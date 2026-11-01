using System;
using System.Collections.Generic;
using System.Text;
using BusDriver.Core;
using BusDriver.Core.Audio;
using BusDriver.Core.Vehicle.Powertrain;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// TP1–TP3 traction-program self-test scene (docs/vvvf-traction-program-design.md §6, §7.1, §8, §10).
///
/// <para><b>What it proves.</b> Unlike the pure-core smoke suites, this scene exercises the real
/// Godot integration chain end to end and without fabricated configuration:</para>
/// <list type="number">
/// <item>the project <c>config/</c> overlay is mounted in the VFS, <c>powertrain/profiles.json</c> is
/// parsed, the <c>bydbus3</c> binding resolves and the <c>bydbus3-vvvf</c> profile carries
/// <c>drive_program = "dev_im_program_a"</c>;</item>
/// <item><see cref="PowertrainProfileCatalogLoader.TryCreateProfile"/> resolves the env override, reads
/// and compiles the program JSON through <see cref="GamePaths.Vfs"/> and attaches it to the preset /
/// definition (the <c>ToDefinition</c> → <c>ElectrifiedPowertrainController</c> path a real vehicle uses);</item>
/// <item>a real <see cref="ElectrifiedPowertrainController"/> (same class the BEV adapter drives) runs
/// HV precharge/READY, a motoring sweep across the program's own entry-region boundaries, a
/// regenerating-brake context, a coasting context, a program reset with a high-speed re-entry, and a
/// per-step CommitStep energy audit;</item>
/// <item>the resulting physical <see cref="DriveProgramState"/> is fed into a real
/// <see cref="VvvfMotorSynth"/> (program/stage/acoustic-map authority, no legacy 4 kHz fallback), and
/// the synth output is asserted finite and non-silent with the stage acoustic map active.</item>
/// </list>
///
/// <para><b>Headless usage.</b> The scene builds everything in <c>_Ready</c> (the core controller is
/// driven synchronously, so no physics frames are needed) and prints the evidence lines:</para>
/// <code>
/// &amp; 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' ^
///     --path . --headless --fixed-fps 60 scenes/dev/VvvfProgramTest.tscn
/// </code>
/// <para>With <c>BUSDRIVER_VVVF_PROGRAM_SELFTEST=1</c> it prints <c>VvvfProgramTest PASS/FAIL</c> and
/// exits 0/1 (headless runs without the flag also exit, so they can never hang CI). Without the flag
/// in a normal windowed run it keeps the readable HUD on screen and quits on Esc.</para>
///
/// <para><b>A/B and legacy runs.</b> The scene follows the profile/environment actually in effect:</para>
/// <list type="bullet">
/// <item><c>BUSDRIVER_DRIVE_PROGRAM=dev_im_program_b</c> — the loaded program is B; the sweep derives
/// its expected stages/thresholds from B's own compiled entry regions instead of hard-coded A ids.</item>
/// <item><c>BUSDRIVER_DRIVE_PROGRAM=legacy</c> — asserts the legacy path is reported (never Loaded),
/// the program controller is absent, the legacy fixed-carrier baseline still runs, and the program-specific
/// steps are reported as skipped (not failures).</item>
/// </list>
/// <para>It never edits game data, never spawns a vehicle and needs no <c>base/</c> game data: the whole
/// chain is the project config overlay + core model. A missing catalog/program is a FAIL here because
/// this scene is specifically the config/VFS integration gate.</para>
/// </summary>
public partial class VvvfProgramTestScene : Node3D {
    // =============================================================================================
    // Environment / constants
    // =============================================================================================

    /// <summary>When set to 1/true, the scene prints PASS/FAIL and quits with exit code 0/1.</summary>
    public const string SelfTestEnvVariable = "BUSDRIVER_VVVF_PROGRAM_SELFTEST";

    /// <summary>Deterministic simulated step used by the controller harness (60 Hz, matches dev scenes).</summary>
    const float StepSeconds = 1f / 60f;

    /// <summary>VFS path of the catalog (must come from the mounted project config overlay).</summary>
    const string CatalogVfsPath = PowertrainProfileCatalogLoader.CatalogPath;

    /// <summary>Catalog binding exercised here (the VVVF development profile).</summary>
    const string TargetSiiPath = "/vehicle/driveable/bydbus3.sii";
    const string TargetUnitName = "vehicle.bydbus3";
    const string ExpectedProfileId = "bydbus3-vvvf";

    /// <summary>Program ids checked directly through the VFS loader (A/B switch evidence).</summary>
    const string ProgramAId = "dev_im_program_a";
    const string ProgramBId = "dev_im_program_b";

    /// <summary>Program A declares 6 stages in total (3 motoring + 2 regenerating + 1 coasting).</summary>
    const int ProgramAExpectedStageCount = 6;

    /// <summary>Program B's motoring branch has FOUR entry regions (&gt; 3 stages, §10 acceptance).</summary>
    const int ProgramBExpectedMotoringRegions = 4;

    /// <summary>Audit limit for the per-step CommitStep ledger residual, kWh (matches basin gates).</summary>
    const double MaxEnergyResidualKwh = 1e-5;

    /// <summary>Audio sample rate / block layout used for the real synth DSP check.</summary>
    const int AudioSampleRate = 48000;
    const int AudioBlockFrames = 480;      // 10 ms block
    const float AudioSeconds = 0.6f;

    /// <summary>Fixed order of the compiled branch array (Motoring, Regenerating, Coasting).</summary>
    const TractionBranchKind MotoringBranch = TractionBranchKind.Motoring;
    const TractionBranchKind RegeneratingBranch = TractionBranchKind.Regenerating;
    const TractionBranchKind CoastingBranch = TractionBranchKind.Coasting;

    // =============================================================================================
    // Report state
    // =============================================================================================

    readonly List<string> _report = new();
    readonly List<string> _failures = new();
    int _checks;
    int _skips;
    CanvasLayer _hudLayer = null!;
    Label _hudLabel = null!;
    bool _selfTest;

    // =============================================================================================
    // Unity-style scene entry
    // =============================================================================================

    public override void _Ready() {
        _selfTest = ReadBoolEnv(SelfTestEnvVariable);
        BuildHud();

        int code;
        try {
            RunAll();
            code = _failures.Count == 0 ? 0 : 1;
        } catch (Exception exception) {
            Fail("unhandled-exception", $"{exception.GetType().Name}: {exception.Message}");
            code = 1;
        }

        PublishReport();

        // Headless runs must never hang CI: quit either way (the flag only changes the verdict text,
        // but the exit code is always the verdict so a headless run is a real gate).
        bool headless = DisplayServer.GetName() == "headless";
        if (_selfTest || headless) {
            GD.Print(_failures.Count == 0 ? "VvvfProgramTest PASS" : "VvvfProgramTest FAIL");
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GetTree().Quit(code);
        } else {
            GD.Print("[VVVF] demo complete; HUD stays on screen (Esc quits).");
        }
    }

    public override void _UnhandledInput(InputEvent @event) {
        if (@event is InputEventKey { Pressed: true, Keycode: Key.Escape }) {
            GetTree().Quit(_failures.Count == 0 ? 0 : 1);
        }
    }

    // =============================================================================================
    // Steps
    // =============================================================================================

    void RunAll() {
        Info($"config overlay: catalog='/{CatalogVfsPath}' audio='/{VvvfAudioProfileLoader.DefaultVfsPath}'");
        Info($"environment: {SelfTestEnvVariable}={Disp(System.Environment.GetEnvironmentVariable(SelfTestEnvVariable))}" +
             $" {TractionProgramLoader.ProgramOverrideEnvVariable}=" +
             $"{Disp(System.Environment.GetEnvironmentVariable(TractionProgramLoader.ProgramOverrideEnvVariable))}");

        StepConfigLayer();
        StepProfileAndPrograms();
        StepDefinitionRoundTrip();
        StepDriveSweep();
        StepReferencePrograms();
    }

    // ---------------------------------------------------------------------------------------------
    // (a) config layer in the VFS + catalog binding
    // ---------------------------------------------------------------------------------------------

    void StepConfigLayer() {
        Check("vfs.catalog", GamePaths.Vfs.Exists(CatalogVfsPath),
            $"GamePaths.Vfs.Exists(\"{CatalogVfsPath}\") — the project config/ overlay must be mounted");
        Check("vfs.programA", GamePaths.Vfs.Exists(TractionProgramLoader.VfsPathFor(ProgramAId)),
            $"GamePaths.Vfs.Exists(\"{TractionProgramLoader.VfsPathFor(ProgramAId)}\")");
        Check("vfs.programB", GamePaths.Vfs.Exists(TractionProgramLoader.VfsPathFor(ProgramBId)),
            $"GamePaths.Vfs.Exists(\"{TractionProgramLoader.VfsPathFor(ProgramBId)}\")");
    }

    void StepProfileAndPrograms() {
        PowertrainProfileCatalogLoader.Reload();
        PowertrainProfileCatalog? catalog = PowertrainProfileCatalogLoader.Catalog;
        Check("catalog.loaded", catalog != null,
            $"catalog={PowertrainProfileCatalogLoader.SourceDescription} error='{PowertrainProfileCatalogLoader.LastError}'");

        bool resolvedBinding = PowertrainProfileCatalogLoader.TryResolveBinding(
            TargetSiiPath, TargetUnitName, out PowertrainProfileBinding? binding, out string bindingError);
        Check("binding.resolved", resolvedBinding && binding != null,
            $"TryResolveBinding(\"{TargetSiiPath}\") -> " +
            $"{(binding == null ? "null" : $"'{binding.Id}' ({binding.Kind})")} error='{bindingError}'");
        if (binding != null) {
            Check("binding.profile", binding.Id == ExpectedProfileId,
                $"binding id '{binding.Id}' == expected '{ExpectedProfileId}'");
            bool configuredInDefinition =
                binding.Definition?.Motor?.Induction?.DriveProgram == ProgramAId;
            Check("binding.configured_program", configuredInDefinition,
                $"profiles.json motor.induction.drive_program=" +
                $"'{binding.Definition?.Motor?.Induction?.DriveProgram}'");
        }

        bool created = PowertrainProfileCatalogLoader.TryCreateProfile(
            TargetSiiPath, TargetUnitName, out ElectrifiedPowertrainPreset? profile,
            out string? displayName, out string source, out string profileError);
        Check("profile.created", created && profile != null,
            $"TryCreateProfile -> {(profile == null ? "null" : profile.ProfileId)} from '{source}' error='{profileError}'");
        if (!created || profile == null) {
            return;
        }

        _profile = profile;
        Info($"profile '{profile.ProfileId}' display '{displayName}' source '{source}' " +
             $"drive_model {profile.DriveModel} audio {profile.AudioModel}");
        Check("profile.drive_program_id", profile.DriveProgramId == ProgramAId,
            $"preset.DriveProgramId='{profile.DriveProgramId}' (profiles.json)");
        Check("profile.status_observable", profile.TractionProgramStatus is DriveProgramStatus.Loaded
                or DriveProgramStatus.Legacy or DriveProgramStatus.InvalidFallback,
            $"preset.TractionProgramStatus={profile.TractionProgramStatus}");

        string? overrideValue =
            System.Environment.GetEnvironmentVariable(TractionProgramLoader.ProgramOverrideEnvVariable);
        string effectiveId = TractionProgramLoader.ResolveProgramId(profile.DriveProgramId, overrideValue,
            out bool disabled, out string overrideNote);
        Info($"program override: configured '{profile.DriveProgramId}' effective '{effectiveId}'" +
             $" disabled={disabled}" + (overrideNote.Length == 0 ? "" : $" ({overrideNote})"));

        bool expectLoaded = !disabled && GamePaths.Vfs.Exists(TractionProgramLoader.VfsPathFor(effectiveId));
        if (expectLoaded) {
            Check("profile.program_loaded", profile.TractionProgramStatus == DriveProgramStatus.Loaded
                    && profile.TractionProgram != null,
                $"status={profile.TractionProgramStatus} program=" +
                $"'{profile.TractionProgram?.Id}' stages={profile.TractionProgram?.StageCount} " +
                $"message='{profile.TractionProgramStatusMessage}'");
            Check("profile.program_matches_override",
                profile.TractionProgram == null ||
                string.Equals(profile.TractionProgram.Id, effectiveId, StringComparison.OrdinalIgnoreCase),
                $"loaded program '{profile.TractionProgram?.Id}' == effective '{effectiveId}'");
        } else {
            // legacy / disabled / invalid fallback: the vehicle must still be loadable and report it.
            Check("profile.program_not_loaded",
                profile.TractionProgramStatus != DriveProgramStatus.Loaded && profile.TractionProgram == null,
                $"status={profile.TractionProgramStatus} program={profile.TractionProgram?.Id ?? "null"}");
        }

        // Direct VFS load of A and B: two different programs through the same loader (§10 "at least
        // two different configured programs, one branch longer than three stages").
        TractionProgramHardwareLimits limits = TractionProgramHardwareLimits.FromInduction(
            profile.ToDefinition().Motor.Induction);
        CompiledTractionProgram? programA = TractionProgramLoader.Load(
            GamePaths.Vfs, ProgramAId, in limits, out DriveProgramStatus statusA, out string messageA);
        CompiledTractionProgram? programB = TractionProgramLoader.Load(
            GamePaths.Vfs, ProgramBId, in limits, out DriveProgramStatus statusB, out string messageB);
        Check("loader.programA", programA != null && statusA == DriveProgramStatus.Loaded,
            $"A status={statusA} stages={programA?.StageCount} message='{messageA}'");
        Check("loader.programA_stages", programA != null && programA.StageCount == ProgramAExpectedStageCount,
            $"A stage count {programA?.StageCount} == {ProgramAExpectedStageCount}");
        Check("loader.programA_motoring_regions",
            programA != null && programA.GetBranch(MotoringBranch).EntryRegions.Length == 3,
            $"A motoring entry regions={programA?.GetBranch(MotoringBranch).EntryRegions.Length}");
        int motoringRegionsB = programB?.GetBranch(MotoringBranch).EntryRegions.Length ?? -1;
        Check("loader.programB", programB != null && statusB == DriveProgramStatus.Loaded,
            $"B status={statusB} stages={programB?.StageCount} message='{messageB}'");
        Check("loader.programB_motoring_regions", motoringRegionsB == ProgramBExpectedMotoringRegions,
            $"B motoring entry regions={motoringRegionsB} == {ProgramBExpectedMotoringRegions} (> 3 stages)");
        Check("loader.programs_differ",
            programA != null && programB != null && !string.Equals(programA.Id, programB.Id),
            $"A='{programA?.Id}' rev=0x{programA?.Revision:X8}  B='{programB?.Id}' rev=0x{programB?.Revision:X8}");
        Info($"program A: {programA?.StageCount} stages, motoring regions " +
             $"{programA?.GetBranch(MotoringBranch).EntryRegions.Length}, max_hold ... " +
             $"audio_transition={programA?.AudioTransitionSeconds:0.###}s");
        Info($"program B: {programB?.StageCount} stages, motoring regions {motoringRegionsB}, " +
             $"audio_transition={programB?.AudioTransitionSeconds:0.###}s");

        // Configuration-error contract (§7.1): a malformed id is rejected by Validate (never silent),
        // while a well-formed but missing program is only a runtime InvalidFallback.
        var invalid = new ElectrifiedPowertrainPreset { DriveProgramId = "../escape" };
        bool invalidRejected = !invalid.Validate(out string invalidError) &&
                               invalidError.Contains("restricted identifier", StringComparison.Ordinal);
        Check("config.invalid_id_rejected", invalidRejected,
            $"Validate('../escape') -> {invalidError}");

        if (binding?.Definition != null) {
            ElectrifiedPowertrainPreset clone = ElectrifiedPowertrainPreset.FromDefinition(
                binding.Definition, "selftest-invalid-program");
            string? savedOverride =
                System.Environment.GetEnvironmentVariable(TractionProgramLoader.ProgramOverrideEnvVariable);
            try {
                System.Environment.SetEnvironmentVariable(
                    TractionProgramLoader.ProgramOverrideEnvVariable, "definitely_missing_program_xyz");
                PowertrainProfileCatalogLoader.TryAttachTractionProgram(clone, out _);
            } finally {
                System.Environment.SetEnvironmentVariable(
                    TractionProgramLoader.ProgramOverrideEnvVariable, savedOverride);
            }
            Check("config.missing_program_invalid_fallback",
                clone.TractionProgram == null && clone.TractionProgramStatus == DriveProgramStatus.InvalidFallback,
                $"status={clone.TractionProgramStatus} message='{clone.TractionProgramStatusMessage}'");
        }
    }

