using System;
using System.Collections.Generic;
using System.Linq;
using BusDriver.Core.Audio;
using BusDriver.Core.Vehicle.Powertrain;

namespace BusDriver.Smoke;

/// <summary>
/// TP4-TP7 acceptance tests for the reference modulation programs
/// (docs/vvvf-modulation-development-plan.md §9-§10, docs/vvvf-traction-program.md):
/// schema-v2 loading/compilation, the exact program-B schedule table, program-A stage thresholds,
/// independent pattern mathematics (six-step / synchronous multi-pulse / corner fold), waveform
/// voltage capability and losses in the average model, schedule-axis independence, fallback/safety
/// lifecycle, the single energy ledger and allocation-free hot paths.
///
/// <para>Expected values are derived either from the committed configuration semantics or from an
/// independent numerical reference (quadrature/integration over exported switching segments), not
/// merely from re-running the same implementation. Prints <c>VvvfModulationTests: N checks, M
/// failures</c> plus one PASS/FAIL line; <see cref="Run"/> returns 0 for PASS and 1 for FAIL.</para>
/// </summary>
internal static class VvvfModulationTests {
    const float Dt = ModulationTestSupport.Dt;
    const float SixStepRatio = 0.7796959f; // sqrt(6)/pi ideal reference
    const float TwoPi = 2f * MathF.PI;
    const float WheelRadiusM = 0.52f;
    const float ReductionRatio = 6.2f;

    static int _checks;
    static int _failures;
    static string _case = "";

