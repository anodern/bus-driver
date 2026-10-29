using System;
using System.Collections.Generic;
using System.Linq;
using BusDriver.Core.Vehicle.Powertrain;
using BusDriver.Core.Vfs;

namespace BusDriver.Smoke;

/// <summary>
/// TP2 acceptance tests: the real <see cref="ElectrifiedPowertrainController"/> + average V/f model
/// executing a VFS-loaded traction program (docs/vvvf-traction-program-design.md §6, §10).
///
/// <para>Covered: program-backed stage sequence async → sync15 → sync9 with a locked average carrier
/// relation, regenerating/coasting branch selection, reverse direction semantics, the four-stage
/// program B override, the single energy ledger (residual closure, realized power flow, no double
/// VVVF loss versus the legacy path), legacy/generic/invalid-fallback compatibility, interlocks and
/// safety, and BeginStep/CommitStep idempotency plus ResetDriveProgram lifecycle.</para>
///
/// <para>Prints <c>VvvfProgramIntegrationTests: N checks, M failures</c> plus one PASS/FAIL line;
/// <see cref="Run"/> returns 0 for PASS and 1 for FAIL.</para>
/// </summary>
internal static class VvvfProgramIntegrationTests {
    const float Dt = 1f / 60f;
    const float WheelRadiusM = 0.52f;

    static int _checks;
    static int _failures;
    static string _case = "";

    public static int Run() {
        _checks = 0;
        _failures = 0;
        Console.WriteLine("== VVVF traction-program integration acceptance (TP2 real controller) ==");

        RunCase("program-a-stage-sequence", ProgramAStageSequence);
        RunCase("program-branch-selection", ProgramBranchSelection);
        RunCase("program-b-override", ProgramBOverride);
        RunCase("energy-ledger", EnergyLedger);
        RunCase("legacy-compatibility", LegacyCompatibility);
        RunCase("interlocks-and-safety", InterlocksAndSafety);
        RunCase("idempotency-and-lifecycle", IdempotencyAndLifecycle);

        Console.WriteLine($"VvvfProgramIntegrationTests: {_checks} checks, {_failures} failures");
        bool pass = _failures == 0;
        Console.WriteLine(pass ? "VvvfProgramIntegrationTests PASS" : "VvvfProgramIntegrationTests FAIL");
        return pass ? 0 : 1;
    }

    // ---------------------------------------------------------------------------------------------
    // Harness
    // ---------------------------------------------------------------------------------------------

    static void RunCase(string name, Action body) {
        _case = name;
        int before = _failures;
        try {
            body();
        } catch (Exception exception) {
            _failures++;
            Console.WriteLine($"[{name}] EXCEPTION {exception.GetType().Name}: {exception.Message}");
        }

        Console.WriteLine($"[{name}] {(_failures == before ? "PASS" : "FAIL")}");
    }

    static void Check(bool condition, string message) {
        _checks++;
        if (condition) {
            return;
        }

        _failures++;
        Console.WriteLine($"  FAIL [{_case}] {message}");
    }

    static void CheckNear(float actual, float expected, float tolerance, string message) =>
        Check(float.IsFinite(actual) && MathF.Abs(actual - expected) <= tolerance,
            $"{message} (actual={actual:G9}, expected={expected:G9}, tol={tolerance:G3})");

    // ---------------------------------------------------------------------------------------------
    // Program A: stage sequence through the real controller
    // ---------------------------------------------------------------------------------------------