    ElectrifiedPowertrainPreset? _profile;

    /// <summary>
    /// Preset ↔ definition round trip (the field-loss bug this workstream exists to prevent): the
    /// compiled program attached by the catalog loader must survive <c>ToDefinition()</c> and
    /// <c>ApplyDefinition()</c>.
    /// </summary>
    void StepDefinitionRoundTrip() {
        if (_profile == null) {
            Skip("roundtrip", "no profile resolved");
            return;
        }

        ElectricPowertrainDefinition definition = _profile.ToDefinition();
        Check("roundtrip.definition_id", definition.Motor.Induction.DriveProgram == _profile.DriveProgramId,
            $"definition motor.induction.drive_program='{definition.Motor.Induction.DriveProgram}'");
        Check("roundtrip.definition_program",
            ReferenceEquals(definition.TractionProgram, _profile.TractionProgram)
            && definition.TractionProgramStatus == _profile.TractionProgramStatus,
            $"definition program='{definition.TractionProgram?.Id}' status={definition.TractionProgramStatus}");

        ElectrifiedPowertrainPreset again = ElectrifiedPowertrainPreset.FromDefinition(definition, "roundtrip");
        Check("roundtrip.preset_id", again.DriveProgramId == _profile.DriveProgramId,
            $"rebuilt preset DriveProgramId='{again.DriveProgramId}'");
        Check("roundtrip.preset_program",
            ReferenceEquals(again.TractionProgram, _profile.TractionProgram)
            && again.TractionProgramStatus == _profile.TractionProgramStatus
            && again.TractionProgramStatusMessage == _profile.TractionProgramStatusMessage,
            $"rebuilt preset program='{again.TractionProgram?.Id}' status={again.TractionProgramStatus}");

        // Hybrid propagation (deliverable: never drop the fields through the hybrid copy chain).
        var hybrid = new HybridPowertrainPreset();
        hybrid.ApplyDefinition(definition, "roundtrip-hybrid");
        HybridDefinition hybridDefinition = hybrid.ToHybridDefinition();
        Check("roundtrip.hybrid_program",
            hybridDefinition.Motor.Induction.DriveProgram == _profile.DriveProgramId
            && ReferenceEquals(hybridDefinition.TractionProgram, _profile.TractionProgram)
            && hybridDefinition.TractionProgramStatus == _profile.TractionProgramStatus,
            $"hybrid definition program='{hybridDefinition.TractionProgram?.Id}' " +
            $"status={hybridDefinition.TractionProgramStatus} id='{hybridDefinition.Motor.Induction.DriveProgram}'");
    }

    // ---------------------------------------------------------------------------------------------
    // (c)–(g) real controller execution + audio mapping
    // ---------------------------------------------------------------------------------------------

    void StepDriveSweep() {
        if (_profile == null) {
            Skip("drive", "no profile resolved");
            return;
        }

        ElectricPowertrainDefinition definition = _profile.ToDefinition();
        CompiledTractionProgram? program = definition.TractionProgram;
        var controller = new ElectrifiedPowertrainController(definition);

        // Warm up HV: precharge (0.7 s) + READY (1.0 s) at standstill with no torque request.
        var rig = new DriveRig(controller, definition, StepSeconds);
        float warmupSeconds = definition.HighVoltage.PrechargeSeconds + definition.HighVoltage.ReadySeconds + 0.2f;
        rig.SetStandstill();
        for (float t = 0f; t < warmupSeconds; t += StepSeconds) {
            rig.Step();
        }
        Info($"HV warm-up: {warmupSeconds:0.00} s -> state {rig.LastResult?.HvState} ready={rig.LastResult?.Ready} " +
             $"drive_permitted={rig.LastResult?.DrivePermitted}");
        Check("drive.hv_ready", rig.LastResult is { Ready: true },
            $"HV state {rig.LastResult?.HvState}");

        if (program == null || controller.DriveProgram == null) {
            StepLegacyDrivePath(rig, definition);
            return;
        }

        Check("drive.program_controller", controller.DriveProgram != null,
            $"controller.DriveProgram (status {controller.DriveProgram?.State.Status}) for program '{program!.Id}'");

        TractionBranch motoring = program.GetBranch(MotoringBranch);
        int polePairs = Math.Max(1, definition.Motor.Induction?.PolePairs ?? 1);
        var scratch = new InductionMotorVvvfModel(definition.Motor);

        // Shared compiled program, per-vehicle runtime state (§8.1/§10): a second vehicle built from the
        // same definition (which is what ElectricPowertrain.Reset() does) gets its own fresh controller
        // state, never the first vehicle's stage/guard/sync timers.
        var secondController = new ElectrifiedPowertrainController(definition);
        Check("lifecycle.reset_rebuild",
            secondController.DriveProgram != null
            && ReferenceEquals(secondController.DriveProgram.Program, program),
            $"new controller from the same definition -> program " +
            $"'{secondController.DriveProgram?.Program.Id}' (shared compiled instance)");
        Check("lifecycle.initial_state_clean",
            !secondController.DriveProgram!.State.HasStage
            && secondController.DriveProgram.StageIndex < 0
            && secondController.DriveProgram.State.Status == DriveProgramStatus.Loaded,
            $"second controller stage='{secondController.DriveProgram.State.StageId ?? "null"}' " +
            $"index={secondController.DriveProgram.StageIndex} status={secondController.DriveProgram.State.Status}");

        // ---- (c) motoring sweep across the program's own entry regions ------------------------------
        var visited = new List<DriveProgramState>();
        int[] expectedStages = new int[motoring.EntryRegions.Length];
        float[] targets = MotoringTargets(motoring);
        ElectricDriveState lowDrive = default;
        for (int region = 0; region < motoring.EntryRegions.Length; region++) {
            TractionEntryRegion entry = motoring.EntryRegions[region];
            expectedStages[region] = entry.StageIndex;
            float targetHz = targets[region];
            float axleOmega = AxleOmegaForElectricalHz(scratch, definition, targetHz, DriveTorqueNm,
                                                       RegenTorqueNm, polePairs);
            rig.SetMotoring(axleOmega, DriveTorqueNm, brakePedal: 0f);
            // min_hold + guard hold + carrier slew + bounded sync capture all need simulated time.
            DriveProgramState state = rig.Hold(expectedSeconds: 1.4f, out ElectricDriveState drive);
            visited.Add(state);
            if (region == 0) {
                lowDrive = drive;
            }

            TractionStage expected = program.Stages[expectedStages[region]];
            bool stageOk = state.StageId == expected.Id;
            Check($"sweep.region{region}.stage", stageOk,
                $"target f_e={targetHz:0.0} Hz (region [{entry.MinElectricalHz:0.#},{entry.MaxElectricalHz:0.#})) " +
                $"-> stage '{state.StageId}' expected '{expected.Id}' (f_e actual {drive.ElectricalFrequencyHz:0.0} Hz)");

            bool carrierInRange = state.ResolvedCarrierHz >= definition.Motor.Induction!.CarrierMinHz - 0.5f
                                  && state.ResolvedCarrierHz <= definition.Motor.Induction.CarrierMaxHz + 0.5f;
            float fe = drive.ElectricalFrequencyHz;
            string syncInfo = $"{state.SynchronizationState}";
            if (expected.IsSynchronous) {
                bool locked = state.SynchronizationState == SynchronizationState.Locked;
                float ratioError = MathF.Abs(state.ResolvedPulseRatio - state.RequestedPulseRatio);
                float ratioTolerance = program.FrequencyRatioTolerance * expected.PulseRatio +
                                       program.FrequencyRatioTolerance;
                bool ratioOk = state.RequestedPulseRatio > 0f && ratioError <= ratioTolerance + 1e-4f;
                float carrierError = MathF.Abs(state.ResolvedCarrierHz -
                                               state.RequestedPulseRatio * fe);
                bool qCarrierOk = carrierError <= 0.05f * MathF.Max(state.ResolvedCarrierHz, 1f);
                Check($"sweep.region{region}.sync_locked", locked,
                    $"stage '{expected.Id}' sync={state.SynchronizationState} (expected Locked)");
                Check($"sweep.region{region}.pulse_ratio", ratioOk,
                    $"q req {state.RequestedPulseRatio:0.###} res {state.ResolvedPulseRatio:0.###} " +
                    $"|err| {ratioError:0.####} <= {ratioTolerance:0.####}");
                Check($"sweep.region{region}.carrier_q_fe", qCarrierOk,
                    $"f_c {state.ResolvedCarrierHz:0.#} Hz vs q*f_e {state.RequestedPulseRatio * fe:0.#} Hz " +
                    $"(err {carrierError:0.##} Hz), f_e {fe:0.0} Hz");
                Check($"sweep.region{region}.carrier_in_range", carrierInRange,
                    $"f_c {state.ResolvedCarrierHz:0.#} Hz in " +
                    $"[{definition.Motor.Induction.CarrierMinHz:0},{definition.Motor.Induction.CarrierMaxHz:0}] Hz");
                syncInfo = $"{state.SynchronizationState} q={state.RequestedPulseRatio:0.##}->" +
                           $"{state.ResolvedPulseRatio:0.###}";
            } else {
                Check($"sweep.region{region}.async", state.SynchronizationState == SynchronizationState.NotApplicable,
                    $"async stage sync={state.SynchronizationState}");
                Check($"sweep.region{region}.carrier_in_range", carrierInRange,
                    $"f_c {state.ResolvedCarrierHz:0.#} Hz in " +
                    $"[{definition.Motor.Induction.CarrierMinHz:0},{definition.Motor.Induction.CarrierMaxHz:0}] Hz");
            }

            Check($"sweep.region{region}.branch", state.BranchId == motoring.Id,
                $"branch '{state.BranchId}' == '{motoring.Id}'");
            Check($"sweep.region{region}.mode", state.OperatingMode == ElectricOperatingMode.Motoring,
                $"operating mode {state.OperatingMode} (requested {state.RequestedOperatingMode})");
            Check($"sweep.region{region}.map", state.AcousticMapId == expected.AcousticMapId,
                $"acoustic map '{state.AcousticMapId}' == '{expected.AcousticMapId}'");
            Info($"sweep[{region}] f_e={fe,6:0.0} Hz stage={state.StageId,-18} branch={state.BranchId,-10} " +
                 $"map={state.AcousticMapId,-18} sync={syncInfo,-28} " +
                 $"f_c={state.ResolvedCarrierHz,7:0.#}/{state.RequestedCarrierHz,7:0.#} Hz " +
                 $"V={state.VoltageRequestV:0}/{state.AvailableVoltageV:0} V " +
                 $"region={state.PowerRegion} flow={state.RealizedPowerFlow}");
        }

        DriveProgramState highState = visited[^1];
        DriveProgramState lowState = visited[0];
        Check("sweep.stage_progressed", visited.Count >= 2 && !string.Equals(lowState.StageId, highState.StageId),
            $"low '{lowState.StageId}' -> high '{highState.StageId}' (section 10: at least two stages in one executor)");

        // ---- (d) regenerating (brake demand) context ------------------------------------------------
        TractionBranch regen = program.GetBranch(RegeneratingBranch);
        TractionEntryRegion regenEntry = regen.EntryRegions[0];
        float regenTargetHz = MidpointTarget(regenEntry, fallbackSpanHz: 60f);
        float regenOmega = AxleOmegaForElectricalHz(scratch, definition, regenTargetHz, 0f, RegenTorqueNm,
                                                    polePairs);
        rig.SetRegenerating(regenOmega, RegenTorqueNm, brakePedal: 1f);
        DriveProgramState regenState = rig.Hold(expectedSeconds: 1.2f, out ElectricDriveState regenDrive);
        TractionStage expectedRegen = program.Stages[regenEntry.StageIndex];
        Check("regen.branch", regenState.BranchId == regen.Id,
            $"branch '{regenState.BranchId}' == '{regen.Id}'");
        Check("regen.stage", regenState.StageId == expectedRegen.Id,
            $"stage '{regenState.StageId}' expected '{expectedRegen.Id}' at f_e {regenDrive.ElectricalFrequencyHz:0.0} Hz");
        Check("regen.mode", regenState.OperatingMode == ElectricOperatingMode.Regenerating,
            $"operating mode {regenState.OperatingMode} (requested {regenState.RequestedOperatingMode})");
        Check("regen.flow", regenState.RealizedPowerFlow == ElectricPowerFlow.Charging,
            $"realized power flow {regenState.RealizedPowerFlow} (commit work must classify as charging)");
        Info($"regen f_e={regenDrive.ElectricalFrequencyHz,6:0.0} Hz stage={regenState.StageId,-18} " +
             $"branch={regenState.BranchId,-12} mode={regenState.OperatingMode} flow={regenState.RealizedPowerFlow} " +
             $"f_c={regenState.ResolvedCarrierHz:0.#} Hz");

        // ---- (d) coasting context -------------------------------------------------------------------
        TractionBranch coast = program.GetBranch(CoastingBranch);
        TractionEntryRegion coastEntry = coast.EntryRegions[0];
        float coastTargetHz = MathF.Min(MidpointTarget(coastEntry, fallbackSpanHz: 120f), 140f);
        float coastOmega = AxleOmegaForElectricalHz(scratch, definition, coastTargetHz, 0f, 0f, polePairs);
        rig.SetCoasting(coastOmega);
        DriveProgramState coastState = rig.Hold(expectedSeconds: 0.8f, out ElectricDriveState coastDrive);
        TractionStage expectedCoast = program.Stages[coastEntry.StageIndex];
        Check("coast.branch", coastState.BranchId == coast.Id,
            $"branch '{coastState.BranchId}' == '{coast.Id}'");
        Check("coast.stage", coastState.StageId == expectedCoast.Id,
            $"stage '{coastState.StageId}' expected '{expectedCoast.Id}' at f_e {coastDrive.ElectricalFrequencyHz:0.0} Hz");
        Check("coast.mode", coastState.OperatingMode == ElectricOperatingMode.Coasting,
            $"operating mode {coastState.OperatingMode}");
        Info($"coast f_e={coastDrive.ElectricalFrequencyHz,6:0.0} Hz stage={coastState.StageId,-18} " +
             $"branch={coastState.BranchId,-12} mode={coastState.OperatingMode} " +
             $"f_c={coastState.ResolvedCarrierHz:0.#} Hz");

        // ---- (e) reset + high-speed re-entry (no walking through low stages) -----------------------
        float highTargetHz = targets[^1];
        float reentryOmega = AxleOmegaForElectricalHz(scratch, definition, highTargetHz, DriveTorqueNm,
                                                      0f, polePairs);
        controller.ResetDriveProgram();
        Check("reset.stage_cleared", !controller.DriveProgram!.State.HasStage
                && controller.DriveProgram.StageIndex < 0,
            $"after ResetDriveProgram: stage='{controller.DriveProgram.State.StageId ?? "null"}' " +
            $"index={controller.DriveProgram.StageIndex} branch={controller.DriveProgram.BranchIndex}");

        rig.SetMotoring(reentryOmega, DriveTorqueNm, brakePedal: 0f);
        rig.Step();
        DriveProgramState reentryState = rig.LastResult!.Drive.Program;
        TractionStage expectedHigh = program.Stages[expectedStages[^1]];
        Check("reentry.direct_stage", reentryState.StageId == expectedHigh.Id,
            $"first step after reset at f_e~{highTargetHz:0.#} Hz -> stage '{reentryState.StageId}' " +
            $"expected '{expectedHigh.Id}' (no intermediate low-speed stages)");
        Check("reentry.transition", reentryState.TransitionKind == TractionTransitionKind.Initialize,
            $"transition {reentryState.TransitionKind}/{reentryState.TransitionReason} " +
            $"from='{reentryState.FromStageId ?? "null"}'");
        DriveProgramState reentryHeld = rig.Hold(1.4f, out ElectricDriveState reentryDrive);
        if (expectedHigh.IsSynchronous) {
            Check("reentry.locked_after_hold", reentryHeld.SynchronizationState == SynchronizationState.Locked
                    && reentryHeld.StageId == expectedHigh.Id,
                $"stage '{reentryHeld.StageId}' sync {reentryHeld.SynchronizationState} q " +
                $"{reentryHeld.ResolvedPulseRatio:0.###}");
        }
        Info($"reset+reentry f_e~{highTargetHz:0.#} Hz -> stage '{reentryState.StageId}' " +
             $"transition={reentryState.TransitionKind}/{reentryState.TransitionReason} " +
             $"held stage='{reentryHeld.StageId}' sync={reentryHeld.SynchronizationState}");

        // ---- (f) transition log + single-settlement energy audit -----------------------------------
        Check("audit.transition_log_drained",
            controller.DriveProgram!.PendingTransitionCount == 0 && rig.TransitionCount > 0,
            $"events dequeued={rig.TransitionCount} pending={controller.DriveProgram.PendingTransitionCount} " +
            $"(bounded ring capacity {TractionProgramController.TransitionLogCapacity})");
        Check("audit.commit_accepted", rig.RejectedCommits == 0,
            $"CommitStep rejected {rig.RejectedCommits} of {rig.Steps} steps (duplicate/stale commit)");
        Check("audit.energy_residual",
            rig.MaxAbsResidualKwh <= MaxEnergyResidualKwh,
            $"max |EnergyResidual| = {rig.MaxAbsResidualKwh:0.000e+00} kWh <= {MaxEnergyResidualKwh:0.000e+00} " +
            $"over {rig.Steps} committed steps");
        Info($"audit: steps={rig.Steps} transitions={rig.TransitionCount} " +
             $"max|residual|={rig.MaxAbsResidualKwh:0.000e+00} kWh (limit {MaxEnergyResidualKwh:0.000e+00})");

        // Human-readable adapter line (the HUD/telemetry formatter shipped to vehicles).
        Info($"status_line: {ElectricPowertrain.FormatDriveProgramStatus(highState)}");

        // ---- (g) real VVVF synth fed from the physical snapshot ------------------------------------
        StepAudioMapping(lowState, lowDrive, reentryHeld, reentryDrive);
    }