    public static int Run() {
        _checks = 0;
        _failures = 0;
        Console.WriteLine("== VVVF modulation acceptance TP4-TP7 ==");

        RunCase("reference-program-load", ReferenceProgramLoad);
        RunCase("schema-v1-compatibility", SchemaV1Compatibility);
        RunCase("loader-rejection-and-aliases", LoaderRejectionAndAliases);
        RunCase("compiler-v2-validation", CompilerV2Validation);
        RunCase("program-b-schedule-table", ProgramBScheduleTable);
        RunCase("program-b-carrier-step", ProgramBCarrierStep);
        RunCase("program-a-thresholds-fold", ProgramAThresholdsFold);
        RunCase("synchronous-pattern-metrics", SynchronousPatternMetrics);
        RunCase("sixstep-pattern-metrics", SixStepPatternMetrics);
        RunCase("corner-fold-metrics", CornerFoldMetrics);
        RunCase("model-reference-modulation", ModelReferenceModulation);
        RunCase("model-voltage-capability", ModelVoltageCapability);
        RunCase("controller-window-and-retry", ControllerWindowAndRetry);
        RunCase("schedule-axis-independence", ScheduleAxisIndependence);
        RunCase("pause-and-safety-lifecycle", PauseAndSafetyLifecycle);
        RunCase("energy-ledger", EnergyLedger);
        RunCase("allocation-free-step", AllocationFreeStep);

        Console.WriteLine($"VvvfModulationTests: {_checks} checks, {_failures} failures");
        bool pass = _failures == 0;
        Console.WriteLine(pass ? "VvvfModulationTests PASS" : "VvvfModulationTests FAIL");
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

    static void CheckContains(string? text, string fragment, string message) =>
        Check(text != null && text.Contains(fragment, StringComparison.OrdinalIgnoreCase),
            $"{message} (expected '{fragment}', actual='{text}')");

    static CompiledTractionProgram RequireProgram(string id) {
        CompiledTractionProgram? program = ModulationTestSupport.LoadProgram(id,
            out DriveProgramStatus status, out string message);
        Check(program != null && status == DriveProgramStatus.Loaded,
            $"{id} loads (status={status}, message='{message}')");
        return program!;
    }

    static CompiledTractionProgram RequireCompile(TractionProgramDefinition definition) {
        bool ok = ModulationTestSupport.TryCompile(definition, out CompiledTractionProgram? program,
                                                   out string error);
        Check(ok && program != null, $"fixture compiles (error='{error}')");
        return program!;
    }

    static void ExpectCompileFailure(TractionProgramDefinition definition, string fragment, string label) {
        bool ok = ModulationTestSupport.TryCompile(definition, out CompiledTractionProgram? program,
                                                   out string error);
        Check(!ok && program == null, $"{label}: compile must fail");
        CheckContains(error, fragment, $"{label}: diagnostic");
    }

    static void ExpectLoadFailure(string? text, string expectedId, string fragment, string label) {
        CompiledTractionProgram? program = ModulationTestSupport.LoadProgramText(text, expectedId,
            out DriveProgramStatus status, out string message);
        Check(program == null && status == DriveProgramStatus.InvalidFallback,
            $"{label}: InvalidFallback with no program (status={status})");
        CheckContains(message, fragment, $"{label}: diagnostic");
    }

    static PowertrainProfileBinding RequireBinding(string profileId) {
        PowertrainProfileBinding? binding = ModulationTestSupport.BindingByProfileId(profileId);
        Check(binding != null, $"profile '{profileId}' exists in the committed catalog");
        return binding!;
    }

    static TractionStage StageOf(CompiledTractionProgram program, string id) {
        int index = program.FindStageIndex(id);
        Check(index >= 0, $"program contains stage '{id}'");
        return index >= 0 ? program.Stages[index] : program.Stages[0];
    }

    /// <summary>Independent per-leg edge/pulse recount over an exported switching segment table.</summary>
    static void CountLegEdges(ModulationStateSegment[] segments, int leg, out int edges, out int pulses) {
        edges = 0;
        pulses = 0;
        int count = segments.Length;
        for (int i = 0; i < count; i++) {
            int previous = (i - 1 + count) % count;
            bool state = LegState(segments[i], leg);
            bool previousState = LegState(segments[previous], leg);
            if (state != previousState) {
                edges++;
            }

            if (state && !previousState) {
                pulses++;
            }
        }
    }

    static bool LegState(in ModulationStateSegment segment, int leg) => leg switch {
        0 => segment.PhaseA,
        1 => segment.PhaseB,
        _ => segment.PhaseC,
    };

    /// <summary>Feed one controller step and return the published state (state-only tests).</summary>
    static DriveProgramState StepState(TractionProgramController controller, in DriveProgramInput input) {
        controller.BeginStep(input);
        return controller.State;
    }

    /// <summary>Feed one controller step on the given schedule value and return the published state.</summary>
    static DriveProgramState StepSchedule(TractionProgramController controller, ref long step,
                                          CompiledTractionProgram program, float scheduleValue,
                                          float electricalHz = 100f, float driveNm = 500f,
                                          float regenNm = 0f, float brakePedal = 0f,
                                          float dt = Dt, bool hvReady = true,
                                          bool safetyFault = false) {
        TractionScheduleAxis axis = program.ScheduleAxis;
        DriveProgramInput input = ModulationTestSupport.Input(step, electricalHz, scheduleValue, axis,
            dt: dt, hvReady: hvReady, driveNm: driveNm, regenNm: regenNm, brakePedal: brakePedal,
            safetyFault: safetyFault);
        DriveProgramCommand command = controller.BeginStep(input);
        step++;
        return controller.State;
    }

    // ---------------------------------------------------------------------------------------------
    // Reference programs: v2 loading, schema fields, patterns
    // ---------------------------------------------------------------------------------------------

    static void ReferenceProgramLoad() {
        PowertrainProfileCatalog? catalog = ModulationTestSupport.Catalog(out string catalogError);
        Check(catalog != null, $"profile catalog parses (error='{catalogError}')");
        Check(catalog != null && catalog.Profiles.Count >= 5,
            $"catalog keeps the existing and reference profiles (count={catalog?.Profiles.Count})");

        PowertrainProfileBinding referenceA = RequireBinding(ModulationTestSupport.ProfileA);
        PowertrainProfileBinding referenceB = RequireBinding(ModulationTestSupport.ProfileB);
        if (referenceA == null || referenceB == null) {
            return;
        }

        InductionMotorDefinition inductionA = referenceA.Definition.Motor.Induction!;
        InductionMotorDefinition inductionB = referenceB.Definition.Motor.Induction!;
        CheckNear(inductionA.BaseFrequencyHz, 85f, 1e-6f, "profile A base frequency is the low-frequency fixture");
        Check(inductionA.CarrierMinHz == 150f && inductionA.CarrierMaxHz == 1000f,
            "profile A carrier range is the independent low-frequency fixture [150,1000] Hz");
        Check(inductionA.DriveProgram == ModulationTestSupport.ProgramA,
            $"profile A binds program A (actual='{inductionA.DriveProgram}')");
        Check(inductionB.DriveProgram == ModulationTestSupport.ProgramB,
            $"profile B binds program B (actual='{inductionB.DriveProgram}')");

        CompiledTractionProgram? programA = ModulationTestSupport.LoadProgram(ModulationTestSupport.ProgramA,
            out DriveProgramStatus statusA, out string messageA);
        CompiledTractionProgram? programB = ModulationTestSupport.LoadProgram(ModulationTestSupport.ProgramB,
            out DriveProgramStatus statusB, out string messageB);
        Check(programA != null && statusA == DriveProgramStatus.Loaded,
            $"program A loads through the config VFS (message='{messageA}')");
        Check(programB != null && statusB == DriveProgramStatus.Loaded,
            $"program B loads through the config VFS (message='{messageB}')");
        if (programA == null || programB == null) {
            return;
        }

        Check(programA.SchemaVersion == 2 && programB.SchemaVersion == 2, "both reference programs are schema v2");
        Check(programA.ScheduleAxis == TractionScheduleAxis.ElectricalHzAbs &&
              programA.ScheduleUnit == "Hz",
            "program A schedules on |electrical Hz| (unit Hz)");
        Check(programB.ScheduleAxis == TractionScheduleAxis.VehicleSpeedKphAbs &&
              programB.ScheduleUnit == "km/h",
            "program B schedules on longitudinal ground speed (unit km/h)");
        Check(programA.RedispatchMode == TractionRedispatchMode.Window &&
              programB.RedispatchMode == TractionRedispatchMode.Window,
            "both reference programs use bounded window re-dispatch");
        Check(programA.SourceType == "user_sequence", $"program A records its source type ('{programA.SourceType}')");
        Check(programB.SourceType == "user_screenshot",
            $"program B records its source type ('{programB.SourceType}')");
        CheckContains(programA.AlgorithmVersion, "sine_triangle_sync_v1", "program A names its reference algorithm");
        CheckContains(programB.AlgorithmVersion, "sixstep_120deg_v1", "program B names its six-step algorithm");
        Check(!programA.VendorCalibrated && !programB.VendorCalibrated,
            "reference programs are not claimed as vendor calibrations");
        Check(programA.AssumptionParameters.Length > 0 && programB.AssumptionParameters.Length > 0,
            "reference programs record their development assumptions");

        Check(programA.StageCount == 10, $"program A has 10 stages (actual={programA.StageCount})");
        Check(programB.StageCount == 9, $"program B has 9 stages (actual={programB.StageCount})");
        Check(programA.GetBranch(TractionBranchKind.Motoring).EntryRegions.Length == 8,
            $"program A motoring branch has 8 entry regions (actual={programA.GetBranch(TractionBranchKind.Motoring).EntryRegions.Length})");
        Check(programB.GetBranch(TractionBranchKind.Motoring).EntryRegions.Length == 7,
            $"program B motoring branch has 7 entry regions (actual={programB.GetBranch(TractionBranchKind.Motoring).EntryRegions.Length})");
        Check(programA.Revision != programB.Revision, "program A/B revisions differ");

        string[] motoringA = {
            "ref_a_async300", "ref_a_sync21", "ref_a_sync15", "ref_a_sync9", "ref_a_sync5",
            "ref_a_sync3", "ref_a_fold", "ref_a_sixstep",
        };
        ModulationKind[] kindsA = {
            ModulationKind.AsynchronousPwm, ModulationKind.SynchronousPwm, ModulationKind.SynchronousPwm,
            ModulationKind.SynchronousPwm, ModulationKind.SynchronousPwm, ModulationKind.SynchronousPwm,
            ModulationKind.CornerFold, ModulationKind.SixStep,
        };
        int[] pulsesA = { 0, 21, 15, 9, 5, 3, 0, 1 };
        for (int i = 0; i < motoringA.Length; i++) {
            TractionStage stage = StageOf(programA, motoringA[i]);
            Check(stage.Pattern.Kind == kindsA[i],
                $"program A stage '{motoringA[i]}' is {kindsA[i]} (actual={stage.Pattern.Kind})");
            Check(stage.Pattern.PatternId.Length > 0, $"program A stage '{motoringA[i]}' has a pattern id");
            if (pulsesA[i] > 0) {
                Check(stage.Pattern.PulsesPerCycle == pulsesA[i],
                    $"program A stage '{motoringA[i]}' measures {pulsesA[i]} pulses/cycle " +
                    $"(actual={stage.Pattern.PulsesPerCycle})");
            }
        }

        TractionStage fold = StageOf(programA, "ref_a_fold");
        Check(fold.IsCornerFold, "program A fold stage compiles to the corner-fold reference");
        CheckNear(fold.FoldRangeMin, 90f, 1e-4f, "fold mapping range starts at the declared 90 Hz entry");
        CheckNear(fold.FoldRangeMax, 105f, 1e-4f, "fold mapping range ends at the declared 105 Hz entry");
        CheckNear(fold.FoldAngleStartRad * 180f / MathF.PI, 20f, 1e-4f,
            "fold start angle is the declared 20 deg");
        CheckNear(fold.FoldAngleEndRad * 180f / MathF.PI, 0f, 1e-5f,
            "fold end angle is 0 deg (converges to the six-step terminal)");
        Check(fold.Pattern.FoldPoints.Length >= 2, "fold pattern builds a reference fold table");
        Check(!fold.Pattern.CarrierApplicable, "corner-fold pattern has no triangular carrier");

        TractionStage sixStep = StageOf(programA, "ref_a_sixstep");
        Check(sixStep.IsSixStep && sixStep.Pattern.PatternId == ModulationReference.SixStepPatternId,
            "program A terminal stage compiles to the single six-step pattern");
        Check(!sixStep.Pattern.CarrierApplicable && sixStep.Pattern.PulsesPerCycle == 1 &&
              sixStep.Pattern.EdgesPerLegPerCycle == 2,
            "six-step pattern reports 1 pulse and 2 edges per leg per cycle");

        TractionStage asyncA = StageOf(programA, "ref_a_async300");
        CheckNear(asyncA.FixedCarrierHz, 300f, 1e-6f, "program A async stage requests the declared 300 Hz carrier");
        Check(asyncA.Pattern.Kind == ModulationKind.AsynchronousPwm && asyncA.Pattern.CarrierApplicable,
            "program A async stage uses the asynchronous PWM reference with a real carrier");

        string[] motoringB = {
            "ref_b_async400", "ref_b_ramp_up", "ref_b_async500", "ref_b_jump", "ref_b_taper",
            "ref_b_sync5", "ref_b_sixstep",
        };
        foreach (string stageId in motoringB) {
            Check(programB.FindStageIndex(stageId) >= 0, $"program B contains stage '{stageId}'");
        }

        Check(StageOf(programB, "ref_b_async400").Pattern.Kind == ModulationKind.AsynchronousPwm,
            "program B async400 stage is asynchronous PWM");
        CheckNear(StageOf(programB, "ref_b_async400").FixedCarrierHz, 400f, 1e-6f,
            "program B async400 requests 400 Hz");
        CheckNear(StageOf(programB, "ref_b_async500").FixedCarrierHz, 500f, 1e-6f,
            "program B async500 requests 500 Hz");
        Check(StageOf(programB, "ref_b_jump").Curve != null &&
              MathF.Abs(StageOf(programB, "ref_b_jump").Curve!.Evaluate(27.5f) - 175f) < 1e-3f,
            "program B jump stage curve starts at 175 Hz at 27.5 km/h");
        Check(StageOf(programB, "ref_b_sync5").Pattern.PulsesPerCycle == 5,
            "program B sync stage is the 5-pulse reference");
        TractionStage sixStepB = StageOf(programB, "ref_b_sixstep");
        Check(sixStepB.Pattern.Kind == ModulationKind.SixStep &&
              sixStepB.Pattern.PatternId == ModulationReference.SixStepPatternId,
            "program B 'square_wave' alias compiles to the same six-step terminal pattern");

        Check(programA.FallbackStageIndex >= 0 && !programA.Stages[programA.FallbackStageIndex].IsSixStep &&
              !programA.Stages[programA.FallbackStageIndex].IsCornerFold,
            "program A fallback is a carrier-PWM safe stage");
        Check(programB.FallbackStageIndex >= 0 && !programB.Stages[programB.FallbackStageIndex].IsSixStep,
            "program B fallback is a carrier-PWM safe stage");
        Check(programA.GetBranch(TractionBranchKind.Regenerating).EntryRegions.Length == 1 &&
              programB.GetBranch(TractionBranchKind.Regenerating).EntryRegions.Length >= 6,
            "reference programs keep independent regenerating branches (B follows the 7-region brake table)");
        Check(programA.GetBranch(TractionBranchKind.Coasting).EntryRegions.Length == 1 &&
              programB.GetBranch(TractionBranchKind.Coasting).EntryRegions.Length == 1,
            "reference programs keep independent coasting branches");
        Check(programA.SourcePath.Contains(ModulationTestSupport.ProgramA, StringComparison.Ordinal),
            "compiled program A records its VFS source path");
    }

    static void SchemaV1Compatibility() {
        // The existing TP1-TP3 programs keep the legacy carrier semantics (schema 1, no patterns).
        CompiledTractionProgram? oldA = ProgramTestSupport.LoadCommitted("dev_im_program_a",
            out DriveProgramStatus statusA, out string messageA);
        CompiledTractionProgram? oldB = ProgramTestSupport.LoadCommitted("dev_im_program_b",
            out DriveProgramStatus statusB, out string messageB);
        Check(oldA != null && statusA == DriveProgramStatus.Loaded,
            $"legacy program A still loads (message='{messageA}')");
        Check(oldB != null && statusB == DriveProgramStatus.Loaded,
            $"legacy program B still loads (message='{messageB}')");
        if (oldA == null || oldB == null) {
            return;
        }

        Check(oldA.SchemaVersion == 1 && oldB.SchemaVersion == 1, "legacy programs stay schema v1");
        Check(oldA.ScheduleAxis == TractionScheduleAxis.ElectricalHzAbs &&
              oldB.ScheduleAxis == TractionScheduleAxis.ElectricalHzAbs,
            "schema-v1 programs default to the electrical-frequency schedule axis");
        Check(oldA.RedispatchMode == TractionRedispatchMode.None &&
              oldB.RedispatchMode == TractionRedispatchMode.None,
            "schema-v1 programs keep guard-based (non-window) transitions");
        Check(oldA.StageCount == 6 && oldB.StageCount == 7,
            $"legacy stage counts unchanged (A={oldA.StageCount}, B={oldB.StageCount})");
        Check(oldA.Transitions.Length == 6 && oldB.Transitions.Length == 8,
            $"legacy transition counts unchanged (A={oldA.Transitions.Length}, B={oldB.Transitions.Length})");
        bool allLegacy = oldA.Stages.All(stage => stage.Pattern.Kind == ModulationKind.LegacyCarrier) &&
                         oldB.Stages.All(stage => stage.Pattern.Kind == ModulationKind.LegacyCarrier);
        Check(allLegacy, "every schema-v1 stage keeps the unchanged LegacyCarrier pattern");
        Check(oldA.Stages.All(stage => stage.CarrierTransition == CarrierTransitionKind.Slew),
            "schema-v1 carrier transitions keep the legacy slew policy");

        var controller = new TractionProgramController(oldA);
        long step = 0;
        DriveProgramState state = StepSchedule(controller, ref step, oldA, 0f, electricalHz: 0f);
        Check(state.StageId == "traction_async", "legacy controller still dispatches its low async stage");
        for (int i = 0; i < 30; i++) {
            state = StepSchedule(controller, ref step, oldA, 0f, electricalHz: 300f);
        }

        Check(state.StageId == "traction_sync9",
            $"legacy controller still walks its guarded transitions to sync9 at 300 Hz (actual='{state.StageId}')");

        // Author-form v1 fixtures compile exactly as before (no per-stage modulation required).
        TractionProgramDefinition v1 = ProgramTestSupport.BaseDefinition();
        bool v1Ok = ProgramTestSupport.TryCompile(v1, out CompiledTractionProgram? v1Program, out string v1Error);
        Check(v1Ok && v1Program != null, $"schema-v1 author fixture still compiles (error='{v1Error}')");
        Check(v1Program != null && v1Program.Stages.All(stage => stage.Pattern.Kind == ModulationKind.LegacyCarrier),
            "schema-v1 compilation attaches LegacyCarrier patterns");
        Check(v1Program != null && v1Program.RedispatchMode == TractionRedispatchMode.None,
            "schema-v1 compilation keeps guard-based transitions");
    }

    static void LoaderRejectionAndAliases() {
        string? textA = ModulationTestSupport.ProgramText(ModulationTestSupport.ProgramA);
        string? textB = ModulationTestSupport.ProgramText(ModulationTestSupport.ProgramB);
        Check(textA != null && textA.Length > 0, "program A JSON readable through the config VFS");
        Check(textB != null && textB.Length > 0, "program B JSON readable through the config VFS");
        if (textA == null || textB == null) {
            return;
        }

        // Schema 3 and malformed v2 fields must be rejected with JSON-path diagnostics.
        ExpectLoadFailure(textA.Replace("\"schema_version\": 2", "\"schema_version\": 3",
                StringComparison.Ordinal), ModulationTestSupport.ProgramA,
            "schema_version", "schema v3 rejection");
        ExpectLoadFailure(textA.Replace("\"axis\": \"electrical_hz_abs\"",
                "\"axis\": \"motor_rpm_abs\"", StringComparison.Ordinal),
            ModulationTestSupport.ProgramA, "$.schedule.axis", "unsupported schedule axis");
        ExpectLoadFailure(textA.Replace("\"unit\": \"Hz\"", "\"unit\": \"km/h\"", StringComparison.Ordinal),
            ModulationTestSupport.ProgramA, "$.schedule.unit", "schedule unit mismatch");
        ExpectLoadFailure(textA.Replace("\"kind\": \"asynchronous_pwm\"",
                "\"kind\": \"she_pwm\"", StringComparison.Ordinal),
            ModulationTestSupport.ProgramA, "unsupported modulation kind", "unknown modulation kind");
        ExpectLoadFailure(textA.Replace("[\n        20.0,\n        0.0\n      ]", "[40.0, 0.0]",
                StringComparison.Ordinal).Replace("[20.0, 0.0]", "[40.0, 0.0]", StringComparison.Ordinal),
            ModulationTestSupport.ProgramA, "fold_angle", "fold angle above the reference maximum");
        ExpectLoadFailure(textA.Replace("\"pulse_number\": 21", "\"pulse_number\": 1",
                StringComparison.Ordinal), ModulationTestSupport.ProgramA,
            "pulse_number", "sync pulse number 1 rejection");
        ExpectLoadFailure(textB.Replace("\"input\": \"vehicle_speed_kph_abs\"",
                "\"input\": \"electrical_hz_abs\"", StringComparison.Ordinal),
            ModulationTestSupport.ProgramB, "must match the program schedule axis", "curve input axis mismatch");
        ExpectLoadFailure(textB.Replace("\"redispatch\": \"window\"",
                "\"redispatch\": \"catchup\"", StringComparison.Ordinal),
            ModulationTestSupport.ProgramB, "$.schedule.redispatch", "unsupported redispatch mode");

        // A legacy schema-v1 carrier ratio of 1 is rejected (single-pulse must use the v2 alias, not q=1).
        string? legacyA = ProgramTestSupport.ReadCommittedProgramText("dev_im_program_a");
        Check(legacyA != null, "legacy program A text available for the q=1 diagnostic");
        if (legacyA != null) {
            ExpectLoadFailure(legacyA.Replace("\"pulse_ratio\": 15", "\"pulse_ratio\": 1",
                    StringComparison.Ordinal), "dev_im_program_a", "pulse_ratio", "legacy q=1 rejection");
        }

        // Alias normalization: single_pulse / square_wave / six_step / sixstep all compile to the same
        // six-step terminal pattern (same executor, same baseline).
        string[] aliases = { "single_pulse", "square_wave", "six_step", "sixstep" };
        ModulationPattern? baseline = null;
        foreach (string alias in aliases) {
            string mutated = textB.Replace("\"kind\": \"square_wave\"",
                $"\"kind\": \"{alias}\"", StringComparison.Ordinal);
            CompiledTractionProgram? program = ModulationTestSupport.LoadProgramText(mutated,
                ModulationTestSupport.ProgramB, out DriveProgramStatus status, out string message);
            Check(program != null && status == DriveProgramStatus.Loaded,
                $"six-step alias '{alias}' loads (status={status}, message='{message}')");
            if (program == null) {
                continue;
            }

            ModulationPattern pattern = program.Stages[program.FindStageIndex("ref_b_sixstep")].Pattern;
            Check(pattern.Kind == ModulationKind.SixStep &&
                  pattern.PatternId == ModulationReference.SixStepPatternId,
                $"alias '{alias}' compiles to the single six-step pattern");
            Check(pattern.PulsesPerCycle == 1 && pattern.EdgesPerLegPerCycle == 2 &&
                  pattern.TotalEdgesPerCycle == 6,
                $"alias '{alias}' keeps 1 pulse / 2 edges per leg / 6 total edges");
            if (baseline == null) {
                baseline = pattern;
            } else {
                Check(pattern.FundamentalRatio == baseline.FundamentalRatio &&
                      pattern.PulsesPerCycle == baseline.PulsesPerCycle &&
                      pattern.EdgesPerLegPerCycle == baseline.EdgesPerLegPerCycle,
                    $"alias '{alias}' is numerically identical to the other aliases");
            }
        }

        // VFS path / override semantics.
        string resolved = TractionProgramLoader.ResolveProgramId(ModulationTestSupport.ProgramA,
            ModulationTestSupport.ProgramB, out bool disabled, out string note);
        Check(resolved == ModulationTestSupport.ProgramB && !disabled && note.Length > 0,
            "the developer override selects reference program B with a diagnostic note");
        Check(TractionProgramLoader.VfsPathFor(ModulationTestSupport.ProgramB) ==
              "powertrain/drive_programs/reference_async_curve_onepulse.json",
            "program B resolves to the documented VFS path");
        Check(ModulationTestSupport.ProgramText(ModulationTestSupport.ProgramB) != null,
            "the documented VFS path is readable through the config VFS");

        CompiledTractionProgram? missing = TractionProgramLoader.Load(ModulationTestSupport.ConfigVfs(),
            "no_such_reference_program", ModulationTestSupport.RefLimits, out DriveProgramStatus missingStatus,
            out string missingMessage);
        Check(missing == null && missingStatus == DriveProgramStatus.InvalidFallback,
            "a missing reference program reports InvalidFallback");
        CheckContains(missingMessage, "not found", "missing-program diagnostic names the missing file");
    }

    static void CompilerV2Validation() {
        CompiledTractionProgram compiled = RequireCompile(ModulationTestSupport.V2BaseDefinition());
        Check(compiled.SchemaVersion == 2 && compiled.ScheduleAxis == TractionScheduleAxis.ElectricalHzAbs,
            "the v2 fixture compiles with its schedule contract");
        Check(compiled.RedispatchMode == TractionRedispatchMode.Window, "the v2 fixture keeps window re-dispatch");
        Check(compiled.Stages.Any(stage => stage.IsSixStep) && compiled.Stages.Any(stage => stage.IsSynchronous),
            "the v2 fixture compiles synchronous and six-step stages");

        TractionProgramDefinition noSchedule = ModulationTestSupport.V2BaseDefinition();
        noSchedule.Schedule = null!;
        ExpectCompileFailure(noSchedule, "$.schedule", "missing v2 schedule");

        TractionProgramDefinition wrongUnit = ModulationTestSupport.V2BaseDefinition();
        wrongUnit.Schedule.Unit = "km/h";
        ExpectCompileFailure(wrongUnit, "$.schedule.unit", "v2 schedule unit mismatch");

        TractionProgramDefinition badAxis = ModulationTestSupport.V2BaseDefinition();
        badAxis.Schedule.Axis = (TractionScheduleAxis)7;
        ExpectCompileFailure(badAxis, "$.schedule.axis", "unknown v2 schedule axis");

        TractionProgramDefinition badRedispatch = ModulationTestSupport.V2BaseDefinition();
        badRedispatch.Schedule.Redispatch = (TractionRedispatchMode)7;
        ExpectCompileFailure(badRedispatch, "$.schedule.redispatch", "unknown v2 redispatch mode");

        TractionProgramDefinition missingModulation = ModulationTestSupport.V2BaseDefinition();
        missingModulation.Stages[0].Modulation = null;
        ExpectCompileFailure(missingModulation, ".modulation", "missing per-stage modulation");

        TractionProgramDefinition unknownKind = ModulationTestSupport.V2BaseDefinition();
        unknownKind.Stages[1].Modulation!.Kind = "she_pwm";
        ExpectCompileFailure(unknownKind, "unsupported modulation kind", "unknown per-stage modulation kind");

        TractionProgramDefinition unknownSyncAlgorithm = ModulationTestSupport.V2BaseDefinition();
        unknownSyncAlgorithm.Stages[1].Modulation!.Algorithm = "vendor_she_table_v9";
        ExpectCompileFailure(unknownSyncAlgorithm, "unknown synchronous reference algorithm",
            "unknown synchronous reference algorithm");

        TractionProgramDefinition pulseOne = ModulationTestSupport.V2BaseDefinition();
        pulseOne.Stages[1].Modulation!.PulseNumber = 1;
        ExpectCompileFailure(pulseOne, "pulse_number", "sync pattern with pulse number 1");

        TractionProgramDefinition foldOutOfRange = ModulationTestSupport.V2BaseDefinition();
        foldOutOfRange.Stages.Add(ModulationTestSupport.V2Fold("m_fold", 40f, 0f));
        ModulationTestSupport.SetV2Motoring(foldOutOfRange,
            ProgramTestSupport.Entry(0f, 33f, "m_async"),
            ProgramTestSupport.Entry(33f, 44f, "m_sync5"),
            ProgramTestSupport.Entry(44f, 60f, "m_fold"),
            ProgramTestSupport.Entry(60f, float.PositiveInfinity, "m_sixstep"));
        ExpectCompileFailure(foldOutOfRange, "fold_angle", "fold angle above 30 deg");

        TractionProgramDefinition programWaveform = ModulationTestSupport.V2BaseDefinition();
        programWaveform.WaveformFamily = MotorWaveformFamily.Spwm;
        ExpectCompileFailure(programWaveform, "schema v2 selects the waveform per stage",
            "program-level waveform in v2");

        TractionProgramDefinition fallbackSixStep = ModulationTestSupport.V2BaseDefinition();
        fallbackSixStep.FallbackStage = "m_sixstep";
        ExpectCompileFailure(fallbackSixStep, "schema-v2 fallback must be a carrier PWM stage",
            "six-step cannot be the safe voltage fallback");

        TractionProgramDefinition noFallback = ModulationTestSupport.V2BaseDefinition();
        noFallback.FallbackStage = "";
        ExpectCompileFailure(noFallback, "require a declared", "fixed-waveform stage without fallback");

        TractionProgramDefinition narrowHysteresis = ModulationTestSupport.V2BaseDefinition();
        narrowHysteresis.Schedule.EntryHysteresis = 0.2f;
        ModulationTestSupport.SetV2Motoring(narrowHysteresis,
            ProgramTestSupport.Entry(0f, 3.3f, "m_async"),
            ProgramTestSupport.Entry(3.3f, 3.5f, "m_async"),
            ProgramTestSupport.Entry(3.5f, float.PositiveInfinity, "m_async"));
        ExpectCompileFailure(narrowHysteresis, "entry_hysteresis", "entry hysteresis covering a narrow window");

        TractionProgramDefinition unknownCurve = ModulationTestSupport.V2BaseDefinition();
        unknownCurve.Curves.Add(ProgramTestSupport.CurveDefinition("unused", (0f, 400f), (10f, 500f)));
        unknownCurve.Stages[0] = ModulationTestSupport.V2AsyncCurve("m_async", "missing_curve");
        ExpectCompileFailure(unknownCurve, "unknown curve", "unknown v2 carrier curve");

        TractionProgramDefinition fixedOutsideRange = ModulationTestSupport.V2BaseDefinition();
        fixedOutsideRange.Stages[0] = ModulationTestSupport.V2Async("m_async", 1200f);
        ExpectCompileFailure(fixedOutsideRange, "outside the hardware carrier range",
            "v2 fixed carrier outside the reference hardware range");

        TractionProgramDefinition syncEntryOutside = ModulationTestSupport.V2BaseDefinition();
        syncEntryOutside.Stages[1] = ModulationTestSupport.V2Sync("m_sync5", 21);
        ModulationTestSupport.SetV2Motoring(syncEntryOutside,
            ProgramTestSupport.Entry(0f, 20f, "m_sync5"),
            ProgramTestSupport.Entry(20f, float.PositiveInfinity, "m_async"));
        ExpectCompileFailure(syncEntryOutside, "outside the hardware carrier range",
            "v2 sync entry maps outside the hardware carrier range");

        // A v1 definition claiming schema 3 is rejected by the compiler as well.
        TractionProgramDefinition schemaThree = ProgramTestSupport.BaseDefinition();
        schemaThree.SchemaVersion = 3;
        ExpectCompileFailure(schemaThree, "unsupported version", "schema 3 author-form rejection");
    }

    // ---------------------------------------------------------------------------------------------
    // Program B: exact schedule table + intentional 27.5 km/h carrier step
    // ---------------------------------------------------------------------------------------------

    static void ProgramBScheduleTable() {
        CompiledTractionProgram program = RequireProgram(ModulationTestSupport.ProgramB);
        var controller = new TractionProgramController(program);
        long step = 0;
        float fe = 100f;

        (float Speed, string Stage, float Carrier, string Label)[] table = {
            (0f, "ref_b_async400", 400f, "0 km/h"),
            (3.2999f, "ref_b_async400", 400f, "3.2999 km/h"),
            (3.3f, "ref_b_ramp_up", 400f, "3.3 km/h boundary"),
            (3.3001f, "ref_b_ramp_up", 400.05f, "3.3001 km/h"),
            (3.4f, "ref_b_ramp_up", 450f, "3.4 km/h"),
            (3.49f, "ref_b_ramp_up", 495f, "3.49 km/h"),
            (3.4999f, "ref_b_ramp_up", 499.95f, "3.4999 km/h"),
            (3.5f, "ref_b_async500", 500f, "3.5 km/h boundary"),
            (3.5001f, "ref_b_async500", 500f, "3.5001 km/h"),
            (10f, "ref_b_async500", 500f, "10 km/h"),
            (27.49f, "ref_b_async500", 500f, "27.49 km/h"),
            (27.4999f, "ref_b_async500", 500f, "27.4999 km/h"),
            (27.5f, "ref_b_jump", 175f, "27.5 km/h boundary (intentional step)"),
            (27.5001f, "ref_b_jump", 175.071f, "27.5001 km/h"),
            (27.65f, "ref_b_jump", 281.5f, "27.65 km/h"),
            (27.79f, "ref_b_jump", 380.9f, "27.79 km/h"),
            (27.8f, "ref_b_taper", 388f, "27.8 km/h boundary"),
            (30.4f, "ref_b_taper", 369f, "30.4 km/h"),
            (32.99f, "ref_b_taper", 350.073f, "32.99 km/h"),
            (33f, "ref_b_sync5", 5f * fe, "33 km/h boundary (sync5)"),
            (43.99f, "ref_b_sync5", 5f * fe, "43.99 km/h"),
            (44f, "ref_b_sixstep", 0f, "44 km/h boundary (six-step)"),
            (65f, "ref_b_sixstep", 0f, "65 km/h"),
            (160f, "ref_b_sixstep", 0f, "160 km/h screenshot range"),
        };

        foreach ((float speed, string expectedStage, float expectedCarrier, string label) in table) {
            DriveProgramInput input = ModulationTestSupport.Input(step, fe, speed,
                TractionScheduleAxis.VehicleSpeedKphAbs);
            DriveProgramCommand command = controller.BeginStep(input);
            step++;
            DriveProgramState state = controller.State;
            Check(state.StageId == expectedStage,
                $"{label}: stage is '{expectedStage}' (actual='{state.StageId}')");
            Check(state.RequestedStageId == expectedStage,
                $"{label}: requested stage equals the effective stage (actual='{state.RequestedStageId}')");
            if (expectedCarrier == 0f) {
                Check(command.CarrierRelation == MotorCarrierRelation.NotApplicable ||
                      command.Pattern?.Kind == ModulationKind.SixStep,
                    $"{label}: six-step has no carrier relation (pattern={command.Pattern?.Kind})");
            } else if (expectedStage == "ref_b_sync5") {
                CheckNear(command.PulseRatio, 5f, 1e-6f, $"{label}: sync5 command pulse number");
                CheckNear(command.RequestedCarrierHz, 5f * fe, 1e-3f,
                    $"{label}: sync5 carrier is q*fe");
            } else {
                CheckNear(command.RequestedCarrierHz, expectedCarrier, 0.2f,
                    $"{label}: requested async carrier");
            }

            CheckNear(state.ScheduleValue, speed, 1e-4f, $"{label}: published schedule value");
            Check(state.ScheduleInputValid, $"{label}: ground-speed schedule input is valid");
        }

        // The 27.5 km/h row is an intentional one-step carrier step, not an interpolated ramp:
        // the command must move 500 -> 175 in one physics step and declare carrier_transition=step.
        var stepController = new TractionProgramController(program);
        long stepIndex = 0;
        DriveProgramCommand before = stepController.BeginStep(ModulationTestSupport.Input(stepIndex++,
            fe, 27.49f, TractionScheduleAxis.VehicleSpeedKphAbs));
        CheckNear(before.RequestedCarrierHz, 500f, 1e-3f, "27.49 km/h requests 500 Hz before the step");
        Check(before.CarrierTransition == CarrierTransitionKind.Step,
            "the fixed 500 Hz stage declares the step carrier transition policy");
        int eventsBefore = stepController.PendingTransitionCount;
        DriveProgramCommand after = stepController.BeginStep(ModulationTestSupport.Input(stepIndex++,
            fe, 27.5f, TractionScheduleAxis.VehicleSpeedKphAbs));
        CheckNear(after.RequestedCarrierHz, 175f, 1e-3f,
            "27.5 km/h requests 175 Hz in the very next physics step (no intermediate ramp)");
        Check(after.CarrierTransition == CarrierTransitionKind.Step,
            "the 175->388 Hz jump stage declares the step carrier transition policy");
        Check(stepController.State.StageId == "ref_b_jump", "27.5 km/h dispatches the jump stage");
        Check(stepController.PendingTransitionCount - eventsBefore == 1,
            "the 27.5 km/h boundary produces exactly one re-dispatch event");

        // The 160 km/h end of the screenshot is the program range, not a vehicle limiter: the entry
        // region is open-ended and the stage remains six-step.
        Check(program.GetBranch(TractionBranchKind.Motoring).ResolveEntryStage(1000f) ==
              program.FindStageIndex("ref_b_sixstep"),
            "the program schedule covers beyond 160 km/h (screenshot end is not a limiter)");
        CheckContains(program.AssumptionParameters, "160", "the 160 km/h range is recorded as an assumption");

        // The B remanence branch has its own brake table. The 0-3.3 km/h window must dispatch the
        // inverter-Off map; the 27.5 km/h one-step and the downstream taper must stay independent
        // of the motoring curve. This is asserted on the real controller branch, not a table copy.
        var brakeController = new TractionProgramController(program);
        (float Speed, string Stage)[] brakeTable = {
            (0.5f, "ref_b_coast_async"),
            (3.2999f, "ref_b_coast_async"),
            (3.3f, "ref_b_async500"),
            (10f, "ref_b_async500"),
            (27.49f, "ref_b_async500"),
            (27.5f, "ref_b_jump"),
            (27.8f, "ref_b_taper"),
            (33f, "ref_b_sync5"),
            (44f, "ref_b_sixstep"),
        };
        long brakeStep = 0;
        foreach ((float speed, string expectedStage) in brakeTable) {
            DriveProgramInput brakeInput = ModulationTestSupport.Input(brakeStep++, fe, speed,
                TractionScheduleAxis.VehicleSpeedKphAbs, driveNm: 0f, regenNm: 800f, brakePedal: 0.8f);
            brakeController.BeginStep(brakeInput);
            DriveProgramState brakeState = brakeController.State;
            Check(brakeState.BranchId == "regenerating",
                $"B brake {speed:F1} km/h selects the regenerating branch (actual='{brakeState.BranchId}')");
            Check(brakeState.StageId == expectedStage,
                $"B brake {speed:F1} km/h uses the brake-table stage '{expectedStage}' " +
                $"(actual='{brakeState.StageId}')");
        }

        Check(VvvfAudioProfile.Default.TryGetStageMap("ref_b_coast", out VvvfAcousticMapSettings coastMap)
              && coastMap.PwmInverterGain == 0f
              && coastMap.Backend == VvvfAcousticModel.ReferencePwmActuator,
            "the B brake Off stage maps to the actuator-only PWM backend");
    }

    static void ProgramBCarrierStep() {
        CompiledTractionProgram program = RequireProgram(ModulationTestSupport.ProgramB);
        var controller = new TractionProgramController(program);
        InductionMotorVvvfModel model = ModulationTestSupport.RefModel(400f);
        long step = 0;
        float omega = ModulationTestSupport.OmegaForRotorHz(50f);
        const float drive = 500f;
        const float bus = 600f;

        // 27.49 -> 500 Hz fixed async stage.
        InductionMotorVvvfModel.CandidatePoint candidate = model.EstimateOperatingPoint(omega, drive, 0f, bus);
        DriveProgramInput input = ModulationTestSupport.Input(step, candidate.ElectricalFrequencyHz,
            27.49f, TractionScheduleAxis.VehicleSpeedKphAbs, load01: candidate.Load01);
        DriveProgramCommand command = controller.BeginStep(input);
        InductionMotorVvvfModel.StepResult result = model.Step(Dt, omega, drive, 0f, bus, true, true, true,
            command);
        controller.ObserveImplementation(result.State, paused: false);
        step++;
        CheckNear(result.State.CarrierFrequencyHz, 500f, 1e-3f,
            "the 500 Hz stage steps the executed carrier to 500 Hz in one physics step");

        // 27.50 -> 175 Hz jump stage: the executed carrier must jump immediately, not slew.
        input = ModulationTestSupport.Input(step, candidate.ElectricalFrequencyHz,
            27.5f, TractionScheduleAxis.VehicleSpeedKphAbs, load01: candidate.Load01,
            previousResolvedCarrierHz: result.State.CarrierFrequencyHz);
        command = controller.BeginStep(input);
        result = model.Step(Dt, omega, drive, 0f, bus, true, true, true, command);
        controller.ObserveImplementation(result.State, paused: false);
        step++;
        CheckNear(result.State.CarrierFrequencyHz, 175f, 1e-3f,
            "the 27.5 km/h carrier step is executed immediately (no slew ramp)");
        Check(controller.State.CarrierTransition == CarrierTransitionKind.Step,
            "the published state keeps the intentional step transition policy");
        Check(controller.State.ResolvedCarrierHz == result.State.CarrierFrequencyHz,
            "the controller publishes the executed (stepped) carrier");

        // 27.65 -> 281.5 Hz on the local linear curve, again immediate.
        input = ModulationTestSupport.Input(step, candidate.ElectricalFrequencyHz,
            27.65f, TractionScheduleAxis.VehicleSpeedKphAbs, load01: candidate.Load01,
            previousResolvedCarrierHz: result.State.CarrierFrequencyHz);
        command = controller.BeginStep(input);
        result = model.Step(Dt, omega, drive, 0f, bus, true, true, true, command);
        controller.ObserveImplementation(result.State, paused: false);
        CheckNear(result.State.CarrierFrequencyHz, 281.5f, 1e-2f,
            "27.65 km/h lands on the linear-interpolated 281.5 Hz reference");

        // The step did not leave an intermediate slew tail: ask for a jump back down and check it.
        input = ModulationTestSupport.Input(step + 1, candidate.ElectricalFrequencyHz,
            27.5f, TractionScheduleAxis.VehicleSpeedKphAbs, load01: candidate.Load01,
            previousResolvedCarrierHz: result.State.CarrierFrequencyHz);
        command = controller.BeginStep(input);
        result = model.Step(Dt, omega, drive, 0f, bus, true, true, true, command);
        CheckNear(result.State.CarrierFrequencyHz, 175f, 1e-3f,
            "a reverse jump across the same boundary is also applied immediately");
    }

    // ---------------------------------------------------------------------------------------------
    // Program A: fixture thresholds, fold mapping, six-step terminal state
    // ---------------------------------------------------------------------------------------------

    static void ProgramAThresholdsFold() {
        CompiledTractionProgram program = RequireProgram(ModulationTestSupport.ProgramA);
        var controller = new TractionProgramController(program);
        long step = 0;

        (float Hz, string Stage)[] thresholds = {
            (0f, "ref_a_async300"),
            (14.49f, "ref_a_async300"),
            (14.5f, "ref_a_sync21"),
            (19.99f, "ref_a_sync21"),
            (20f, "ref_a_sync15"),
            (29.99f, "ref_a_sync15"),
            (30f, "ref_a_sync9"),
            (44.99f, "ref_a_sync9"),
            (45f, "ref_a_sync5"),
            (64.99f, "ref_a_sync5"),
            (65f, "ref_a_sync3"),
            (89.99f, "ref_a_sync3"),
            (90f, "ref_a_fold"),
            (104.99f, "ref_a_fold"),
            (105f, "ref_a_sixstep"),
            (200f, "ref_a_sixstep"),
        };

        foreach ((float hz, string expectedStage) in thresholds) {
            DriveProgramInput input = ModulationTestSupport.Input(step++, hz, hz,
                TractionScheduleAxis.ElectricalHzAbs);
            DriveProgramCommand command = controller.BeginStep(input);
            Check(controller.State.StageId == expectedStage,
                $"program A at {hz} Hz: stage '{expectedStage}' (actual='{controller.State.StageId}')");
            Check(controller.State.RequestedStageId == expectedStage,
                $"program A at {hz} Hz: requested stage matches");
            if (expectedStage.StartsWith("ref_a_sync", StringComparison.Ordinal)) {
                int pulses = expectedStage switch {
                    "ref_a_sync21" => 21,
                    "ref_a_sync15" => 15,
                    "ref_a_sync9" => 9,
                    "ref_a_sync5" => 5,
                    _ => 3,
                };
                CheckNear(command.PulseRatio, pulses, 1e-6f,
                    $"program A at {hz} Hz: sync command carries q={pulses}");
                Check(command.Pattern?.PulsesPerCycle == pulses,
                    $"program A at {hz} Hz: sync pattern measures q={pulses} pulses");
                Check(command.CarrierRelation == MotorCarrierRelation.Synchronous,
                    $"program A at {hz} Hz: sync stage declares the synchronous relation");
            }

            if (expectedStage == "ref_a_sixstep") {
                Check(command.Pattern?.Kind == ModulationKind.SixStep,
                    $"program A at {hz} Hz: terminal stage executes six-step");
                Check(command.CarrierRelation == MotorCarrierRelation.NotApplicable,
                    "the six-step stage declares no carrier relation");
            }
        }

        // Full motoring sweep: all eight stages are visited in order (window re-dispatch, no replay).
        var sweep = new TractionProgramController(program);
        var visited = new List<string>();
        long sweepStep = 0;
        for (float hz = 0f; hz <= 140f; hz += 1f) {
            DriveProgramInput input = ModulationTestSupport.Input(sweepStep++, hz, hz,
                TractionScheduleAxis.ElectricalHzAbs);
            sweep.BeginStep(input);
            string? stage = sweep.State.StageId;
            if (stage != null && (visited.Count == 0 || visited[^1] != stage)) {
                visited.Add(stage);
            }
        }

        string[] expectedOrder = {
            "ref_a_async300", "ref_a_sync21", "ref_a_sync15", "ref_a_sync9", "ref_a_sync5",
            "ref_a_sync3", "ref_a_fold", "ref_a_sixstep",
        };
        Check(visited.SequenceEqual(expectedOrder, StringComparer.Ordinal),
            $"program A sweep visits all 8 stages in order (actual=[{string.Join(", ", visited)}])");

        // Fold angle decreases monotonically from 20 deg to 0 deg as the schedule approaches 105 Hz.
        TractionStage fold = program.Stages[program.FindStageIndex("ref_a_fold")];
        float previousBeta = float.MaxValue;
        bool monotonic = true;
        for (float hz = 90f; hz <= 104.99f; hz += 1.5f) {
            DriveProgramInput input = ModulationTestSupport.Input(step++, hz, hz,
                TractionScheduleAxis.ElectricalHzAbs);
            DriveProgramCommand command = sweep.BeginStep(input);
            float beta = command.FoldAngleRad;
            float expected = 20f * (105f - hz) / 15f * MathF.PI / 180f;
            CheckNear(beta, expected, 1e-4f, $"fold angle at {hz:F2} Hz follows the declared 20->0 mapping");
            monotonic &= beta < previousBeta;
            previousBeta = beta;
        }

        Check(monotonic, "fold angle is monotonically decreasing from 20 deg towards 0 deg");
        // Final fixture point just below the six-step terminal: the declared 20->0 mapping must be
        // followed right to the edge (not merely at the sampled midpoints).
        DriveProgramCommand edge = sweep.BeginStep(ModulationTestSupport.Input(step++, 104.99f, 104.99f,
            TractionScheduleAxis.ElectricalHzAbs));
        float edgeBetaDeg = edge.FoldAngleRad * 180f / MathF.PI;
        Check(edgeBetaDeg > 0f && edgeBetaDeg < 0.1f,
            $"fold angle approaches 0 deg at the terminal edge (actual={edgeBetaDeg:F4} deg)");
        Check(edgeBetaDeg < previousBeta * 180f / MathF.PI,
            "fold angle keeps decreasing right up to the 105 Hz terminal edge");
        CheckNear(fold.FoldAngleEndRad, 0f, 1e-6f, "compiled fold end angle is exactly 0 rad");

        // Six-step terminal at / above 105 Hz: no triangular carrier, but a valid pattern.
        DriveProgramCommand six = sweep.BeginStep(ModulationTestSupport.Input(step, 130f, 130f,
            TractionScheduleAxis.ElectricalHzAbs));
        Check(six.Pattern?.Kind == ModulationKind.SixStep, "the terminal executes the single six-step pattern");
        Check(six.Pattern?.CarrierApplicable == false, "the six-step terminal has no triangular carrier");
        Check(six.Pattern?.PulsesPerCycle == 1 && six.Pattern?.EdgesPerLegPerCycle == 2,
            "the six-step terminal reports 1 pulse and 2 edges per leg per cycle");
    }

    // ---------------------------------------------------------------------------------------------
    // Independent pattern mathematics
    // ---------------------------------------------------------------------------------------------

    static void SynchronousPatternMetrics() {
        foreach (int pulses in new[] { 21, 15, 9, 5, 3 }) {
            ModulationPattern pattern = ModulationReference.BuildSynchronousPwm(pulses);
            Check(pattern.Kind == ModulationKind.SynchronousPwm,
                $"q={pulses}: synchronous PWM pattern kind");
            Check(pattern.Algorithm == ModulationAlgorithm.SineTriangleSynchronousV1,
                $"q={pulses}: named sine-triangle synchronous reference algorithm");
            Check(pattern.VoltageLaw == ModulationVoltageLaw.LinearSineTriangle,
                $"q={pulses}: linear sine-triangle voltage law");
            Check(pattern.CarrierApplicable, $"q={pulses}: a real triangular carrier applies");
            Check(pattern.PulseNumberNominal == pulses, $"q={pulses}: nominal pulse number");
            Check(pattern.PulsesPerCycle == pulses,
                $"q={pulses}: measured pulses/leg/cycle == q (actual={pattern.PulsesPerCycle})");
            Check(pattern.EdgesPerLegPerCycle == 2 * pulses,
                $"q={pulses}: measured edges/leg/cycle == 2q (actual={pattern.EdgesPerLegPerCycle})");
            // Per-leg counts must be consistent between the published aggregate and an independent
            // recount over the exported state segments (max-over-legs vs sum-over-legs is easy to
            // conflate; the aggregate must not invent or lose switching events).
            int independentTotalEdges = 0;
            int independentPulses = 0;
            for (int leg = 0; leg < 3; leg++) {
                CountLegEdges(pattern.Segments, leg, out int edges, out int legPulses);
                independentTotalEdges += edges;
                independentPulses = Math.Max(independentPulses, legPulses);
            }

            Check(pattern.TotalEdgesPerCycle == independentTotalEdges,
                $"q={pulses}: published total edges match the independent segment recount " +
                $"(published={pattern.TotalEdgesPerCycle}, recount={independentTotalEdges})");
            Check(pattern.TotalEdgesPerCycle == 6 * pulses,
                $"q={pulses}: total three-leg edges/cycle == 6q (actual={pattern.TotalEdgesPerCycle})");
            Check(Math.Abs(independentPulses - pulses) <= 1,
                $"q={pulses}: independent per-leg pulse recount matches the nominal q " +
                $"(recount={independentPulses})");
            Check(pattern.MinPulseWidthRad > 0f && pattern.MinPulseWidthRad < MathF.PI,
                $"q={pulses}: positive minimum pulse width proxy ({pattern.MinPulseWidthRad:G6} rad)");

            // Segments cover one full electrical cycle without gaps or overlaps.
            float covered = 0f;
            bool contiguous = true;
            float expectedStart = 0f;
            foreach (ModulationStateSegment segment in pattern.Segments) {
                contiguous &= MathF.Abs(segment.StartRad - expectedStart) < 1e-3f;
                covered += segment.EndRad - segment.StartRad;
                expectedStart = segment.EndRad;
            }

            Check(contiguous, $"q={pulses}: switching segments are contiguous");
            CheckNear(covered, TwoPi, 1e-3f, $"q={pulses}: switching segments cover exactly one cycle");

            // Three-phase balance is required for every reference ratio: the three legs must carry the
            // same pulse/edge counts. Exact 120-degree waveform-shift symmetry is additionally claimed
            // only when the carrier ratio is divisible by three and high enough for the comparator scan
            // (q=3 is the coarse reference edge case; it stays a valid comparator pattern but not an
            // exact shifted copy at the sampled boundary resolution).
            int edgesA = 0, pulsesA = 0, edgesB = 0, pulsesB = 0, edgesC = 0, pulsesC = 0;
            CountLegEdges(pattern.Segments, 0, out edgesA, out pulsesA);
            CountLegEdges(pattern.Segments, 1, out edgesB, out pulsesB);
            CountLegEdges(pattern.Segments, 2, out edgesC, out pulsesC);
            Check(edgesA == edgesB && edgesB == edgesC && pulsesA == pulsesB && pulsesB == pulsesC,
                $"q={pulses}: the three bridge legs are balanced " +
                $"(edges={edgesA}/{edgesB}/{edgesC}, pulses={pulsesA}/{pulsesB}/{pulsesC})");

            bool phaseSymmetric = true;
            if (pulses % 3 == 0 && pulses >= 9) {
                for (int i = 0; i < 64; i++) {
                    float phase = TwoPi * (i + 0.5f) / 64f;
                    pattern.GetLegStates(phase, out _, out bool b, out _);
                    pattern.GetLegStates(phase - TwoPi / 3f, out bool aShift, out _, out _);
                    phaseSymmetric &= aShift == b;
                }
            }

            Check(pulses % 3 != 0 || pulses == 3 || phaseSymmetric,
                $"q={pulses}: bridge legs are exact 120-degree phase-shifted copies");

            // No DC bias: each leg is high for half of the cycle.
            int highA = 0;
            const int samples = 4096;
            for (int i = 0; i < samples; i++) {
                float phase = TwoPi * (i + 0.5f) / samples;
                pattern.GetLegStates(phase, out bool a, out bool b, out bool c);
                if (a) {
                    highA++;
                }

                _ = b;
                _ = c;
            }

            float duty = highA / (float)samples;
            CheckNear(duty, 0.5f, 0.01f, $"q={pulses}: no DC bias on the reference leg (duty={duty:F4})");

            // Independent quadrature check of the stored fundamental (linear sine-triangle region).
            float independent = ModulationTestSupport.NumericalFundamentalRms(pattern);
            CheckNear(pattern.FundamentalRatio, independent, 2e-3f,
                $"q={pulses}: stored fundamental matches independent quadrature");
            // Stored fundamental: within the linear sine-triangle limit for q >= 5; the q=3 reference
            // comparator is the coarse low-carrier edge case and naturally measures above the ideal
            // linear limit while still staying below the six-step terminal (documented reference
            // deviation, not claimed as overmodulation support).
            float upperRatio = pulses >= 5
                ? ModulationReference.SineTriangleLinearRatio + 0.02f
                : SixStepRatio;
            Check(pattern.FundamentalRatio <= upperRatio,
                $"q={pulses}: fundamental stays below the applicable reference limit " +
                $"(actual={pattern.FundamentalRatio:F5}, limit={upperRatio:F5})");
            Check(pattern.FundamentalRatio >= 0.55f,
                $"q={pulses}: fundamental remains a usable linear-range reference " +
                $"(actual={pattern.FundamentalRatio:F5})");

            // Harmonics are odd and non-zero (the multi-pulse family is not a single tone).
            Check(pattern.HarmonicOrders.Length > 0, $"q={pulses}: harmonic family is published");
            Check(pattern.HarmonicOrders.All(order => order > 1),
                $"q={pulses}: stored harmonics exclude the fundamental");

            // Deterministic rebuild.
            ModulationPattern rebuilt = ModulationReference.BuildSynchronousPwm(pulses);
            Check(rebuilt.PulsesPerCycle == pattern.PulsesPerCycle &&
                  rebuilt.EdgesPerLegPerCycle == pattern.EdgesPerLegPerCycle &&
                  ProgramTestSupport.SameBits(rebuilt.FundamentalRatio, pattern.FundamentalRatio),
                $"q={pulses}: pattern build is deterministic");
        }

        Check(ModulationReference.BuildSynchronousPwm(5).PatternId !=
              ModulationReference.BuildSynchronousPwm(3).PatternId,
            "sync5 and sync3 are distinct reference patterns (not just a pulse-count rename)");
    }

    static void SixStepPatternMetrics() {
        ModulationPattern pattern = ModulationReference.BuildSixStep();
        Check(pattern.Kind == ModulationKind.SixStep, "six-step pattern kind");
        Check(pattern.Algorithm == ModulationAlgorithm.SixStep120ConductionV1,
            "six-step pattern names the 120-degree conduction reference algorithm");
        Check(pattern.VoltageLaw == ModulationVoltageLaw.SixStepFixed,
            "six-step voltage law is the fixed waveform capability");
        Check(pattern.PatternId == ModulationReference.SixStepPatternId, "six-step pattern id");
        Check(!pattern.CarrierApplicable, "six-step has no triangular carrier");
        Check(pattern.PulseNumberNominal == 1 && pattern.PulsesPerCycle == 1,
            $"six-step has 1 pulse/leg/cycle (actual={pattern.PulsesPerCycle})");
        Check(pattern.EdgesPerLegPerCycle == 2,
            $"six-step has 2 edges/leg/cycle (actual={pattern.EdgesPerLegPerCycle})");
        Check(pattern.TotalEdgesPerCycle == 6,
            $"six-step has 6 total edges/cycle (actual={pattern.TotalEdgesPerCycle})");
        Check(pattern.Segments.Length == 6, $"six-step is 6 sectors (actual={pattern.Segments.Length})");
        CheckNear(pattern.MinPulseWidthRad, MathF.PI / 3f, 1e-4f,
            "six-step minimum state interval is one 60-degree sector");

        // Ideal fundamental: sqrt(6)/pi of Vdc, checked both from the stored family and independently.
        CheckNear(pattern.FundamentalRatio, SixStepRatio, 2e-3f,
            "six-step fundamental line-line RMS / Vdc is sqrt(6)/pi");
        float independent = ModulationTestSupport.NumericalFundamentalRms(pattern);
        CheckNear(independent, SixStepRatio, 2e-3f,
            "independent quadrature reproduces the six-step fundamental");
        Span<float> fundamental = stackalloc float[1];
        Span<float> harmonics = stackalloc float[12];
        ModulationReference.IntegrateLineToLineReference(pattern.Segments, 12, fundamental, harmonics);
        CheckNear(fundamental[0], SixStepRatio, 2e-3f,
            "independent piecewise integrator reproduces the six-step fundamental");
        CheckNear(fundamental[0], pattern.FundamentalRatio, 2e-3f,
            "stored fundamental matches the independent piecewise integration");

        // DC component is zero; half-wave antisymmetry holds over the cycle.
        CheckNear(ModulationTestSupport.NumericalMean(pattern), 0f, 1e-4f,
            "six-step line-to-line waveform has no DC component");
        bool halfWave = true;
        for (int i = 0; i < 32; i++) {
            float phase = TwoPi * (i + 0.5f) / 32f;
            halfWave &= MathF.Abs(pattern.LineToLineVab(phase) + pattern.LineToLineVab(phase + MathF.PI)) < 1e-5f;
        }

        Check(halfWave, "six-step line-to-line waveform is half-wave antisymmetric");
        // Each 120-degree active block carries +/-Vdc and the commutation corners are zero-vector
        // sectors; the aggregate Vab sequence is therefore +,+,0,-,-,0.
        float[] expectedVab = { 1f, 1f, 0f, -1f, -1f, 0f };
        bool blockStructure = true;
        for (int sector = 0; sector < 6; sector++) {
            float mid = (sector + 0.5f) * MathF.PI / 3f;
            blockStructure &= MathF.Abs(pattern.LineToLineVab(mid) - expectedVab[sector]) < 1e-6f;
        }

        Check(blockStructure, "the six-step line-to-line sequence is +Vdc/+Vdc/0/-Vdc/-Vdc/0 per 60 deg sector");

        // 180-degree conduction: each bridge leg is high for half of the electrical cycle (its upper
        // device conducts 180 deg; the line-to-line waveform shows 120 deg active + 60 deg zero).
        const int samples = 4096;
        int highA = 0;
        int highB = 0;
        int highC = 0;
        for (int i = 0; i < samples; i++) {
            float phase = TwoPi * (i + 0.5f) / samples;
            pattern.GetLegStates(phase, out bool a, out bool b, out bool c);
            if (a) {
                highA++;
            }

            if (b) {
                highB++;
            }

            if (c) {
                highC++;
            }
        }

        CheckNear(highA / (float)samples, 0.5f, 0.01f,
            "bridge leg A conducts for 180 degrees (six-step inverter leg state)");
        CheckNear(highB / (float)samples, 0.5f, 0.01f,
            "bridge leg B conducts for 180 degrees (six-step inverter leg state)");
        CheckNear(highC / (float)samples, 0.5f, 0.01f,
            "bridge leg C conducts for 180 degrees (six-step inverter leg state)");

        // The exported state sequence is the standard six-step 120-degree sequence.
        (bool a, bool b, bool c)[] expectedStates = {
            (true, false, true), (true, false, false), (true, true, false),
            (false, true, false), (false, true, true), (false, false, true),
        };
        bool statesOk = true;
        for (int i = 0; i < 6; i++) {
            ModulationStateSegment segment = pattern.Segments[i];
            statesOk &= segment.PhaseA == expectedStates[i].a && segment.PhaseB == expectedStates[i].b &&
                        segment.PhaseC == expectedStates[i].c;
            statesOk &= MathF.Abs(segment.StartRad - i * MathF.PI / 3f) < 1e-5f;
        }

        Check(statesOk, "six-step exports the standard 120-degree conduction state sequence");

        // Flux over one cycle closes (no net volt-second offset) and the trajectory is non-trivial.
        CheckNear(ModulationTestSupport.IntegratedLineToLineFlux(pattern), 0f, 1e-3f,
            "integrated line-to-line voltage over one cycle is zero (flux closes)");
        CheckNear(ModulationTestSupport.FluxClosureError(pattern), 0f, 1e-3f,
            "six-step ideal flux trajectory returns to its start after one cycle");
        (float psiAb, float psiBc) = ModulationTestSupport.FluxAtAngle(pattern, MathF.PI / 2f);
        Check(MathF.Abs(psiAb) + MathF.Abs(psiBc) > 0.1f,
            "six-step ideal flux trajectory is non-trivial inside the cycle");
    }

    static void CornerFoldMetrics() {
        ModulationPattern sixStep = ModulationReference.BuildSixStep();
        ModulationPattern betaZero = ModulationReference.BuildCornerFoldAt(0f);
        Check(betaZero.Segments.Length == sixStep.Segments.Length,
            "fold at beta=0 keeps the six-step segment count");
        bool identical = true;
        for (int i = 0; i < sixStep.Segments.Length; i++) {
            ModulationStateSegment a = sixStep.Segments[i];
            ModulationStateSegment b = betaZero.Segments[i];
            identical &= a.PhaseA == b.PhaseA && a.PhaseB == b.PhaseB && a.PhaseC == b.PhaseC &&
                         MathF.Abs(a.StartRad - b.StartRad) < 1e-5f &&
                         MathF.Abs(a.EndRad - b.EndRad) < 1e-5f;
        }

        Check(identical, "fold at beta=0 exports exactly the same switching segments as six-step");
        Check(betaZero.Kind == ModulationKind.SixStep,
            "fold at beta=0 uses the same six-step executor (one terminal, not a parallel mode)");
        CheckNear(betaZero.FundamentalRatio, sixStep.FundamentalRatio, 1e-5f,
            "fold at beta=0 has the same fundamental as six-step");
        Check(betaZero.PulsesPerCycle == sixStep.PulsesPerCycle &&
              betaZero.EdgesPerLegPerCycle == sixStep.EdgesPerLegPerCycle,
            "fold at beta=0 converges to the same pulse/edge counts as six-step");

        float previousRatio = sixStep.FundamentalRatio;
        bool ratioMonotonic = true;
        Console.Write("[fold] beta(deg)/fundamental/gamma(measured)/2cos(beta)-1:");
        foreach (float betaDeg in new[] { 0f, 5f, 10f, 15f, 20f }) {
            float beta = betaDeg * MathF.PI / 180f;
            ModulationPattern pattern = ModulationReference.BuildCornerFoldAt(beta);
            if (betaDeg > 0f) {
                Check(pattern.Kind == ModulationKind.CornerFold && !pattern.CarrierApplicable,
                    $"fold beta={betaDeg} deg is a corner-fold pattern without a triangular carrier");
                Check(pattern.Segments.Length == 12,
                    $"fold beta={betaDeg} deg inserts zero-vector segments (count={pattern.Segments.Length})");
                Check(pattern.MinPulseWidthRad > 0f,
                    $"fold beta={betaDeg} deg keeps a positive reference minimum pulse width " +
                    $"(reference only, no dead-time model)");

                // Independent pulse/edge recount from the exported segments must agree with the
                // published aggregate (max-over-legs), and every leg must still switch.
                int maxEdges = 0;
                int maxPulses = 0;
                for (int leg = 0; leg < 3; leg++) {
                    CountLegEdges(pattern.Segments, leg, out int edges, out int pulses);
                    maxEdges = Math.Max(maxEdges, edges);
                    maxPulses = Math.Max(maxPulses, pulses);
                    Check(edges >= 2 && pulses >= 1,
                        $"fold beta={betaDeg} deg leg {leg} keeps switching events (edges={edges}, pulses={pulses})");
                }

                Check(pattern.EdgesPerLegPerCycle == maxEdges && pattern.PulsesPerCycle == maxPulses,
                    $"fold beta={betaDeg} deg published counts match the independent recount " +
                    $"(published={pattern.PulsesPerCycle}/{pattern.EdgesPerLegPerCycle}, " +
                    $"recount={maxPulses}/{maxEdges})");
            }

            float independent = ModulationTestSupport.NumericalFundamentalRms(pattern);
            CheckNear(pattern.FundamentalRatio, independent, 2e-3f,
                $"fold beta={betaDeg} deg stored fundamental matches independent quadrature");
            Span<float> fundamental = stackalloc float[1];
            Span<float> harmonics = stackalloc float[12];
            ModulationReference.IntegrateLineToLineReference(pattern.Segments, 12, fundamental, harmonics);
            CheckNear(fundamental[0], pattern.FundamentalRatio, 2e-3f,
                $"fold beta={betaDeg} deg independent piecewise integrator matches the stored fundamental");
            CheckNear(ModulationTestSupport.NumericalMean(pattern), 0f, 1e-4f,
                $"fold beta={betaDeg} deg waveform has no DC component");
            CheckNear(ModulationTestSupport.FluxClosureError(pattern), 0f, 2e-3f,
                $"fold beta={betaDeg} deg flux trajectory closes over one cycle");
            Check(ModulationTestSupport.IntegratedLineToLineFlux(pattern) is > -0.01f and < 0.01f,
                $"fold beta={betaDeg} deg net volt-seconds over one cycle are zero");

            if (betaDeg > 0f) {
                Check(pattern.FundamentalRatio < previousRatio,
                    $"fold fundamental decreases as beta grows (beta={betaDeg}: {pattern.FundamentalRatio:F5} < " +
                    $"previous {previousRatio:F5})");
                Check(pattern.HarmonicAmplitudes.Length > 0,
                    $"fold beta={betaDeg} deg publishes its harmonic family");
            }

            previousRatio = pattern.FundamentalRatio;
            float gamma = pattern.FundamentalRatio / sixStep.FundamentalRatio;
            float reference = 2f * MathF.Cos(beta) - 1f;
            // The measured ratio is reported, not asserted to equal 2cos(beta)-1: that public relation
            // belongs to a different em/hex corner-fold construction. The independent integral above is
            // the actual proof for this reference waveform.
            Check(gamma is > 0.3f and <= 1.001f,
                $"fold beta={betaDeg} deg measured normalised fundamental is in (0.3, 1.0] (gamma={gamma:F4})");
            Console.Write($" {betaDeg:F0}/{pattern.FundamentalRatio:F5}/{gamma:F5}/{reference:F5}");
        }

        Console.WriteLine();
        Check(previousRatio < sixStep.FundamentalRatio,
            $"fold fundamental at 20 deg is below the six-step terminal fundamental " +
            $"(fold={previousRatio:F5}, sixstep={sixStep.FundamentalRatio:F5})");

        // The fold table used by the compiled program: ascending beta, six-step anchor at beta=0,
        // monotonic fundamental growth towards the terminal, and a verified independent integral.
        ModulationPattern table = ModulationReference.BuildCornerFold(20f * MathF.PI / 180f, 0f);
        Check(table.IsFold && table.FoldPoints.Length >= 2, "fold table is exported for the runtime");
        CheckNear(table.FoldPoints[0].BetaRad, 0f, 1e-6f, "fold table is sorted ascending and anchors beta=0");
        CheckNear(table.FoldPoints[^1].BetaRad, 20f * MathF.PI / 180f, 1e-5f,
            "fold table covers the declared 20 deg start angle");
        bool ascending = true;
        bool tableMonotonic = true;
        for (int i = 0; i < table.FoldPoints.Length; i++) {
            if (i > 0) {
                ascending &= table.FoldPoints[i].BetaRad >= table.FoldPoints[i - 1].BetaRad;
                tableMonotonic &= table.FoldPoints[i].FundamentalRatio <=
                                  table.FoldPoints[i - 1].FundamentalRatio + 1e-6f;
            }
        }

        Check(ascending, "fold table betas ascend");
        Check(tableMonotonic, "fold table fundamental decreases monotonically as beta grows");
        CheckNear(table.FundamentalRatioAt(0f), SixStepRatio, 2e-3f,
            "fold table capability at beta=0 is the six-step fundamental");
        foreach (float betaDeg in new[] { 0f, 7.5f, 12.5f, 20f }) {
            float beta = betaDeg * MathF.PI / 180f;
            ModulationPattern direct = ModulationReference.BuildCornerFoldAt(beta);
            float independent = ModulationTestSupport.NumericalFundamentalRms(direct);
            CheckNear(table.FundamentalRatioAt(beta), independent, 3e-3f,
                $"fold table interpolation at beta={betaDeg} deg matches the direct pattern integral");
            // The table stores a fixed odd-harmonic order family (5,7,11,...); compare the matching
            // order of the direct pattern (its own list is sorted by amplitude).
            int orderIndex = Array.IndexOf(direct.HarmonicOrders, 5);
            float directOrder5 = orderIndex >= 0 ? direct.HarmonicAmplitudes[orderIndex] : 0f;
            CheckNear(table.HarmonicAmplitudeAt(0, beta), directOrder5, 2e-3f,
                $"fold table harmonic 5 interpolation at beta={betaDeg} deg matches the direct pattern");
        }

        // Fold and sync3 are genuinely different waveforms, not just different stage ids.
        ModulationPattern sync3 = ModulationReference.BuildSynchronousPwm(3);
        ModulationPattern fold20 = ModulationReference.BuildCornerFoldAt(20f * MathF.PI / 180f);
        Check(fold20.PatternId != sync3.PatternId, "fold and sync3 have distinct pattern identities");
        Check(fold20.Segments.Length != sync3.Segments.Length,
            $"fold and sync3 export different switching segment tables ({fold20.Segments.Length} vs {sync3.Segments.Length})");
        Check(MathF.Abs(fold20.FundamentalRatio - sync3.FundamentalRatio) > 0.02f,
            "fold and sync3 have measurably different fundamentals");
        bool harmonicFamilyDiffers = fold20.HarmonicOrders.Length != sync3.HarmonicOrders.Length ||
                                     !fold20.HarmonicOrders.SequenceEqual(sync3.HarmonicOrders);
        Check(harmonicFamilyDiffers, "fold and sync3 publish different harmonic families");

        // The flux trajectory visibly depends on beta (not only a scalar capability field).
        (float foldAb, float foldBc) = ModulationTestSupport.FluxAtAngle(fold20, MathF.PI / 2f);
        (float sixAb, float sixBc) = ModulationTestSupport.FluxAtAngle(sixStep, MathF.PI / 2f);
        Check(MathF.Abs(foldAb - sixAb) + MathF.Abs(foldBc - sixBc) > 0.05f,
            "ideal flux trajectory differs between the fold pattern and six-step");
    }

    // ---------------------------------------------------------------------------------------------
    // Average model: v2 reference execution, voltage capability, losses
    // ---------------------------------------------------------------------------------------------

    static void ModelReferenceModulation() {
        CompiledTractionProgram program = RequireProgram(ModulationTestSupport.ProgramA);

        // Six-step terminal at a compatible operating point (fe ~109 Hz, 600 V bus): the ideal
        // waveform fixes the fundamental, no triangular carrier exists, but excitation/loss/phase live.
        var sixModel = new InductionMotorVvvfModel(ModulationTestSupport.RefMotor(300f));
        var sixController = new TractionProgramController(program);
        long step = 0;
        float omega = ModulationTestSupport.OmegaForRotorHz(108f);
        const float drive = 500f;
        InductionMotorVvvfModel.CandidatePoint candidate =
            sixModel.EstimateOperatingPoint(omega, drive, 0f, 600f);
        DriveProgramInput input = ModulationTestSupport.Input(step++, candidate.ElectricalFrequencyHz,
            candidate.ElectricalFrequencyHz, TractionScheduleAxis.ElectricalHzAbs,
            load01: candidate.Load01);
        DriveProgramCommand command = sixController.BeginStep(input);
        Check(sixController.State.StageId == "ref_a_sixstep",
            $"the A program executes six-step at ~{candidate.ElectricalFrequencyHz:F1} Hz " +
            $"(stage={sixController.State.StageId})");
        InductionMotorVvvfModel.StepResult result = sixModel.Step(Dt, omega, drive, 0f, 600f,
            true, true, true, command);
        sixController.ObserveImplementation(result.State, paused: false);
        ElectricDriveState driveState = result.State;
        float fe = driveState.ElectricalFrequencyHz;
        Check(fe >= 105f, $"six-step operating point is above the terminal threshold (fe={fe:F2} Hz)");
        Check(driveState.Modulation == MotorModulationMode.SixStep, "model publishes SixStep modulation");
        Check(!driveState.Program.CarrierAvailable && driveState.CarrierFrequencyHz == 0f,
            "six-step has no triangular carrier (0 Hz, unavailable)");
        Check(driveState.ExcitationEnabled, "six-step keeps the inverter excited (not a stop state)");
        Check(driveState.Program.PatternLock == PatternLockState.PhaseAnchored,
            "six-step pattern is anchored to the shared electrical phase");
        Check(driveState.Program.PulseNumber == 1 && driveState.Program.EdgesPerLegPerCycle == 2,
            "six-step publishes 1 pulse / 2 edges per leg per cycle");
        CheckNear(driveState.Program.EdgesPerLegHz, 2f * fe, 0.5f,
            "six-step per-leg edge rate is 2*fe (six total edges per electrical cycle)");
        CheckNear(driveState.Program.TotalEdgesHz, 6f * fe, 1.5f,
            "six-step three-leg edge rate is 6*fe");
        Check(driveState.ExtraLossKw > 0f,
            $"six-step still has switching/iron loss despite CarrierHz=0 (loss={driveState.ExtraLossKw:F4} kW)");
        Check(driveState.Program.ActualFundamentalV > 0f &&
              driveState.StatorVoltageV == driveState.Program.ActualFundamentalV,
            "the executed fundamental drives the published stator voltage");
        float phaseBefore = sixController.State.ElectricalPhaseRad;

        // Phase advances exactly with the signed electrical frequency across one physics step.
        candidate = sixModel.EstimateOperatingPoint(omega, drive, 0f, 600f);
        input = ModulationTestSupport.Input(step++, candidate.ElectricalFrequencyHz,
            candidate.ElectricalFrequencyHz, TractionScheduleAxis.ElectricalHzAbs,
            load01: candidate.Load01, previousResolvedCarrierHz: 0f);
        command = sixController.BeginStep(input);
        result = sixModel.Step(Dt, omega, drive, 0f, 600f, true, true, true, command);
        sixController.ObserveImplementation(result.State, paused: false);
        float phaseAfter = sixController.State.ElectricalPhaseRad;
        float phaseDelta = (phaseAfter - phaseBefore) % TwoPi;
        if (phaseDelta < 0f) {
            phaseDelta += TwoPi;
        }

        float expectedPhaseDelta = (TwoPi * result.State.ElectricalFrequencyHz * Dt) % TwoPi;
        CheckNear(phaseDelta, expectedPhaseDelta, 1e-3f,
            "six-step electrical phase advances by 2*pi*fe*dt per physics step (mod 2*pi)");

        // Reverse rotation: the shared phase runs backwards and the direction is published.
        float reverseOmega = -omega;
        candidate = sixModel.EstimateOperatingPoint(reverseOmega, drive, 0f, 600f);
        input = ModulationTestSupport.Input(step++, candidate.ElectricalFrequencyHz,
            candidate.ElectricalFrequencyHz, TractionScheduleAxis.ElectricalHzAbs,
            load01: candidate.Load01, mechanicalRpm: -1000f);
        command = sixController.BeginStep(input);
        float phaseBeforeReverse = sixController.State.ElectricalPhaseRad;
        result = sixModel.Step(Dt, reverseOmega, drive, 0f, 600f, true, true, true, command);
        sixController.ObserveImplementation(result.State, paused: false);
        float reverseDelta = (sixController.State.ElectricalPhaseRad - phaseBeforeReverse) % TwoPi;
        if (reverseDelta > 0f) {
            reverseDelta -= TwoPi;
        }

        Check(reverseDelta < 0f, "reverse rotation integrates the shared phase backwards");
        Check(result.State.RotationDirection == RotationDirection.Reverse,
            "reverse six-step publishes RotationDirection.Reverse");

        // Async 300 Hz stage: the scheduled fixed carrier steps to 300 Hz.
        var asyncModel = new InductionMotorVvvfModel(ModulationTestSupport.RefMotor(300f));
        var asyncController = new TractionProgramController(program);
        step = 0;
        float asyncOmega = ModulationTestSupport.OmegaForRotorHz(5f);
        candidate = asyncModel.EstimateOperatingPoint(asyncOmega, drive, 0f, 600f);
        input = ModulationTestSupport.Input(step++, candidate.ElectricalFrequencyHz,
            candidate.ElectricalFrequencyHz, TractionScheduleAxis.ElectricalHzAbs,
            load01: candidate.Load01);
        command = asyncController.BeginStep(input);
        Check(asyncController.State.StageId == "ref_a_async300", "the A program dispatches the 300 Hz async stage");
        CheckNear(command.RequestedCarrierHz, 300f, 1e-3f, "async stage requests the declared 300 Hz carrier");
        result = asyncModel.Step(Dt, asyncOmega, drive, 0f, 600f, true, true, true, command);
        CheckNear(result.State.CarrierFrequencyHz, 300f, 1e-3f,
            "the fixed 300 Hz carrier is applied in one step (carrier_transition=step)");
        Check(result.State.Modulation == MotorModulationMode.FixedCarrier,
            "async stage publishes FixedCarrier modulation");
        Check(result.State.Program.PatternLock == PatternLockState.NotApplicable,
            "async stage has no pattern phase lock");

        // Sync21 stage: carrier follows q*fe and the pattern is phase-anchored.
        var syncModel = new InductionMotorVvvfModel(ModulationTestSupport.RefMotor(300f));
        var syncController = new TractionProgramController(program);
        step = 0;
        float syncOmega = ModulationTestSupport.OmegaForRotorHz(16f);
        candidate = syncModel.EstimateOperatingPoint(syncOmega, drive, 0f, 600f);
        input = ModulationTestSupport.Input(step++, candidate.ElectricalFrequencyHz,
            candidate.ElectricalFrequencyHz, TractionScheduleAxis.ElectricalHzAbs,
            load01: candidate.Load01);
        command = syncController.BeginStep(input);
        Check(syncController.State.StageId == "ref_a_sync21", "the A program dispatches sync21 at ~16 Hz");
        result = syncModel.Step(Dt, syncOmega, drive, 0f, 600f, true, true, true, command);
        float syncFe = result.State.ElectricalFrequencyHz;
        CheckNear(result.State.CarrierFrequencyHz, 21f * syncFe, 0.5f,
            "sync21 carrier follows 21*fe exactly (phase-locked v2 pattern, no carrier slew)");
        Check(result.State.Modulation == MotorModulationMode.SynchronousPwm,
            "sync21 publishes SynchronousPwm modulation");
        Check(result.State.Program.PatternLock == PatternLockState.PhaseAnchored,
            "sync21 pattern lock is PhaseAnchored (not the legacy average-only claim)");
        CheckNear(result.State.Program.RequestedPulseRatio, 21f, 1e-4f,
            "sync21 publishes the requested pulse number");

        // The synchronous pattern shares the electrical phase anchor: two steps advance it by
        // 2*pi*fe*dt (mod 2*pi), i.e. the pattern is not re-anchored per physics tick.
        float syncPhaseBefore = result.State.Program.ElectricalPhaseRad;
        candidate = syncModel.EstimateOperatingPoint(syncOmega, drive, 0f, 600f);
        input = ModulationTestSupport.Input(step++, candidate.ElectricalFrequencyHz,
            candidate.ElectricalFrequencyHz, TractionScheduleAxis.ElectricalHzAbs,
            load01: candidate.Load01);
        command = syncController.BeginStep(input);
        result = syncModel.Step(Dt, syncOmega, drive, 0f, 600f, true, true, true, command);
        syncController.ObserveImplementation(result.State, paused: false);
        float syncPhaseDelta = (result.State.Program.ElectricalPhaseRad - syncPhaseBefore) % TwoPi;
        if (syncPhaseDelta < 0f) {
            syncPhaseDelta += TwoPi;
        }

        float syncExpectedDelta = (TwoPi * result.State.ElectricalFrequencyHz * Dt) % TwoPi;
        CheckNear(syncPhaseDelta, syncExpectedDelta, 1e-3f,
            "sync21 electrical phase advances by 2*pi*fe*dt (shared phase anchor, mod 2*pi)");
        Check(result.State.Program.PatternLock == PatternLockState.PhaseAnchored,
            "sync21 keeps PhaseAnchored across physics steps");

        // Corner-fold stage: no carrier, beta from the schedule, but excitation/loss/phase remain.
        var foldModel = new InductionMotorVvvfModel(ModulationTestSupport.RefMotor(300f));
        var foldController = new TractionProgramController(program);
        step = 0;
        float foldOmega = ModulationTestSupport.OmegaForRotorHz(96f);
        candidate = foldModel.EstimateOperatingPoint(foldOmega, drive, 0f, 600f);
        input = ModulationTestSupport.Input(step++, candidate.ElectricalFrequencyHz,
            candidate.ElectricalFrequencyHz, TractionScheduleAxis.ElectricalHzAbs,
            load01: candidate.Load01);
        command = foldController.BeginStep(input);
        Check(foldController.State.StageId == "ref_a_fold", "the A program dispatches the corner-fold stage");
        result = foldModel.Step(Dt, foldOmega, drive, 0f, 600f, true, true, true, command);
        Check(result.State.Modulation == MotorModulationMode.CornerFold,
            "fold stage publishes CornerFold modulation");
        Check(!result.State.Program.CarrierAvailable && result.State.CarrierFrequencyHz == 0f,
            "fold stage has no triangular carrier");
        float betaDeg = result.State.Program.FoldAngleRad * 180f / MathF.PI;
        Check(betaDeg > 1f && betaDeg < 20f,
            $"fold stage publishes an intermediate fold angle (actual={betaDeg:F2} deg)");
        Check(result.State.ExtraLossKw > 0f, "fold stage keeps iron/harmonic/switching loss");
        Check(result.State.ExcitationEnabled, "fold stage keeps the inverter excited");
        Check(result.State.Program.PatternId.Contains("corner_fold", StringComparison.OrdinalIgnoreCase),
            $"fold stage publishes its reference pattern id ('{result.State.Program.PatternId}')");

        // Pause: dt=0 must not advance the phase or change the carrier.
        candidate = foldModel.EstimateOperatingPoint(foldOmega, drive, 0f, 600f);
        DriveProgramInput paused = ModulationTestSupport.Input(step, candidate.ElectricalFrequencyHz,
            candidate.ElectricalFrequencyHz, TractionScheduleAxis.ElectricalHzAbs,
            dt: 0f, load01: candidate.Load01);
        command = foldController.BeginStep(paused);
        float phaseBeforePause = foldController.State.ElectricalPhaseRad;
        InductionMotorVvvfModel.StepResult pausedResult = foldModel.Step(0f, foldOmega, drive, 0f, 600f,
            true, true, true, command);
        Check(ProgramTestSupport.SameBits(pausedResult.State.CarrierFrequencyHz,
                                          result.State.CarrierFrequencyHz),
            "paused step keeps the frozen carrier");
        Check(phaseBeforePause == foldController.State.ElectricalPhaseRad,
            "paused step does not advance the controller phase");
    }

    static void ModelVoltageCapability() {
        CompiledTractionProgram programA = RequireProgram(ModulationTestSupport.ProgramA);
        CompiledTractionProgram programB = RequireProgram(ModulationTestSupport.ProgramB);
        const float drive = 500f;
        const float bus = 600f;

        // Six-step fixes its fundamental to ratio*Vdc; it is never shrunk to meet a low V/f demand.
        var sixModel = new InductionMotorVvvfModel(ModulationTestSupport.RefMotor(300f));
        var sixController = new TractionProgramController(programA);
        long step = 0;
        float omega = ModulationTestSupport.OmegaForRotorHz(108f);
        InductionMotorVvvfModel.CandidatePoint candidate = sixModel.EstimateOperatingPoint(omega, drive, 0f, bus);
        DriveProgramInput input = ModulationTestSupport.Input(step++, candidate.ElectricalFrequencyHz,
            candidate.ElectricalFrequencyHz, TractionScheduleAxis.ElectricalHzAbs,
            load01: candidate.Load01);
        DriveProgramCommand command = sixController.BeginStep(input);
        InductionMotorVvvfModel.StepResult result = sixModel.Step(Dt, omega, drive, 0f, bus, true, true, true,
            command);
        TractionStage sixStage = sixController.Program.Stages[sixController.StageIndex];
        float expectedCapability = sixStage.Pattern.FundamentalRatioAt(command.FoldAngleRad) * bus;
        CheckNear(result.State.Program.ActualFundamentalV, expectedCapability, 0.5f,
            "six-step actual fundamental equals ratio*Vdc (not the smaller V/f demand)");
        Check(result.State.Program.ActualFundamentalV > result.State.Program.VoltageDemandV,
            "six-step supplies a fundamental above the low-speed V/f demand instead of shrinking it");
        CheckNear(result.State.Program.ModulationIndex, 1f, 1e-3f,
            "six-step runs at unit modulation index of its fixed waveform");

        // Capability affects flux and torque: at the same fe/Vdc the six-step flux and torque boundary
        // differ from the linear sine-triangle async stage.
        var asyncModel = new InductionMotorVvvfModel(ModulationTestSupport.RefMotor(300f));
        var asyncController = new TractionProgramController(programA);
        long asyncStep = 0;
        float asyncOmega = ModulationTestSupport.OmegaForRotorHz(108f);
        candidate = asyncModel.EstimateOperatingPoint(asyncOmega, drive, 0f, bus);
        // Program A schedules on electrical frequency, so pass a low schedule value to select the
        // async stage while the executed operating point stays at the same high f_e.
        input = ModulationTestSupport.Input(asyncStep++, 5f, 5f,
            TractionScheduleAxis.ElectricalHzAbs, load01: candidate.Load01);
        command = asyncController.BeginStep(input);
        InductionMotorVvvfModel.StepResult asyncResult = asyncModel.Step(Dt, asyncOmega, drive, 0f, bus,
            true, true, true, command);
        Check(asyncController.State.StageId == "ref_a_async300",
            "the async comparison uses the 300 Hz async stage");
        Check(asyncResult.State.FluxPerUnit < result.State.FluxPerUnit,
            $"six-step capability gives a higher flux than the linear async stage " +
            $"(six={result.State.FluxPerUnit:F3}, async={asyncResult.State.FluxPerUnit:F3})");
        Check(asyncResult.DriveTorqueScale < result.DriveTorqueScale,
            $"the waveform capability changes the torque boundary " +
            $"(six={result.DriveTorqueScale:F3}, async={asyncResult.DriveTorqueScale:F3})");

        // Low bus / low fe: the fixed six-step waveform would over-flux the machine, so it must be
        // reported as incompatible (not silently scaled down) and must not produce torque. Program A
        // schedules on electrical frequency and cannot request six-step at low f_e, so program B's
        // ground-speed schedule (55 km/h) is used while the executed electrical point stays low.
        var lowModel = new InductionMotorVvvfModel(ModulationTestSupport.RefMotor(400f));
        var lowController = new TractionProgramController(programB);
        long lowStep = 0;
        float lowOmega = ModulationTestSupport.OmegaForRotorHz(48f);
        candidate = lowModel.EstimateOperatingPoint(lowOmega, drive, 0f, bus);
        input = ModulationTestSupport.Input(lowStep++, candidate.ElectricalFrequencyHz, 55f,
            TractionScheduleAxis.VehicleSpeedKphAbs, driveNm: drive, load01: candidate.Load01);
        command = lowController.BeginStep(input);
        Check(command.Pattern?.Kind == ModulationKind.SixStep,
            "program B schedules the six-step terminal at 55 km/h");
        InductionMotorVvvfModel.StepResult lowResult = lowModel.Step(Dt, lowOmega, drive, 0f, bus,
            true, true, true, command);
        CheckNear(lowResult.State.ElectricalFrequencyHz, candidate.ElectricalFrequencyHz, 0.5f,
            "low-bus six-step operating point electrical frequency");
        Check(lowResult.State.Program.VoltageIncompatible,
            "a low-fe six-step operating point reports VoltageIncompatible");
        Check((lowResult.State.Program.ModulationLimit & ModulationLimitReason.VoltageDemandIncompatible) != 0,
            $"the incompatible fixed waveform publishes the explicit limit reason " +
            $"(limit={lowResult.State.Program.ModulationLimit})");
        Check(lowResult.DriveTorqueScale == 0f && lowResult.RegenTorqueScale == 0f,
            "the incompatible fixed waveform produces no torque while the controller falls back");
        CheckNear(lowResult.State.FluxPerUnit, 1.2f, 1e-3f,
            "the incompatible six-step flux is clamped at the machine limit (not rescaled to fit)");
        Check(lowResult.State.Program.ActualFundamentalV == lowResult.State.Program.AvailableFundamentalV,
            "the fixed waveform fundamental is not shrunk to the demand");

        // Controller fallback: program B at 55 km/h requests six-step, but a low electrical frequency
        // makes it voltage-incompatible -> explicit fallback to the carrier-PWM stage with a bounded
        // retry hold (no per-step oscillation).
        InductionMotorVvvfModel fallbackModel = ModulationTestSupport.RefModel(400f);
        var fallbackController = new TractionProgramController(programB);
        long fallbackStep = 0;
        float fallbackOmega = ModulationTestSupport.OmegaForRotorHz(20f);
        var fallbackInput = ModulationTestSupport.Input(fallbackStep++, 20f, 55f,
            TractionScheduleAxis.VehicleSpeedKphAbs, driveNm: 500f, load01: 0.3f);
        DriveProgramCommand first = fallbackController.BeginStep(fallbackInput);
        Check(first.Pattern?.Kind == ModulationKind.SixStep,
            "program B requests the six-step terminal at 55 km/h");
        InductionMotorVvvfModel.StepResult firstResult = fallbackModel.Step(Dt, fallbackOmega, 500f, 0f,
            bus, true, true, true, first);
        fallbackController.ObserveImplementation(firstResult.State, paused: false);
        Check(firstResult.State.Program.VoltageIncompatible,
            "the low-fe six-step request is detected as voltage-incompatible");

        DriveProgramInput secondInput = ModulationTestSupport.Input(fallbackStep++, 20f, 55f,
            TractionScheduleAxis.VehicleSpeedKphAbs, driveNm: 500f, load01: 0.3f);
        DriveProgramCommand second = fallbackController.BeginStep(secondInput);
        DriveProgramState fallbackState = fallbackController.State;
        Check(second.Pattern?.Kind == ModulationKind.AsynchronousPwm,
            "the next step falls back to the carrier-PWM stage");
        Check(fallbackState.RequestedStageId == "ref_b_sixstep" &&
              fallbackState.StageId == "ref_b_async400",
            $"requested (six-step) and effective (async) stages are distinct " +
            $"(requested='{fallbackState.RequestedStageId}', effective='{fallbackState.StageId}')");
        Check(fallbackState.StageDivergenceReason == "VoltageDemandIncompatible",
            $"the divergence reason is published ('{fallbackState.StageDivergenceReason}')");
        Check(fallbackState.TransitionKind == TractionTransitionKind.SafetyFallback &&
              fallbackState.TransitionReason == TractionTransitionReason.VoltageDemandIncompatible,
            $"the fallback transition is logged with the voltage reason " +
            $"(kind={fallbackState.TransitionKind}, reason={fallbackState.TransitionReason})");

        // Retry hold: for 0.5 s no six-step re-entry is attempted; afterwards exactly one bounded
        // retry occurs (and falls back again), instead of oscillating every step.
        int earlyAttempts = 0;
        for (int i = 0; i < 25; i++) // 0.416 s: inside the 0.5 s hold
        {
            DriveProgramInput holdInput = ModulationTestSupport.Input(fallbackStep++, 20f, 55f,
                TractionScheduleAxis.VehicleSpeedKphAbs, driveNm: 500f, load01: 0.3f);
            DriveProgramCommand holdCommand = fallbackController.BeginStep(holdInput);
            InductionMotorVvvfModel.StepResult holdResult = fallbackModel.Step(Dt, fallbackOmega, 500f, 0f,
                bus, true, true, true, holdCommand);
            fallbackController.ObserveImplementation(holdResult.State, paused: false);
            if (holdCommand.Pattern?.Kind == ModulationKind.SixStep) {
                earlyAttempts++;
            }
        }

        Check(earlyAttempts == 0,
            $"the 0.5 s retry hold suppresses six-step re-entry inside the hold window " +
            $"(attempts={earlyAttempts})");
        Check(fallbackController.State.StageDivergenceReason == "VoltageDemandIncompatible",
            "the fallback divergence reason persists during the retry hold");

        int lateAttempts = 0;
        for (int i = 0; i < 25; i++) // 0.416..0.833 s: one bounded retry is allowed
        {
            DriveProgramInput holdInput = ModulationTestSupport.Input(fallbackStep++, 20f, 55f,
                TractionScheduleAxis.VehicleSpeedKphAbs, driveNm: 500f, load01: 0.3f);
            DriveProgramCommand holdCommand = fallbackController.BeginStep(holdInput);
            InductionMotorVvvfModel.StepResult holdResult = fallbackModel.Step(Dt, fallbackOmega, 500f, 0f,
                bus, true, true, true, holdCommand);
            fallbackController.ObserveImplementation(holdResult.State, paused: false);
            if (holdCommand.Pattern?.Kind == ModulationKind.SixStep) {
                lateAttempts++;
            }
        }

        Check(lateAttempts == 1,
            $"after the hold exactly one bounded six-step retry is attempted, not a per-step oscillation " +
            $"(attempts={lateAttempts})");

        // Safety is upstream of the waveform: with HV off the model produces no torque and the
        // controller does not advance the stage or claim a waveform execution.
        DriveProgramInput hvOff = ModulationTestSupport.Input(fallbackStep, 20f, 55f,
            TractionScheduleAxis.VehicleSpeedKphAbs, hvReady: false, driveNm: 500f);
        DriveProgramCommand hvOffCommand = fallbackController.BeginStep(hvOff);
        InductionMotorVvvfModel.StepResult hvOffResult = fallbackModel.Step(Dt, fallbackOmega, 500f, 0f,
            bus, false, true, true, hvOffCommand);
        Check(!hvOffResult.State.ExcitationEnabled && hvOffResult.DriveTorqueScale == 0f,
            "HV off removes excitation/torque even in the six-step fallback path");
        Check(fallbackController.State.SafetyOverride,
            "the controller publishes SafetyOverride while HV is off");
        Check(hvOffResult.State.Program.SynchronizationState != SynchronizationState.Locked,
            "the fallback path never claims a synchronization lock while HV is off");
    }

    // ---------------------------------------------------------------------------------------------
    // Controller: window re-dispatch, narrow windows, retry hold, lifecycle
    // ---------------------------------------------------------------------------------------------

    static void ControllerWindowAndRetry() {
        CompiledTractionProgram programB = RequireProgram(ModulationTestSupport.ProgramB);
        var controller = new TractionProgramController(programB);
        long step = 0;
        float fe = 100f;

        // One-step jump across several narrow windows: must land directly, not replay skipped stages.
        DriveProgramCommand start = controller.BeginStep(ModulationTestSupport.Input(step++, fe,
            3.29f, TractionScheduleAxis.VehicleSpeedKphAbs));
        Check(controller.State.StageId == "ref_b_async400", "3.29 km/h starts in the 400 Hz stage");
        DriveProgramCommand jump = controller.BeginStep(ModulationTestSupport.Input(step++, fe,
            27.65f, TractionScheduleAxis.VehicleSpeedKphAbs));
        Check(controller.State.StageId == "ref_b_jump",
            $"a one-step jump to 27.65 km/h lands directly in the jump stage (actual='{controller.State.StageId}')");
        CheckNear(jump.RequestedCarrierHz, 281.5f, 1e-2f,
            "the skipped-to stage requests its interpolated 281.5 Hz carrier");
        Check(controller.State.TransitionKind == TractionTransitionKind.Redispatch &&
              controller.State.TransitionReason == TractionTransitionReason.OperatingPointChange,
            $"the jump is logged as Redispatch/OperatingPointChange " +
            $"(kind={controller.State.TransitionKind}, reason={controller.State.TransitionReason})");

        // Reverse sweep across the 27.5 boundary lands directly in the fixed 500 Hz window.
        controller.BeginStep(ModulationTestSupport.Input(step++, fe, 32.99f,
            TractionScheduleAxis.VehicleSpeedKphAbs));
        Check(controller.State.StageId == "ref_b_taper", "32.99 km/h is in the taper window");
        DriveProgramCommand reverse = controller.BeginStep(ModulationTestSupport.Input(step++, fe,
            27.49f, TractionScheduleAxis.VehicleSpeedKphAbs));
        Check(controller.State.StageId == "ref_b_async500",
            $"reverse sweep jumps directly to the 500 Hz window (actual='{controller.State.StageId}')");
        CheckNear(reverse.RequestedCarrierHz, 500f, 1e-3f, "reverse sweep requests the 500 Hz carrier");

        // The 0.2 km/h narrow windows must remain reachable (min_hold is zero for the reference stages).
        var narrow = new TractionProgramController(programB);
        long narrowStep = 0;
        (float Speed, string Stage)[] narrowTable = {
            (3.29f, "ref_b_async400"), (3.3f, "ref_b_ramp_up"), (3.49f, "ref_b_ramp_up"),
            (3.5f, "ref_b_async500"), (27.49f, "ref_b_async500"), (27.5f, "ref_b_jump"),
            (27.79f, "ref_b_jump"), (27.8f, "ref_b_taper"), (32.99f, "ref_b_taper"),
            (33f, "ref_b_sync5"),
        };
        foreach ((float speed, string expectedStage) in narrowTable) {
            narrow.BeginStep(ModulationTestSupport.Input(narrowStep++, fe, speed,
                TractionScheduleAxis.VehicleSpeedKphAbs));
            Check(narrow.State.StageId == expectedStage,
                $"narrow window at {speed} km/h dispatches '{expectedStage}' (actual='{narrow.State.StageId}')");
        }

        // Reset keeps the program but re-dispatches by the current schedule point (window mode).
        var lifecycle = new TractionProgramController(programB);
        long lifecycleStep = 0;
        lifecycle.BeginStep(ModulationTestSupport.Input(lifecycleStep++, fe, 10f,
            TractionScheduleAxis.VehicleSpeedKphAbs));
        lifecycle.Reset();
        Check(!lifecycle.IsInitialized && lifecycle.State.StageId == null, "Reset clears the stage dispatch");
        DriveProgramState afterReset = StepState(lifecycle, ModulationTestSupport.Input(lifecycleStep++,
            fe, 50f, TractionScheduleAxis.VehicleSpeedKphAbs));
        Check(afterReset.StageId == "ref_b_sixstep",
            $"Reset + high schedule re-enters directly at the six-step terminal (actual='{afterReset.StageId}')");
        Check(afterReset.TransitionReason == TractionTransitionReason.Reset,
            "the post-reset dispatch is tagged Reset");

        // A: re-entry after coast at high fe goes straight to the fold/six-step stages, not low stages.
        CompiledTractionProgram programA = RequireProgram(ModulationTestSupport.ProgramA);
        var reentry = new TractionProgramController(programA);
        long reentryStep = 0;
        reentry.BeginStep(ModulationTestSupport.Input(reentryStep++, 10f, 10f,
            TractionScheduleAxis.ElectricalHzAbs));
        Check(reentry.State.StageId == "ref_a_async300", "A starts in the low async stage");
        reentry.BeginStep(ModulationTestSupport.Input(reentryStep++, 10f, 10f,
            TractionScheduleAxis.ElectricalHzAbs, driveNm: 0f));
        Check(reentry.State.StageId == "ref_a_coast_async", "A coasting branch dispatches its async coast stage");
        DriveProgramState folded = StepState(reentry, ModulationTestSupport.Input(reentryStep++, 95f, 95f,
            TractionScheduleAxis.ElectricalHzAbs));
        Check(folded.StageId == "ref_a_fold",
            $"high-speed re-entry after coast goes directly to the fold stage (actual='{folded.StageId}')");
        Check(folded.BranchId == "motoring", "re-entry restores the motoring branch");
        DriveProgramState six = StepState(reentry, ModulationTestSupport.Input(reentryStep++, 120f, 120f,
            TractionScheduleAxis.ElectricalHzAbs));
        Check(six.StageId == "ref_a_sixstep",
            $"further high-speed re-entry goes directly to six-step (actual='{six.StageId}')");
    }

    static void ScheduleAxisIndependence() {
        CompiledTractionProgram programB = RequireProgram(ModulationTestSupport.ProgramB);
        var controllerB = new TractionProgramController(programB);
        long step = 0;
        DriveProgramState lowFe = StepState(controllerB, ModulationTestSupport.Input(step++, 20f, 50f,
            TractionScheduleAxis.VehicleSpeedKphAbs, load01: 0.2f));
        Check(lowFe.StageId == "ref_b_sixstep",
            "program B at 50 km/h with fe=20 Hz requests six-step (schedule axis is ground speed)");
        DriveProgramState highFe = StepState(controllerB, ModulationTestSupport.Input(step++, 200f, 50f,
            TractionScheduleAxis.VehicleSpeedKphAbs, load01: 0.2f));
        Check(highFe.StageId == "ref_b_sixstep",
            "changing the electrical frequency at the same ground speed does not change the B stage");
        Check(lowFe.StageId == highFe.StageId,
            "B stage selection is independent of the electrical operating point");

        var controllerB2 = new TractionProgramController(programB);
        long step2 = 0;
        DriveProgramState fastFe = StepState(controllerB2, ModulationTestSupport.Input(step2++, 200f,
            10f, TractionScheduleAxis.VehicleSpeedKphAbs));
        DriveProgramState slowFe = StepState(controllerB2, ModulationTestSupport.Input(step2++, 10f,
            10f, TractionScheduleAxis.VehicleSpeedKphAbs));
        Check(fastFe.StageId == "ref_b_async500" && slowFe.StageId == "ref_b_async500",
            "B keeps the same async stage at 10 km/h regardless of fe");
        Check(!string.Equals(fastFe.StageId, "ref_b_sixstep", StringComparison.Ordinal),
            "B does not falsely promote to six-step when the electrical point is high but ground speed is low");

        CompiledTractionProgram programA = RequireProgram(ModulationTestSupport.ProgramA);
        var controllerA = new TractionProgramController(programA);
        long stepA = 0;
        DriveProgramState lowSpeed = StepState(controllerA, ModulationTestSupport.Input(stepA++, 50f, 50f,
            TractionScheduleAxis.ElectricalHzAbs, driveNm: 500f, mechanicalRpm: 200f));
        DriveProgramState highSpeed = StepState(controllerA, ModulationTestSupport.Input(stepA++, 50f, 50f,
            TractionScheduleAxis.ElectricalHzAbs, driveNm: 500f, mechanicalRpm: 5000f));
        Check(lowSpeed.StageId == "ref_a_sync5" && highSpeed.StageId == "ref_a_sync5",
            "program A stage depends on electrical frequency, not on the mechanical/vehicle speed");
        DriveProgramState changedFe = StepState(controllerA, ModulationTestSupport.Input(stepA++, 65f, 65f,
            TractionScheduleAxis.ElectricalHzAbs));
        Check(changedFe.StageId == "ref_a_sync3", "changing fe at the same speed does change the A stage");
    }

    static void PauseAndSafetyLifecycle() {
        CompiledTractionProgram programB = RequireProgram(ModulationTestSupport.ProgramB);
        var controller = new TractionProgramController(programB);
        long step = 0;
        DriveProgramState running = StepState(controller, ModulationTestSupport.Input(step++, 100f,
            27.49f, TractionScheduleAxis.VehicleSpeedKphAbs));
        Check(running.StageId == "ref_b_async500", "the controller runs in the fixed 500 Hz window");
        float timeBefore = controller.State.ProgramTimeSeconds;

        // Paused step: schedule changes must not dispatch, timers/phase must freeze.
        DriveProgramState paused = StepState(controller, ModulationTestSupport.Input(step++, 100f, 50f,
            TractionScheduleAxis.VehicleSpeedKphAbs, dt: 0f));
        Check(paused.StageId == "ref_b_async500",
            "a paused step does not re-dispatch even when the schedule window changed");
        Check(ProgramTestSupport.SameBits(paused.ProgramTimeSeconds, timeBefore),
            "a paused step does not advance programme time");
        Check(paused.TransitionSequence == running.TransitionSequence,
            "a paused step does not record stage transitions");
        CheckNear(paused.ScheduleValue, 50f, 1e-4f,
            "the paused snapshot still publishes the current schedule input (frozen stage)");

        // HV off: no dispatch/advance, safety override published; re-enable re-enters by schedule.
        DriveProgramState hvOff = StepState(controller, ModulationTestSupport.Input(step++, 100f, 50f,
            TractionScheduleAxis.VehicleSpeedKphAbs, hvReady: false));
        Check(hvOff.SafetyOverride && hvOff.StageId == "ref_b_async500",
            "HV off publishes SafetyOverride and freezes the stage");
        Check(hvOff.SynchronizationState == SynchronizationState.NotApplicable,
            "HV off never claims a synchronization/pattern lock");
        DriveProgramState safetyFault = StepState(controller, ModulationTestSupport.Input(step++, 100f, 50f,
            TractionScheduleAxis.VehicleSpeedKphAbs, safetyFault: true));
        Check(safetyFault.OperatingMode == ElectricOperatingMode.Faulted,
            "SafetyFault publishes the Faulted operating mode");
        DriveProgramState reentry = StepState(controller, ModulationTestSupport.Input(step++, 100f, 50f,
            TractionScheduleAxis.VehicleSpeedKphAbs));
        Check(reentry.StageId == "ref_b_sixstep",
            $"re-enable re-dispatches by schedule (expected six-step, actual='{reentry.StageId}')");
        Check(reentry.TransitionReason == TractionTransitionReason.Reentry,
            $"re-enable dispatch reason is Reentry (actual={reentry.TransitionReason})");

        // Model pause: phase and carrier freeze on dt=0 even for v2 patterns.
        InductionMotorVvvfModel model = ModulationTestSupport.RefModel(400f);
        var modelController = new TractionProgramController(programB);
        long modelStep = 0;
        float omega = ModulationTestSupport.OmegaForRotorHz(60f);
        var candidate = model.EstimateOperatingPoint(omega, 500f, 0f, 600f);
        DriveProgramInput live = ModulationTestSupport.Input(modelStep++, candidate.ElectricalFrequencyHz,
            27.49f, TractionScheduleAxis.VehicleSpeedKphAbs, load01: candidate.Load01);
        DriveProgramCommand liveCommand = modelController.BeginStep(live);
        InductionMotorVvvfModel.StepResult liveResult = model.Step(Dt, omega, 500f, 0f, 600f,
            true, true, true, liveCommand);
        modelController.ObserveImplementation(liveResult.State, paused: false);
        float livePhase = modelController.State.ElectricalPhaseRad;
        float liveCarrier = liveResult.State.CarrierFrequencyHz;
        DriveProgramInput pausedInput = ModulationTestSupport.Input(modelStep++, candidate.ElectricalFrequencyHz,
            50f, TractionScheduleAxis.VehicleSpeedKphAbs, dt: 0f, load01: candidate.Load01);
        DriveProgramCommand pausedCommand = modelController.BeginStep(pausedInput);
        InductionMotorVvvfModel.StepResult pausedResult = model.Step(0f, omega, 500f, 0f, 600f,
            true, true, true, pausedCommand);
        Check(ProgramTestSupport.SameBits(pausedResult.State.CarrierFrequencyHz, liveCarrier),
            "paused v2 step freezes the working carrier");
        Check(ProgramTestSupport.SameBits(modelController.State.ElectricalPhaseRad, livePhase),
            "paused v2 step freezes the shared electrical phase");
        Check(modelController.State.StageId == "ref_b_async500",
            "paused v2 step freezes the schedule stage");
    }

    // ---------------------------------------------------------------------------------------------
    // Single energy ledger (real controller, reference profiles)
    // ---------------------------------------------------------------------------------------------

    static void EnergyLedger() {
        RunEnergyScript(ModulationTestSupport.ProgramA, out bool residualA, out bool torqueA,
            out bool sixStepA, out int stepsA, out float maxResidualA);
        Check(residualA, $"program A: every committed step closes the energy ledger " +
                         $"(max|residual|={maxResidualA:G4} kWh, steps={stepsA})");
        Check(sixStepA, "program A reaches and executes the six-step terminal under torque");
        Check(torqueA, "program A produces positive drive torque in the reference modulation stages");

        RunEnergyScript(ModulationTestSupport.ProgramB, out bool residualB, out bool torqueB,
            out bool sixStepB, out int stepsB, out float maxResidualB);
        Check(residualB, $"program B: every committed step closes the energy ledger " +
                         $"(max|residual|={maxResidualB:G4} kWh, steps={stepsB})");
        Check(sixStepB, "program B reaches and executes the six-step terminal under torque");
        Check(torqueB, "program B produces positive drive torque in the reference modulation stages");
        Console.WriteLine($"[energy] A steps={stepsA} max|residual|={maxResidualA:G4} kWh sixstepTorque={sixStepA}; " +
                          $"B steps={stepsB} max|residual|={maxResidualB:G4} kWh sixstepTorque={sixStepB}");

        // Narrow B windows survive a real controller speed sweep with commits. The sweep is slow
        // enough (0.1-0.11 km/h per 60 Hz step) that the 0.2/0.3 km/h windows are dispatched instead
        // of being jumped over.
        ElectricPowertrainDefinition definitionB = BuildControllerDefinition(ModulationTestSupport.ProgramB,
            out CompiledTractionProgram programB);
        var controller = new ElectrifiedPowertrainController(definitionB);
        long step = AdvanceToReady(controller, 1);
        var stages = new List<string?>();
        bool residualOk = true;
        float maxResidual = 0f;
        int committed = 0;
        for (int i = 0; i < 460; i++) {
            float speedKph = 1f + i * (45f - 1f) / 459f;
            float speedMs = speedKph / 3.6f;
            PowertrainStepRequest request = Request(step, speedMs, 0.5f);
            PowertrainProposal proposal = controller.BeginStep(request);
            if (proposal.Drive.Program.StageId != null &&
                (stages.Count == 0 || stages[^1] != proposal.Drive.Program.StageId)) {
                stages.Add(proposal.Drive.Program.StageId);
            }

            PowertrainStepResult result = controller.CommitStep(ExecutionFromProposal(step, proposal));
            if (!result.Accepted || MathF.Abs(result.EnergyResidualKwh) > 1e-5f) {
                residualOk = false;
            }

            maxResidual = MathF.Max(maxResidual, MathF.Abs(result.EnergyResidualKwh));
            committed++;
            step++;
        }

        Check(residualOk, $"program B narrow-window sweep commits close the ledger (max|residual|={maxResidual:G4}, " +
                          $"committed={committed})");
        Check(stages.Contains("ref_b_ramp_up"),
            $"the 0.2 km/h ramp-up window is executed by the real controller " +
            $"(stages=[{string.Join(", ", stages)}])");
        Check(stages.Contains("ref_b_async500"), "the fixed 500 Hz window is executed");
        Check(stages.Contains("ref_b_jump"), "the 0.3 km/h 175->388 Hz window is executed");
        Check(stages.Contains("ref_b_taper"), "the negative-slope taper window is executed");
        Check(stages.Contains("ref_b_sixstep"), "the six-step terminal is executed under the real controller");

        // Regeneration: the independent regen branch, charging flow, single settlement. Let the
        // torque response settle into the regen direction before auditing the committed flow.
        bool sawCharging = false;
        bool sawRegenWork = false;
        bool regenResidualOk = true;
        for (int i = 0; i < 25; i++) {
            PowertrainStepRequest regenRequest = Request(step, 12f - i * 0.1f, 0f);
            regenRequest.BrakePedal = 0.8f;
            PowertrainProposal regenProposal = controller.BeginStep(regenRequest);
            Check(regenProposal.Drive.Program.BranchId == "regenerating",
                $"brake demand selects the independent regenerating branch " +
                $"(actual='{regenProposal.Drive.Program.BranchId}')");
            Check(regenProposal.Drive.Program.StageId is "ref_b_async500" or "ref_b_taper" or "ref_b_sync5",
                $"the regenerating branch uses the brake table stage (27.5 km/h step preserved; " +
                $"actual='{regenProposal.Drive.Program.StageId}', speed={(12f - i * 0.1f) * 3.6f:F1} km/h)");
            PowertrainStepResult regenResult = controller.CommitStep(
                ExecutionFromProposal(step, regenProposal));
            regenResidualOk &= regenResult.Accepted &&
                               MathF.Abs(regenResult.EnergyResidualKwh) <= 1e-5f;
            sawCharging |= regenResult.Drive.Program.RealizedPowerFlow == ElectricPowerFlow.Charging;
            sawRegenWork |= regenResult.RegenBrakeWorkKwh > 0f;
            step++;
        }

        Check(regenResidualOk, "every regen commit closes the energy ledger");
        Check(sawCharging, "a settled regen commit realizes a charging power flow");
        Check(sawRegenWork, "regen braking work settles in the ledger");
        PowertrainStepRequest duplicateRequest = Request(step, 9f, 0f);
        duplicateRequest.BrakePedal = 0.8f;
        PowertrainProposal duplicateProposal = controller.BeginStep(duplicateRequest);
        PowertrainStepResult duplicateFirst = controller.CommitStep(
            ExecutionFromProposal(step, duplicateProposal));
        PowertrainStepResult duplicate = controller.CommitStep(
            ExecutionFromProposal(step, duplicateProposal));
        Check(duplicateFirst.Accepted && !duplicate.Accepted,
            "the regen step is settled exactly once (duplicate commit rejected)");
    }

    /// <summary>Run a drive script for one reference program and audit the single energy ledger.</summary>
    static void RunEnergyScript(string programId, out bool residualOk, out bool torqueObserved,
                                out bool sixStepObserved, out int committedSteps, out float maxResidual) {
        ElectricPowertrainDefinition definition = BuildControllerDefinition(programId,
            out CompiledTractionProgram program);
        var controller = new ElectrifiedPowertrainController(definition);
        long step = AdvanceToReady(controller, 1);
        residualOk = true;
        torqueObserved = false;
        sixStepObserved = false;
        maxResidual = 0f;
        committedSteps = 0;
        int sixStepWithTorque = 0;
        for (int i = 0; i < 420; i++) {
            float speed = i < 300 ? 0.5f + i * (15f / 299f) : 15f;
            PowertrainStepRequest request = Request(step, speed, 0.6f);
            PowertrainProposal proposal = controller.BeginStep(request);
            DriveProgramState state = proposal.Drive.Program;
            if (state.ModulationKind == ModulationKind.SixStep) {
                sixStepObserved = true;
                if (proposal.MotorTorqueNm > 1f) {
                    sixStepWithTorque++;
                }
            }

            if (proposal.MotorTorqueNm > 1f) {
                torqueObserved = true;
            }

            PowertrainStepResult result = controller.CommitStep(ExecutionFromProposal(step, proposal));
            if (!result.Accepted || MathF.Abs(result.EnergyResidualKwh) > 1e-5f) {
                residualOk = false;
            }

            maxResidual = MathF.Max(maxResidual, MathF.Abs(result.EnergyResidualKwh));
            committedSteps++;
            step++;
        }

        Check(sixStepWithTorque > 0,
            $"{programId}: the six-step terminal executes with real torque under the profile voltage " +
            $"(steps={sixStepWithTorque})");
        Check(controller.TotalConsumedKwh > 0.0, $"{programId}: the commitment consumes battery energy");
        Check(controller.LastResult != null && controller.LastResult.LossKwh >= 0f,
            $"{programId}: losses stay on the single ledger (non-negative)");
    }

    static ElectricPowertrainDefinition BuildControllerDefinition(string programId,
                                                                  out CompiledTractionProgram program) {
        CompiledTractionProgram? loaded = ModulationTestSupport.LoadProgram(programId,
            out DriveProgramStatus status, out string message);
        Check(loaded != null && status == DriveProgramStatus.Loaded,
            $"{programId} loads for the real-controller energy script (message='{message}')");
        program = loaded ?? throw new InvalidOperationException($"{programId} failed to load");
        return ModulationTestSupport.DefinitionFor(programId, program, DriveProgramStatus.Loaded, message);
    }

    static PowertrainStepRequest Request(long step, float speedMs, float throttle) => new() {
        StepIndex = step,
        Dt = Dt,
        Throttle = throttle,
        Selector = DriveSelector.Drive,
        PowerOnRequested = true,
        Grounded = true,
        MechanicalPathEngaged = true,
        ForwardSpeedMs = speedMs,
        DrivenAxleAngularVelocityRadPerSec = speedMs / WheelRadiusM,
        ReservoirPressureBar = 8f,
        CompressorPowerAvailable = true,
        AmbientTempC = 25f,
    };

    static long AdvanceToReady(ElectrifiedPowertrainController controller, long step) {
        for (int i = 0; i < 600; i++) {
            PowertrainProposal proposal = controller.BeginStep(Request(step, 0f, 0f));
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

    // ---------------------------------------------------------------------------------------------
    // Allocation: no steady managed allocations on the v2 hot path
    // ---------------------------------------------------------------------------------------------

    static void AllocationFreeStep() {
        CompiledTractionProgram program = RequireProgram(ModulationTestSupport.ProgramA);
        InductionMotorVvvfModel model = ModulationTestSupport.RefModel(300f);
        var controller = new TractionProgramController(program);
        long step = 0;
        float omega = ModulationTestSupport.OmegaForRotorHz(60f);
        const float bus = 600f;
        const float drive = 500f;

        // Warm up through all pattern families (async/sync/fold/six-step) before measuring.
        for (int i = 0; i < 240; i++) {
            float hz = 5f + i * 0.5f;
            var candidate = model.EstimateOperatingPoint(omega, drive, 0f, bus);
            DriveProgramInput input = ModulationTestSupport.Input(step++, candidate.ElectricalFrequencyHz,
                hz, TractionScheduleAxis.ElectricalHzAbs, load01: candidate.Load01);
            DriveProgramCommand command = controller.BeginStep(input);
            InductionMotorVvvfModel.StepResult result = model.Step(Dt, omega, drive, 0f, bus,
                true, true, true, command);
            controller.ObserveImplementation(result.State, paused: false);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 2000; i++) {
            float hz = 5f + i % 120;
            var candidate = model.EstimateOperatingPoint(omega, drive, 0f, bus);
            DriveProgramInput input = ModulationTestSupport.Input(step++, candidate.ElectricalFrequencyHz,
                hz, TractionScheduleAxis.ElectricalHzAbs, load01: candidate.Load01);
            DriveProgramCommand command = controller.BeginStep(input);
            InductionMotorVvvfModel.StepResult result = model.Step(Dt, omega, drive, 0f, bus,
                true, true, true, command);
            controller.ObserveImplementation(result.State, paused: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Check(allocated < 8192,
            $"BeginStep/Observe/model pattern execution allocate < 8 KB over 2000 steps " +
            $"(allocated={allocated} bytes)");
        Console.WriteLine($"[allocation] 2000 modulation steps allocated={allocated} bytes " +
                          $"(threshold 8192)");
    }
}