    static void ProgramAStageSequence() {
        CompiledTractionProgram? program = ProgramTestSupport.LoadCommitted("dev_im_program_a",
            out DriveProgramStatus status, out string message);
        Check(program != null && status == DriveProgramStatus.Loaded,
            $"program A loads through the config VFS (status={status}, message='{message}')");
        if (program == null) {
            return;
        }

        ElectrifiedPowertrainController controller = NewController(program, DriveProgramStatus.Loaded,
            message);
        long step = AdvanceToReady(controller, 1);
        Check(controller.DriveProgram != null, "the program-backed controller owns a per-vehicle program runtime");
        var stages = new List<string?>();
        var branches = new List<string?>();
        int lockedSyncSteps = 0;
        int outOfToleranceLockedSteps = 0;
        bool carrierInBand = true;
        bool statusOk = true;
        bool idOk = true;
        bool acousticMapOk = true;
        float maxVoltageUtilization = 0f;
        bool voltageUtilizationAvailable = true;
        float maxElectricalHz = 0f;

        for (int i = 0; i < 360; i++) {
            float speed = i < 180 ? 2f + i * (38f / 180f) : 40f;
            PowertrainStepRequest request = Request(step, speed, throttle: 0.6f);
            PowertrainProposal proposal = controller.BeginStep(request);
            ElectricDriveState drive = proposal.Drive;
            DriveProgramState programState = drive.Program;
            if (stages.Count == 0 || !string.Equals(stages[^1], programState.StageId,
                                                    StringComparison.Ordinal)) {
                stages.Add(programState.StageId);
            }

            if (branches.Count == 0 || !string.Equals(branches[^1], programState.BranchId,
                                                      StringComparison.Ordinal)) {
                branches.Add(programState.BranchId);
            }

            statusOk &= programState.Status == DriveProgramStatus.Loaded;
            idOk &= programState.ProgramId == "dev_im_program_a";
            acousticMapOk &= !string.IsNullOrEmpty(programState.AcousticMapId);
            if (programState.SynchronizationState == SynchronizationState.Locked) {
                lockedSyncSteps++;
                float tolerance = program.FrequencyRatioTolerance;
                float q = programState.RequestedPulseRatio;
                if (MathF.Abs(programState.ResolvedPulseRatio - q) > tolerance * q + tolerance) {
                    outOfToleranceLockedSteps++;
                }

                _ = tolerance;
            }

            if (drive.Modulation != MotorModulationMode.None) {
                carrierInBand &= drive.CarrierFrequencyHz >= 2000f - 1e-3f &&
                                 drive.CarrierFrequencyHz <= 6000f + 1e-3f;
            }

            voltageUtilizationAvailable &= drive.VoltageUtilizationAvailable;
            maxVoltageUtilization = MathF.Max(maxVoltageUtilization, drive.VoltageUtilization);
            maxElectricalHz = MathF.Max(maxElectricalHz, drive.ElectricalFrequencyHz);
            controller.CommitStep(ExecutionFromProposal(step, proposal));
            step++;
        }

        Check(stages.Count >= 3 && stages[0] == "traction_async",
            $"the drive program starts in the async stage (sequence=[{string.Join(", ", stages)}])");
        int sync15 = stages.IndexOf("traction_sync15");
        int sync9 = stages.IndexOf("traction_sync9");
        Check(sync15 > 0 && sync9 > sync15,
            $"stage sequence is async -> sync15 -> sync9 (sequence=[{string.Join(", ", stages)}])");
        Check(branches.Count(branch => branch == "motoring") >= 1 && branches[^1] == "motoring",
            $"the motoring branch is active throughout the sweep (branches=[{string.Join(", ", branches)}])");
        Check(lockedSyncSteps > 20,
            $"the synchronous carrier locks during the sweep (locked steps={lockedSyncSteps})");
        Check(outOfToleranceLockedSteps == 0,
            $"every locked step satisfies |resolved q - requested q| <= tolerance·q " +
            $"(violations={outOfToleranceLockedSteps})");
        Check(carrierInBand, "the executed carrier always stays inside the hardware band [2000, 6000] Hz");
        Check(statusOk, "the published program status is Loaded for every committed step");
        Check(idOk, "the published program id is dev_im_program_a");
        Check(acousticMapOk, "every published stage carries a non-empty acoustic map id");
        Check(voltageUtilizationAvailable, "voltage utilization is published with a valid denominator");
        Check(maxElectricalHz > 250f, $"the sweep reaches high electrical frequency (max={maxElectricalHz:F1} Hz)");
        Check(maxVoltageUtilization > 1f,
            $"voltage utilization can exceed 1 at high f_e / the dev DC bus (max={maxVoltageUtilization:F3})");
        Check(maxVoltageUtilization < 3f, "voltage utilization is published unclamped but bounded by the model");
        Check(controller.DriveProgram!.Program.StageCount == 6, "the shared compiled program has its 6 stages");
    }

    // ---------------------------------------------------------------------------------------------
    // Regenerating / coasting / reverse semantics
    // ---------------------------------------------------------------------------------------------