    /// <summary>
    /// Legacy baseline: no program controller. The vehicle must still drive on the verified
    /// fixed/synchronous/segmented carrier path and report Legacy (never Loaded).
    /// </summary>
    void StepLegacyDrivePath(DriveRig rig, ElectricPowertrainDefinition definition) {
        Check("legacy.no_program_controller", rig.Controller.DriveProgram == null,
            $"controller.DriveProgram={(rig.Controller.DriveProgram == null ? "null" : "present")} " +
            $"(status {definition.TractionProgramStatus})");
        Check("legacy.not_loaded", definition.TractionProgramStatus != DriveProgramStatus.Loaded,
            $"definition.TractionProgramStatus={definition.TractionProgramStatus}");

        int polePairs = Math.Max(1, definition.Motor.Induction?.PolePairs ?? 1);
        var scratch = new InductionMotorVvvfModel(definition.Motor);
        float axleOmega = AxleOmegaForElectricalHz(scratch, definition, 120f, DriveTorqueNm, 0f, polePairs);
        rig.SetMotoring(axleOmega, DriveTorqueNm, brakePedal: 0f);
        DriveProgramState state = rig.Hold(1.0f, out ElectricDriveState drive);
        Check("legacy.status_published", state.Status != DriveProgramStatus.Loaded,
            $"published status {state.Status} (program id '{state.ProgramId ?? "null"}')");
        Check("legacy.stage_absent", !state.HasStage,
            $"stage '{state.StageId ?? "null"}' (legacy path has no program stage)");
        Check("legacy.carrier_runs",
            drive.CarrierFrequencyHz >= (definition.Motor.Induction?.CarrierMinHz ?? 0f) - 0.5f
            && drive.CarrierFrequencyHz <= (definition.Motor.Induction?.CarrierMaxHz ?? 6000f) + 0.5f
            && drive.Modulation != MotorModulationMode.None,
            $"legacy carrier {drive.CarrierFrequencyHz:0} Hz modulation {drive.Modulation} " +
            $"f_e {drive.ElectricalFrequencyHz:0.0} Hz");
        Check("legacy.energy_residual", rig.MaxAbsResidualKwh <= MaxEnergyResidualKwh,
            $"max |EnergyResidual| = {rig.MaxAbsResidualKwh:0.000e+00} kWh");
        Info($"legacy path: status={state.Status} id='{state.ProgramId ?? "null"}' " +
             $"f_c={drive.CarrierFrequencyHz:0} Hz f_e={drive.ElectricalFrequencyHz:0.0} Hz " +
             $"modulation={drive.Modulation} torque={drive.Load01:0.00}");
        Info($"status_line: {ElectricPowertrain.FormatDriveProgramStatus(state)}");
        Skip("sweep/regen/coast/reentry", "legacy path: no drive program loaded");
        Skip("audio.stage_map", "legacy path: no stage/acoustic map to map");
    }

    void StepAudioMapping(DriveProgramState asyncState, in ElectricDriveState asyncDrive,
                          DriveProgramState syncState, in ElectricDriveState syncDrive) {
        VvvfAudioProfile audioProfile = VvvfAudioProfileLoader.Load(GamePaths.Vfs, out string audioStatus);
        Info($"audio profile: {audioStatus} stage_maps={audioProfile.StageMaps.Count}");
        Check("audio.profile_loaded", audioProfile.StageMaps.Count > 0,
            $"VvvfAudioProfileLoader.Load(GamePaths.Vfs) status '{audioStatus}' stage maps {audioProfile.StageMaps.Count}");
        string syncMapId = syncState.AcousticMapId ?? "";
        Check("audio.stage_map_present", audioProfile.TryGetStageMap(syncMapId, out _),
            $"stage map '{syncMapId}' present in the VFS audio profile " +
            $"(maps: {audioProfile.StageMaps.Count})");

        var synth = new VvvfMotorSynth(AudioSampleRate, audioProfile);
        var buffer = new float[AudioBlockFrames * 2];

        // Feed the low-speed motoring state first (asynchronous stage map), then the synchronized
        // high-speed state: the physical layer commands the stage, the synth only maps timbre.
        MotorSynthControl controlAsync = BuildSynthControl(asyncState, asyncDrive, load01: 0.35f);
        float rmsAsync = RenderRms(synth, buffer, in controlAsync, AudioSeconds,
                                   out bool finiteAsync, out int blocksAsync);
        string mapAsync = synth.ActiveAcousticMapId ?? "";

        MotorSynthControl controlSync = BuildSynthControl(syncState, syncDrive, load01: 0.85f);
        float rmsSync = RenderRms(synth, buffer, in controlSync, AudioSeconds,
                                  out bool finiteSync, out int blocksSync);

        Check("audio.finite", finiteAsync && finiteSync,
            $"render {blocksAsync + blocksSync} blocks ({(blocksAsync + blocksSync) * AudioBlockFrames} frames) " +
            $"finiteAsync={finiteAsync} finiteSync={finiteSync}");
        Check("audio.non_silent", rmsAsync > 1e-4f && rmsSync > 1e-4f,
            $"rms async={rmsAsync:0.00000} sync={rmsSync:0.00000} (must be > 0)");
        Check("audio.stage_map_applied", synth.ActiveAcousticMapId == syncMapId,
            $"synth active map '{synth.ActiveAcousticMapId ?? "null"}' == stage map '{syncMapId}' " +
            $"(ambient stage map '{mapAsync}')");
        Check("audio.stage_map_blend", synth.AcousticMapBlend01 >= 0.9f,
            $"acoustic map blend {synth.AcousticMapBlend01:0.00} after {(blocksAsync + blocksSync) * 10} ms");
        Check("audio.stage_map_switch", synth.AcousticMapSwitchCount >= 1,
            $"stage-map switches={synth.AcousticMapSwitchCount} (stage change must crossfade, not reset)");
        // Missing-map policy (§7.1/§10): a stage whose map is absent must not silence the synth or fake a
        // legacy 4 kHz carrier — it falls back to the common timbre and reports the miss. Program B
        // deliberately omits some maps (dev fallback path), so the expected flag is derived from the
        // profile instead of hard-coded.
        bool asyncMapped = audioProfile.TryGetStageMap(asyncState.AcousticMapId, out _);
        bool syncMapped = audioProfile.TryGetStageMap(syncMapId, out _);
        bool expectedMissing = !asyncMapped || !syncMapped;
        Check("audio.map_fallback_policy", synth.MissingStageMap == expectedMissing,
            $"missing-map flag={synth.MissingStageMap} expected={expectedMissing} " +
            $"(async map '{(asyncState.AcousticMapId ?? "null")}' mapped={asyncMapped}, " +
            $"sync map '{syncMapId}' mapped={syncMapped}, last miss " +
            $"'{synth.LastMissingAcousticMapId ?? "null"}'; fallback rms stays {rmsAsync:0.0000})");
        // StateAuthority: the physical carrier is authoritative, so the synth must follow it instead
        // of falling back to the profile's legacy 4 kHz table.
        bool followsPhysical = syncState.CarrierAvailable && syncState.ResolvedCarrierHz > 0f
                               && MathF.Abs(synth.SmoothedCarrierHz - syncState.ResolvedCarrierHz)
                                  <= 0.10f * syncState.ResolvedCarrierHz;
        Check("audio.carrier_authority", followsPhysical,
            $"synth carrier {synth.SmoothedCarrierHz:0.#} Hz follows physical {syncState.ResolvedCarrierHz:0.#} Hz " +
            $"(even with a clamped carrier: limited={syncState.CarrierLimited})");
        Check("audio.program_state", controlSync.ProgramActive && controlSync.StateAuthority
                && syncState.Status == DriveProgramStatus.Loaded,
            $"programActive={controlSync.ProgramActive} stateAuthority={controlSync.StateAuthority} " +
            $"status={syncState.Status} stage={syncState.StageId}");

        Info($"audio: profile maps={audioProfile.StageMaps.Count} rms async={rmsAsync:0.00000} " +
             $"sync={rmsSync:0.00000} map='{synth.ActiveAcousticMapId ?? "null"}' " +
             $"blend={synth.AcousticMapBlend01:0.00} switches={synth.AcousticMapSwitchCount} " +
             $"carrier={synth.SmoothedCarrierHz:0.#} Hz (physical {syncState.ResolvedCarrierHz:0.#}) " +
             $"missing={synth.MissingStageMap}");
    }

    // =============================================================================================
    // Synthesizer control mapping (no allocation; built directly from the physical snapshot)
    // =============================================================================================

    /// <summary>
    /// Map the authoritative physical program state into the audio control struct, exactly the way the
    /// vehicle audio layer must: program id/status/stage/acoustic map, state authority, carrier
    /// availability and the resolved modulation values. Timbre decisions stay in the synth.
    /// </summary>
    static MotorSynthControl BuildSynthControl(in DriveProgramState program, in ElectricDriveState drive,
                                               float load01) {
        int polePairs = drive.PolePairs > 0 ? drive.PolePairs : 4;
        bool programActive = program.Status == DriveProgramStatus.Loaded && program.HasStage;
        return new MotorSynthControl {
            Rpm = drive.ElectricalFrequencyHz > 0f
                ? drive.ElectricalFrequencyHz * 60f / Math.Max(1, polePairs)
                : 0f,
            Load01 = load01,
            ElectricalFrequencyHz = drive.ElectricalFrequencyHz,
            Slip = drive.Slip,
            StatorVoltageV = program.VoltageRequestV,
            FluxPerUnit = drive.FluxPerUnit,
            CarrierFrequencyHz = program.ResolvedCarrierHz,
            Modulation = ModulationFor(program),
            Enabled = program.ExcitationEnabled || program.CarrierAvailable,
            ExcitationEnabled = program.ExcitationEnabled,
            Driving = program.OperatingMode == ElectricOperatingMode.Motoring,
            Regenerating = program.OperatingMode == ElectricOperatingMode.Regenerating,
            Coasting = program.OperatingMode == ElectricOperatingMode.Coasting,
            PolePairs = polePairs,
            CurrentProvenance = drive.CurrentProvenance,
            StatorCurrentArms = drive.StatorCurrentArms,
            ProgramStatus = program.Status,
            StageId = program.StageId,
            AcousticMapId = program.AcousticMapId,
            StageIndex = program.StageIndex,
            ProgramActive = programActive,
            StateAuthority = true,
            CarrierAvailable = program.CarrierAvailable,
            CarrierRelation = program.CarrierRelation,
            SynchronizationState = program.SynchronizationState,
            CarrierLimited = program.CarrierLimited,
            RequestedCarrierHz = program.RequestedCarrierHz,
            RequestedPulseRatio = program.RequestedPulseRatio,
            ResolvedPulseRatio = program.ResolvedPulseRatio,
            OperatingMode = program.OperatingMode,
            PowerRegion = program.PowerRegion,
            TransitionKind = program.TransitionKind,
            TransitionProgress = program.TransitionProgress,
            AudioTransitionSeconds = 0f,
            // TP5/TP6 pattern authority (audio contract for the reference programs): the synth renders
            // the executed pattern harmonic family (six-step/fold = no carrier band), anchors the
            // synchronous patterns to the shared electrical phase and honours the intentional carrier
            // step instead of smoothing it into a long slew.
            Pattern = program.Pattern,
            ModulationKind = program.ModulationKind,
            PhaseAnchored = program.PatternLock == PatternLockState.PhaseAnchored,
            ElectricalPhaseRad = program.ElectricalPhaseRad,
            FoldAngleRad = program.FoldAngleRad,
            PulseNumber = program.PulseNumber,
            EdgesPerLegHz = program.EdgesPerLegHz,
            PatternLock = program.PatternLock,
            CarrierStep = program.ModulationKind == ModulationKind.AsynchronousPwm
                          && program.CarrierTransition is CarrierTransitionKind.Step
                              or CarrierTransitionKind.PhaseBoundary,
            ActualFundamentalV = program.ActualFundamentalV,
            AvailableFundamentalV = program.AvailableFundamentalV,
            VoltageDemandV = program.VoltageDemandV,
            ModulationIndex = program.AvailableFundamentalV > 1e-3f
                ? Math.Clamp(program.ActualFundamentalV / program.AvailableFundamentalV, 0f, 2f)
                : 0f,
        };
    }

    static MotorModulationMode ModulationFor(in DriveProgramState program) {
        // TP5/TP6: the executed reference waveform is authoritative. A SixStep / corner-fold terminal
        // legitimately has no carrier but is still excited and audible (never "None" = silent/stopped).
        switch (program.ModulationKind) {
            case ModulationKind.SixStep:
                return MotorModulationMode.SixStep;
            case ModulationKind.CornerFold:
                return MotorModulationMode.CornerFold;
            case ModulationKind.SynchronousPwm:
                return MotorModulationMode.SynchronousPwm;
        }

        if (!program.CarrierAvailable) {
            return MotorModulationMode.None;
        }

        return program.CarrierRelation switch {
            MotorCarrierRelation.Synchronous => MotorModulationMode.SynchronousPwm,
            MotorCarrierRelation.Asynchronous => program.CarrierLaw switch {
                MotorCarrierLaw.Curve => MotorModulationMode.AsynchronousCurve,
                MotorCarrierLaw.Piecewise => MotorModulationMode.SegmentedCarrier,
                _ => MotorModulationMode.FixedCarrier,
            },
            _ => MotorModulationMode.None,
        };
    }

    /// <summary>Render <paramref name="seconds"/> of audio and return the RMS level (plus finite/blocks).</summary>
    static float RenderRms(IMotorSynth synth, float[] buffer, in MotorSynthControl control, float seconds,
                           out bool finite, out int blocks) {
        blocks = Math.Max(1, (int)MathF.Round(seconds / (AudioBlockFrames / (float)AudioSampleRate)));
        double sumSquares = 0.0;
        long samples = 0;
        finite = true;
        for (int block = 0; block < blocks; block++) {
            synth.SetControl(control);
            Array.Clear(buffer);
            synth.Render(buffer);
            for (int i = 0; i < buffer.Length; i++) {
                float value = buffer[i];
                if (!float.IsFinite(value)) {
                    finite = false;
                    continue;
                }
                sumSquares += (double)value * value;
                samples++;
            }
        }

        return samples > 0 ? (float)Math.Sqrt(sumSquares / samples) : 0f;
    }

    // =============================================================================================
    // Drive harness: a real ElectrifiedPowertrainController stepped with physically coherent
    // execution feedback (no fabricated energy: work is derived from the proposal the controller
    // itself produced, so the CommitStep ledger audit stays meaningful).
    // =============================================================================================

    const float DriveTorqueNm = 900f;
    const float RegenTorqueNm = 800f;

    sealed class DriveRig {
        readonly ElectrifiedPowertrainController _controller;
        readonly ElectricPowertrainDefinition _definition;
        readonly float _dt;
        long _step;
        float _axleOmega;
        float _groundSpeedMs;
        float _driveNm;
        float _regenNm;
        float _brakePedal;
        bool _motoring = true;
        DriveSelector _selector = DriveSelector.Drive;

        public DriveRig(ElectrifiedPowertrainController controller, ElectricPowertrainDefinition definition,
                        float dt) {
            _controller = controller;
            _definition = definition;
            _dt = dt;
        }

        public ElectrifiedPowertrainController Controller => _controller;
        public PowertrainProposal? LastProposal { get; private set; }
        public PowertrainStepResult? LastResult { get; private set; }
        public long Steps => _step;
        public int RejectedCommits { get; private set; }
        public int TransitionCount { get; private set; }
        public double MaxAbsResidualKwh { get; private set; }

        public void SetStandstill() {
            _axleOmega = 0f;
            _groundSpeedMs = 0f;
            _driveNm = 0f;
            _regenNm = 0f;
            _brakePedal = 0f;
            _motoring = true;
            _selector = DriveSelector.Drive;
        }

        public void SetMotoring(float axleOmega, float driveNm, float brakePedal) {
            _axleOmega = axleOmega;
            _groundSpeedMs = axleOmega * MathF.Max(0f, _definition.Drivetrain.WheelRadiusM);
            _driveNm = driveNm;
            _regenNm = 0f;
            _brakePedal = brakePedal;
            _motoring = true;
            _selector = DriveSelector.Drive;
        }

        /// <summary>
        /// Drive at an explicit longitudinal ground speed (program B schedules on ground speed). The
        /// axle speed is derived from the same speed so the physical operating point stays coherent.
        /// </summary>
        public void SetMotoringSpeedKmh(float speedKmh, float driveNm, float brakePedal = 0f) {
            float radius = MathF.Max(1e-3f, _definition.Drivetrain.WheelRadiusM);
            _groundSpeedMs = speedKmh / 3.6f;
            _axleOmega = _groundSpeedMs / radius;
            _driveNm = driveNm;
            _regenNm = 0f;
            _brakePedal = brakePedal;
            _motoring = true;
            _selector = DriveSelector.Drive;
        }

        /// <summary>Reverse drive: negative rotation/ground speed, motor torque signed by the selector.</summary>
        public void SetReverse(float axleOmega, float driveNm, float brakePedal = 0f) {
            _axleOmega = -MathF.Abs(axleOmega);
            _groundSpeedMs = _axleOmega * MathF.Max(0f, _definition.Drivetrain.WheelRadiusM);
            _driveNm = driveNm;
            _regenNm = 0f;
            _brakePedal = brakePedal;
            _motoring = true;
            _selector = DriveSelector.Reverse;
        }

        public void SetRegenerating(float axleOmega, float regenNm, float brakePedal) {
            _axleOmega = axleOmega;
            _groundSpeedMs = axleOmega * MathF.Max(0f, _definition.Drivetrain.WheelRadiusM);
            _driveNm = 0f;
            _regenNm = regenNm;
            _brakePedal = brakePedal;
            _motoring = false;
            _selector = DriveSelector.Drive;
        }

        public void SetCoasting(float axleOmega) {
            _axleOmega = axleOmega;
            _groundSpeedMs = axleOmega * MathF.Max(0f, _definition.Drivetrain.WheelRadiusM);
            _driveNm = 0f;
            _regenNm = 0f;
            _brakePedal = 0f;
            _motoring = false;
            _selector = DriveSelector.Drive;
        }

        public PowertrainStepResult Step() {
            var request = new PowertrainStepRequest {
                StepIndex = _step,
                Dt = _dt,
                Throttle = 0f,
                BrakePedal = _brakePedal,
                Selector = _selector,
                ParkingBrakeEngaged = false,
                DoorOpen = false,
                ChargingPlugInserted = false,
                PowerOnRequested = true,
                PowerOffRequested = false,
                Grounded = true,
                ForwardSpeedMs = _groundSpeedMs,
                DrivenAxleAngularVelocityRadPerSec = _axleOmega,
                AbsActive = false,
                ShiftInProgress = false,
                MechanicalPathEngaged = true,
                AmbientTempC = 25f,
                ReservoirPressureBar = 8f,
                CompressorPowerAvailable = true,
                HvacOn = false,
                Paused = false,
                ManualTorqueControl = true,
                ManualDriveTorqueNm = _motoring ? _driveNm : 0f,
                ManualRegenTorqueNm = _motoring ? 0f : _regenNm,
            };

            LastProposal = _controller.BeginStep(in request);

            float reduction = MathF.Max(1e-3f, _definition.Drivetrain.ReductionRatio);
            float motorOmega = _axleOmega * reduction;
            float motorTorque = LastProposal.MotorTorqueNm;
            // Signed mechanical power decides the work bucket, so reverse drive (torque and speed both
            // negative) settles as drive work instead of being silently dropped.
            float mechanicalPowerW = motorTorque * motorOmega;
            float drivenWorkJ = mechanicalPowerW > 0f ? mechanicalPowerW * _dt : 0f;
            float regenWorkJ = MathF.Max(0f, LastProposal.RegenTorqueNm) * MathF.Abs(motorOmega) * _dt;
            var execution = new PowertrainExecution {
                StepIndex = _step,
                Airborne = false,
                MotorDriveWorkJ = drivenWorkJ,
                MotorRegenWorkJ = regenWorkJ,
                MotorSpeedRadPerSec = motorOmega,
                AverageMotorTorqueNm = motorTorque -
                                      MathF.Max(0f, LastProposal.RegenTorqueNm) *
                                      (motorOmega < 0f ? -1f : 1f),
            };

            PowertrainStepResult result = _controller.CommitStep(in execution);
            LastResult = result;
            if (!result.Accepted) {
                RejectedCommits++;
            } else {
                MaxAbsResidualKwh = Math.Max(MaxAbsResidualKwh, Math.Abs(result.EnergyResidualKwh));
            }

            TractionProgramController? programController = _controller.DriveProgram;
            if (programController != null) {
                while (programController.TryDequeueTransition(out _)) {
                    TransitionCount++;
                }
            }

            _step++;
            return result;
        }

        /// <summary>Step for <paramref name="expectedSeconds"/> of simulated time and return the last program state.</summary>
        public DriveProgramState Hold(float expectedSeconds, out ElectricDriveState drive) {
            int steps = Math.Max(1, (int)MathF.Round(expectedSeconds / _dt));
            DriveProgramState state = default;
            drive = default;
            for (int i = 0; i < steps; i++) {
                PowertrainStepResult result = Step();
                state = result.Drive.Program;
                drive = result.Drive;
            }

            LastProgramState = state;
            LastDriveState = drive;
            return state;
        }

        public DriveProgramState LastProgramState { get; private set; }
        public ElectricDriveState LastDriveState { get; private set; }
    }

    // =============================================================================================
    // Frequencies / targets
    // =============================================================================================

    /// <summary>
    /// Solve the driven-axle angular velocity that makes the model's candidate |f_e| equal
    /// <paramref name="targetHz"/> for the current torque request. Uses the (pure) average-model point
    /// estimator, so the program controller sees exactly the frequency the test asked for.
    /// </summary>
    float AxleOmegaForElectricalHz(InductionMotorVvvfModel scratch,
                                   ElectricPowertrainDefinition definition, float targetHz,
                                   float driveNm, float regenNm, int polePairs) {
        float reduction = MathF.Max(1e-3f, definition.Drivetrain.ReductionRatio);
        int pp = Math.Max(1, polePairs);
        // rotorHz = |omega| * pp / 2π; f_e = rotorHz / (1 - slip) (above the standstill blend band).
        float rotorHzGuess = targetHz * 0.98f;
        float motorOmegaGuess = 2f * MathF.PI * rotorHzGuess / pp;
        float busV = MathF.Max(300f, (definition.Motor.Induction?.DcBusNominalV ?? 600f) * 1.05f);
        InductionMotorVvvfModel.CandidatePoint point = scratch.EstimateOperatingPoint(
            motorOmegaGuess, driveNm, regenNm, busV);
        float slip = float.IsFinite(point.Slip) ? point.Slip : 0f;
        float rotorHz = targetHz * (1f - slip);
        for (int i = 0; i < 3; i++) {
            float motorOmega = 2f * MathF.PI * rotorHz / pp;
            point = scratch.EstimateOperatingPoint(motorOmega, driveNm, regenNm, busV);
            float actual = point.ElectricalFrequencyHz;
            if (!(actual > 0.1f)) {
                break;
            }
            if (MathF.Abs(actual - targetHz) <= 0.005f * targetHz) {
                break;
            }
            rotorHz *= targetHz / actual;
        }
        return 2f * MathF.PI * rotorHz / pp / reduction;
    }

    /// <summary>
    /// One representative |f_e| target per motoring entry region: region interior midpoint, or
    /// <c>min + 60 Hz</c> for the open-ended top region. Derived from the compiled program, so the
    /// same harness follows program A and B (and any future program) without editing the scene.
    /// </summary>
    static float[] MotoringTargets(TractionBranch branch) {
        var targets = new float[branch.EntryRegions.Length];
        for (int i = 0; i < branch.EntryRegions.Length; i++) {
            targets[i] = MidpointTarget(branch.EntryRegions[i], fallbackSpanHz: 60f);
        }
        return targets;
    }

    static float MidpointTarget(in TractionEntryRegion region, float fallbackSpanHz) {
        float min = region.MinElectricalHz;
        if (float.IsNegativeInfinity(region.MaxElectricalHz) || float.IsPositiveInfinity(region.MaxElectricalHz)
            || region.MaxElectricalHz - min > 1e4f) {
            return min + fallbackSpanHz;
        }
        return 0.5f * (min + region.MaxElectricalHz);
    }