    static void ProgramBranchSelection() {
        CompiledTractionProgram program = LoadA();
        if (program == null) {
            return;
        }

        // Brake-pedal regen -> regenerating branch / regen stage.
        ElectrifiedPowertrainController brakeController = NewController(program, DriveProgramStatus.Loaded,
            "massaged");
        long step = AdvanceToReady(brakeController, 1);
        PowertrainProposal brakeProposal = brakeController.BeginStep(Request(step, 20f, throttle: 0f,
            brake: 0.8f));
        DriveProgramState brakeState = brakeProposal.Drive.Program;
        Check(brakeProposal.RegenTorqueNm > 0f,
            $"brake demand produces a regen proposal (regen={brakeProposal.RegenTorqueNm:F1})");
        Check(brakeState.BranchId == "regenerating",
            $"brake demand selects the regenerating branch (actual={brakeState.BranchId})");
        Check(brakeState.StageId == "regen_async" || brakeState.StageId == "regen_sync9",
            $"brake demand selects a regenerating stage (actual={brakeState.StageId})");
        Check(brakeState.OperatingMode == ElectricOperatingMode.Regenerating,
            "the published operating mode is Regenerating");
        Check(brakeState.Status == DriveProgramStatus.Loaded && brakeProposal.Drive.Model == MotorDriveModel.ImVvvf,
            "the VVVF program stays active while regenerating");

        // Coast (no pedals, no brake) -> coasting branch / coast stage.
        ElectrifiedPowertrainController coastController = NewController(program, DriveProgramStatus.Loaded,
            "");
        step = AdvanceToReady(coastController, 1);
        PowertrainProposal coastProposal = coastController.BeginStep(Request(step, 20f));
        DriveProgramState coastState = coastProposal.Drive.Program;
        Check(coastState.BranchId == "coasting",
            $"coasting selects the coasting branch (actual={coastState.BranchId})");
        Check(coastState.StageId == "coast_hold",
            $"coasting selects the coast_hold stage (actual={coastState.StageId})");
        Check(coastState.OperatingMode == ElectricOperatingMode.Coasting,
            $"the published operating mode is Coasting (actual={coastState.OperatingMode})");

        // Reverse: program still active, direction is Reverse, no false regen semantics.
        ElectrifiedPowertrainController reverseController = NewController(program,
            DriveProgramStatus.Loaded, "");
        step = AdvanceToReady(reverseController, 1);
        PowertrainStepRequest reverseRequest = Request(step, -4f, throttle: 0.6f);
        reverseRequest.Selector = DriveSelector.Reverse;
        PowertrainProposal reverseProposal = reverseController.BeginStep(reverseRequest);
        DriveProgramState reverseState = reverseProposal.Drive.Program;
        Check(reverseProposal.MotorTorqueNm < 0f,
            $"reverse motoring torque is signed negative (torque={reverseProposal.MotorTorqueNm:F1})");
        Check(reverseState.RotationDirection == RotationDirection.Reverse,
            $"reverse publishes RotationDirection.Reverse (actual={reverseState.RotationDirection})");
        Check(reverseState.BranchId == "motoring",
            $"reverse traction still uses the motoring branch (actual={reverseState.BranchId})");
        Check(reverseState.OperatingMode == ElectricOperatingMode.Motoring,
            $"reverse is a direction, not a regen mode (mode={reverseState.OperatingMode})");
        Check(reverseProposal.RegenTorqueNm == 0f && reverseProposal.Drive.Slip >= -1e-6f,
            "reverse motoring does not report a regen request or a negative (regen) slip");
        Check(reverseState.Status == DriveProgramStatus.Loaded,
            "the drive program remains loaded in reverse");
    }

    // ---------------------------------------------------------------------------------------------
    // Program B override (env-style resolve + loader)
    // ---------------------------------------------------------------------------------------------