    // =============================================================================================
    // TP4–TP7: delivered reference programs through the real VFS loader + real controller.
    //
    //   A = reference_multisync_fold       (schema v2, schedule axis = |f_e| Hz, 10 stages:
    //       async300 -> sync21/15/9/5/3 -> corner fold -> six-step terminal)
    //   B = reference_async_curve_onepulse (schema v2, schedule axis = |ground speed| km/h, 9 stages,
    //       7 windows; intentional 500 -> 175 Hz step at 27.5 km/h, sync5 33–44 km/h, six-step ≥ 44)
    //
    // These fixtures are development assumptions (vendor_calibrated=false): the thresholds and fold
    // angles are engineering choices, not a manufacturer calibration (§3).
    // =============================================================================================

    const string RefAProfileId = "bydbus4-vvvf-ref-a";
    const string RefAProfileSii = "/vehicle/driveable/bydbus4.sii";
    const string RefAProfileUnit = "vehicle.bydbus4";
    const string RefAProgramId = "reference_multisync_fold";
    const int RefAStageCount = 10;
    const int RefAMotoringRegions = 8;

    const string RefBProfileId = "bydbus5-vvvf-ref-b";
    const string RefBProfileSii = "/vehicle/driveable/bydbus5.sii";
    const string RefBProfileUnit = "vehicle.bydbus5";
    const string RefBProgramId = "reference_async_curve_onepulse";
    const int RefBStageCount = 9;
    const int RefBMotoringRegions = 7;

    /// <summary>Program A motoring stages in schedule order (delivered reference fixture §3.1).</summary>
    static readonly string[] RefAMotoringStageIds = {
        "ref_a_async300", "ref_a_sync21", "ref_a_sync15", "ref_a_sync9", "ref_a_sync5",
        "ref_a_sync3", "ref_a_fold", "ref_a_sixstep",
    };

    /// <summary>Synchronous pulse numbers of A's sync21/15/9/5/3 stages (indices 1..5).</summary>
    static readonly int[] RefASyncPulses = { 21, 15, 9, 5, 3 };

    /// <summary>One representative |f_e| per A motoring region (inside the delivered half-open window).</summary>
    static readonly float[] RefAFeTargets = { 7f, 17.2f, 25f, 37.5f, 55f, 77.5f, 97.5f, 120f };

    /// <summary>Program B motoring stages in schedule (ground-speed) order (delivered fixture §3.2).</summary>
    static readonly string[] RefBMotoringStageIds = {
        "ref_b_async400", "ref_b_ramp_up", "ref_b_async500", "ref_b_jump", "ref_b_taper",
        "ref_b_sync5", "ref_b_sixstep",
    };

    readonly struct RefBSpeedProbe {
        public readonly float Kmh;
        public readonly string StageId;

        /// <summary>Expected requested/resolved carrier, Hz (NaN for sync/six-step windows).</summary>
        public readonly float CarrierHz;

        public readonly bool HasCarrier;

        public RefBSpeedProbe(float kmh, string stageId, float carrierHz, bool hasCarrier) {
            Kmh = kmh;
            StageId = stageId;
            CarrierHz = carrierHz;
            HasCarrier = hasCarrier;
        }
    }

    /// <summary>
    /// Program B reference-table probes. Values are the delivered screenshot table with the documented
    /// linear interpolation inside each segment (§3.2): the 27.5 km/h boundary is probed just inside the
    /// [27.5,27.8) window (half-open intervals; +0.0005 km/h avoids float boundary ambiguity), and the
    /// 30.4 km/h point is the §10 acceptance value (369 Hz).
    /// </summary>
    static readonly RefBSpeedProbe[] RefBSpeedProbes = {
        new(0f, "ref_b_async400", 400f, true),
        new(3.302f, "ref_b_ramp_up", 401f, true),
        new(3.502f, "ref_b_async500", 500f, true),
        new(27.5005f, "ref_b_jump", 175.35f, true),
        new(27.65f, "ref_b_jump", 281.5f, true),
        new(27.8005f, "ref_b_taper", 388f, true),
        new(30.4f, "ref_b_taper", 369f, true),
        new(32.9f, "ref_b_taper", 350.7f, true),
        new(33.002f, "ref_b_sync5", float.NaN, false),
        new(44.002f, "ref_b_sixstep", float.NaN, false),
        new(60f, "ref_b_sixstep", float.NaN, false),
    };

    // Snapshots retained for the real-synth checks (fold/sixstep terminal, B 500->175 step, sync5).
    DriveProgramState _refAFoldState;
    ElectricDriveState _refAFoldDrive;
    DriveProgramState _refASixStepState;
    ElectricDriveState _refASixStepDrive;
    DriveProgramState _refB500State;
    ElectricDriveState _refB500Drive;
    DriveProgramState _refB175State;
    ElectricDriveState _refB175Drive;
    DriveProgramState _refBSync5State;
    ElectricDriveState _refBSync5Drive;

    void StepReferencePrograms() {
        string? savedOverride = System.Environment.GetEnvironmentVariable(
            TractionProgramLoader.ProgramOverrideEnvVariable);
        Info($"reference programs: {TractionProgramLoader.ProgramOverrideEnvVariable} cleared for this section " +
             $"(saved '{Disp(savedOverride)}') — the delivered catalog defaults are tested, not the A/B override");
        try {
            System.Environment.SetEnvironmentVariable(TractionProgramLoader.ProgramOverrideEnvVariable, null);
            PowertrainProfileCatalogLoader.Reload();
            RunReferencePrograms();
        } finally {
            System.Environment.SetEnvironmentVariable(
                TractionProgramLoader.ProgramOverrideEnvVariable, savedOverride);
            PowertrainProfileCatalogLoader.Reload();
        }
    }

    void RunReferencePrograms() {
        bool haveA = TryResolveReferenceProgram("refA", RefAProfileSii, RefAProfileUnit, RefAProfileId,
            RefAProgramId, RefAStageCount, TractionScheduleAxis.ElectricalHzAbs, "Hz", "user_sequence",
            out ElectrifiedPowertrainPreset? presetA, out CompiledTractionProgram? programA);
        bool haveB = TryResolveReferenceProgram("refB", RefBProfileSii, RefBProfileUnit, RefBProfileId,
            RefBProgramId, RefBStageCount, TractionScheduleAxis.VehicleSpeedKphAbs, "km/h", "user_screenshot",
            out ElectrifiedPowertrainPreset? presetB, out CompiledTractionProgram? programB);

        if (haveA && presetA != null && programA != null) {
            CheckReferenceAStructure(programA);
            RunReferenceA(presetA, programA);
        } else {
            Skip("refA.execution", "reference program A did not resolve/load");
        }

        if (haveB && presetB != null && programB != null) {
            CheckReferenceBStructure(programB);
            RunReferenceB(presetB, programB);
        } else {
            Skip("refB.execution", "reference program B did not resolve/load");
        }

        bool snapshotsReady = _refAFoldState.HasStage && _refASixStepState.HasStage
                              && _refB500State.HasStage && _refB175State.HasStage
                              && _refBSync5State.HasStage;
        if (programA != null && programB != null && haveA && haveB && snapshotsReady) {
            RunReferenceAudio();
        } else {
            Skip("refAudio", "reference programs or execution snapshots did not resolve/load");
        }
    }

    bool TryResolveReferenceProgram(
        string label, string siiPath, string unitName, string profileId, string programId,
        int expectedStageCount, TractionScheduleAxis expectedAxis, string expectedUnit, string expectedSource,
        out ElectrifiedPowertrainPreset? profile, out CompiledTractionProgram? program) {
        profile = null;
        program = null;

        Check($"{label}.vfs_program", GamePaths.Vfs.Exists(TractionProgramLoader.VfsPathFor(programId)),
            $"GamePaths.Vfs.Exists(\"{TractionProgramLoader.VfsPathFor(programId)}\")");

        bool bound = PowertrainProfileCatalogLoader.TryResolveBinding(
            siiPath, unitName, out PowertrainProfileBinding? binding, out string bindingError);
        Check($"{label}.binding", bound && binding != null,
            $"TryResolveBinding(\"{siiPath}\", \"{unitName}\") -> " +
            $"{(binding == null ? "null" : $"'{binding.Id}'")} error='{bindingError}'");
        Check($"{label}.profile_id", binding?.Id == profileId,
            $"binding id '{binding?.Id ?? "null"}' == '{profileId}'");
        Check($"{label}.configured_program",
            binding?.Definition.Motor?.Induction?.DriveProgram == programId,
            $"profiles.json motor.induction.drive_program=" +
            $"'{binding?.Definition.Motor?.Induction?.DriveProgram}'");

        bool created = PowertrainProfileCatalogLoader.TryCreateProfile(
            siiPath, unitName, out profile, out string? displayName, out string source, out string error);
        Check($"{label}.profile_created", created && profile != null,
            $"TryCreateProfile -> {(profile == null ? "null" : profile.ProfileId)} from '{source}' " +
            $"display '{displayName}' error='{error}'");
        if (!created || profile == null) {
            return false;
        }

        program = profile.TractionProgram;
        Check($"{label}.program", profile.TractionProgramStatus == DriveProgramStatus.Loaded
                && program != null && program.Id == programId,
            $"status={profile.TractionProgramStatus} program='{program?.Id}' " +
            $"message='{profile.TractionProgramStatusMessage}'");
        Check($"{label}.stages", program?.StageCount == expectedStageCount,
            $"stage count {program?.StageCount} == {expectedStageCount}");
        Check($"{label}.schema", program?.SchemaVersion == 2,
            $"schema version {program?.SchemaVersion} == 2");
        Check($"{label}.schedule_axis",
            program != null && program.ScheduleAxis == expectedAxis && program.ScheduleUnit == expectedUnit,
            $"axis {program?.ScheduleAxis} unit '{program?.ScheduleUnit}' (expected {expectedAxis}/{expectedUnit})");
        Check($"{label}.source_metadata",
            program != null && program.SourceType == expectedSource && !program.VendorCalibrated
            && program.AssumptionParameters.Length > 0,
            $"source_type='{program?.SourceType}' vendor_calibrated={program?.VendorCalibrated} " +
            $"assumptions='{program?.AssumptionParameters}'");
        Check($"{label}.motoring_regions",
            program != null && program.GetBranch(MotoringBranch).EntryRegions.Length ==
            (label == "refA" ? RefAMotoringRegions : RefBMotoringRegions),
            $"motoring entry regions={program?.GetBranch(MotoringBranch).EntryRegions.Length}");
        Info($"{(label == "refA" ? "A" : "B")}: '{program?.Id}' schema v{program?.SchemaVersion} " +
             $"axis {program?.ScheduleAxis} ({program?.ScheduleUnit}) stages {program?.StageCount} " +
             $"regions {program?.GetBranch(MotoringBranch).EntryRegions.Length} " +
             $"source '{program?.SourceType}' vendor_calibrated={program?.VendorCalibrated}");
        return program != null;
    }

    void CheckReferenceAStructure(CompiledTractionProgram program) {
        TractionBranch motoring = program.GetBranch(MotoringBranch);
        for (int region = 0; region < RefAMotoringRegions; region++) {
            int stageIndex = motoring.EntryRegions[region].StageIndex;
            Check($"refA.region{region}.stage_id",
                stageIndex >= 0 && stageIndex < program.Stages.Length
                && program.Stages[stageIndex].Id == RefAMotoringStageIds[region],
                $"region [{motoring.EntryRegions[region].MinElectricalHz:0.##}," +
                $"{motoring.EntryRegions[region].MaxElectricalHz:0.##}) -> " +
                $"'{program.Stages[Math.Max(0, stageIndex)].Id}' expected '{RefAMotoringStageIds[region]}'");
        }

        Check("refA.region0.kind", StageKind(program, 0) == ModulationKind.AsynchronousPwm,
            $"async300 kind {StageKind(program, 0)}");
        for (int i = 0; i < RefASyncPulses.Length; i++) {
            int region = i + 1;
            TractionStage stage = StageAt(program, region);
            Check($"refA.region{region}.sync{RefASyncPulses[i]}",
                stage.Pattern.Kind == ModulationKind.SynchronousPwm
                && stage.Pattern.PulseNumberNominal == RefASyncPulses[i]
                && stage.IsSynchronous,
                $"stage '{stage.Id}' kind {stage.Pattern.Kind} q {stage.Pattern.PulseNumberNominal} " +
                $"expected sync {RefASyncPulses[i]}");
        }

        Check("refA.region6.kind", StageKind(program, 6) == ModulationKind.CornerFold,
            $"corner fold kind {StageKind(program, 6)} pattern " +
            $"'{StageAt(program, 6).Pattern.PatternId}' fold points " +
            $"{StageAt(program, 6).Pattern.FoldPoints.Length}");
        Check("refA.fold_angle_range",
            StageAt(program, 6).FoldAngleStartRad > StageAt(program, 6).FoldAngleEndRad
            && MathF.Abs(StageAt(program, 6).FoldAngleEndRad) < 1e-4f,
            $"fold {StageAt(program, 6).FoldAngleStartRad * 180f / MathF.PI:0.#} deg -> " +
            $"{StageAt(program, 6).FoldAngleEndRad * 180f / MathF.PI:0.#} deg");
        Check("refA.region7.kind", StageKind(program, 7) == ModulationKind.SixStep,
            $"six-step kind {StageKind(program, 7)} pattern '{StageAt(program, 7).Pattern.PatternId}'");
        Check("refA.sixstep_terminal",
            StageAt(program, 7).Pattern.PulsesPerCycle == 1
            && StageAt(program, 7).Pattern.EdgesPerLegPerCycle == 2
            && !StageAt(program, 7).Pattern.CarrierApplicable,
            $"pulses {StageAt(program, 7).Pattern.PulsesPerCycle}, " +
            $"edges {StageAt(program, 7).Pattern.EdgesPerLegPerCycle}, " +
            $"carrierApplicable {StageAt(program, 7).Pattern.CarrierApplicable}");
        Check("refA.fold_converges_to_sixstep",
            MathF.Abs(StageAt(program, 6).Pattern.FundamentalRatioAt(0f) -
                      StageAt(program, 7).Pattern.FundamentalRatio) < 1e-3f,
            $"fold(beta=0) fundamental ratio {StageAt(program, 6).Pattern.FundamentalRatioAt(0f):0.0000} " +
            $"vs six-step {StageAt(program, 7).Pattern.FundamentalRatio:0.0000}");
    }

    void CheckReferenceBStructure(CompiledTractionProgram program) {
        TractionBranch motoring = program.GetBranch(MotoringBranch);
        for (int region = 0; region < RefBMotoringRegions; region++) {
            int stageIndex = motoring.EntryRegions[region].StageIndex;
            string actual = stageIndex >= 0 && stageIndex < program.Stages.Length
                ? program.Stages[stageIndex].Id
                : "null";
            Check($"refB.region{region}.stage_id", actual == RefBMotoringStageIds[region],
                $"region [{motoring.EntryRegions[region].MinElectricalHz:0.###}," +
                $"{motoring.EntryRegions[region].MaxElectricalHz:0.###}) -> '{actual}' " +
                $"expected '{RefBMotoringStageIds[region]}'");
        }

        for (int region = 0; region < 5; region++) {
            Check($"refB.region{region}.async_kind", StageKind(program, region) == ModulationKind.AsynchronousPwm,
                $"stage '{StageAt(program, region).Id}' kind {StageKind(program, region)}");
        }

        TractionStage sync5 = StageAt(program, 5);
        Check("refB.sync5_kind",
            sync5.Pattern.Kind == ModulationKind.SynchronousPwm
            && sync5.Pattern.PulseNumberNominal == 5 && sync5.IsSynchronous,
            $"kind {sync5.Pattern.Kind} q {sync5.Pattern.PulseNumberNominal}");
        TractionStage sixStep = StageAt(program, 6);
        Check("refB.sixstep_alias",
            sixStep.Pattern.Kind == ModulationKind.SixStep
            && sixStep.Pattern.PulseNumberNominal == 1
            && sixStep.Pattern.EdgesPerLegPerCycle == 2
            && !sixStep.Pattern.CarrierApplicable,
            $"kind {sixStep.Pattern.Kind} (alias square_wave normalized), pulses " +
            $"{sixStep.Pattern.PulseNumberNominal}, edges {sixStep.Pattern.EdgesPerLegPerCycle}");
        Check("refB.top_region_open",
            float.IsPositiveInfinity(motoring.EntryRegions[^1].MaxElectricalHz),
            $"top region max {motoring.EntryRegions[^1].MaxElectricalHz} (64 km/h+ and the screenshot's " +
            "160 km/h range are program table coverage, not a vehicle speed limit)");
    }

    static TractionStage StageAt(CompiledTractionProgram program, int motoringRegion) =>
        program.Stages[program.GetBranch(MotoringBranch).EntryRegions[motoringRegion].StageIndex];

    static ModulationKind StageKind(CompiledTractionProgram program, int motoringRegion) =>
        program.GetBranch(MotoringBranch).EntryRegions[motoringRegion].StageIndex >= 0
            ? StageAt(program, motoringRegion).Pattern.Kind
            : ModulationKind.LegacyCarrier;

    void WarmUpRig(DriveRig rig, ElectricPowertrainDefinition definition) {
        rig.SetStandstill();
        float seconds = definition.HighVoltage.PrechargeSeconds + definition.HighVoltage.ReadySeconds + 0.2f;
        for (float t = 0f; t < seconds; t += StepSeconds) {
            rig.Step();
        }
    }

    // ---------------------------------------------------------------------------------------------
    // A: electrical-frequency schedule, multisync -> corner fold -> six-step
    // ---------------------------------------------------------------------------------------------

    void RunReferenceA(ElectrifiedPowertrainPreset preset, CompiledTractionProgram program) {
        ElectricPowertrainDefinition definition = preset.ToDefinition();
        InductionMotorDefinition induction = definition.Motor.Induction ?? new InductionMotorDefinition();
        int polePairs = Math.Max(1, induction.PolePairs);
        var controller = new ElectrifiedPowertrainController(definition);
        var rig = new DriveRig(controller, definition, StepSeconds);
        WarmUpRig(rig, definition);
        Check("refA.hv_ready", rig.LastResult is { Ready: true },
            $"HV warm-up state {rig.LastResult?.HvState}");
        var scratch = new InductionMotorVvvfModel(definition.Motor);

        for (int region = 0; region < RefAMotoringRegions; region++) {
            string expectedId = RefAMotoringStageIds[region];
            TractionStage stage = StageAt(program, region);
            float targetHz = RefAFeTargets[region];
            float axleOmega = AxleOmegaForElectricalHz(scratch, definition, targetHz, DriveTorqueNm, 0f,
                                                       polePairs);
            rig.SetMotoring(axleOmega, DriveTorqueNm, brakePedal: 0f);
            DriveProgramState state = rig.Hold(expectedSeconds: 0.6f, out ElectricDriveState drive);
            float fe = drive.ElectricalFrequencyHz;

            Check($"refA.{expectedId}.stage", state.StageId == expectedId,
                $"f_e target {targetHz:0.0} Hz -> stage '{state.StageId}' expected '{expectedId}' " +
                $"(f_e actual {fe:0.0} Hz)");
            Check($"refA.{expectedId}.schedule",
                state.ScheduleAxis == TractionScheduleAxis.ElectricalHzAbs && state.ScheduleUnit == "Hz"
                && state.ScheduleInputValid
                && MathF.Abs(state.ScheduleValue - fe) <= 0.02f * MathF.Max(fe, 1f),
                $"axis {state.ScheduleAxis} unit '{state.ScheduleUnit}' value {state.ScheduleValue:0.00} " +
                $"Hz valid {state.ScheduleInputValid} (f_e {fe:0.00} Hz)");
            Check($"refA.{expectedId}.requested_effective",
                state.RequestedStageId == state.StageId && string.IsNullOrEmpty(state.StageDivergenceReason),
                $"requested '{Disp(state.RequestedStageId)}' -> effective '{Disp(state.StageId)}' " +
                $"divergence '{Disp(state.StageDivergenceReason)}'");
            Check($"refA.{expectedId}.branch",
                state.BranchId == program.GetBranch(MotoringBranch).Id
                && state.OperatingMode == ElectricOperatingMode.Motoring,
                $"branch '{state.BranchId}' mode {state.OperatingMode}");
            Check($"refA.{expectedId}.waveform",
                state.ModulationKind == stage.Pattern.Kind
                && state.PatternId == stage.Pattern.PatternId
                && state.ModulationAlgorithm == stage.Pattern.Algorithm,
                $"kind {state.ModulationKind} pattern '{state.PatternId}' algorithm {state.ModulationAlgorithm}");
            Check($"refA.{expectedId}.voltage",
                state.AvailableFundamentalV > 0f && state.ActualFundamentalV > 0f
                && state.ActualFundamentalV <= state.AvailableFundamentalV + 1f
                && state.ModulationIndex <= 1.01f && !state.VoltageIncompatible,
                $"demand {state.VoltageDemandV:0} / capability {state.AvailableFundamentalV:0} / " +
                $"actual {state.ActualFundamentalV:0} V MI {state.ModulationIndex:0.000} " +
                $"limit {state.ModulationLimit} incompatible {state.VoltageIncompatible}");

            if (stage.IsSynchronous) {
                int expectedQ = RefASyncPulses[region - 1];
                float ratioTolerance = program.FrequencyRatioTolerance * expectedQ +
                                       program.FrequencyRatioTolerance;
                Check($"refA.{expectedId}.pulse_number", state.PulseNumber == expectedQ,
                    $"pulse number {state.PulseNumber} == {expectedQ} " +
                    $"(edges/cycle {state.EdgesPerLegPerCycle})");
                Check($"refA.{expectedId}.sync_locked",
                    state.SynchronizationState == SynchronizationState.Locked
                    && state.PatternLock == PatternLockState.PhaseAnchored,
                    $"sync {state.SynchronizationState} pattern lock {state.PatternLock}");
                Check($"refA.{expectedId}.pulse_ratio",
                    MathF.Abs(state.RequestedPulseRatio - expectedQ) <= 1e-3f
                    && MathF.Abs(state.ResolvedPulseRatio - expectedQ) <= ratioTolerance,
                    $"q req {state.RequestedPulseRatio:0.###} res {state.ResolvedPulseRatio:0.###} " +
                    $"expected {expectedQ} tol {ratioTolerance:0.####}");
                Check($"refA.{expectedId}.carrier",
                    state.CarrierAvailable && !state.CarrierLimited
                    && MathF.Abs(state.ResolvedCarrierHz - expectedQ * fe) <= 0.02f * MathF.Max(expectedQ * fe, 1f)
                    && state.ResolvedCarrierHz >= induction.CarrierMinHz - 0.5f
                    && state.ResolvedCarrierHz <= induction.CarrierMaxHz + 0.5f
                    && state.CarrierTransition == CarrierTransitionKind.PhaseBoundary,
                    $"f_c {state.ResolvedCarrierHz:0.#} Hz vs q*f_e {expectedQ * fe:0.#} Hz in " +
                    $"[{induction.CarrierMinHz:0},{induction.CarrierMaxHz:0}] transition " +
                    $"{state.CarrierTransition}");
            } else if (stage.IsCornerFold) {
                Check($"refA.{expectedId}.carrier_absent",
                    !state.CarrierAvailable && state.ResolvedCarrierHz <= 0.01f
                    && state.ExcitationEnabled,
                    $"carrierAvailable {state.CarrierAvailable} f_c {state.ResolvedCarrierHz:0.#} Hz " +
                    $"excitation {state.ExcitationEnabled} (legal no-carrier terminal, not stopped)");
                Check($"refA.{expectedId}.fold_metrics",
                    state.FoldAngleRad > 0f
                    && state.FoldAngleRad <= ModulationReference.MaxCornerFoldAngleRad + 1e-4f
                    && state.PatternLock == PatternLockState.PhaseAnchored
                    && state.PulseNumber >= 1,
                    $"fold {state.FoldAngleRad * 180f / MathF.PI:0.0} deg pulses {state.PulseNumber} " +
                    $"lock {state.PatternLock}");
                Check($"refA.{expectedId}.events",
                    state.EdgesPerLegPerCycle >= 2
                    && MathF.Abs(state.EdgesPerLegHz -
                                 state.EdgesPerLegPerCycle * fe) <= 0.02f * MathF.Max(fe, 1f)
                    && MathF.Abs(state.TotalEdgesHz - 3f * state.EdgesPerLegHz) <= 0.02f * MathF.Max(fe, 1f),
                    $"edges {state.EdgesPerLegPerCycle}/cycle -> {state.EdgesPerLegHz:0.#}/leg/s, " +
                    $"total {state.TotalEdgesHz:0.#}/s at f_e {fe:0.0} Hz");
                Check($"refA.{expectedId}.loss", drive.ExtraLossKw > 0f,
                    $"extra loss {drive.ExtraLossKw:0.000} kW (fixed waveform still has iron/harmonic loss)");
                _refAFoldState = state;
                _refAFoldDrive = drive;
            } else if (stage.IsSixStep) {
                Check($"refA.{expectedId}.carrier_absent",
                    !state.CarrierAvailable && state.ResolvedCarrierHz <= 0.01f
                    && state.ExcitationEnabled,
                    $"carrierAvailable {state.CarrierAvailable} f_c {state.ResolvedCarrierHz:0.#} Hz " +
                    $"excitation {state.ExcitationEnabled}");
                Check($"refA.{expectedId}.sixstep_metrics",
                    state.PulseNumber == 1 && state.EdgesPerLegPerCycle == 2
                    && MathF.Abs(state.EdgesPerLegHz - 2f * fe) <= 0.02f * MathF.Max(fe, 1f)
                    && MathF.Abs(state.TotalEdgesHz - 6f * fe) <= 0.02f * MathF.Max(fe, 1f)
                    && state.PatternLock == PatternLockState.PhaseAnchored,
                    $"pulses {state.PulseNumber} edges {state.EdgesPerLegPerCycle}/cycle " +
                    $"{state.EdgesPerLegHz:0.#}/leg/s total {state.TotalEdgesHz:0.#}/s at f_e {fe:0.0} Hz, " +
                    $"lock {state.PatternLock}");
                Check($"refA.{expectedId}.loss", drive.ExtraLossKw > 0f,
                    $"extra loss {drive.ExtraLossKw:0.000} kW (zero carrier is not zero switching loss)");
                _refASixStepState = state;
                _refASixStepDrive = drive;
            } else {
                Check($"refA.{expectedId}.async_carrier",
                    state.CarrierAvailable && MathF.Abs(state.ResolvedCarrierHz - 300f) <= 1f
                    && MathF.Abs(state.RequestedCarrierHz - 300f) <= 1f
                    && state.CarrierTransition == CarrierTransitionKind.Step
                    && state.PatternLock == PatternLockState.NotApplicable,
                    $"fixed carrier {state.ResolvedCarrierHz:0.#}/{state.RequestedCarrierHz:0.#} Hz " +
                    $"transition {state.CarrierTransition} lock {state.PatternLock}");
            }

            Info($"refA[{region}] f_e={fe,6:0.0} stage={state.StageId,-16} " +
                 $"kind={state.ModulationKind,-14} pulses={state.PulseNumber,2} " +
                 $"lock={state.PatternLock,-14} f_c={state.ResolvedCarrierHz,7:0.#} Hz " +
                 $"V d/c/a={state.VoltageDemandV:0}/{state.AvailableFundamentalV:0}/" +
                 $"{state.ActualFundamentalV:0} MI={state.ModulationIndex:0.00} " +
                 $"fold={state.FoldAngleRad * 180f / MathF.PI:0.0}deg phase={state.ElectricalPhaseRad:0.00}");
        }

        // ---- fold angle decreases with |f_e| inside the 90–105 Hz corner-fold window ----------------
        float foldLowAngle = FoldAngleAt(rig, scratch, definition, program, polePairs, 92f);
        float foldHighAngle = FoldAngleAt(rig, scratch, definition, program, polePairs, 101.5f);
        Check("refA.fold_decreasing", foldHighAngle < foldLowAngle - 1e-3f,
            $"fold angle at 92 Hz = {foldLowAngle * 180f / MathF.PI:0.0} deg < " +
            $"at 101.5 Hz = {foldHighAngle * 180f / MathF.PI:0.0} deg (decreasing, §3.1)");

        // ---- reset + high-speed re-entry: land directly on the six-step terminal -------------------
        float sixStepFe = RefAFeTargets[^1];
        float sixStepAxle = AxleOmegaForElectricalHz(scratch, definition, sixStepFe, DriveTorqueNm, 0f,
                                                     polePairs);
        controller.ResetDriveProgram();
        Check("refA.reset.stage_cleared", !controller.DriveProgram!.State.HasStage,
            $"after ResetDriveProgram: stage='{controller.DriveProgram.State.StageId ?? "null"}'");
        rig.SetMotoring(sixStepAxle, DriveTorqueNm, brakePedal: 0f);
        rig.Step();
        DriveProgramState reentry = rig.LastResult!.Drive.Program;
        Check("refA.reentry.direct_sixstep",
            reentry.StageId == RefAMotoringStageIds[^1]
            && reentry.TransitionKind == TractionTransitionKind.Initialize,
            $"first step after reset at f_e~{sixStepFe:0.#} Hz -> '{reentry.StageId}' " +
            $"transition {reentry.TransitionKind}/{reentry.TransitionReason} " +
            $"(no low-speed stage walk)");
        DriveProgramState reentryHeld = rig.Hold(0.4f, out ElectricDriveState reentryDrive);
        Check("refA.reentry.sixstep_held",
            reentryHeld.StageId == RefAMotoringStageIds[^1] && !reentryHeld.CarrierAvailable
            && reentryHeld.ExcitationEnabled,
            $"held '{reentryHeld.StageId}' carrier {reentryHeld.CarrierAvailable} " +
            $"excitation {reentryHeld.ExcitationEnabled} lock {reentryHeld.PatternLock}");
        if (reentryHeld.StageId == RefAMotoringStageIds[^1]) {
            _refASixStepState = reentryHeld;
            _refASixStepDrive = reentryDrive;
        }

        // ---- CommitStep ledger + transition log ----------------------------------------------------
        Check("refA.audit.energy_residual", rig.MaxAbsResidualKwh <= MaxEnergyResidualKwh,
            $"max |EnergyResidual| = {rig.MaxAbsResidualKwh:0.000e+00} kWh <= {MaxEnergyResidualKwh:0.000e+00} " +
            $"over {rig.Steps} committed steps");
        Check("refA.audit.transition_log",
            controller.DriveProgram!.PendingTransitionCount == 0 && rig.TransitionCount > 0,
            $"events dequeued={rig.TransitionCount} pending={controller.DriveProgram.PendingTransitionCount}");
        Info($"refA audit: steps={rig.Steps} transitions={rig.TransitionCount} " +
             $"max|residual|={rig.MaxAbsResidualKwh:0.000e+00} kWh");

        // ---- regenerating branch + signed electrical phase (reverse) ------------------------------
        float regenFe = 10f;
        float regenAxle = AxleOmegaForElectricalHz(scratch, definition, regenFe, 0f, RegenTorqueNm, polePairs);
        rig.SetRegenerating(regenAxle, RegenTorqueNm, brakePedal: 1f);
        DriveProgramState regenState = rig.Hold(0.4f, out ElectricDriveState regenDrive);
        Check("refA.regen.branch_stage",
            regenState.BranchId == program.GetBranch(RegeneratingBranch).Id
            && regenState.StageId == "ref_a_regen_async"
            && regenState.OperatingMode == ElectricOperatingMode.Regenerating,
            $"branch '{regenState.BranchId}' stage '{regenState.StageId}' mode {regenState.OperatingMode}");
        Check("refA.regen.flow", regenState.RealizedPowerFlow == ElectricPowerFlow.Charging,
            $"realized power flow {regenState.RealizedPowerFlow}");
        float regenPhaseBefore = regenState.ElectricalPhaseRad;
        rig.Step();
        DriveProgramState regenAfter = rig.LastResult!.Drive.Program;
        float regenFeNow = rig.LastResult!.Drive.ElectricalFrequencyHz;
        float regenDelta = WrapToPi(regenAfter.ElectricalPhaseRad - regenPhaseBefore);
        float regenExpected = 2f * MathF.PI * regenFeNow * StepSeconds;
        Check("refA.regen.phase_positive",
            regenDelta > 0f && MathF.Abs(regenDelta - regenExpected) <= 0.25f * MathF.Abs(regenExpected) + 0.02f,
            $"phase delta {regenDelta:0.000} rad vs +2π·f_e·dt {regenExpected:0.000} at f_e {regenFeNow:0.00} Hz");

        float reverseFe = 6f;
        float reverseAxle = AxleOmegaForElectricalHz(scratch, definition, reverseFe, DriveTorqueNm, 0f,
                                                     polePairs);
        rig.SetReverse(reverseAxle, DriveTorqueNm);
        DriveProgramState reverseState = rig.Hold(0.4f, out ElectricDriveState reverseDrive);
        Check("refA.reverse.stage",
            reverseState.StageId == RefAMotoringStageIds[0]
            && reverseState.OperatingMode == ElectricOperatingMode.Motoring
            && reverseState.RotationDirection == RotationDirection.Reverse,
            $"reverse f_e {reverseDrive.ElectricalFrequencyHz:0.0} Hz stage '{reverseState.StageId}' " +
            $"mode {reverseState.OperatingMode} rotation {reverseState.RotationDirection}");
        float reversePhaseBefore = reverseState.ElectricalPhaseRad;
        rig.Step();
        DriveProgramState reverseAfter = rig.LastResult!.Drive.Program;
        float reverseFeNow = rig.LastResult!.Drive.ElectricalFrequencyHz;
        float reverseDelta = WrapToPi(reverseAfter.ElectricalPhaseRad - reversePhaseBefore);
        float reverseExpected = -2f * MathF.PI * reverseFeNow * StepSeconds;
        Check("refA.reverse.phase_negative",
            reverseDelta < 0f
            && MathF.Abs(reverseDelta - reverseExpected) <= 0.25f * MathF.Abs(reverseExpected) + 0.02f,
            $"phase delta {reverseDelta:0.000} rad vs -2π·f_e·dt {reverseExpected:0.000} at " +
            $"f_e {reverseFeNow:0.00} Hz (signed electrical phase, §7.8)");
        Info($"refA regen f_e={regenFeNow:0.0} Hz flow={regenAfter.RealizedPowerFlow} " +
             $"phaseΔ={regenDelta:+0.000;-0.000} rad; reverse f_e={reverseFeNow:0.0} Hz " +
             $"rotation={reverseAfter.RotationDirection} phaseΔ={reverseDelta:+0.000;-0.000} rad");
    }