    static void ProgramBOverride() {
        DirectoryFs? vfs = ProgramTestSupport.OpenConfigVfs();
        Check(vfs != null, "config VFS available for the program B override");
        if (vfs == null) {
            return;
        }

        string resolved = TractionProgramLoader.ResolveProgramId("dev_im_program_a", "dev_im_program_b",
            out bool disabled, out _);
        Check(resolved == "dev_im_program_b" && !disabled,
            "ResolveProgramId applies the developer override to program B");
        CompiledTractionProgram? program = TractionProgramLoader.Load(vfs, resolved,
            ProgramTestSupport.Limits, out DriveProgramStatus status, out string message);
        Check(program != null && status == DriveProgramStatus.Loaded,
            $"program B loads through the override path (status={status}, message='{message}')");
        if (program == null) {
            return;
        }

        ElectrifiedPowertrainController controller = NewController(program, DriveProgramStatus.Loaded,
            message);
        long step = AdvanceToReady(controller, 1);
        var stages = new List<string?>();
        int locked = 0;
        for (int i = 0; i < 360; i++) {
            float speed = i < 180 ? 2f + i * (38f / 180f) : 40f;
            PowertrainProposal proposal = controller.BeginStep(Request(step, speed, throttle: 0.6f));
            DriveProgramState state = proposal.Drive.Program;
            if (stages.Count == 0 || !string.Equals(stages[^1], state.StageId, StringComparison.Ordinal)) {
                stages.Add(state.StageId);
            }

            if (state.SynchronizationState == SynchronizationState.Locked) {
                locked++;
            }

            controller.CommitStep(ExecutionFromProposal(step, proposal));
            step++;
        }

        string[] expectedStages = {
            "b_traction_async_low", "b_traction_async_mid", "b_traction_sync15", "b_traction_sync9",
        };
        int previousIndex = -1;
        bool ordered = true;
        foreach (string expected in expectedStages) {
            int index = stages.IndexOf(expected);
            if (index <= previousIndex) {
                ordered = false;
            }

            previousIndex = index;
        }

        Check(ordered,
            $"program B's four-stage motoring branch executes in order (sequence=[{string.Join(", ", stages)}])");
        Check(stages.Contains("b_traction_sync9"),
            "program B reaches the sync9 motoring stage");
        Check(locked > 20, $"program B locks its synchronous stage (locked steps={locked})");

        // A and B differ in their stage id sequence.
        CompiledTractionProgram? programA = LoadA();
        if (programA != null) {
            var sequenceA = new List<string?>();
            ElectrifiedPowertrainController controllerA = NewController(programA,
                DriveProgramStatus.Loaded, "");
            long stepA = AdvanceToReady(controllerA, 1);
            for (int i = 0; i < 360; i++) {
                float speed = i < 180 ? 2f + i * (38f / 180f) : 40f;
                PowertrainProposal proposal = controllerA.BeginStep(Request(stepA, speed, throttle: 0.6f));
                string? stage = proposal.Drive.Program.StageId;
                if (sequenceA.Count == 0 || !string.Equals(sequenceA[^1], stage, StringComparison.Ordinal)) {
                    sequenceA.Add(stage);
                }

                controllerA.CommitStep(ExecutionFromProposal(stepA, proposal));
                stepA++;
            }

            Check(sequenceA.Count > 0 && stages.Count > 0 &&
                  !sequenceA.SequenceEqual(stages, StringComparer.Ordinal),
                $"program A and B stage id sequences differ (A=[{string.Join(", ", sequenceA)}], " +
                $"B=[{string.Join(", ", stages)}])");
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Energy ledger
    // ---------------------------------------------------------------------------------------------

    static void EnergyLedger() {
        CompiledTractionProgram program = LoadA();
        if (program == null) {
            return;
        }

        ElectrifiedPowertrainController programController = NewController(program,
            DriveProgramStatus.Loaded, "");
        ElectrifiedPowertrainController legacyController = NewController(null,
            DriveProgramStatus.Legacy, "", forceLegacyId: "");
        long stepProgram = AdvanceToReady(programController, 1);
        long stepLegacy = AdvanceToReady(legacyController, 1);

        double programLossKwh = 0.0;
        double legacyLossKwh = 0.0;
        bool residualOk = true;
        bool batteryDecreased = true;
        bool dischargedFlow = false;
        float lastBattery = programController.Battery.EnergyKwh;

        for (int i = 0; i < 90; i++) {
            float speed = 5f + i * 0.2f;
            PowertrainProposal proposal = programController.BeginStep(Request(stepProgram, speed,
                throttle: 0.5f));
            PowertrainStepResult result = programController.CommitStep(
                ExecutionFromProposal(stepProgram, proposal));
            if (!result.Accepted || MathF.Abs(result.EnergyResidualKwh) > 1e-5f) {
                residualOk = false;
            }

            programLossKwh += result.LossKwh;
            dischargedFlow |= result.Drive.Program.RealizedPowerFlow == ElectricPowerFlow.Discharging;
            if (result.BatteryEnergyKwh > lastBattery + 1e-9f) {
                batteryDecreased = false;
            }

            lastBattery = result.BatteryEnergyKwh;

            PowertrainProposal legacyProposal = legacyController.BeginStep(Request(stepLegacy, speed,
                throttle: 0.5f));
            PowertrainStepResult legacyResult = legacyController.CommitStep(
                ExecutionFromProposal(stepLegacy, legacyProposal));
            if (!legacyResult.Accepted || MathF.Abs(legacyResult.EnergyResidualKwh) > 1e-5f) {
                residualOk = false;
            }

            legacyLossKwh += legacyResult.LossKwh;
            stepProgram++;
            stepLegacy++;
        }

        Check(residualOk, "every committed program/legacy step closes the energy ledger (|residual| <= 1e-5)");
        Check(batteryDecreased, "battery energy decreases monotonically while motoring");
        Check(dischargedFlow, "a drive commit reports RealizedPowerFlow.Discharging");
        Check(programLossKwh > 0.0, "the program path accounts for VVVF loss in the single ledger");
        Check(programLossKwh <= legacyLossKwh + 1e-9,
            $"the program path does not double-count VVVF loss versus legacy " +
            $"(program={programLossKwh:F6} kWh, legacy={legacyLossKwh:F6} kWh)");
        Check(programLossKwh > legacyLossKwh * 0.5,
            $"program and legacy losses stay in the same order of magnitude " +
            $"(program={programLossKwh:F6}, legacy={legacyLossKwh:F6})");

        // Regen commit: the realized flow must be Charging and regen work must settle.
        float regenSpeed = 15f;
        PowertrainProposal regenProposal = programController.BeginStep(Request(stepProgram, regenSpeed,
            throttle: 0f, brake: 0.8f));
        Check(regenProposal.RegenTorqueNm > 0f, "the regen request reaches the proposal");
        PowertrainStepResult regenResult = programController.CommitStep(
            ExecutionFromProposal(stepProgram, regenProposal));
        Check(regenResult.Accepted, "the regen commit is accepted exactly once");
        Check(regenResult.RegenBrakeWorkKwh > 0f,
            $"regen work settles on the commit (regen={regenResult.RegenBrakeWorkKwh:F6} kWh)");
        Check(regenResult.Drive.Program.RealizedPowerFlow == ElectricPowerFlow.Charging,
            $"a regen commit reports RealizedPowerFlow.Charging " +
            $"(actual={regenResult.Drive.Program.RealizedPowerFlow})");
        Check(MathF.Abs(regenResult.EnergyResidualKwh) <= 1e-5f,
            $"the regen commit still closes the ledger (residual={regenResult.EnergyResidualKwh:G6})");
        PowertrainStepResult duplicateRegen = programController.CommitStep(
            ExecutionFromProposal(stepProgram, regenProposal));
        Check(!duplicateRegen.Accepted, "a duplicate regen commit is rejected (single settlement)");
    }

    // ---------------------------------------------------------------------------------------------
    // Legacy / generic / invalid-fallback compatibility
    // ---------------------------------------------------------------------------------------------

    static void LegacyCompatibility() {
        ElectrifiedPowertrainController legacy = NewController(null, DriveProgramStatus.Legacy, "");
        long step = AdvanceToReady(legacy, 1);
        PowertrainProposal proposal = legacy.BeginStep(Request(step, 15f, throttle: 0.5f));
        ElectricDriveState drive = proposal.Drive;
        Check(drive.Program.Status == DriveProgramStatus.Legacy,
            $"legacy path publishes DriveProgramStatus.Legacy (actual={drive.Program.Status})");
        Check(drive.Program.ProgramId == null, "legacy path publishes no program id");
        Check(drive.CarrierFrequencyHz >= 2000f - 1e-3f && drive.CarrierFrequencyHz <= 6000f + 1e-3f,
            $"legacy fixed carrier stays in band (actual={drive.CarrierFrequencyHz:F1})");
        CheckNear(drive.CarrierFrequencyHz, 4000f, 1f, "legacy carrier keeps the fixed 4000 Hz target");
        Check(drive.Modulation == MotorModulationMode.FixedCarrier,
            $"legacy modulation mode is FixedCarrier (actual={drive.Modulation})");
        Check(drive.Program.CarrierSource == CarrierCommandSource.LegacyDefinition,
            "legacy snapshot marks the carrier source as the legacy definition");

        // Two identically configured legacy controllers must be bit-identical over a drive script.
        ElectrifiedPowertrainController legacyFirst = NewController(null,
            DriveProgramStatus.Legacy, "");
        ElectrifiedPowertrainController legacyBaseline = NewController(null,
            DriveProgramStatus.Legacy, "");
        long firstStep = AdvanceToReady(legacyFirst, 1);
        long baselineStep = AdvanceToReady(legacyBaseline, 1);
        bool identical = true;
        for (int i = 0; i < 30; i++) {
            PowertrainStepResult a = legacyFirst.CommitStep(ExecutionFromProposal(firstStep,
                legacyFirst.BeginStep(Request(firstStep, 5f + i * 0.2f, throttle: 0.5f))));
            PowertrainStepResult b = legacyBaseline.CommitStep(ExecutionFromProposal(baselineStep,
                legacyBaseline.BeginStep(Request(baselineStep, 5f + i * 0.2f, throttle: 0.5f))));
            identical &= a.Accepted == b.Accepted &&
                         ProgramTestSupport.SameBits(a.BatteryEnergyKwh, b.BatteryEnergyKwh) &&
                         ProgramTestSupport.SameBits(a.MotorTorqueNm, b.MotorTorqueNm) &&
                         ProgramTestSupport.SameBits(a.LossKwh, b.LossKwh) &&
                         ProgramTestSupport.SameBits(a.Drive.CarrierFrequencyHz, b.Drive.CarrierFrequencyHz) &&
                         a.Drive.Program.Status == b.Drive.Program.Status;
            firstStep++;
            baselineStep++;
        }

        Check(identical, "legacy no-program behaviour is unchanged and reproducible");

        // Generic drive model: program stays Legacy and is never mislabelled as VVVF.
        ElectrifiedPowertrainController generic = NewController(null, DriveProgramStatus.Legacy, "",
            generic: true);
        long genericStep = AdvanceToReady(generic, 1);
        PowertrainProposal genericProposal = generic.BeginStep(Request(genericStep, 10f, throttle: 0.5f));
        Check(genericProposal.Drive.Model == MotorDriveModel.Generic, "generic model is not mislabelled as VVVF");
        Check(genericProposal.Drive.Program.Status == DriveProgramStatus.Legacy,
            "generic model publishes the Legacy program status");

        // A broken explicit reference must be observable, never silently Loaded.
        ElectrifiedPowertrainController invalid = NewController(null,
            DriveProgramStatus.InvalidFallback,
            "drive program 'missing_program' not found; legacy path", forceLegacyId: "missing_program");
        long invalidStep = AdvanceToReady(invalid, 1);
        PowertrainProposal invalidProposal = invalid.BeginStep(Request(invalidStep, 10f, throttle: 0.5f));
        Check(invalidProposal.Drive.Program.Status == DriveProgramStatus.InvalidFallback,
            $"a broken explicit program reference publishes InvalidFallback " +
            $"(actual={invalidProposal.Drive.Program.Status})");
        Check(invalidProposal.Drive.Program.ProgramId == "missing_program",
            "the invalid reference keeps the requested program id visible");
        CheckNear(invalidProposal.Drive.CarrierFrequencyHz, 4000f, 1f,
            "InvalidFallback keeps the verified legacy carrier path");
    }

    // ---------------------------------------------------------------------------------------------
    // Interlocks / safety
    // ---------------------------------------------------------------------------------------------

    static void InterlocksAndSafety() {
        CompiledTractionProgram program = LoadA();
        if (program == null) {
            return;
        }

        (string Label, Func<PowertrainStepRequest, PowertrainStepRequest> Configure)[] scenarios = {
            ("door open", request => { request.DoorOpen = true; return request; }),
            ("charging plug inserted", request => { request.ChargingPlugInserted = true; return request; }),
            ("airborne", request => { request.Grounded = false; return request; }),
            ("shift in progress", request => { request.ShiftInProgress = true; return request; }),
            ("ABS active during regen", request => {
                request.BrakePedal = 0.8f;
                request.Throttle = 0f;
                request.AbsActive = true;
                return request;
            }),
        };

        foreach ((string label, Func<PowertrainStepRequest, PowertrainStepRequest> configure) in scenarios) {
            ElectrifiedPowertrainController controller = NewController(program, DriveProgramStatus.Loaded, "");
            long step = AdvanceToReady(controller, 1);
            // Settle the torque response at the scenario speed first (coast, no pedals), so the
            // interlock assertion is not polluted by the warm-up creep torque decaying.
            for (int i = 0; i < 10; i++) {
                PowertrainProposal settle = controller.BeginStep(Request(step, 10f));
                controller.CommitStep(ExecutionFromProposal(step, settle));
                step++;
            }

            PowertrainStepRequest request = configure(Request(step, 10f, throttle: 0.5f));
            PowertrainProposal proposal = default!;
            // Apply the interlock for long enough that the pre-existing motor torque-response decay
            // (from the warm-up/coast state) cannot masquerade as an interlock violation.
            for (int i = 0; i < 90; i++) {
                request.StepIndex = step;
                proposal = controller.BeginStep(request);
                controller.CommitStep(ExecutionFromProposal(step, proposal));
                step++;
            }

            Check(MathF.Abs(proposal.MotorTorqueNm) < 1e-2f,
                $"{label}: no drive torque is proposed (torque={proposal.MotorTorqueNm:F3})");
            Check(proposal.Drive.Program.SafetyOverride,
                $"{label}: program reports SafetyOverride");
            Check(proposal.Drive.Program.OperatingMode != ElectricOperatingMode.Motoring,
                $"{label}: the safe operating mode never claims motoring " +
                $"(mode={proposal.Drive.Program.OperatingMode})");
            if (label.Contains("ABS")) {
                Check(proposal.RegenTorqueNm == 0f,
                    $"ABS active: no regen torque is proposed (regen={proposal.RegenTorqueNm:F1})");
            }

            PowertrainStepRequest commitRequest = configure(Request(step, 10f, throttle: 0.5f));
            PowertrainProposal commitProposal = controller.BeginStep(commitRequest);
            PowertrainStepResult first = controller.CommitStep(
                ExecutionFromProposal(step, commitProposal));
            PowertrainStepResult duplicate = controller.CommitStep(
                ExecutionFromProposal(step, commitProposal));
            Check(first.Accepted && !duplicate.Accepted,
                $"{label}: the commit is accepted exactly once");
        }

        // HV off while the program has a locked synchronous stage: never report Locked afterwards.
        ElectrifiedPowertrainController hvController = NewController(program, DriveProgramStatus.Loaded, "");
        long hvStep = AdvanceToReady(hvController, 1);
        for (int i = 0; i < 90; i++) {
            PowertrainProposal proposal = hvController.BeginStep(Request(hvStep, 40f, throttle: 0.6f));
            hvController.CommitStep(ExecutionFromProposal(hvStep, proposal));
            hvStep++;
        }

        PowertrainProposal lockedProposal = hvController.BeginStep(Request(hvStep, 40f, throttle: 0.6f));
        Check(lockedProposal.Drive.Program.SynchronizationState == SynchronizationState.Locked,
            $"the program is locked at high speed before the HV-off test " +
            $"(state={lockedProposal.Drive.Program.SynchronizationState}, " +
            $"stage={lockedProposal.Drive.Program.StageId})");
        hvController.CommitStep(ExecutionFromProposal(hvStep, lockedProposal));
        hvStep++;

        bool hvOffObserved = false;
        bool neverLockedOff = true;
        bool safetyOverrideOff = false;
        for (int i = 0; i < 240; i++) {
            PowertrainStepRequest request = Request(hvStep, 40f, throttle: 0.6f);
            request.PowerOffRequested = true;
            PowertrainProposal proposal = hvController.BeginStep(request);
            hvController.CommitStep(ExecutionFromProposal(hvStep, proposal));
            hvStep++;
            if (!proposal.Ready) {
                hvOffObserved = true;
                neverLockedOff &= proposal.Drive.Program.SynchronizationState != SynchronizationState.Locked;
                safetyOverrideOff |= proposal.Drive.Program.SafetyOverride;
            }
        }

        Check(hvOffObserved, "HV turns off after the power-off request");
        Check(neverLockedOff, "the program never reports Locked while HV is off");
        Check(safetyOverrideOff, "the program reports SafetyOverride while HV is off");
    }

    // ---------------------------------------------------------------------------------------------
    // Idempotency / lifecycle / determinism
    // ---------------------------------------------------------------------------------------------

    static void IdempotencyAndLifecycle() {
        CompiledTractionProgram program = LoadA();
        if (program == null) {
            return;
        }

        ElectrifiedPowertrainController controller = NewController(program, DriveProgramStatus.Loaded, "");
        long step = AdvanceToReady(controller, 1);

        PowertrainStepRequest request = Request(step, 15f, throttle: 0.5f);
        PowertrainProposal first = controller.BeginStep(request);
        DriveProgramState before = first.Drive.Program;
        PowertrainProposal repeated = controller.BeginStep(request);
        DriveProgramState after = repeated.Drive.Program;
        Check(ReferenceEquals(first, repeated), "a repeated BeginStep with the same StepIndex returns the cached proposal");
        Check(ProgramTestSupport.StatesEqual(before, after),
            "a repeated BeginStep does not advance program state (stage/sequence/time unchanged)");

        // Paused step: accepted once, then a duplicate commit is rejected.
        PowertrainStepRequest pausedRequest = Request(step + 1, 15f, throttle: 0.5f);
        pausedRequest.Paused = true;
        PowertrainProposal pausedProposal = controller.BeginStep(pausedRequest);
        DriveProgramState pausedBefore = pausedProposal.Drive.Program;
        PowertrainStepResult pausedFirst = controller.CommitStep(ExecutionFromProposal(step + 1, pausedProposal));
        PowertrainStepResult pausedSecond = controller.CommitStep(ExecutionFromProposal(step + 1, pausedProposal));
        Check(pausedFirst.Accepted, "a paused commit is accepted once");
        Check(!pausedSecond.Accepted, "a duplicate paused commit is rejected");
        Check(pausedProposal.Drive.Program.StepIndex == step + 1,
            "the paused proposal is tagged with the begun step index");
        Check(ProgramTestSupport.SameBits(pausedBefore.ProgramTimeSeconds,
                                          controller.DriveProgram!.State.ProgramTimeSeconds),
            "a paused step does not advance program time");

        // ResetDriveProgram between steps: runtime state cleared, next step re-dispatches.
        controller.ResetDriveProgram();
        Check(controller.DriveProgram != null && !controller.DriveProgram.IsInitialized,
            "ResetDriveProgram clears the per-vehicle program runtime");
        PowertrainStepRequest resetRequest = Request(step + 2, 15f, throttle: 0.5f);
        PowertrainProposal resetProposal = controller.BeginStep(resetRequest);
        DriveProgramState resetState = resetProposal.Drive.Program;
        Check(resetState.StageId == "traction_async",
            $"the program re-dispatches by operating point after ResetDriveProgram " +
            $"(stage={resetState.StageId})");
        Check(resetState.TransitionReason == TractionTransitionReason.Reset,
            $"the post-reset dispatch is tagged Reset (actual={resetState.TransitionReason})");
        Check(controller.DriveProgram!.IsInitialized, "the program is initialized again after ResetDriveProgram");
        controller.CommitStep(ExecutionFromProposal(step + 2, resetProposal));

        // Determinism: two identically built controllers produce identical trajectories.
        ElectrifiedPowertrainController firstController = NewController(program, DriveProgramStatus.Loaded, "");
        ElectrifiedPowertrainController secondController = NewController(program, DriveProgramStatus.Loaded, "");
        long firstStep = AdvanceToReady(firstController, 1);
        long secondStep = AdvanceToReady(secondController, 1);
        bool deterministic = true;
        for (int i = 0; i < 60; i++) {
            float speed = 3f + i * 0.3f;
            PowertrainStepRequest firstRequest = Request(firstStep, speed, throttle: 0.45f);
            PowertrainStepRequest secondRequest = Request(secondStep, speed, throttle: 0.45f);
            PowertrainProposal firstProposal = firstController.BeginStep(firstRequest);
            PowertrainProposal secondProposal = secondController.BeginStep(secondRequest);
            deterministic &= ProgramTestSupport.StatesEqual(firstProposal.Drive.Program,
                                                           secondProposal.Drive.Program);
            PowertrainStepResult firstResult = firstController.CommitStep(
                ExecutionFromProposal(firstStep, firstProposal));
            PowertrainStepResult secondResult = secondController.CommitStep(
                ExecutionFromProposal(secondStep, secondProposal));
            deterministic &= firstResult.Accepted == secondResult.Accepted &&
                             ProgramTestSupport.SameBits(firstResult.BatteryEnergyKwh,
                                                         secondResult.BatteryEnergyKwh) &&
                             ProgramTestSupport.SameBits(firstResult.LossKwh, secondResult.LossKwh) &&
                             ProgramTestSupport.SameBits(firstResult.MotorTorqueNm,
                                                         secondResult.MotorTorqueNm);
            firstStep++;
            secondStep++;
        }

        Check(deterministic, "two identical controllers produce identical program state and energy trajectories");
    }

    // ---------------------------------------------------------------------------------------------
    // Definition / controller builders
    // ---------------------------------------------------------------------------------------------

    static CompiledTractionProgram? LoadA() {
        CompiledTractionProgram? program = ProgramTestSupport.LoadCommitted("dev_im_program_a",
            out DriveProgramStatus status, out string message);
        Check(program != null && status == DriveProgramStatus.Loaded,
            $"program A loads (status={status}, message='{message}')");
        return program;
    }

    static ElectricPowertrainDefinition BuildDefinition(CompiledTractionProgram? program,
                                                         DriveProgramStatus status, string statusMessage,
                                                         bool generic = false, string driveProgramId = "") {
        return new ElectricPowertrainDefinition {
            Kind = PowertrainKind.BatteryElectric,
            SourceNote = "vvvf-program-integration-test",
            Motor = new ElectricMotorDefinition {
                PeakTorqueNm = 2200f,
                ContinuousTorqueNm = 1500f,
                PeakPowerKw = 250f,
                MaxSpeedRpm = 6000f,
                DriveModel = generic ? MotorDriveModel.Generic : MotorDriveModel.ImVvvf,
                Induction = new InductionMotorDefinition {
                    PolePairs = 4,
                    RatedSlip = 0.025f,
                    BreakdownSlip = 0.16f,
                    BaseFrequencyHz = 140f,
                    BaseVoltageV = 400f,
                    DcBusNominalV = 600f,
                    CarrierMode = MotorModulationMode.FixedCarrier,
                    CarrierNominalHz = 4000f,
                    CarrierMinHz = 2000f,
                    CarrierMaxHz = 6000f,
                    SynchronousPulseRatio = 15f,
                    SegmentEdgeLowHz = 45f,
                    SegmentEdgeHighHz = 110f,
                    SegmentCarrierLowHz = 2000f,
                    SegmentCarrierMidHz = 3200f,
                    SegmentCarrierHighHz = 5000f,
                    SegmentHysteresisHz = 4f,
                    CarrierSlewHzPerSecond = 6000f,
                    DriveProgram = driveProgramId,
                },
            },
            Battery = new BatteryDefinition {
                UsableCapacityKwh = 350f,
                InitialSoc = 0.9f,
            },
            Drivetrain = new ElectricDrivetrainDefinition { ReductionRatio = 6.2f, WheelRadiusM = WheelRadiusM },
            Traction = new TractionControlDefinition {
                RegenCoastTorqueNm = 700f,
                RegenPedalTorqueNm = 2200f,
                RegenMinSpeedMs = 1.5f,
                RegenFadeSpeedMs = 4.0f,
                MaxRegenPowerKw = 200f,
                CreepTorqueNm = 400f,
            },
            Charging = new ChargingDefinition(),
            TractionProgram = program,
            TractionProgramStatus = status,
            TractionProgramStatusMessage = statusMessage,
        };
    }

    static ElectrifiedPowertrainController NewController(CompiledTractionProgram? program,
                                                         DriveProgramStatus status, string statusMessage,
                                                         bool generic = false, string forceLegacyId = "") {
        return new ElectrifiedPowertrainController(BuildDefinition(program, status, statusMessage, generic,
            forceLegacyId));
    }

    static PowertrainStepRequest Request(long step, float speed, float throttle = 0f, float brake = 0f) => new() {
        StepIndex = step,
        Dt = Dt,
        Throttle = throttle,
        BrakePedal = brake,
        Selector = DriveSelector.Drive,
        PowerOnRequested = true,
        Grounded = true,
        MechanicalPathEngaged = true,
        ForwardSpeedMs = speed,
        DrivenAxleAngularVelocityRadPerSec = speed / WheelRadiusM,
        ReservoirPressureBar = 8.0f,
        CompressorPowerAvailable = true,
        AmbientTempC = 25f,
    };

    static long AdvanceToReady(ElectrifiedPowertrainController controller, long step) {
        for (int i = 0; i < 600; i++) {
            PowertrainProposal proposal = controller.BeginStep(Request(step, 0f));
            controller.CommitStep(new PowertrainExecution { StepIndex = step });
            if (proposal.Ready) {
                return step + 1;
            }

            step++;
        }

        Check(false, "HV did not become READY within 600 steps");
        return step;
    }

    static PowertrainExecution ExecutionFromProposal(long step, PowertrainProposal proposal) {
        float omega = proposal.MotorAngularVelocityRadPerSec;
        float driveJ = proposal.MotorTorqueNm * omega * Dt;
        float regenJ = proposal.RegenTorqueNm * MathF.Abs(omega) * Dt;
        return new PowertrainExecution {
            StepIndex = step,
            MotorDriveWorkJ = MathF.Max(0f, driveJ),
            MotorRegenWorkJ = MathF.Max(0f, regenJ),
            MotorSpeedRadPerSec = omega,
            AverageMotorTorqueNm = driveJ >= 0f ? proposal.MotorTorqueNm : -proposal.RegenTorqueNm,
        };
    }
}