    float FoldAngleAt(DriveRig rig, InductionMotorVvvfModel scratch, ElectricPowertrainDefinition definition,
                      CompiledTractionProgram program, int polePairs, float targetHz) {
        float axleOmega = AxleOmegaForElectricalHz(scratch, definition, targetHz, DriveTorqueNm, 0f, polePairs);
        rig.SetMotoring(axleOmega, DriveTorqueNm, brakePedal: 0f);
        DriveProgramState state = rig.Hold(0.3f, out _);
        Check($"refA.fold_probe_{targetHz:0.#}",
            state.StageId == "ref_a_fold" && state.ModulationKind == ModulationKind.CornerFold,
            $"f_e~{targetHz:0.#} Hz -> '{state.StageId}' kind {state.ModulationKind} " +
            $"fold {state.FoldAngleRad * 180f / MathF.PI:0.0} deg");
        return state.FoldAngleRad;
    }

    // ---------------------------------------------------------------------------------------------
    // B: ground-speed schedule, async curve -> sync5 -> six-step, intentional 500->175 Hz step
    // ---------------------------------------------------------------------------------------------

    void RunReferenceB(ElectrifiedPowertrainPreset preset, CompiledTractionProgram program) {
        ElectricPowertrainDefinition definition = preset.ToDefinition();
        InductionMotorDefinition induction = definition.Motor.Induction ?? new InductionMotorDefinition();
        var controller = new ElectrifiedPowertrainController(definition);
        var rig = new DriveRig(controller, definition, StepSeconds);
        WarmUpRig(rig, definition);
        Check("refB.hv_ready", rig.LastResult is { Ready: true },
            $"HV warm-up state {rig.LastResult?.HvState}");

        foreach (RefBSpeedProbe probe in RefBSpeedProbes) {
            rig.SetMotoringSpeedKmh(probe.Kmh, DriveTorqueNm);
            DriveProgramState state = rig.Hold(expectedSeconds: 0.5f, out ElectricDriveState drive);
            float fe = drive.ElectricalFrequencyHz;
            string label = $"refB.{probe.Kmh:0.000}kmh";

            Check($"{label}.stage", state.StageId == probe.StageId,
                $"ground speed {probe.Kmh:0.000} km/h -> stage '{state.StageId}' expected '{probe.StageId}'");
            Check($"{label}.schedule",
                state.ScheduleAxis == TractionScheduleAxis.VehicleSpeedKphAbs
                && state.ScheduleUnit == "km/h" && state.ScheduleInputValid
                && MathF.Abs(state.ScheduleValue - probe.Kmh) <= 0.02f,
                $"axis {state.ScheduleAxis} unit '{state.ScheduleUnit}' value " +
                $"{state.ScheduleValue:0.000} km/h valid {state.ScheduleInputValid}");
            Check($"{label}.requested_effective",
                state.RequestedStageId == state.StageId && string.IsNullOrEmpty(state.StageDivergenceReason),
                $"requested '{Disp(state.RequestedStageId)}' -> '{Disp(state.StageId)}' " +
                $"divergence '{Disp(state.StageDivergenceReason)}'");
            ModulationKind expectedKind = probe.StageId == "ref_b_sync5"
                ? ModulationKind.SynchronousPwm
                : probe.StageId == "ref_b_sixstep"
                    ? ModulationKind.SixStep
                    : ModulationKind.AsynchronousPwm;
            Check($"{label}.waveform", state.ModulationKind == expectedKind,
                $"kind {state.ModulationKind} expected {expectedKind} pattern '{state.PatternId}'");

            if (probe.HasCarrier) {
                Check($"{label}.carrier_request", MathF.Abs(state.RequestedCarrierHz - probe.CarrierHz) <= 2f,
                    $"requested carrier {state.RequestedCarrierHz:0.##} Hz expected {probe.CarrierHz:0.##} Hz");
                Check($"{label}.carrier_resolved",
                    MathF.Abs(state.ResolvedCarrierHz - probe.CarrierHz) <= 2f
                    && state.CarrierAvailable
                    && state.ResolvedCarrierHz >= induction.CarrierMinHz - 0.5f
                    && state.ResolvedCarrierHz <= induction.CarrierMaxHz + 0.5f
                    && state.CarrierTransition == CarrierTransitionKind.Step,
                    $"resolved carrier {state.ResolvedCarrierHz:0.##} Hz expected {probe.CarrierHz:0.##} Hz " +
                    $"available {state.CarrierAvailable} transition {state.CarrierTransition} " +
                    $"range [{induction.CarrierMinHz:0},{induction.CarrierMaxHz:0}]");
            }

            if (probe.StageId == "ref_b_sync5") {
                Check($"{label}.sync5",
                    state.SynchronizationState == SynchronizationState.Locked
                    && state.PatternLock == PatternLockState.PhaseAnchored
                    && state.PulseNumber == 5
                    && MathF.Abs(state.RequestedPulseRatio - 5f) <= 1e-3f
                    && MathF.Abs(state.ResolvedPulseRatio - 5f) <= 0.01f + 5f * program.FrequencyRatioTolerance,
                    $"sync {state.SynchronizationState} lock {state.PatternLock} pulses " +
                    $"{state.PulseNumber} q {state.RequestedPulseRatio:0.##}->{state.ResolvedPulseRatio:0.###}");
                Check($"{label}.sync5_carrier",
                    state.CarrierAvailable
                    && MathF.Abs(state.ResolvedCarrierHz - 5f * fe) <= 0.02f * MathF.Max(5f * fe, 1f)
                    && state.ResolvedCarrierHz >= induction.CarrierMinHz - 0.5f
                    && state.ResolvedCarrierHz <= induction.CarrierMaxHz + 0.5f,
                    $"f_c {state.ResolvedCarrierHz:0.#} Hz vs 5*f_e {5f * fe:0.#} Hz at f_e {fe:0.0} Hz");
                _refBSync5State = state;
                _refBSync5Drive = drive;
            } else if (probe.StageId == "ref_b_sixstep") {
                Check($"{label}.sixstep",
                    !state.CarrierAvailable && state.ResolvedCarrierHz <= 0.01f
                    && state.PulseNumber == 1 && state.EdgesPerLegPerCycle == 2
                    && MathF.Abs(state.EdgesPerLegHz - 2f * fe) <= 0.02f * MathF.Max(fe, 1f)
                    && MathF.Abs(state.TotalEdgesHz - 6f * fe) <= 0.02f * MathF.Max(fe, 1f)
                    && state.PatternLock == PatternLockState.PhaseAnchored
                    && state.ExcitationEnabled && drive.ExtraLossKw > 0f
                    && !state.VoltageIncompatible,
                    $"f_c {state.ResolvedCarrierHz:0.#} Hz avail {state.CarrierAvailable} " +
                    $"pulses {state.PulseNumber} edges {state.EdgesPerLegPerCycle}/cycle " +
                    $"{state.EdgesPerLegHz:0.#}/leg/s total {state.TotalEdgesHz:0.#}/s lock " +
                    $"{state.PatternLock} excitation {state.ExcitationEnabled} " +
                    $"loss {drive.ExtraLossKw:0.000} kW incompatible {state.VoltageIncompatible}");
            }

            if (probe.Kmh == 3.502f) {
                _refB500State = state;
                _refB500Drive = drive;
            }

            if (probe.Kmh == 27.5005f) {
                _refB175State = state;
                _refB175Drive = drive;
            }

            Info($"refB[{probe.Kmh,8:0.000}km/h] f_e={fe,6:0.0} stage={state.StageId,-16} " +
                 $"kind={state.ModulationKind,-14} req={state.RequestedCarrierHz,7:0.##} " +
                 $"res={state.ResolvedCarrierHz,7:0.##} Hz pulses={state.PulseNumber,2} " +
                 $"phase={state.ElectricalPhaseRad:0.00}");
        }

        // ---- narrow windows (0.2 / 0.3 km/h) must be reachable and not swallowed by min-hold ------
        string rampWindowStage = StageAtSpeed(rig, 3.4f);
        string afterRampStage = StageAtSpeed(rig, 3.6f);
        Check("refB.narrow.ramp_reachable",
            rampWindowStage == "ref_b_ramp_up" && afterRampStage == "ref_b_async500",
            $"3.4 km/h -> '{rampWindowStage}', 3.6 km/h -> '{afterRampStage}'");
        string jumpWindowStage = StageAtSpeed(rig, 27.79f);
        string afterJumpStage = StageAtSpeed(rig, 27.81f);
        Check("refB.narrow.jump_reachable",
            jumpWindowStage == "ref_b_jump" && afterJumpStage == "ref_b_taper",
            $"27.79 km/h -> '{jumpWindowStage}', 27.81 km/h -> '{afterJumpStage}'");

        // ---- 27.5 km/h intentional step 500 -> 175 Hz (not a cross-segment interpolation/slew) -----
        rig.SetMotoringSpeedKmh(27.4f, DriveTorqueNm);
        DriveProgramState beforeStep = rig.Hold(0.5f, out _);
        Check("refB.step_before",
            beforeStep.StageId == "ref_b_async500" && MathF.Abs(beforeStep.ResolvedCarrierHz - 500f) <= 2f,
            $"27.4 km/h -> '{beforeStep.StageId}' f_c {beforeStep.ResolvedCarrierHz:0.##} Hz");
        rig.SetMotoringSpeedKmh(27.5005f, DriveTorqueNm);
        rig.Step();
        DriveProgramState afterStep = rig.LastResult!.Drive.Program;
        Check("refB.step_500_to_175",
            afterStep.StageId == "ref_b_jump"
            && MathF.Abs(afterStep.RequestedCarrierHz - 175.35f) <= 2f
            && MathF.Abs(afterStep.ResolvedCarrierHz - 175.35f) <= 2f
            && afterStep.CarrierTransition == CarrierTransitionKind.Step,
            $"first step at 27.5005 km/h -> '{afterStep.StageId}' req " +
            $"{afterStep.RequestedCarrierHz:0.##} -> res {afterStep.ResolvedCarrierHz:0.##} Hz " +
            $"transition {afterStep.CarrierTransition} (a slew would still read ~433 Hz)");
        Info($"refB 27.5 step: 500.0 -> {afterStep.ResolvedCarrierHz:0.##} Hz in one step " +
             $"(requested {afterStep.RequestedCarrierHz:0.##} Hz, transition {afterStep.CarrierTransition})");

        // ---- window re-dispatch: one step may cross every threshold without replaying stages -------
        rig.SetMotoringSpeedKmh(60f, DriveTorqueNm);
        DriveProgramState fast = rig.Hold(0.4f, out _);
        Check("refB.redispatch.fast", fast.StageId == "ref_b_sixstep",
            $"60 km/h -> '{fast.StageId}'");
        rig.SetMotoringSpeedKmh(0.1f, DriveTorqueNm);
        rig.Step();
        DriveProgramState drop = rig.LastResult!.Drive.Program;
        Check("refB.redispatch.drop_to_zero", drop.StageId == "ref_b_async400",
            $"60 -> 0.1 km/h in one step -> '{drop.StageId}' (expected ref_b_async400, no stale six-step)");
        rig.SetMotoringSpeedKmh(60f, DriveTorqueNm);
        rig.Step();
        DriveProgramState jumpUp = rig.LastResult!.Drive.Program;
        Check("refB.redispatch.jump_to_sixstep", jumpUp.StageId == "ref_b_sixstep",
            $"0.1 -> 60 km/h in one step -> '{jumpUp.StageId}' (skipped narrow windows are logged, " +
            "not replayed)");

        // ---- 160 km/h is program-table range only; the vehicle limiter is unchanged ----------------
        rig.SetMotoringSpeedKmh(160f, DriveTorqueNm);
        DriveProgramState at160 = rig.Hold(0.4f, out ElectricDriveState drive160);
        Check("refB.range160",
            at160.StageId == "ref_b_sixstep" && MathF.Abs(at160.ScheduleValue - 160f) <= 0.05f,
            $"160 km/h table probe -> '{at160.StageId}' schedule {at160.ScheduleValue:0.00} km/h " +
            $"(f_e {drive160.ElectricalFrequencyHz:0.0} Hz; reference range only)");
        Check("refB.vehicle_limiter_unchanged",
            MathF.Abs(preset.MaxSpeedRpm - 6000f) < 1e-3f
            && MathF.Abs(definition.Motor.MaxSpeedRpm - 6000f) < 1e-3f
            && !at160.VoltageIncompatible,
            $"profile/definition MaxSpeedRpm={definition.Motor.MaxSpeedRpm:0} (unchanged dev calibration), " +
            $"top program region max={program.GetBranch(MotoringBranch).EntryRegions[^1].MaxElectricalHz}; " +
            "160 km/h is table coverage, not a claimed bus top speed");
        Info($"refB 160 km/h: program range only (stage '{at160.StageId}'); vehicle MaxSpeedRpm " +
             $"{definition.Motor.MaxSpeedRpm:0} unchanged — the bus is not claimed to reach it");

        // ---- reset + re-entry directly on the six-step terminal -----------------------------------
        controller.ResetDriveProgram();
        Check("refB.reset.stage_cleared", !controller.DriveProgram!.State.HasStage,
            $"after ResetDriveProgram: stage='{controller.DriveProgram.State.StageId ?? "null"}'");
        rig.SetMotoringSpeedKmh(60f, DriveTorqueNm);
        rig.Step();
        DriveProgramState reentry = rig.LastResult!.Drive.Program;
        Check("refB.reentry.direct_sixstep",
            reentry.StageId == "ref_b_sixstep"
            && reentry.TransitionKind == TractionTransitionKind.Initialize,
            $"first step after reset at 60 km/h -> '{reentry.StageId}' " +
            $"transition {reentry.TransitionKind}/{reentry.TransitionReason}");

        Check("refB.audit.energy_residual", rig.MaxAbsResidualKwh <= MaxEnergyResidualKwh,
            $"max |EnergyResidual| = {rig.MaxAbsResidualKwh:0.000e+00} kWh <= {MaxEnergyResidualKwh:0.000e+00} " +
            $"over {rig.Steps} committed steps");
        Check("refB.audit.transition_log",
            controller.DriveProgram!.PendingTransitionCount == 0 && rig.TransitionCount > 0,
            $"events dequeued={rig.TransitionCount} pending={controller.DriveProgram.PendingTransitionCount}");
        Info($"refB audit: steps={rig.Steps} transitions={rig.TransitionCount} " +
             $"max|residual|={rig.MaxAbsResidualKwh:0.000e+00} kWh");
    }

    string StageAtSpeed(DriveRig rig, float kmh) {
        rig.SetMotoringSpeedKmh(kmh, DriveTorqueNm);
        DriveProgramState state = rig.Hold(0.3f, out _);
        return state.StageId ?? "null";
    }

    // ---------------------------------------------------------------------------------------------
    // Real synth fed from the reference snapshots (StateAuthority = true)
    // ---------------------------------------------------------------------------------------------

    void RunReferenceAudio() {
        VvvfAudioProfile audioProfile = VvvfAudioProfileLoader.Load(GamePaths.Vfs, out string audioStatus);
        Info($"reference audio profile: {audioStatus} stage_maps={audioProfile.StageMaps.Count}");
        Check("refAudio.profile", audioProfile.StageMaps.Count > 0,
            $"VFS audio profile '{audioStatus}' stage maps {audioProfile.StageMaps.Count}");

        var synth = new VvvfMotorSynth(AudioSampleRate, audioProfile);
        var buffer = new float[AudioBlockFrames * 2];

        // ---- SixStep terminal: no carrier, still excited/audible, never the 4 kHz legacy fallback ---
        MotorSynthControl sixStep = BuildSynthControl(_refASixStepState, _refASixStepDrive, load01: 0.8f);
        bool sixStepMapped = audioProfile.TryGetStageMap(_refASixStepState.AcousticMapId, out _);
        float rmsSix = RenderRms(synth, buffer, in sixStep, 0.5f, out bool finiteSix, out _);
        Check("refAudio.sixstep_finite", finiteSix,
            $"finite output for six-step state stage '{_refASixStepState.StageId}'");
        Check("refAudio.sixstep_non_silent", rmsSix > 1e-4f,
            $"rms {rmsSix:0.00000} with carrier unavailable but excitation " +
            $"{_refASixStepState.ExcitationEnabled}");
        Check("refAudio.sixstep_no_4k_fallback",
            !_refASixStepState.CarrierAvailable && synth.SmoothedCarrierHz < 50f,
            $"physical carrier unavailable, synth carrier {synth.SmoothedCarrierHz:0.#} Hz " +
            "(no fake 4000 Hz carrier)");
        Check("refAudio.sixstep_map",
            sixStepMapped && synth.ActiveAcousticMapId == _refASixStepState.AcousticMapId
            && synth.AcousticMapBlend01 >= 0.9f,
            $"map '{_refASixStepState.AcousticMapId}' present={sixStepMapped} applied=" +
            $"'{synth.ActiveAcousticMapId ?? "null"}' blend {synth.AcousticMapBlend01:0.00} " +
            $"missing={synth.MissingStageMap}");

        // ---- Corner fold: folded waveform keeps a stage map and audible content --------------------
        MotorSynthControl fold = BuildSynthControl(_refAFoldState, _refAFoldDrive, load01: 0.7f);
        bool foldMapped = audioProfile.TryGetStageMap(_refAFoldState.AcousticMapId, out _);
        float rmsFold = RenderRms(synth, buffer, in fold, 0.5f, out bool finiteFold, out _);
        Check("refAudio.fold_finite_non_silent", finiteFold && rmsFold > 1e-4f,
            $"rms {rmsFold:0.00000} finite {finiteFold} at fold " +
            $"{_refAFoldState.FoldAngleRad * 180f / MathF.PI:0.0} deg");
        Check("refAudio.fold_map",
            foldMapped && synth.ActiveAcousticMapId == _refAFoldState.AcousticMapId,
            $"map '{_refAFoldState.AcousticMapId}' present={foldMapped} applied=" +
            $"'{synth.ActiveAcousticMapId ?? "null"}'");
        Check("refAudio.fold_no_4k_fallback", synth.SmoothedCarrierHz < 50f,
            $"synth carrier {synth.SmoothedCarrierHz:0.#} Hz (corner fold has no triangular carrier)");

        // ---- B: the intentional 500 -> 175 Hz step must be visible in state and control -------------
        Check("refAudio.b_step_state",
            MathF.Abs(_refB500State.RequestedCarrierHz - 500f) <= 2f
            && MathF.Abs(_refB175State.RequestedCarrierHz - 175.35f) <= 2f
            && MathF.Abs(_refB175State.ResolvedCarrierHz - 175.35f) <= 2f,
            $"state requested {_refB500State.RequestedCarrierHz:0.##} -> " +
            $"{_refB175State.RequestedCarrierHz:0.##} Hz (resolved " +
            $"{_refB175State.ResolvedCarrierHz:0.##} Hz)");
        MotorSynthControl b500 = BuildSynthControl(_refB500State, _refB500Drive, load01: 0.6f);
        RenderRms(synth, buffer, in b500, 0.4f, out _, out _);
        float carrierAfter500 = synth.SmoothedCarrierHz;
        MotorSynthControl b175 = BuildSynthControl(_refB175State, _refB175Drive, load01: 0.6f);
        RenderRms(synth, buffer, in b175, 0.5f, out bool finiteB, out _);
        Check("refAudio.b_step_control",
            finiteB && carrierAfter500 > 400f && synth.SmoothedCarrierHz < 300f
            && synth.SmoothedCarrierHz < carrierAfter500 - 200f,
            $"synth carrier {carrierAfter500:0.#} Hz -> {synth.SmoothedCarrierHz:0.#} Hz after the " +
            "program step (control follows the physical jump, no long slew)");

        // ---- sync5: phase-anchored pattern and q*fe carrier agreement -----------------------------
        Check("refAudio.sync5_phase_anchor",
            _refBSync5State.PatternLock == PatternLockState.PhaseAnchored
            && _refBSync5State.SynchronizationState == SynchronizationState.Locked
            && _refBSync5State.PulseNumber == 5,
            $"lock {_refBSync5State.PatternLock} sync {_refBSync5State.SynchronizationState} " +
            $"pulses {_refBSync5State.PulseNumber} phase {_refBSync5State.ElectricalPhaseRad:0.000} rad");
        MotorSynthControl sync5 = BuildSynthControl(_refBSync5State, _refBSync5Drive, load01: 0.7f);
        float rmsSync5 = RenderRms(synth, buffer, in sync5, 0.4f, out bool finiteSync5, out _);
        bool sync5Mapped = audioProfile.TryGetStageMap(_refBSync5State.AcousticMapId, out _);
        Check("refAudio.sync5_carrier",
            finiteSync5 && rmsSync5 > 1e-4f
            && MathF.Abs(synth.SmoothedCarrierHz - _refBSync5State.ResolvedCarrierHz)
               <= 0.10f * MathF.Max(_refBSync5State.ResolvedCarrierHz, 1f),
            $"synth carrier {synth.SmoothedCarrierHz:0.#} Hz vs physical " +
            $"{_refBSync5State.ResolvedCarrierHz:0.#} Hz, rms {rmsSync5:0.00000}");
        Check("refAudio.sync5_map",
            sync5Mapped && synth.ActiveAcousticMapId == _refBSync5State.AcousticMapId,
            $"map '{_refBSync5State.AcousticMapId}' present={sync5Mapped} applied=" +
            $"'{synth.ActiveAcousticMapId ?? "null"}'");

        Info($"refAudio: maps={audioProfile.StageMaps.Count} rms sixstep={rmsSix:0.00000} " +
             $"fold={rmsFold:0.00000} sync5={rmsSync5:0.00000} B step " +
             $"{carrierAfter500:0.#}->{synth.SmoothedCarrierHz:0.#} Hz");
    }

    // =============================================================================================
    // Report helpers
    // =============================================================================================

    void BuildHud() {
        _hudLayer = new CanvasLayer { Name = "VvvfProgramTestHud" };
        AddChild(_hudLayer);
        _hudLabel = new Label {
            Position = new Vector2(16f, 16f),
            Theme = null,
        };
        _hudLabel.AddThemeColorOverride("font_color", new Color(0.85f, 0.95f, 1f));
        _hudLabel.AddThemeColorOverride("font_outline_color", Colors.Black);
        _hudLabel.AddThemeConstantOverride("outline_size", 4);
        _hudLayer.AddChild(_hudLabel);
    }

    void Info(string line) {
        _report.Add(line);
        GD.Print($"[VVVF] {line}");
    }

    void Check(string name, bool ok, string detail) {
        _checks++;
        if (ok) {
            Info($"check {name}: PASS {detail}");
        } else {
            Fail(name, detail);
        }
    }

    void Fail(string name, string detail) {
        _checks++;
        _failures.Add(name);
        Info($"check {name}: FAIL {detail}");
        GD.PushError($"[VVVF] {name} FAIL: {detail}");
    }

    void Skip(string name, string reason) {
        _skips++;
        Info($"skip {name}: {reason}");
    }

    void PublishReport() {
        string verdict = _failures.Count == 0 ? "PASS" : "FAIL";
        Info($"result: {verdict} checks={_checks} failures={_failures.Count} skipped={_skips}");
        if (_failures.Count > 0) {
            Info($"failed: {string.Join(", ", _failures)}");
        }

        var hud = new StringBuilder();
        hud.AppendLine($"VvvfProgramTest {verdict}");
        foreach (string line in _report) {
            hud.AppendLine(line);
        }
        _hudLabel.Text = hud.ToString();
        GD.Print("[VVVF] ---- HUD ----");
        GD.Print(_hudLabel.Text);
    }

    static bool ReadBoolEnv(string name) {
        string? value = System.Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value)) {
            return false;
        }
        value = value.Trim();
        return value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("on", StringComparison.OrdinalIgnoreCase);
    }

    static string Disp(string? value) => string.IsNullOrWhiteSpace(value) ? "(unset)" : value;

    /// <summary>Wrap an angle difference into (-π, π] so one-step phase deltas stay unambiguous.</summary>
    static float WrapToPi(float angle) {
        while (angle > MathF.PI) {
            angle -= 2f * MathF.PI;
        }
        while (angle <= -MathF.PI) {
            angle += 2f * MathF.PI;
        }
        return angle;
    }
}
