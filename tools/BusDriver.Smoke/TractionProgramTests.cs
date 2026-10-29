using System;
using System.Collections.Generic;
using System.Linq;
using BusDriver.Core.Vehicle.Powertrain;
using BusDriver.Core.Vfs;

namespace BusDriver.Smoke;

/// <summary>
/// TP1 acceptance tests for the data-driven traction program (docs/vvvf-traction-program-design.md §5,
/// §7.2, §7.3, §10): VFS loader/path/ID policy, compiler validation and diagnostics, and the
/// per-vehicle program controller (entry dispatch, hysteresis, min-hold, guard timers, priority,
/// transition log ring, pause/safety semantics, synchronization capture/lock/limited/lost/fallback,
/// piecewise carrier reuse, isolation between vehicles and determinism).
///
/// <para>Engine-independent: only the committed <c>config/</c> tree is read through
/// <see cref="DirectoryFs"/> (exactly like the game VFS). Prints
/// <c>TractionProgramTests: N checks, M failures</c> plus one PASS/FAIL line; <see cref="Run"/> returns
/// 0 for PASS and 1 for FAIL.</para>
/// </summary>
internal static class TractionProgramTests {
    const float Dt = ProgramTestSupport.Dt;

    static int _checks;
    static int _failures;
    static string _case = "";

    public static int Run() {
        _checks = 0;
        _failures = 0;
        Console.WriteLine("== Traction program TP1 acceptance (loader / compiler / controller) ==");

        RunCase("loader-committed-programs", LoaderCommittedPrograms);
        RunCase("loader-resolve-program-id", LoaderResolveProgramId);
        RunCase("loader-rejects-invalid-ids", LoaderRejectsInvalidIds);
        RunCase("loader-failure-status", LoaderFailureStatus);
        RunCase("loader-json-capability-rejection", LoaderJsonCapabilityRejection);
        RunCase("compiler-reference-validation", CompilerReferenceValidation);
        RunCase("compiler-entry-regions", CompilerEntryRegions);
        RunCase("compiler-priority", CompilerPriority);
        RunCase("compiler-guard-validation", CompilerGuardValidation);
        RunCase("compiler-capability-validation", CompilerCapabilityValidation);
        RunCase("compiler-sync-fallback", CompilerSyncFallback);
        RunCase("compiler-hardware-limits", CompilerHardwareLimits);
        RunCase("compiler-loop-and-hysteresis", CompilerLoopAndHysteresis);
        RunCase("compiler-numeric-validation", CompilerNumericValidation);
        RunCase("compiler-bounded-config", CompilerBoundedConfig);
        RunCase("controller-init-entry", ControllerInitEntry);
        RunCase("controller-branch-selection", ControllerBranchSelection);
        RunCase("controller-reentry-after-coast", ControllerReentryAfterCoast);
        RunCase("controller-one-transition-per-step", ControllerOneTransitionPerStep);
        RunCase("controller-hysteresis-no-chatter", ControllerHysteresisNoChatter);
        RunCase("controller-min-hold", ControllerMinHold);
        RunCase("controller-guard-timer-reset", ControllerGuardTimerReset);
        RunCase("controller-priority-order", ControllerPriorityOrder);
        RunCase("controller-transition-log-ring", ControllerTransitionLogRing);
        RunCase("controller-reset-reentry", ControllerResetReentry);
        RunCase("controller-paused-freeze", ControllerPausedFreeze);
        RunCase("controller-safety-priority", ControllerSafetyPriority);
        RunCase("controller-sync-capture-lock", ControllerSyncCaptureLock);
        RunCase("controller-sync-limited-fallback", ControllerSyncLimitedFallback);
        RunCase("controller-sync-stay-limited", ControllerSyncStayLimited);
        RunCase("controller-sync-capture-timeout-lost", ControllerSyncCaptureTimeoutLost);
        RunCase("controller-piecewise-carrier", ControllerPiecewiseCarrier);
        RunCase("controller-carrier-curve-clamp", ControllerCarrierCurveClamp);
        RunCase("controller-instance-isolation", ControllerInstanceIsolation);
        RunCase("controller-determinism", ControllerDeterminism);
        RunCase("controller-allocation", ControllerAllocation);

        Console.WriteLine($"TractionProgramTests: {_checks} checks, {_failures} failures");
        bool pass = _failures == 0;
        Console.WriteLine(pass ? "TractionProgramTests PASS" : "TractionProgramTests FAIL");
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

    static CompiledTractionProgram RequireProgramA() {
        CompiledTractionProgram? program = ProgramTestSupport.LoadCommitted("dev_im_program_a",
            out DriveProgramStatus status, out string message);
        Check(program != null && status == DriveProgramStatus.Loaded,
            $"committed program A loads (status={status}, message='{message}')");
        return program!;
    }

    static CompiledTractionProgram RequireProgramB() {
        CompiledTractionProgram? program = ProgramTestSupport.LoadCommitted("dev_im_program_b",
            out DriveProgramStatus status, out string message);
        Check(program != null && status == DriveProgramStatus.Loaded,
            $"committed program B loads (status={status}, message='{message}')");
        return program!;
    }

    static CompiledTractionProgram RequireCompile(TractionProgramDefinition definition) {
        bool ok = ProgramTestSupport.TryCompile(definition, out CompiledTractionProgram? program,
                                                out string error);
        Check(ok && program != null, $"fixture program compiles (error='{error}')");
        return program!;
    }

    static void ExpectCompileFailure(TractionProgramDefinition definition, string fragment, string label) {
        bool ok = ProgramTestSupport.TryCompile(definition, out CompiledTractionProgram? program,
                                                out string error);
        Check(!ok && program == null, $"{label}: compile must fail");
        CheckContains(error, fragment, $"{label}: diagnostic names the problem");
    }

    static void ExpectCompileSuccess(TractionProgramDefinition definition, string label,
                                     TractionProgramHardwareLimits? limits = null) {
        TractionProgramHardwareLimits hardware = limits ?? ProgramTestSupport.Limits;
        bool ok = TractionProgramCompiler.TryCompile(definition, "test://program.json", 1u, hardware,
                                                     out CompiledTractionProgram? program, out string error);
        Check(ok && program != null, $"{label}: compile must succeed (error='{error}')");
    }

    static void ExpectLoadFailure(string? json, string expectedId, string fragment, string label) {
        CompiledTractionProgram? program = ProgramTestSupport.LoadFromText(json, "test://program.json",
            expectedId, out DriveProgramStatus status, out string message);
        Check(program == null && status == DriveProgramStatus.InvalidFallback,
            $"{label}: must report InvalidFallback with no program (status={status})");
        CheckContains(message, fragment, $"{label}: diagnostic names the problem");
    }

    /// <summary>Run a program controller with the fake physical bridge for <paramref name="steps"/> steps.</summary>
    static DriveProgramState Run(ProgramHarness harness, long startStep, int steps, Func<int, DriveProgramInput> input,
                                 List<string?>? stageSequence = null) {
        DriveProgramState state = harness.State;
        for (int i = 0; i < steps; i++) {
            state = harness.Step(input(i));
            if (stageSequence != null &&
                (stageSequence.Count == 0 || !string.Equals(stageSequence[^1], state.StageId,
                                                            StringComparison.Ordinal))) {
                stageSequence.Add(state.StageId);
            }
        }

        return state;
    }

    // ---------------------------------------------------------------------------------------------
    // Loader
    // ---------------------------------------------------------------------------------------------

    static void LoaderCommittedPrograms() {
        CompiledTractionProgram? a = ProgramTestSupport.LoadCommitted("dev_im_program_a",
            out DriveProgramStatus statusA, out string messageA);
        CompiledTractionProgram? b = ProgramTestSupport.LoadCommitted("dev_im_program_b",
            out DriveProgramStatus statusB, out string messageB);

        Check(statusA == DriveProgramStatus.Loaded && a != null, $"program A status Loaded (message='{messageA}')");
        Check(statusB == DriveProgramStatus.Loaded && b != null, $"program B status Loaded (message='{messageB}')");
        if (a == null || b == null) {
            return;
        }

        Check(a.StageCount == 6, $"program A has 6 stages (actual={a.StageCount})");
        Check(b.StageCount == 7, $"program B has 7 stages (actual={b.StageCount})");
        Check(a.Transitions.Length == 6, $"program A compiles 6 transitions (actual={a.Transitions.Length})");
        Check(b.Transitions.Length == 8, $"program B compiles 8 transitions (actual={b.Transitions.Length})");
        Check(a.Branches.Length == 3 && b.Branches.Length == 3, "both programs keep 3 ordered branches");
        Check(a.GetBranch(TractionBranchKind.Motoring).EntryRegions.Length == 3,
            "program A motoring branch has 3 entry regions");
        Check(b.GetBranch(TractionBranchKind.Motoring).EntryRegions.Length == 4,
            $"program B motoring branch has 4 entry regions (> 3, design §10) " +
            $"(actual={b.GetBranch(TractionBranchKind.Motoring).EntryRegions.Length})");
        Check(a.Revision != b.Revision, "program A/B revisions differ (content hash)");
        Check(a.SourcePath.Contains("dev_im_program_a", StringComparison.Ordinal) &&
              b.SourcePath.Contains("dev_im_program_b", StringComparison.Ordinal),
            "compiled programs record their VFS source path");
        CheckContains(messageA, "loaded", "loader message is a non-empty human diagnostic");
        CheckContains(messageB, "loaded", "loader message is a non-empty human diagnostic");

        Check(a.GetBranch(TractionBranchKind.Motoring).Id == "motoring" &&
              a.GetBranch(TractionBranchKind.Regenerating).Id == "regenerating" &&
              a.GetBranch(TractionBranchKind.Coasting).Id == "coasting",
            "branch ids are recorded in the documented order");
        Check(a.FindStageIndex("traction_async") >= 0 && a.FindStageIndex("traction_sync15") >= 0 &&
              a.FindStageIndex("traction_sync9") >= 0 && a.FindStageIndex("regen_async") >= 0 &&
              a.FindStageIndex("regen_sync9") >= 0 && a.FindStageIndex("coast_hold") >= 0,
            "program A stage ids are the documented ones");
        bool acousticMapsPresent = a.Stages.All(stage => !string.IsNullOrEmpty(stage.AcousticMapId));
        Check(acousticMapsPresent, "every compiled stage has a non-empty acoustic map id");

        // Deterministic revision and equal content from the same VFS.
        CompiledTractionProgram? aAgain = ProgramTestSupport.LoadCommitted("dev_im_program_a",
            out _, out _);
        Check(aAgain != null && aAgain.Revision == a.Revision,
            "reloading the same JSON yields the same revision");
    }

    static void LoaderResolveProgramId() {
        string resolved = TractionProgramLoader.ResolveProgramId("dev_im_program_a", null,
            out bool disabled, out string note);
        Check(resolved == "dev_im_program_a" && !disabled && note.Length == 0,
            $"no override keeps the configured id (got '{resolved}', disabled={disabled})");

        resolved = TractionProgramLoader.ResolveProgramId("dev_im_program_a", "dev_im_program_b",
            out disabled, out note);
        Check(resolved == "dev_im_program_b" && !disabled,
            $"override selects program B (got '{resolved}', disabled={disabled})");
        Check(note.Length > 0, "override produces a non-empty diagnostic note");

        resolved = TractionProgramLoader.ResolveProgramId("dev_im_program_a", "  dev_im_program_b  ",
            out disabled, out _);
        Check(resolved == "dev_im_program_b" && !disabled, "override is trimmed");

        foreach (string value in new[] { "legacy", "none", "off", "disabled", "LEGACY" }) {
            resolved = TractionProgramLoader.ResolveProgramId("dev_im_program_a", value,
                out disabled, out note);
            Check(disabled && resolved.Length == 0, $"override '{value}' disables the program");
            Check(note.Length > 0, $"override '{value}' produces a disabling note");
        }

        resolved = TractionProgramLoader.ResolveProgramId(null, null, out disabled, out _);
        Check(resolved.Length == 0 && !disabled, "no configured id and no override resolves empty");
        Check(TractionProgramLoader.VfsPathFor("dev_im_program_a") ==
              "powertrain/drive_programs/dev_im_program_a.json",
            "VFS path helper uses the documented directory");
        Check(TractionProgramLoader.DirectoryVfsPath == "powertrain/drive_programs",
            "VFS directory constant is the documented one");
    }

    static void LoaderRejectsInvalidIds() {
        var throwing = new ProgramThrowingVfs();
        string[] invalidIds = { "../x", "/abs", "C:\\x", "a/b", "a\\b", "a..b", "a b", ".hidden" };
        foreach (string id in invalidIds) {
            CompiledTractionProgram? program = TractionProgramLoader.Load(throwing, id,
                ProgramTestSupport.Limits, out DriveProgramStatus status, out string message);
            Check(program == null && status == DriveProgramStatus.InvalidFallback,
                $"invalid id '{id}' is rejected as InvalidFallback (status={status})");
            CheckContains(message, "invalid drive program id", $"invalid id '{id}' diagnostic");
        }

        Check(throwing.AccessCount == 0,
            $"invalid ids are rejected before any VFS access (accesses={throwing.AccessCount})");
        Check(!TractionProgramIdentifier.IsValid("../x") && !TractionProgramIdentifier.IsValid("/abs") &&
              !TractionProgramIdentifier.IsValid("C:\\x") && !TractionProgramIdentifier.IsValid("") &&
              !TractionProgramIdentifier.IsValid("a/b") && !TractionProgramIdentifier.IsValid("a..b"),
            "identifier validation rejects traversal/absolute/path ids");
        Check(TractionProgramIdentifier.IsValid("dev_im_program_a") &&
              TractionProgramIdentifier.IsValid("a.b-c_1"),
            "identifier validation accepts the documented restricted id charset");

        foreach (string? id in new[] { null, "", "   " }) {
            CompiledTractionProgram? program = TractionProgramLoader.Load(throwing, id,
                ProgramTestSupport.Limits, out DriveProgramStatus status, out string message);
            Check(program == null && status == DriveProgramStatus.Legacy,
                $"empty id '{id ?? "<null>"}' is the Legacy (no program) path, not an error");
            CheckContains(message, "legacy", "empty id message mentions the legacy path");
        }

        Check(throwing.AccessCount == 0, "empty/null ids also perform no VFS access");
    }

    static void LoaderFailureStatus() {
        DirectoryFs? vfs = ProgramTestSupport.OpenConfigVfs();
        Check(vfs != null, "repository config VFS is available");
        if (vfs == null) {
            return;
        }

        CompiledTractionProgram? missing = TractionProgramLoader.Load(vfs, "no_such_program_xyz",
            ProgramTestSupport.Limits, out DriveProgramStatus missingStatus, out string missingMessage);
        Check(missing == null && missingStatus == DriveProgramStatus.InvalidFallback,
            $"missing program file reports InvalidFallback (status={missingStatus})");
        CheckContains(missingMessage, "not found", "missing program diagnostic names the missing file");

        CompiledTractionProgram? noVfs = TractionProgramLoader.Load(null, "dev_im_program_a",
            ProgramTestSupport.Limits, out DriveProgramStatus noVfsStatus, out string noVfsMessage);
        Check(noVfs == null && noVfsStatus == DriveProgramStatus.InvalidFallback,
            $"no VFS reports InvalidFallback (status={noVfsStatus})");
        CheckContains(noVfsMessage, "no VFS", "no-VFS diagnostic is explicit");

        CompiledTractionProgram? nullVfs = TractionProgramLoader.Load(NullVfs.Instance, "dev_im_program_a",
            ProgramTestSupport.Limits, out DriveProgramStatus nullVfsStatus, out _);
        Check(nullVfs == null && nullVfsStatus == DriveProgramStatus.InvalidFallback,
            "NullVfs reports InvalidFallback without claiming the program loaded");

        string textA = ProgramTestSupport.ReadCommittedProgramText("dev_im_program_a") ?? "";
        Check(textA.Length > 0, "committed program A JSON readable through the config VFS");

        CompiledTractionProgram? mismatch = ProgramTestSupport.LoadFromText(textA, "test/a.json",
            "dev_im_program_b", out DriveProgramStatus mismatchStatus, out string mismatchMessage);
        Check(mismatch == null && mismatchStatus == DriveProgramStatus.InvalidFallback,
            "id mismatch is a hard configuration error");
        CheckContains(mismatchMessage, "does not match", "id mismatch diagnostic is explicit");

        CompiledTractionProgram? empty = ProgramTestSupport.LoadFromText("   ", "test/a.json",
            null, out DriveProgramStatus emptyStatus, out string emptyMessage);
        Check(empty == null && emptyStatus == DriveProgramStatus.InvalidFallback,
            "empty JSON reports InvalidFallback");
        CheckContains(emptyMessage, "empty", "empty JSON diagnostic");

        string oversized = new string('x', TractionProgramLoader.MaxProgramBytes + 1);
        CompiledTractionProgram? tooBig = ProgramTestSupport.LoadFromText(oversized, "test/a.json",
            null, out DriveProgramStatus tooBigStatus, out string tooBigMessage);
        Check(tooBig == null && tooBigStatus == DriveProgramStatus.InvalidFallback,
            $"oversized program (> {TractionProgramLoader.MaxProgramBytes} bytes) is rejected");
        CheckContains(tooBigMessage, "byte limit", "oversized program diagnostic mentions the byte limit");

        CompiledTractionProgram? badJson = ProgramTestSupport.LoadFromText("{ not json", "test/a.json",
            null, out DriveProgramStatus badJsonStatus, out string badJsonMessage);
        Check(badJson == null && badJsonStatus == DriveProgramStatus.InvalidFallback,
            "invalid JSON reports InvalidFallback");
        CheckContains(badJsonMessage, "invalid JSON", "invalid JSON diagnostic");

        CompiledTractionProgram? loaded = ProgramTestSupport.LoadFromText(textA,
            TractionProgramLoader.VfsPathFor("dev_im_program_a"), "dev_im_program_a",
            out DriveProgramStatus loadedStatus, out string loadedMessage);
        Check(loaded != null && loadedStatus == DriveProgramStatus.Loaded,
            $"LoadFromText loads committed program A (message='{loadedMessage}')");
        Check(loaded != null && loaded.Revision == Fnv1a(textA),
            "loader revision equals the documented FNV-1a of the JSON text");
    }

    static void LoaderJsonCapabilityRejection() {
        string textA = ProgramTestSupport.ReadCommittedProgramText("dev_im_program_a") ?? "";
        Check(textA.Length > 0, "program A text available for parser mutation tests");
        if (textA.Length == 0) {
            return;
        }

        (string Original, string Replacement, string Fragment, string Label)[] mutations = {
            ("\"waveform_family\": \"legacy_average_pwm\"", "\"waveform_family\": \"spwm\"",
                "waveform_family", "SPWM waveform family"),
            ("\"waveform_family\": \"legacy_average_pwm\"", "\"waveform_family\": \"svpwm\"",
                "waveform_family", "SVPWM waveform family"),
            ("\"modulation_region\": \"linear\"", "\"modulation_region\": \"overmodulation\"",
                "modulation_region", "overmodulation region"),
            ("\"modulation_region\": \"linear\"", "\"modulation_region\": \"six_step\"",
                "modulation_region", "six-step region"),
            ("\"control_strategy\": \"legacy_average_vf\"", "\"control_strategy\": \"fov\"",
                "control_strategy", "FOV control strategy"),
            ("\"idle_policy\": \"legacy_excitation\"", "\"idle_policy\": \"disabled\"",
                "idle_policy", "disabled idle policy"),
            ("\"schema_version\": 1", "\"schema_version\": 3",
                "schema_version", "unsupported schema version"),
            ("\"relation\": \"synchronous\"", "\"relation\": \"three_level\"",
                "unsupported carrier relation", "unsupported carrier relation"),
            ("\"law\": \"curve\"", "\"law\": \"spread_spectrum\"",
                "unsupported carrier law", "unsupported carrier law"),
            ("\"transition\": \"synchronize\"", "\"transition\": \"magic\"",
                "unsupported transition kind", "unsupported transition kind"),
            ("\"coasting\": {", "\"cruising\": {",
                "unknown branch", "unknown branch name"),
            ("\"when\": { \"electrical_hz_gte\": 160 }", "\"when\": { \"electrical_hz_gte\": 160, \"load01_gte\": 1.5 }",
                "load01_gte", "load guard above 1"),
            ("\"when\": { \"electrical_hz_gte\": 160 }, ", "",
                "transitions[0].when", "missing guard object"),
        };

        foreach ((string original, string replacement, string fragment, string label) in mutations) {
            Check(textA.Contains(original, StringComparison.Ordinal),
                $"mutation target present for {label}");
            string mutated = textA.Replace(original, replacement, StringComparison.Ordinal);
            ExpectLoadFailure(mutated, null, fragment, label);
        }

        // An unsupported capability must never be accepted just because the field deserializes.
        string svpwmText = textA.Replace("\"waveform_family\": \"legacy_average_pwm\"",
            "\"waveform_family\": \"svpwm\"", StringComparison.Ordinal);
        CompiledTractionProgram? rejected = ProgramTestSupport.LoadFromText(svpwmText, "test/a.json",
            null, out DriveProgramStatus rejectedStatus, out _);
        Check(rejected == null && rejectedStatus == DriveProgramStatus.InvalidFallback,
            "unsupported waveform family yields no compiled program (no silent downgrade)");
    }

    static uint Fnv1a(string text) {
        uint hash = 2166136261u;
        foreach (char c in text) {
            hash ^= c;
            hash *= 16777619u;
        }

        return hash;
    }

    // ---------------------------------------------------------------------------------------------
    // Compiler validation
    // ---------------------------------------------------------------------------------------------

    static void CompilerReferenceValidation() {
        ExpectCompileSuccess(ProgramTestSupport.BaseDefinition(), "base fixture program");

        TractionProgramDefinition duplicateStage = ProgramTestSupport.BaseDefinition();
        duplicateStage.Stages.Add(ProgramTestSupport.AsyncFixed("traction_low", 2200f));
        ExpectCompileFailure(duplicateStage, "duplicate stage id", "duplicate stage id");

        TractionProgramDefinition duplicateCurve = ProgramTestSupport.BaseDefinition();
        duplicateCurve.Curves.Add(ProgramTestSupport.CurveDefinition("async_curve", (0f, 2000f), (10f, 2200f)));
        ExpectCompileFailure(duplicateCurve, "duplicate curve id", "duplicate curve id");

        TractionProgramDefinition unknownCurve = ProgramTestSupport.BaseDefinition();
        unknownCurve.Stages[1].Carrier.Curve = "missing_curve";
        ExpectCompileFailure(unknownCurve, "unknown curve", "unknown curve reference");

        TractionProgramDefinition unknownEntryStage = ProgramTestSupport.BaseDefinition();
        unknownEntryStage.Branches[0].EntryRegions[0] = ProgramTestSupport.Entry(0f, 100f, "missing_stage");
        ExpectCompileFailure(unknownEntryStage, "unknown stage", "unknown entry-region stage");

        TractionProgramDefinition unknownTransitionStage = ProgramTestSupport.BaseDefinition();
        unknownTransitionStage.Branches[0].Transitions[0].From = "missing_stage";
        ExpectCompileFailure(unknownTransitionStage, "unknown stage", "unknown transition source");

        TractionProgramDefinition unknownTarget = ProgramTestSupport.BaseDefinition();
        unknownTarget.Branches[0].Transitions[0].To = "missing_stage";
        ExpectCompileFailure(unknownTarget, "unknown stage", "unknown transition target");

        TractionProgramDefinition selfTransition = ProgramTestSupport.BaseDefinition();
        selfTransition.Branches[0].Transitions[0].To = "traction_low";
        ExpectCompileFailure(selfTransition, "from and to must be different", "self transition");

        TractionProgramDefinition duplicateBranch = ProgramTestSupport.BaseDefinition();
        duplicateBranch.Branches.Add(ProgramTestSupport.Branch(TractionBranchKind.Motoring,
            new[] { ProgramTestSupport.Entry(0f, float.PositiveInfinity, "traction_low") }));
        ExpectCompileFailure(duplicateBranch, "duplicate branch kind", "duplicate branch kind");

        TractionProgramDefinition missingBranch = ProgramTestSupport.BaseDefinition();
        missingBranch.Branches.RemoveAt(2);
        ExpectCompileFailure(missingBranch, "missing required branch", "missing branch");

        TractionProgramDefinition invalidStageId = ProgramTestSupport.BaseDefinition();
        invalidStageId.Stages[0].Id = "bad stage!";
        ExpectCompileFailure(invalidStageId, "not a valid stage id", "invalid stage id");

        TractionProgramDefinition invalidAcousticMap = ProgramTestSupport.BaseDefinition();
        invalidAcousticMap.Stages[0].AcousticMap = "bad/map";
        ExpectCompileFailure(invalidAcousticMap, "acoustic map", "invalid acoustic map id");
    }

    static void CompilerEntryRegions() {
        TractionProgramDefinition gap = ProgramTestSupport.BaseDefinition();
        ProgramTestSupport.SetMotoring(gap, new[] {
            ProgramTestSupport.Entry(0f, 100f, "traction_low"),
            ProgramTestSupport.Entry(110f, float.PositiveInfinity, "traction_mid"),
        }, gap.Branches[0].Transitions);
        ExpectCompileFailure(gap, "no gap/overlap", "entry gap");

        TractionProgramDefinition overlap = ProgramTestSupport.BaseDefinition();
        ProgramTestSupport.SetMotoring(overlap, new[] {
            ProgramTestSupport.Entry(0f, 120f, "traction_low"),
            ProgramTestSupport.Entry(100f, float.PositiveInfinity, "traction_mid"),
        }, overlap.Branches[0].Transitions);
        ExpectCompileFailure(overlap, "no gap/overlap", "entry overlap");

        TractionProgramDefinition holeAtStart = ProgramTestSupport.BaseDefinition();
        ProgramTestSupport.SetMotoring(holeAtStart, new[] {
            ProgramTestSupport.Entry(10f, 100f, "traction_low"),
            ProgramTestSupport.Entry(100f, float.PositiveInfinity, "traction_mid"),
        }, holeAtStart.Branches[0].Transitions);
        ExpectCompileFailure(holeAtStart, "no gap/overlap", "hole at start of the domain");

        TractionProgramDefinition noInfinity = ProgramTestSupport.BaseDefinition();
        ProgramTestSupport.SetMotoring(noInfinity, new[] {
            ProgramTestSupport.Entry(0f, 100f, "traction_low"),
            ProgramTestSupport.Entry(100f, 200f, "traction_mid"),
        }, noInfinity.Branches[0].Transitions);
        ExpectCompileFailure(noInfinity, "last region must have a null/+inf upper bound",
            "missing +inf upper bound");

        TractionProgramDefinition negativeMin = ProgramTestSupport.BaseDefinition();
        ProgramTestSupport.SetMotoring(negativeMin, new[] {
            ProgramTestSupport.Entry(-1f, 100f, "traction_low"),
            ProgramTestSupport.Entry(100f, float.PositiveInfinity, "traction_mid"),
        }, negativeMin.Branches[0].Transitions);
        ExpectCompileFailure(negativeMin, "must be finite and >= 0", "negative entry region lower bound");

        TractionProgramDefinition emptyRegions = ProgramTestSupport.BaseDefinition();
        ProgramTestSupport.SetMotoring(emptyRegions,
            Array.Empty<TractionEntryRegionDefinition>(), emptyRegions.Branches[0].Transitions);
        ExpectCompileFailure(emptyRegions, "entry_regions", "no entry regions");

        TractionProgramDefinition wrongDomain = ProgramTestSupport.BaseDefinition();
        ProgramTestSupport.SetBranches(wrongDomain,
            ProgramTestSupport.Branch(TractionBranchKind.Motoring,
                new[] {
                    ProgramTestSupport.Entry(0f, 50f, "traction_low"),
                    ProgramTestSupport.Entry(50f, float.PositiveInfinity, "traction_low"),
                }, wrongDomain.Branches[0].Transitions),
            ProgramTestSupport.Branch(TractionBranchKind.Regenerating,
                new[] { ProgramTestSupport.Entry(0f, 50f, "regen_low") }),
            ProgramTestSupport.Branch(TractionBranchKind.Coasting,
                new[] { ProgramTestSupport.Entry(0f, float.PositiveInfinity, "coast_hold") }));
        ExpectCompileFailure(wrongDomain, "last region must have a null/+inf upper bound",
            "regenerating branch without coverage up to +inf");
    }

    static void CompilerPriority() {
        TractionProgramDefinition duplicatePriority = ProgramTestSupport.BaseDefinition();
        ProgramTestSupport.SetMotoring(duplicatePriority, duplicatePriority.Branches[0].EntryRegions,
            new[] {
                ProgramTestSupport.Transition("traction_low", "traction_mid", 1, electricalHzGte: 100f),
                ProgramTestSupport.Transition("traction_low", "regen_low", 1, electricalHzGte: 200f),
            });
        ExpectCompileFailure(duplicatePriority, "priorities must be unique per source stage",
            "duplicate priority from one source");

        // Different transitions from the same source with distinct priorities must be accepted
        // (program A itself has sync15 with priority 1 down + priority 2 up).
        TractionProgramDefinition distinctPriorities = ProgramTestSupport.BaseDefinition();
        ProgramTestSupport.SetMotoring(distinctPriorities, distinctPriorities.Branches[0].EntryRegions,
            new[] {
                ProgramTestSupport.Transition("traction_low", "traction_mid", 1, electricalHzGte: 100f),
                ProgramTestSupport.Transition("traction_low", "traction_high", 2, electricalHzGte: 160f),
                ProgramTestSupport.Transition("traction_mid", "traction_low", 1, electricalHzLte: 90f),
            });
        ExpectCompileSuccess(distinctPriorities, "distinct priorities from one source");

        TractionProgramDefinition zeroPriority = ProgramTestSupport.BaseDefinition();
        ProgramTestSupport.SetMotoring(zeroPriority, zeroPriority.Branches[0].EntryRegions,
            new[] { ProgramTestSupport.Transition("traction_low", "traction_mid", 0, electricalHzGte: 100f) });
        ExpectCompileFailure(zeroPriority, "priority", "priority below 1");

        TractionProgramDefinition hugePriority = ProgramTestSupport.BaseDefinition();
        ProgramTestSupport.SetMotoring(hugePriority, hugePriority.Branches[0].EntryRegions,
            new[] { ProgramTestSupport.Transition("traction_low", "traction_mid", 1001, electricalHzGte: 100f) });
        ExpectCompileFailure(hugePriority, "priority", "priority above 1000");
    }

    static void CompilerGuardValidation() {
        TractionProgramDefinition emptyGuard = ProgramTestSupport.BaseDefinition();
        emptyGuard.Branches[0].Transitions[0].When = new TractionGuardDefinition();
        ExpectCompileFailure(emptyGuard, "typed AND guard is required", "missing when guard");

        TractionProgramDefinition ordered = ProgramTestSupport.BaseDefinition();
        ordered.Branches[0].Transitions[0].When = new TractionGuardDefinition {
            ElectricalHzGte = 200f,
            ElectricalHzLte = 100f,
        };
        ExpectCompileFailure(ordered, "electrical_hz_gte must be <= electrical_hz_lte",
            "electrical guard bounds out of order");

        TractionProgramDefinition rpmOrdered = ProgramTestSupport.BaseDefinition();
        rpmOrdered.Branches[0].Transitions[0].When = new TractionGuardDefinition {
            AbsRpmGte = 2000f,
            AbsRpmLte = 1000f,
        };
        ExpectCompileFailure(rpmOrdered, "abs_rpm_gte must be <= abs_rpm_lte", "rpm guard bounds out of order");

        TractionProgramDefinition loadOrdered = ProgramTestSupport.BaseDefinition();
        loadOrdered.Branches[0].Transitions[0].When = new TractionGuardDefinition {
            Load01Gte = 0.9f,
            Load01Lte = 0.1f,
        };
        ExpectCompileFailure(loadOrdered, "load01_gte must be <= load01_lte", "load guard bounds out of order");

        TractionProgramDefinition negativeBound = ProgramTestSupport.BaseDefinition();
        negativeBound.Branches[0].Transitions[0].When = new TractionGuardDefinition { ElectricalHzGte = -5f };
        ExpectCompileFailure(negativeBound, "must be finite and >= 0", "negative guard bound");

        TractionProgramDefinition validGuard = ProgramTestSupport.BaseDefinition();
        validGuard.Branches[0].Transitions[0].When = new TractionGuardDefinition {
            ElectricalHzGte = 100f,
            ElectricalHzLte = 200f,
            AbsRpmGte = 500f,
            Load01Lte = 0.8f,
        };
        ExpectCompileSuccess(validGuard, "valid typed-AND guard");
    }

    static void CompilerCapabilityValidation() {
        (Action<TractionProgramDefinition> Mutate, string Fragment, string Label)[] cases = {
            (d => d.ControlStrategy = MotorControlStrategy.LegacyAverageVf + 1, "control_strategy",
                "unsupported control strategy"),
            (d => d.WaveformFamily = MotorWaveformFamily.Spwm, "waveform_family", "SPWM"),
            (d => d.WaveformFamily = MotorWaveformFamily.Svpwm, "waveform_family", "SVPWM"),
            (d => d.WaveformFamily = MotorWaveformFamily.Dpwm, "waveform_family", "DPWM"),
            (d => d.WaveformFamily = MotorWaveformFamily.SixStep, "waveform_family", "six-step"),
            (d => d.ModulationRegion = MotorModulationRegion.Overmodulation, "modulation_region",
                "overmodulation"),
            (d => d.ModulationRegion = MotorModulationRegion.SixStep, "modulation_region", "six-step"),
            (d => d.IdlePolicy = MotorIdlePolicy.Disabled, "idle_policy", "disabled idle policy"),
            (d => d.SchemaVersion = 3, "schema_version", "unsupported schema version"),
            (d => d.Id = "../bad", "not a valid restricted program id", "invalid program id"),
        };

        foreach ((Action<TractionProgramDefinition> mutate, string fragment, string label) in cases) {
            TractionProgramDefinition definition = ProgramTestSupport.BaseDefinition();
            mutate(definition);
            ExpectCompileFailure(definition, fragment, label);
        }
    }

    static void CompilerSyncFallback() {
        TractionProgramDefinition syncNoFallback = ProgramTestSupport.BaseDefinition();
        syncNoFallback.FallbackStage = "";
        ProgramTestSupport.SetMotoring(syncNoFallback, syncNoFallback.Branches[0].EntryRegions,
            new[] {
                ProgramTestSupport.Transition("traction_low", "traction_high", 1, electricalHzGte: 100f,
                    kind: TractionTransitionKind.CarrierChange),
            });
        ExpectCompileFailure(syncNoFallback, "require an asynchronous fallback stage",
            "sync without async fallback");

        TractionProgramDefinition syncFallback = ProgramTestSupport.BaseDefinition();
        syncFallback.FallbackStage = "traction_high";
        ExpectCompileFailure(syncFallback, "fallback must be an asynchronous stage", "sync fallback stage");

        TractionProgramDefinition unknownFallback = ProgramTestSupport.BaseDefinition();
        unknownFallback.FallbackStage = "nope";
        ExpectCompileFailure(unknownFallback, "unknown stage", "unknown fallback stage");

        TractionProgramDefinition asyncNoFallback = ProgramTestSupport.BaseDefinition();
        asyncNoFallback.Stages.RemoveAll(stage => stage.Carrier.Relation == MotorCarrierRelation.Synchronous);
        asyncNoFallback.FallbackStage = "";
        ExpectCompileSuccess(asyncNoFallback, "async-only program without a fallback stage");

        TractionProgramDefinition syncEntry = ProgramTestSupport.BaseDefinition();
        ProgramTestSupport.SetMotoring(syncEntry, new[] {
            ProgramTestSupport.Entry(0f, 100f, "traction_low"),
            ProgramTestSupport.Entry(100f, 140f, "traction_mid"),
            ProgramTestSupport.Entry(140f, float.PositiveInfinity, "traction_high"),
        });
        ExpectCompileSuccess(syncEntry, "sync entry with async fallback");

        TractionProgramDefinition syncSource = ProgramTestSupport.BaseDefinition();
        ProgramTestSupport.SetMotoring(syncSource, new[] {
            ProgramTestSupport.Entry(0f, 100f, "traction_low"),
            ProgramTestSupport.Entry(100f, float.PositiveInfinity, "traction_high"),
        }, new[] {
            ProgramTestSupport.Transition("traction_high", "traction_mid", 1, electricalHzLte: 80f,
                kind: TractionTransitionKind.Synchronize),
        });
        ExpectCompileFailure(syncSource, "'synchronize' requires an async source and a synchronous target",
            "attempt to synchronize from a sync source");
    }

    static void CompilerHardwareLimits() {
        TractionProgramDefinition fixedOutside = ProgramTestSupport.BaseDefinition();
        fixedOutside.Stages[0] = ProgramTestSupport.AsyncFixed("traction_low", 6500f);
        ProgramTestSupport.SetSimpleBranches(fixedOutside, "traction_low");
        fixedOutside.Stages.RemoveAll(stage => stage.Id is "traction_mid" or "traction_high");
        ExpectCompileFailure(fixedOutside, "outside the hardware carrier range",
            "fixed carrier above the hardware range");

        bool ok = ProgramTestSupport.TryCompile(fixedOutside, new TractionProgramHardwareLimits(2000f, 7000f, 140f, 4),
                                                out CompiledTractionProgram? wideProgram, out string wideError);
        Check(ok && wideProgram != null, $"fixed carrier inside a wider hardware range compiles (error='{wideError}')");

        bool unspecified = ProgramTestSupport.TryCompile(fixedOutside, TractionProgramHardwareLimits.Unspecified,
                                                         out CompiledTractionProgram? unspecifiedProgram,
                                                         out string unspecifiedError);
        Check(unspecified && unspecifiedProgram != null,
            $"unspecified hardware limits skip static range checks (error='{unspecifiedError}')");

        TractionProgramDefinition piecewiseOutside = ProgramTestSupport.BaseDefinition();
        piecewiseOutside.Stages[0] = ProgramTestSupport.AsyncPiecewise("traction_low", 4f,
            new[] {
                new TractionCarrierSegmentDefinition(50f, 1800f),
                new TractionCarrierSegmentDefinition(1000f, 5000f),
            });
        ProgramTestSupport.SetSimpleBranches(piecewiseOutside, "traction_low");
        piecewiseOutside.Stages.RemoveAll(stage => stage.Id is "traction_mid" or "traction_high");
        ExpectCompileFailure(piecewiseOutside, "segments[0].carrier_hz: 1800",
            "piecewise carrier below the hardware range");

        TractionProgramDefinition syncEntryOutside = ProgramTestSupport.BaseDefinition();
        syncEntryOutside.FallbackStage = "traction_mid";
        ProgramTestSupport.SetSimpleBranches(syncEntryOutside, "traction_high");
        ExpectCompileFailure(syncEntryOutside, "synchronous entry", "sync entry region outside the carrier range");

        TractionProgramDefinition syncTransitionOutside = ProgramTestSupport.BaseDefinition();
        ProgramTestSupport.SetMotoring(syncTransitionOutside, syncTransitionOutside.Branches[0].EntryRegions,
            new[] {
                ProgramTestSupport.Transition("traction_low", "traction_high", 1, electricalHzGte: 50f,
                    kind: TractionTransitionKind.Synchronize),
            });
        ExpectCompileFailure(syncTransitionOutside, "outside the hardware carrier range",
            "sync transition threshold outside the carrier range");
    }

    static void CompilerLoopAndHysteresis() {
        TractionProgramDefinition zeroLoop = ProgramTestSupport.BaseDefinition();
        ProgramTestSupport.SetSimpleBranches(zeroLoop, "traction_low", motoringTransitions: new[] {
            ProgramTestSupport.Transition("traction_low", "traction_mid", 1, electricalHzGte: 100f),
            ProgramTestSupport.Transition("traction_mid", "traction_low", 1, electricalHzLte: 200f),
        });
        zeroLoop.Stages[0].MinHoldSeconds = 0f;
        zeroLoop.Stages[1].MinHoldSeconds = 0f;
        ExpectCompileFailure(zeroLoop, "overlapping guards with zero hold and zero residency",
            "reciprocal zero-hold loop with overlapping guards");

        TractionProgramDefinition hysteresisLoop = ProgramTestSupport.BaseDefinition();
        ProgramTestSupport.SetSimpleBranches(hysteresisLoop, "traction_low", motoringTransitions: new[] {
            ProgramTestSupport.Transition("traction_low", "traction_mid", 1, electricalHzGte: 160f),
            ProgramTestSupport.Transition("traction_mid", "traction_low", 1, electricalHzLte: 150f),
        });
        ExpectCompileSuccess(hysteresisLoop, "legitimate hysteresis loop with disjoint guards");

        TractionProgramDefinition heldLoop = ProgramTestSupport.BaseDefinition();
        ProgramTestSupport.SetSimpleBranches(heldLoop, "traction_low", motoringTransitions: new[] {
            ProgramTestSupport.Transition("traction_low", "traction_mid", 1, electricalHzGte: 100f,
                guardHoldSeconds: 0.2f),
            ProgramTestSupport.Transition("traction_mid", "traction_low", 1, electricalHzLte: 200f),
        });
        ExpectCompileSuccess(heldLoop, "overlapping guard loop made safe by a hold time");

        TractionProgramDefinition residencyLoop = ProgramTestSupport.BaseDefinition();
        residencyLoop.Stages[0].MinHoldSeconds = 0.15f;
        ProgramTestSupport.SetSimpleBranches(residencyLoop, "traction_low", motoringTransitions: new[] {
            ProgramTestSupport.Transition("traction_low", "traction_mid", 1, electricalHzGte: 100f),
            ProgramTestSupport.Transition("traction_mid", "traction_low", 1, electricalHzLte: 200f),
        });
        ExpectCompileSuccess(residencyLoop, "overlapping guard loop made safe by stage residency");
    }

    static void CompilerNumericValidation() {
        (Action<TractionProgramDefinition> Mutate, string Fragment, string Label)[] cases = {
            (d => d.Stages[0].MinHoldSeconds = -1f, "min_hold_seconds", "negative min hold"),
            (d => d.AudioTransitionSeconds = float.NaN, "audio_transition_seconds", "NaN audio transition"),
            (d => d.AudioTransitionSeconds = 5f, "audio_transition_seconds", "audio transition above max"),
            (d => d.Synchronization.CaptureTimeoutSeconds = 0f, "capture_timeout_seconds", "zero capture timeout"),
            (d => d.Synchronization.FrequencyRatioTolerance = -0.1f, "frequency_ratio_tolerance",
                "negative frequency ratio tolerance"),
            (d => d.Synchronization.FrequencyRatioTolerance = 0.9f, "frequency_ratio_tolerance",
                "frequency ratio tolerance above max"),
            (d => d.Stages[2].Carrier.PulseRatio = 1f, "pulse_ratio", "pulse ratio below 2"),
            (d => d.Stages[2].Carrier.PulseRatio = 3000f, "pulse_ratio", "pulse ratio above 2000"),
            (d => d.Stages[0].Carrier.FrequencyHz = -1f, "frequency_hz", "negative fixed carrier"),
            (d => d.Stages[0].Carrier.FrequencyHz = float.PositiveInfinity, "frequency_hz",
                "non-finite fixed carrier"),
            (d => d.Curves[0].Points[1] = new TractionCurvePoint(0f, 3000f), "strictly ascending",
                "non-ascending curve x"),
            (d => d.Curves[0].Points.Clear(), "2..64 points", "curve with too few points"),
            (d => d.Curves[0].Points[0] = new TractionCurvePoint(0f, -5f), "finite and >= 0",
                "negative curve y"),
            (d => d.Curves[0].Interpolation = "cubic", "interpolation", "unsupported interpolation"),
            (d => d.Curves[0].Input = "rpm", "input", "unsupported curve input"),
            (d => d.Curves[0].OutputUnit = "rpm", "output_unit", "unsupported curve output unit"),
            (d => d.Stages[0].Carrier.Relation = MotorCarrierRelation.NotApplicable, "relation",
                "not-applicable stage relation"),
        };

        foreach ((Action<TractionProgramDefinition> mutate, string fragment, string label) in cases) {
            TractionProgramDefinition definition = ProgramTestSupport.BaseDefinition();
            mutate(definition);
            ExpectCompileFailure(definition, fragment, label);
        }

        // Hostile stages: synchronous stage with a law must be rejected (pulse ratio is the target).
        TractionProgramDefinition syncWithLaw = ProgramTestSupport.BaseDefinition();
        syncWithLaw.Stages[2].Carrier.Law = MotorCarrierLaw.Fixed;
        ExpectCompileFailure(syncWithLaw, "synchronous stages use pulse_ratio", "sync stage with a carrier law");

        // Piecewise segments: non-ascending edges and out-of-range carrier values.
        TractionProgramDefinition badSegments = ProgramTestSupport.BaseDefinition();
        badSegments.Stages[1] = ProgramTestSupport.AsyncPiecewise("traction_mid", 4f,
            new[] {
                new TractionCarrierSegmentDefinition(100f, 2400f),
                new TractionCarrierSegmentDefinition(100f, 3000f),
            });
        ExpectCompileFailure(badSegments, "strictly ascending", "non-ascending piecewise edges");

        TractionProgramDefinition negativeHysteresis = ProgramTestSupport.BaseDefinition();
        negativeHysteresis.Stages[1] = ProgramTestSupport.AsyncPiecewise("traction_mid", -1f,
            new[] { new TractionCarrierSegmentDefinition(1000f, 3000f) });
        ExpectCompileFailure(negativeHysteresis, "hysteresis_hz", "negative carrier hysteresis");
    }

    static void CompilerBoundedConfig() {
        TractionProgramDefinition tooManyStages = ProgramTestSupport.BaseDefinition();
        for (int i = 0; i < TractionProgramLimits.MaxStages; i++) {
            tooManyStages.Stages.Add(ProgramTestSupport.AsyncFixed($"extra_{i}", 2400f));
        }

        ExpectCompileFailure(tooManyStages, "at most 64 stages", "too many stages");

        TractionProgramDefinition tooManyCurves = ProgramTestSupport.BaseDefinition();
        for (int i = 0; i < TractionProgramLimits.MaxCurves; i++) {
            tooManyCurves.Curves.Add(ProgramTestSupport.CurveDefinition($"curve_{i}", (0f, 2000f), (10f, 2100f)));
        }

        ExpectCompileFailure(tooManyCurves, "at most 16 curves", "too many curves");
        Check(TractionProgramLimits.MaxStages == 64 && TractionProgramLimits.MaxCurves == 16,
            "documented program limits are the compiled ones");
    }

    // ---------------------------------------------------------------------------------------------
    // Controller
    // ---------------------------------------------------------------------------------------------

    static void ControllerInitEntry() {
        CompiledTractionProgram a = RequireProgramA();
        var harness = new ProgramHarness(a);
        DriveProgramState state = harness.Step(ProgramTestSupport.InputForHz(0, 0f, driveNm: 500f, load01: 0.3f));
        Check(state.StageId == "traction_async", $"0 Hz dispatches the low async stage (actual={state.StageId})");
        Check(state.BranchIndex == 0 && state.BranchId == "motoring", "initial dispatch selects the motoring branch");
        Check(harness.Controller.IsInitialized, "controller is initialized after the first enabled step");
        Check(state.TransitionKind == TractionTransitionKind.Initialize,
            $"initial transition kind Initialize (actual={state.TransitionKind})");
        Check(state.TransitionReason == TractionTransitionReason.InitialEntry,
            $"initial transition reason InitialEntry (actual={state.TransitionReason})");
        Check(harness.Events.Count == 1 && harness.Events[0].FromStageId == null &&
              harness.Events[0].ToStageId == "traction_async",
            "first transition-log entry records the initial stage entry");
        Check(harness.Command.Active && harness.Command.CarrierRelation == MotorCarrierRelation.Asynchronous &&
              harness.Command.CarrierLaw == MotorCarrierLaw.Curve,
            "initial command publishes the async curve relation/law");
        CheckNear(harness.Command.RequestedCarrierHz, 2000f, 1e-3f,
            "async curve carrier starts at its first point");
        CheckNear(harness.Command.AudioTransitionSeconds, 0.08f, 1e-4f,
            "command carries the program audio transition time");

        var fast = new ProgramHarness(a);
        state = fast.Step(ProgramTestSupport.InputForHz(0, 300f, driveNm: 500f));
        Check(state.StageId == "traction_sync9",
            $"300 Hz entry dispatches sync9 directly, no intermediate stages (actual={state.StageId})");
        Check(fast.Events.Count == 1 && fast.Events[0].ToStageId == "traction_sync9",
            "high-speed entry produces one dispatch, not a walk through the low stages");
        Check(fast.Command.CarrierRelation == MotorCarrierRelation.Synchronous &&
              MathF.Abs(fast.Command.PulseRatio - 9f) < 1e-4f,
            "sync9 command publishes pulse ratio 9");
        CheckNear(fast.Command.RequestedCarrierHz, 2700f, 1e-3f, "sync9 requested carrier is q·f_e");

        CompiledTractionProgram b = RequireProgramB();
        var bHarness = new ProgramHarness(b);
        state = bHarness.Step(ProgramTestSupport.InputForHz(0, 100f, driveNm: 500f));
        Check(state.StageId == "b_traction_async_mid",
            $"program B 100 Hz entry dispatches its mid async stage (actual={state.StageId})");
        CheckNear(bHarness.Command.RequestedCarrierHz, 3080f, 1e-2f,
            "program B mid async stage evaluates its curve at the entry frequency");
    }

    static void ControllerBranchSelection() {
        CompiledTractionProgram a = RequireProgramA();
        ProgramHarness harness = new(a);
        DriveProgramState state = harness.Step(ProgramTestSupport.InputForHz(0, 100f, driveNm: 500f));
        Check(state.BranchId == "motoring" && state.OperatingMode == ElectricOperatingMode.Motoring,
            "drive request selects the motoring branch/mode");
        Check(harness.Command.StageIndex == a.FindStageIndex("traction_async"), "motoring stage is the async stage");

        harness = new ProgramHarness(a);
        state = harness.Step(ProgramTestSupport.InputForHz(0, 100f, regenNm: 500f, brakePedal01: 0.5f));
        Check(state.BranchId == "regenerating" && state.StageId == "regen_async",
            $"brake-pedal regen selects the regenerating branch (branch={state.BranchId}, stage={state.StageId})");
        Check(state.OperatingMode == ElectricOperatingMode.Regenerating, "regenerating mode published");

        harness = new ProgramHarness(a);
        state = harness.Step(ProgramTestSupport.InputForHz(0, 100f, regenNm: 500f));
        Check(state.BranchId == "coasting" && state.StageId == "coast_hold",
            $"coast regen (no brake pedal) selects the coasting branch (branch={state.BranchId})");

        harness = new ProgramHarness(a);
        state = harness.Step(ProgramTestSupport.InputForHz(0, 100f));
        Check(state.BranchId == "coasting", "no pedals at speed selects the coasting branch");

        harness = new ProgramHarness(a);
        state = harness.Step(ProgramTestSupport.InputForHz(0, 100f, brakePedal01: 0.6f,
            driveNm: 0f, regenNm: 0f));
        Check(state.BranchId == "regenerating",
            "brake pedal without a regen request still selects the regenerating context");

        harness = new ProgramHarness(a);
        state = harness.Step(ProgramTestSupport.InputForHz(0, 0f));
        Check(state.BranchId == "coasting" && state.OperatingMode == ElectricOperatingMode.ExcitedIdle,
            "standstill with no request publishes the coasting branch and ExcitedIdle mode");
        Check(state.StageId == "coast_hold", "standstill entry uses the coasting stage");
    }

    static void ControllerReentryAfterCoast() {
        CompiledTractionProgram a = RequireProgramA();
        var harness = new ProgramHarness(a);
        var stages = new List<string?>();
        Run(harness, 0, 1, _ => ProgramTestSupport.InputForHz(0, 100f, driveNm: 500f), stages);
        Run(harness, 1, 1, _ => ProgramTestSupport.InputForHz(1, 100f), stages);
        Check(harness.State.StageId == "coast_hold", "coast step dispatches the coasting stage");
        DriveProgramState state = harness.Step(ProgramTestSupport.InputForHz(2, 300f, driveNm: 500f));
        if (stages.Count == 0 || stages[^1] != state.StageId) {
            stages.Add(state.StageId);
        }

        Check(state.StageId == "traction_sync9",
            $"high-speed motoring re-entry after coast goes straight to sync9 (actual={state.StageId})");
        Check(state.BranchId == "motoring", "re-entry restores the motoring branch");
        Check(stages.Count == 3 && stages[0] == "traction_async" && stages[1] == "coast_hold" &&
              stages[2] == "traction_sync9",
            $"stage sequence is async -> coast -> sync9 with no intermediate low stages " +
            $"(actual=[{string.Join(", ", stages)}])");
        TractionTransitionEvent reentry = harness.Events[^1];
        Check(reentry.Kind == TractionTransitionKind.BranchEntry &&
              reentry.Reason == TractionTransitionReason.BranchChange,
            $"branch re-entry is logged as BranchEntry/BranchChange (actual={reentry.Kind}/{reentry.Reason})");
        Check(reentry.FromStageId == "coast_hold" && reentry.ToStageId == "traction_sync9",
            "branch re-entry logs from/to stages");
    }

    static void ControllerOneTransitionPerStep() {
        TractionProgramDefinition definition = ProgramTestSupport.BaseDefinition();
        definition.Stages.Add(ProgramTestSupport.AsyncFixed("chain_a", 2400f));
        definition.Stages.Add(ProgramTestSupport.AsyncFixed("chain_b", 2500f));
        definition.Stages.Add(ProgramTestSupport.AsyncFixed("chain_c", 2600f));
        definition.FallbackStage = "chain_a";
        ProgramTestSupport.SetBranches(definition,
            ProgramTestSupport.Branch(TractionBranchKind.Motoring,
                new[] { ProgramTestSupport.Entry(0f, float.PositiveInfinity, "chain_a") },
                new[] {
                    ProgramTestSupport.Transition("chain_a", "chain_b", 1, electricalHzGte: 100f),
                    ProgramTestSupport.Transition("chain_b", "chain_c", 1, electricalHzGte: 100f),
                }),
            ProgramTestSupport.Branch(TractionBranchKind.Regenerating,
                new[] { ProgramTestSupport.Entry(0f, float.PositiveInfinity, "regen_low") }),
            ProgramTestSupport.Branch(TractionBranchKind.Coasting,
                new[] { ProgramTestSupport.Entry(0f, float.PositiveInfinity, "coast_hold") }));
        CompiledTractionProgram program = RequireCompile(definition);
        var harness = new ProgramHarness(program);

        float previousSequence = 0f;
        var sequenceAfterSteps = new List<uint>();
        for (int step = 0; step < 4; step++) {
            DriveProgramState state = harness.Step(
                ProgramTestSupport.InputForHz(step, step == 0 ? 0f : 200f, driveNm: 500f));
            float delta = state.TransitionSequence - previousSequence;
            Check(delta <= 1f, $"at most one transition per step (step={step}, delta={delta})");
            previousSequence = state.TransitionSequence;
            sequenceAfterSteps.Add(state.TransitionSequence);
        }

        Check(harness.State.StageId == "chain_c",
            $"the chained transitions are walked one per step (final={harness.State.StageId})");
        var visited = new List<string?>();
        var replay = new ProgramHarness(program);
        replay.Step(ProgramTestSupport.InputForHz(0, 0f, driveNm: 500f));
        visited.Add(replay.State.StageId);
        for (int step = 1; step <= 2; step++) {
            DriveProgramState state = replay.Step(ProgramTestSupport.InputForHz(step, 200f, driveNm: 500f));
            visited.Add(state.StageId);
        }

        Check(visited.Count == 3 && visited[0] == "chain_a" && visited[1] == "chain_b" && visited[2] == "chain_c",
            $"one tick cannot traverse the whole chain graph (visited=[{string.Join(", ", visited)}])");
    }

    static void ControllerHysteresisNoChatter() {
        CompiledTractionProgram a = RequireProgramA();
        var harness = new ProgramHarness(a);
        long step = 0;

        // Ramp through the 160 Hz up-shift edge (guard hold 0.05 s = 3 steps at 60 Hz).
        harness.Step(ProgramTestSupport.InputForHz(step++, 100f, driveNm: 500f));
        for (float fe = 102f; fe <= 170f; fe += 2f) {
            harness.Step(ProgramTestSupport.InputForHz(step++, fe, driveNm: 500f));
        }

        Check(harness.State.StageId == "traction_sync15",
            $"crossing 160 Hz + guard enters sync15 (actual={harness.State.StageId})");

        // Up threshold is >= 160: 159 Hz must not shift back up from async later; here we check it
        // does not cause an up-shift while already in sync15 (no effect) and, more importantly, the
        // down threshold is <= 150: 151 Hz must be held.
        for (int i = 0; i < 20; i++) {
            harness.Step(ProgramTestSupport.InputForHz(step++, 151f, driveNm: 500f));
        }

        Check(harness.State.StageId == "traction_sync15",
            $"151 Hz is inside the hysteresis band and must not down-shift (actual={harness.State.StageId})");

        for (int i = 0; i < 30; i++) {
            harness.Step(ProgramTestSupport.InputForHz(step++, 159f, driveNm: 500f));
        }

        Check(harness.State.StageId == "traction_sync15",
            "159 Hz is below the up threshold and inside the band; stage is held");

        // Oscillate across the down edge (145/155) faster than the guard hold: no chatter.
        var stageBeforeOscillation = harness.State.StageId;
        uint sequenceBefore = harness.State.TransitionSequence;
        for (int i = 0; i < 60; i++) {
            harness.Step(ProgramTestSupport.InputForHz(step++, i % 2 == 0 ? 145f : 155f, driveNm: 500f));
        }

        Check(harness.State.StageId == stageBeforeOscillation,
            "oscillating across the down edge does not chatter between stages");
        Check(harness.State.TransitionSequence == sequenceBefore,
            "no stage transitions are recorded while the guard is reset every step");

        // Steady 145 Hz satisfies the down guard (<= 150) for long enough: down-shift to async.
        int stepsToDownshift = 0;
        for (; stepsToDownshift < 30; stepsToDownshift++) {
            harness.Step(ProgramTestSupport.InputForHz(step++, 145f, driveNm: 500f));
            if (harness.State.StageId == "traction_async") {
                break;
            }
        }

        Check(harness.State.StageId == "traction_async",
            $"dropping below the down threshold for the guard hold down-shifts to async " +
            $"(actual={harness.State.StageId}, steps={stepsToDownshift})");

        // 149 Hz is above the down threshold (150) so it must not produce an up-shift either.
        for (int i = 0; i < 20; i++) {
            harness.Step(ProgramTestSupport.InputForHz(step++, 149f, driveNm: 500f));
        }

        Check(harness.State.StageId == "traction_async",
            "149 Hz stays below the up threshold (160): no premature up-shift");

        // And the up threshold does fire at 161 Hz after the guard.
        for (int i = 0; i < 20; i++) {
            harness.Step(ProgramTestSupport.InputForHz(step++, 161f, driveNm: 500f));
        }

        Check(harness.State.StageId == "traction_sync15",
            $"161 Hz satisfies the up threshold (160) and up-shifts (actual={harness.State.StageId})");
    }

    static void ControllerMinHold() {
        TractionProgramDefinition definition = ProgramTestSupport.BaseDefinition();
        definition.Stages.Add(ProgramTestSupport.AsyncFixed("hold_stage", 2400f, minHoldSeconds: 0.5f));
        definition.Stages.Add(ProgramTestSupport.AsyncFixed("after_hold", 2500f));
        definition.FallbackStage = "hold_stage";
        ProgramTestSupport.SetBranches(definition,
            ProgramTestSupport.Branch(TractionBranchKind.Motoring,
                new[] { ProgramTestSupport.Entry(0f, float.PositiveInfinity, "hold_stage") },
                new[] {
                    ProgramTestSupport.Transition("hold_stage", "after_hold", 1, electricalHzGte: 100f),
                }),
            ProgramTestSupport.Branch(TractionBranchKind.Regenerating,
                new[] { ProgramTestSupport.Entry(0f, float.PositiveInfinity, "regen_low") }),
            ProgramTestSupport.Branch(TractionBranchKind.Coasting,
                new[] { ProgramTestSupport.Entry(0f, float.PositiveInfinity, "coast_hold") }));
        CompiledTractionProgram program = RequireCompile(definition);
        var harness = new ProgramHarness(program);

        harness.Step(ProgramTestSupport.InputForHz(0, 0f, driveNm: 500f));
        int transitionStep = -1;
        for (int step = 1; step <= 40; step++) {
            DriveProgramState state = harness.Step(ProgramTestSupport.InputForHz(step, 150f, driveNm: 500f));
            if (transitionStep < 0 && state.StageId == "after_hold") {
                transitionStep = step;
            }
        }

        Check(harness.State.StageId == "after_hold", "the guard eventually fires after min_hold elapses");
        Check(transitionStep >= 30,
            $"min_hold_seconds=0.5 blocks the transition for ~30 steps (actual transition step={transitionStep})");
        Check(transitionStep <= 32,
            $"the transition happens as soon as min_hold elapses (actual step={transitionStep})");
    }

    static void ControllerGuardTimerReset() {
        TractionProgramDefinition definition = ProgramTestSupport.BaseDefinition();
        definition.Stages.Add(ProgramTestSupport.AsyncFixed("g1", 2400f));
        definition.Stages.Add(ProgramTestSupport.AsyncFixed("g2", 2500f));
        definition.FallbackStage = "g1";
        ProgramTestSupport.SetBranches(definition,
            ProgramTestSupport.Branch(TractionBranchKind.Motoring,
                new[] { ProgramTestSupport.Entry(0f, float.PositiveInfinity, "g1") },
                new[] {
                    ProgramTestSupport.Transition("g1", "g2", 1, electricalHzGte: 100f,
                        guardHoldSeconds: 0.2f),
                }),
            ProgramTestSupport.Branch(TractionBranchKind.Regenerating,
                new[] { ProgramTestSupport.Entry(0f, float.PositiveInfinity, "regen_low") }),
            ProgramTestSupport.Branch(TractionBranchKind.Coasting,
                new[] { ProgramTestSupport.Entry(0f, float.PositiveInfinity, "coast_hold") }));
        CompiledTractionProgram program = RequireCompile(definition);
        var harness = new ProgramHarness(program);
        harness.Step(ProgramTestSupport.InputForHz(0, 0f, driveNm: 500f));

        // 6 steps at 150 Hz = 0.1 s < 0.2 s guard hold: not enough.
        for (int i = 0; i < 6; i++) {
            harness.Step(ProgramTestSupport.InputForHz(1 + i, 150f, driveNm: 500f));
        }

        Check(harness.State.StageId == "g1", "guard hold has not elapsed after 0.1 s");

        // One step below the threshold resets the guard timer.
        harness.Step(ProgramTestSupport.InputForHz(7, 50f, driveNm: 500f));
        int transitionStep = -1;
        for (int i = 0; i < 18; i++) {
            DriveProgramState state = harness.Step(ProgramTestSupport.InputForHz(8 + i, 150f, driveNm: 500f));
            if (state.StageId == "g2") {
                transitionStep = i;
                break;
            }
        }

        Check(transitionStep >= 11,
            $"guard timer restarts after the condition drops (transition {transitionStep} steps after reset, " +
            "needs 12 accumulation steps at 60 Hz for a 0.2 s hold)");
        Check(harness.State.StageId == "g2", "the transition fires after the full guard hold from the reset");
    }

    static void ControllerPriorityOrder() {
        TractionProgramDefinition definition = ProgramTestSupport.BaseDefinition();
        definition.Stages.Add(ProgramTestSupport.AsyncFixed("priority_source", 2400f));
        definition.Stages.Add(ProgramTestSupport.AsyncFixed("high_priority_target", 2500f));
        definition.Stages.Add(ProgramTestSupport.AsyncFixed("low_priority_target", 2600f));
        definition.FallbackStage = "priority_source";
        ProgramTestSupport.SetBranches(definition,
            ProgramTestSupport.Branch(TractionBranchKind.Motoring,
                new[] { ProgramTestSupport.Entry(0f, float.PositiveInfinity, "priority_source") },
                new[] {
                    // Priority 2 is listed first on purpose: compilation must sort by priority.
                    ProgramTestSupport.Transition("priority_source", "low_priority_target", 2,
                        electricalHzGte: 100f),
                    ProgramTestSupport.Transition("priority_source", "high_priority_target", 1,
                        load01Gte: 0.5f),
                }),
            ProgramTestSupport.Branch(TractionBranchKind.Regenerating,
                new[] { ProgramTestSupport.Entry(0f, float.PositiveInfinity, "regen_low") }),
            ProgramTestSupport.Branch(TractionBranchKind.Coasting,
                new[] { ProgramTestSupport.Entry(0f, float.PositiveInfinity, "coast_hold") }));
        CompiledTractionProgram program = RequireCompile(definition);

        var bothEligible = new ProgramHarness(program);
        bothEligible.Step(ProgramTestSupport.InputForHz(0, 0f, driveNm: 500f, load01: 0.1f));
        DriveProgramState state = bothEligible.Step(ProgramTestSupport.InputForHz(1, 200f, driveNm: 500f,
            load01: 0.9f));
        Check(state.StageId == "high_priority_target",
            $"lower priority number wins when both guards are satisfied (actual={state.StageId})");

        var onlyLow = new ProgramHarness(program);
        onlyLow.Step(ProgramTestSupport.InputForHz(0, 0f, driveNm: 500f, load01: 0.1f));
        state = onlyLow.Step(ProgramTestSupport.InputForHz(1, 200f, driveNm: 500f, load01: 0.1f));
        Check(state.StageId == "low_priority_target",
            $"the only eligible transition fires when the higher-priority guard is false (actual={state.StageId})");

        // Equal conditions with distinct priorities: deterministic, lower priority always wins.
        TractionProgramDefinition tie = ProgramTestSupport.BaseDefinition();
        tie.Stages.Add(ProgramTestSupport.AsyncFixed("tie_source", 2400f));
        tie.Stages.Add(ProgramTestSupport.AsyncFixed("tie_first", 2500f));
        tie.Stages.Add(ProgramTestSupport.AsyncFixed("tie_second", 2600f));
        tie.FallbackStage = "tie_source";
        ProgramTestSupport.SetBranches(tie,
            ProgramTestSupport.Branch(TractionBranchKind.Motoring,
                new[] { ProgramTestSupport.Entry(0f, float.PositiveInfinity, "tie_source") },
                new[] {
                    ProgramTestSupport.Transition("tie_source", "tie_second", 2, electricalHzGte: 100f),
                    ProgramTestSupport.Transition("tie_source", "tie_first", 1, electricalHzGte: 100f),
                }),
            ProgramTestSupport.Branch(TractionBranchKind.Regenerating,
                new[] { ProgramTestSupport.Entry(0f, float.PositiveInfinity, "regen_low") }),
            ProgramTestSupport.Branch(TractionBranchKind.Coasting,
                new[] { ProgramTestSupport.Entry(0f, float.PositiveInfinity, "coast_hold") }));
        CompiledTractionProgram tieProgram = RequireCompile(tie);

        string? firstRun = null;
        for (int run = 0; run < 3; run++) {
            var harness = new ProgramHarness(tieProgram);
            harness.Step(ProgramTestSupport.InputForHz(0, 0f, driveNm: 500f));
            DriveProgramState tieState = harness.Step(ProgramTestSupport.InputForHz(1, 200f, driveNm: 500f));
            firstRun ??= tieState.StageId;
            Check(tieState.StageId == firstRun,
                "equal guard conditions resolve deterministically by priority (no JSON-order luck)");
        }

        Check(firstRun == "tie_first", $"lowest priority number wins the tie (actual={firstRun})");
        Check(program.Branches[0].TransitionIndices.Length == 2 &&
              program.Transitions[program.Branches[0].TransitionIndices[0]].Priority == 1 &&
              program.Transitions[program.Branches[0].TransitionIndices[1]].Priority == 2,
            "compiled branch transition indices are ordered by ascending priority");
    }

    static void ControllerTransitionLogRing() {
        CompiledTractionProgram a = RequireProgramA();
        var controller = new TractionProgramController(a);
        long step = 0;
        for (int i = 0; i < 100; i++) {
            bool motoring = i % 2 == 0;
            DriveProgramInput input = ProgramTestSupport.InputForHz(step++,
                motoring ? 100f : 100f,
                driveNm: motoring ? 500f : 0f,
                regenNm: 0f);
            controller.BeginStep(input);
        }

        Check(controller.PendingTransitionCount == TractionProgramController.TransitionLogCapacity,
            $"the transition log is bounded at {TractionProgramController.TransitionLogCapacity} entries " +
            $"(actual={controller.PendingTransitionCount})");

        var drained = new List<TractionTransitionEvent>();
        while (controller.TryDequeueTransition(out TractionTransitionEvent item)) {
            drained.Add(item);
        }

        Check(drained.Count == TractionProgramController.TransitionLogCapacity,
            $"draining yields exactly the capacity (actual={drained.Count})");
        Check(!controller.TryDequeueTransition(out _), "the drained log reports empty");

        // 100 events happened (initial entry + 99 branch flips); the ring keeps the newest 64.
        Check(drained[0].StepIndex == 36,
            $"the ring keeps the newest entries and drops the oldest (first retained step={drained[0].StepIndex})");
        bool contiguous = true;
        for (int i = 1; i < drained.Count; i++) {
            contiguous &= drained[i].StepIndex == drained[i - 1].StepIndex + 1;
        }

        Check(contiguous, "retained transition-log entries are contiguous in simulation steps");
        Check(drained[0].Kind == TractionTransitionKind.BranchEntry &&
              drained[0].Reason == TractionTransitionReason.BranchChange,
            $"branch flips are logged as BranchEntry/BranchChange (actual={drained[0].Kind}/{drained[0].Reason})");
        Check(drained[0].FromStageId != null && drained[0].ToStageId != null &&
              drained[0].FromStageId != drained[0].ToStageId,
            "transition events record from/to stage ids");
        CheckNear(drained[0].ProgramTimeSeconds, (drained[0].StepIndex + 1) * Dt, 2e-3f,
            "transition events record the simulated program time (never wall clock)");
        CheckNear(drained[^1].ProgramTimeSeconds, 100f * Dt, 2e-3f,
            "the newest retained event carries the latest program time");
        Check(drained[0].ElectricalHz > 0f, "transition events record the candidate electrical frequency");
        Check(controller.State.TransitionSequence == 100,
            $"the monotonic transition sequence counts every event (actual={controller.State.TransitionSequence})");
    }

    static void ControllerResetReentry() {
        CompiledTractionProgram a = RequireProgramA();
        var harness = new ProgramHarness(a);
        for (int i = 0; i < 20; i++) {
            harness.Step(ProgramTestSupport.InputForHz(i, 120f, driveNm: 500f));
        }

        Check(harness.Controller.IsInitialized && harness.State.StageId == "traction_async",
            "controller is running before Reset");
        harness.Controller.Reset();
        DriveProgramState reset = harness.State;
        Check(!harness.Controller.IsInitialized && reset.StageId == null && reset.StageIndex == -1 &&
              reset.BranchIndex == -1,
            "Reset clears the active stage/branch dispatch");
        Check(harness.Controller.PendingTransitionCount == 0, "Reset clears the transition log");
        Check(reset.TransitionSequence == 0 && reset.TransitionKind == TractionTransitionKind.None &&
              reset.TransitionReason == TractionTransitionReason.None,
            "Reset clears the transition sequence/kind/reason");
        CheckNear(reset.ProgramTimeSeconds, 0f, 1e-6f, "Reset clears accumulated program time");
        Check(reset.SynchronizationState == SynchronizationState.NotApplicable,
            "Reset clears synchronization state");
        harness.ClearEvents();

        DriveProgramState state = harness.Step(ProgramTestSupport.InputForHz(20, 120f, driveNm: 500f));
        Check(state.StageId == "traction_async", "the controller redispatches an entry stage after Reset");
        Check(state.TransitionReason == TractionTransitionReason.Reset,
            $"the dispatch after Reset is tagged Reset (actual={state.TransitionReason})");
        Check(state.TransitionKind == TractionTransitionKind.Initialize,
            "the dispatch after Reset is an Initialize transition");
        Check(state.TransitionSequence == 1, "Reset restarts the transition sequence");

        // Re-entry after the HV bus is disabled: Initialize/Reentry dispatch at the current point.
        harness.Step(ProgramTestSupport.InputForHz(21, 120f, driveNm: 500f, hvReady: false));
        Check(harness.State.SafetyOverride, "a disabled HV step reports a safety override");
        Check(harness.State.SynchronizationState == SynchronizationState.NotApplicable,
            "a disabled HV step never claims synchronization");
        state = harness.Step(ProgramTestSupport.InputForHz(22, 140f, driveNm: 500f));
        Check(state.TransitionReason == TractionTransitionReason.Reentry,
            $"re-enabling dispatches the entry stage with Reentry (actual={state.TransitionReason})");
        Check(state.TransitionKind == TractionTransitionKind.Initialize,
            "re-enable dispatch is an Initialize transition");
        Check(state.StageId == "traction_async", "re-enable re-dispatches by the current operating point");

        // Branch change uses BranchEntry/BranchChange.
        state = harness.Step(ProgramTestSupport.InputForHz(23, 140f, driveNm: 0f));
        Check(state.TransitionKind == TractionTransitionKind.BranchEntry &&
              state.TransitionReason == TractionTransitionReason.BranchChange,
            $"branch change is logged as BranchEntry/BranchChange (actual={state.TransitionKind}/{state.TransitionReason})");
    }

    static void ControllerPausedFreeze() {
        CompiledTractionProgram a = RequireProgramA();

        // Reference: only live steps.
        var live = new ProgramHarness(a);
        var liveStates = new List<DriveProgramState>();
        long step = 0;
        for (int i = 0; i < 90; i++) {
            liveStates.Add(live.Step(ProgramTestSupport.InputForHz(step++, 130f, driveNm: 500f)));
        }

        // Same live sequence, with a paused duplicate inserted after every third live step. Only the
        // live-step states are compared: paused steps must be state-free observers.
        var paused = new ProgramHarness(a);
        var pausedLiveStates = new List<DriveProgramState>();
        var pausedStates = new List<DriveProgramState>();
        step = 0;
        for (int i = 0; i < 90; i++) {
            DriveProgramState liveState = paused.Step(ProgramTestSupport.InputForHz(step++, 130f,
                driveNm: 500f));
            pausedLiveStates.Add(liveState);
            if (i % 3 == 0) {
                pausedStates.Add(paused.Step(ProgramTestSupport.InputForHz(step++, 130f,
                    dt: 0f, driveNm: 500f)));
            }
        }

        int mismatches = 0;
        for (int i = 0; i < liveStates.Count; i++) {
            if (!ProgramTestSupport.StatesEqual(liveStates[i], pausedLiveStates[i], compareStepIndex: false)) {
                mismatches++;
            }
        }

        Check(mismatches == 0,
            $"paused steps do not change state apart from StepIndex (mismatches={mismatches})");
        CheckNear(paused.State.ProgramTimeSeconds, live.State.ProgramTimeSeconds, 1e-4f,
            "paused steps do not accumulate program time");
        Check(paused.State.StageId == live.State.StageId,
            "paused steps do not advance the stage residency");

        // Same Dt=0 sequence produces a bit-identical state apart from StepIndex.
        var pausedOnly = new ProgramHarness(a);
        DriveProgramState first = pausedOnly.Step(ProgramTestSupport.InputForHz(0, 100f, dt: 0f, driveNm: 500f));
        DriveProgramState second = pausedOnly.Step(ProgramTestSupport.InputForHz(5, 100f, dt: 0f, driveNm: 500f));
        Check(ProgramTestSupport.StatesEqual(first, second, compareStepIndex: false),
            "repeated paused steps freeze the published state (only StepIndex differs)");
        CheckNear(second.ProgramTimeSeconds, 0f, 1e-6f, "paused steps keep program time at zero");
    }

    static void ControllerSafetyPriority() {
        CompiledTractionProgram a = RequireProgramA();
        var harness = new ProgramHarness(a);
        long step = 0;
        harness.Step(ProgramTestSupport.InputForHz(step++, 300f, driveNm: 800f));
        for (int i = 0; i < 50; i++) {
            harness.Step(ProgramTestSupport.InputForHz(step++, 300f, driveNm: 800f));
        }

        Check(harness.State.SynchronizationState == SynchronizationState.Locked,
            $"the controller locks the sync9 stage before the safety test " +
            $"(actual={harness.State.SynchronizationState}, stage={harness.State.StageId})");
        Check(harness.State.StageId == "traction_sync9", "sync9 is the active high-speed stage");
        string lockedStage = harness.State.StageId!;
        uint sequenceBefore = harness.State.TransitionSequence;
        float timeBefore = harness.State.ProgramTimeSeconds;

        DriveProgramState faulted = harness.Step(ProgramTestSupport.InputForHz(step++, 300f,
            driveNm: 800f, safetyFault: true));
        Check(faulted.SafetyOverride, "SafetyFault publishes SafetyOverride");
        Check(faulted.OperatingMode == ElectricOperatingMode.Faulted,
            $"SafetyFault publishes the Faulted operating mode (actual={faulted.OperatingMode})");
        Check(faulted.SynchronizationState == SynchronizationState.NotApplicable,
            "a faulted step never reports Locked/Capturing");
        Check(faulted.StageId == lockedStage, "a safety step freezes the stage (no advance)");
        Check(faulted.TransitionSequence == sequenceBefore, "safety steps do not advance the transition sequence");
        CheckNear(faulted.ProgramTimeSeconds, timeBefore, 1e-5f, "safety steps do not accumulate program time");
        Check(!harness.Command.CarrierHardwareAvailable, "a faulted command forbids carrier hardware");

        DriveProgramState disabled = harness.Step(ProgramTestSupport.InputForHz(step++, 300f,
            driveNm: 800f, hvReady: false));
        Check(disabled.OperatingMode == ElectricOperatingMode.Disabled,
            $"HV off publishes the Disabled operating mode (actual={disabled.OperatingMode})");
        Check(disabled.SafetyOverride && disabled.SynchronizationState == SynchronizationState.NotApplicable,
            "HV off reports SafetyOverride and no synchronization claim");
        Check(!disabled.ExcitationEnabled, "HV off reports no inverter excitation");

        DriveProgramState resumed = harness.Step(ProgramTestSupport.InputForHz(step, 120f, driveNm: 500f));
        Check(resumed.StageId == "traction_async",
            $"re-enable re-dispatches the entry stage by the current point (actual={resumed.StageId})");
        Check(resumed.TransitionReason == TractionTransitionReason.Reentry,
            $"re-enable dispatch reason is Reentry (actual={resumed.TransitionReason})");
        Check(resumed.TransitionKind == TractionTransitionKind.Initialize,
            "re-enable dispatch is an Initialize transition");
    }

    static TractionProgramDefinition SyncTestProgram(float pulseRatio = 15f, bool lostLockFallsBack = true,
                                                     float captureTimeoutSeconds = 0.3f) {
        TractionProgramDefinition definition = ProgramTestSupport.BaseDefinition();
        definition.Stages.Add(ProgramTestSupport.AsyncFixed("sync_async", 2200f));
        definition.Stages.Add(ProgramTestSupport.Synchronous("sync_target", pulseRatio));
        definition.FallbackStage = "sync_async";
        definition.Stages.RemoveAll(stage => stage.Id is "traction_mid" or "traction_high");
        definition.Synchronization.CaptureTimeoutSeconds = captureTimeoutSeconds;
        definition.Synchronization.LostLockFallsBack = lostLockFallsBack;
        ProgramTestSupport.SetBranches(definition,
            ProgramTestSupport.Branch(TractionBranchKind.Motoring,
                new[] { ProgramTestSupport.Entry(0f, float.PositiveInfinity, "sync_async") },
                new[] {
                    ProgramTestSupport.Transition("sync_async", "sync_target", 1, electricalHzGte: 160f,
                        guardHoldSeconds: 0.05f, kind: TractionTransitionKind.Synchronize),
                }),
            ProgramTestSupport.Branch(TractionBranchKind.Regenerating,
                new[] { ProgramTestSupport.Entry(0f, float.PositiveInfinity, "regen_low") }),
            ProgramTestSupport.Branch(TractionBranchKind.Coasting,
                new[] { ProgramTestSupport.Entry(0f, float.PositiveInfinity, "coast_hold") }));
        return definition;
    }

    static void ControllerSyncCaptureLock() {
        CompiledTractionProgram program = RequireCompile(SyncTestProgram());
        var harness = new ProgramHarness(program);
        long step = 0;
        harness.Step(ProgramTestSupport.InputForHz(step++, 200f, driveNm: 500f));

        bool sawCapturing = false;
        bool sawLocked = false;
        int lockedAt = -1;
        for (int i = 0; i < 60; i++) {
            DriveProgramState state = harness.Step(ProgramTestSupport.InputForHz(step++, 200f, driveNm: 500f));
            if (state.SynchronizationState == SynchronizationState.Capturing) {
                sawCapturing = true;
            }

            if (state.SynchronizationState == SynchronizationState.Locked) {
                sawLocked = true;
                if (lockedAt < 0) {
                    lockedAt = i;
                }
            }
        }

        Check(harness.State.StageId == "sync_target", "the guard transitioned into the sync stage");
        Check(sawCapturing, "the sync stage goes through a bounded Capturing phase");
        Check(sawLocked, "the sync stage eventually locks once the executed carrier reaches q·f_e");
        Check(lockedAt <= 30,
            $"locking is bounded and happens before the capture timeout (locked at step {lockedAt})");
        Check(harness.State.SynchronizationState == SynchronizationState.Locked,
            $"final sync state is Locked (actual={harness.State.SynchronizationState})");
        CheckNear(harness.State.ResolvedPulseRatio, 15f, 0.002f * 15f + 0.002f,
            "locked resolved pulse ratio is within the declared tolerance of q=15");
        Check(!harness.Events.Any(item => item.Kind == TractionTransitionKind.CaptureLost),
            "a successful lock never logs a CaptureLost fallback");
        Check(harness.Events.Any(item => item.Kind == TractionTransitionKind.Synchronize &&
                                        item.Reason == TractionTransitionReason.GuardSatisfied),
            "the async->sync transition is logged as Synchronize/GuardSatisfied");
        Check(!harness.State.CarrierLimited, "the locked carrier is inside the hardware range");
    }

    static void ControllerSyncLimitedFallback() {
        CompiledTractionProgram program = RequireCompile(SyncTestProgram());
        var harness = new ProgramHarness(program);
        long step = 0;
        harness.Step(ProgramTestSupport.InputForHz(step++, 200f, driveNm: 500f));
        for (int i = 0; i < 40; i++) {
            harness.Step(ProgramTestSupport.InputForHz(step++, 200f, driveNm: 500f));
        }

        Check(harness.State.SynchronizationState == SynchronizationState.Locked,
            "the sync stage is locked before the out-of-range test");

        // q·f_e = 15 × 500 Hz = 7500 Hz > 6000 Hz hardware maximum: the carrier is clamped.
        bool sawLimited = false;
        bool sawLockedAfterJump = false;
        int fallbackStep = -1;
        for (int i = 0; i < 40; i++) {
            DriveProgramState state = harness.Step(ProgramTestSupport.InputForHz(step++, 500f, driveNm: 500f));
            if (state.SynchronizationState == SynchronizationState.Limited) {
                sawLimited = true;
            }

            if (state.SynchronizationState == SynchronizationState.Locked) {
                sawLockedAfterJump = true;
            }

            if (state.StageId == "sync_async") {
                fallbackStep = i;
                break;
            }
        }

        Check(sawLimited, "an out-of-range q·f_e target is reported as Limited, never Locked");
        Check(!sawLockedAfterJump, "a clamped carrier is never claimed Locked");
        Check(fallbackStep >= 0 && harness.State.StageId == "sync_async",
            $"capture timeout falls back to the declared async stage (fallback step={fallbackStep})");
        Check(harness.State.SynchronizationState != SynchronizationState.Locked,
            "after the fallback the controller does not claim a lock");
        Check(harness.Events.Any(item => item.Kind == TractionTransitionKind.CaptureLost &&
                                        item.Reason == TractionTransitionReason.SyncLost),
            "the fallback is logged as CaptureLost/SyncLost");
        TractionTransitionEvent lost = harness.Events.First(item => item.Kind == TractionTransitionKind.CaptureLost);
        Check(lost.ToStageId == "sync_async", "the CaptureLost event records the async fallback target");
        Check(harness.Events.Count(item => item.Kind == TractionTransitionKind.CaptureLost) == 1,
            "exactly one synchronized safety fallback is emitted");
    }

    static void ControllerSyncStayLimited() {
        CompiledTractionProgram program = RequireCompile(SyncTestProgram(lostLockFallsBack: false));
        var harness = new ProgramHarness(program);
        long step = 0;
        harness.Step(ProgramTestSupport.InputForHz(step++, 200f, driveNm: 500f));
        for (int i = 0; i < 40; i++) {
            harness.Step(ProgramTestSupport.InputForHz(step++, 200f, driveNm: 500f));
        }

        for (int i = 0; i < 40; i++) {
            harness.Step(ProgramTestSupport.InputForHz(step++, 500f, driveNm: 500f));
        }

        Check(harness.State.StageId == "sync_target",
            $"stay_limited keeps the synchronous stage instead of falling back (actual={harness.State.StageId})");
        Check(harness.State.SynchronizationState == SynchronizationState.Limited,
            $"stay_limited publishes Limited after the capture timeout " +
            $"(actual={harness.State.SynchronizationState})");
        Check(harness.State.CarrierLimited, "the limited carrier is flagged as hardware-clamped");
        Check(!harness.Events.Any(item => item.Kind == TractionTransitionKind.CaptureLost),
            "stay_limited emits no CaptureLost transition");
    }

    static void ControllerSyncCaptureTimeoutLost() {
        CompiledTractionProgram program = RequireCompile(SyncTestProgram());
        // Carrier cannot follow the target: the controller must time out, report Lost and fall back.
        var harness = new ProgramHarness(program, initialCarrierHz: 4000f, slewHzPerSecond: 0f);
        long step = 0;
        harness.Step(ProgramTestSupport.InputForHz(step++, 200f, driveNm: 500f));
        bool sawLost = false;
        bool sawLocked = false;
        for (int i = 0; i < 60; i++) {
            harness.Step(ProgramTestSupport.InputForHz(step++, 200f, driveNm: 500f));
            // The safety fallback moves to an async stage in the same step, so the Lost state is
            // recorded on the transition event (the published stage is already async).
            sawLost |= harness.Events.Any(item =>
                item.SynchronizationState == SynchronizationState.Lost &&
                item.Kind == TractionTransitionKind.CaptureLost);
            sawLocked |= harness.State.SynchronizationState == SynchronizationState.Locked;
        }

        Check(!sawLocked, "a carrier that never reaches q·f_e never reports Locked");
        Check(sawLost, "capture timeout reports Lost before the fallback stage is applied");
        Check(harness.State.StageId == "sync_async",
            $"capture timeout falls back to the declared async fallback stage (actual={harness.State.StageId})");
        // The fallback step itself must report Lost (honest "lock was lost"), and only normal async
        // steps after it report NotApplicable. The final loop step may be either depending on when the
        // last capture timeout landed, so accept both but never Locked/Limited-without-cause.
        Check(harness.State.SynchronizationState is SynchronizationState.Lost
                  or SynchronizationState.NotApplicable,
            "after the async fallback the synchronization state is Lost on the fallback step / " +
            "NotApplicable afterwards (actual=" + harness.State.SynchronizationState +
            ", stage=" + harness.State.StageId + ", seq=" + harness.State.TransitionSequence + ")");
        Check(harness.Events.Any(item => item.Kind == TractionTransitionKind.CaptureLost),
            "the timeout fallback is recorded in the transition log");
    }

    static void ControllerPiecewiseCarrier() {
        CompiledTractionProgram b = RequireProgramB();
        var controller = new TractionProgramController(b);
        long step = 0;
        DriveProgramInput input = ProgramTestSupport.InputForHz(step++, 30f, driveNm: 0f, regenNm: 800f,
            brakePedal01: 1f);
        DriveProgramCommand command = controller.BeginStep(input);
        Check(controller.State.BranchId == "regenerating" && controller.State.StageId == "b_regen_async",
            $"program B regen branch dispatches its piecewise async stage " +
            $"(branch={controller.State.BranchId}, stage={controller.State.StageId})");
        Check(command.CarrierRelation == MotorCarrierRelation.Asynchronous &&
              command.CarrierLaw == MotorCarrierLaw.Piecewise,
            "piecewise stage command publishes the piecewise law");
        Check(command.SegmentCarrierHz is { Length: 2 } && command.SegmentMaxElectricalHz is { Length: 2 },
            "piecewise command carries the compiled band tables");
        CheckNear(command.SegmentHysteresisHz, 5f, 1e-6f, "piecewise command carries the hysteresis");
        Check(float.IsNaN(command.RequestedCarrierHz),
            "piecewise stages do not pretend to have a scalar carrier target");

        // The existing average model must consume the program piecewise table with hysteresis.
        var induction = new InductionMotorDefinition {
            PolePairs = 4,
            RatedSlip = 0.025f,
            BreakdownSlip = 0.16f,
            BaseFrequencyHz = 140f,
            BaseVoltageV = 400f,
            DcBusNominalV = 600f,
            CarrierMinHz = 2000f,
            CarrierMaxHz = 6000f,
            CarrierNominalHz = 4000f,
            CarrierSlewHzPerSecond = 6000f,
            CarrierMode = MotorModulationMode.FixedCarrier,
            IronLossKwAtBase = 0.45f,
            SwitchingLossKwAtNominalCarrier = 0.30f,
        };
        var motor = new ElectricMotorDefinition {
            PeakTorqueNm = 2200f,
            ContinuousTorqueNm = 1500f,
            PeakPowerKw = 250f,
            MaxSpeedRpm = 6000f,
            Induction = induction,
        };
        var model = new InductionMotorVvvfModel(motor);
        float electricalHz = 30f;
        float carrier = RunModelWithProgram(model, controller, ref step, 30, ref electricalHz, 0f, 800f, 1f);
        CheckNear(carrier, 2400f, 1f,
            $"low piecewise band is selected below its 60 Hz edge (carrier={carrier:F1})");

        // Hover inside the 60 Hz edge ± hysteresis: no band change (58/62 Hz).
        bool stayedLow = true;
        for (int i = 0; i < 40; i++) {
            electricalHz = i % 2 == 0 ? 58f : 62f;
            carrier = RunModelWithProgram(model, controller, ref step, 1, ref electricalHz, 0f, 800f, 1f);
            if (MathF.Abs(carrier - 2400f) > 1e-3f) {
                stayedLow = false;
            }
        }

        Check(stayedLow, "piecewise band hysteresis holds the low band while hovering inside the edge window");

        // Cross the edge by more than the hysteresis (70 > 60 + 5): high band.
        electricalHz = 70f;
        carrier = RunModelWithProgram(model, controller, ref step, 30, ref electricalHz, 0f, 800f, 1f);
        CheckNear(carrier, 3200f, 1f,
            $"crossing the edge by more than the hysteresis selects the high band (carrier={carrier:F1})");

        bool stayedHigh = true;
        for (int i = 0; i < 40; i++) {
            electricalHz = i % 2 == 0 ? 58f : 62f;
            carrier = RunModelWithProgram(model, controller, ref step, 1, ref electricalHz, 0f, 800f, 1f);
            if (MathF.Abs(carrier - 3200f) > 1e-3f) {
                stayedHigh = false;
            }
        }

        Check(stayedHigh, "piecewise band hysteresis holds the high band while hovering inside the edge window");
    }

    /// <summary>Step the real average model with a program command at a fixed operating point.</summary>
    static float RunModelWithProgram(InductionMotorVvvfModel model, TractionProgramController controller,
                                     ref long step, int steps, ref float electricalHz, float driveNm,
                                     float regenNm, float brakePedal01) {
        float carrier = 0f;
        for (int i = 0; i < steps; i++) {
            DriveProgramInput input = ProgramTestSupport.InputForHz(step, electricalHz,
                driveNm: driveNm, regenNm: regenNm, brakePedal01: brakePedal01);
            DriveProgramCommand command = controller.BeginStep(input);
            float omega = electricalHz * 2f * MathF.PI / 4f;
            InductionMotorVvvfModel.StepResult result = model.Step(Dt, omega, driveNm, regenNm, 645f,
                true, true, true, command);
            controller.ObserveImplementation(result.State, paused: false);
            carrier = result.State.CarrierFrequencyHz;
            step++;
        }

        return carrier;
    }

    static void ControllerCarrierCurveClamp() {
        CompiledTractionProgram a = RequireProgramA();
        int stageIndex = a.FindStageIndex("traction_async");
        Check(stageIndex >= 0, "program A has the async curve stage");
        CheckNear(a.EvaluateAsyncCarrierTarget(stageIndex, 0f), 2000f, 1e-3f,
            "curve endpoint at |f_e|=0 is the first point");
        CheckNear(a.EvaluateAsyncCarrierTarget(stageIndex, 30f), 2500f, 1e-3f,
            "curve interpolates linearly inside a segment");
        CheckNear(a.EvaluateAsyncCarrierTarget(stageIndex, 60f), 3000f, 1e-3f,
            "curve hits its second point exactly");
        CheckNear(a.EvaluateAsyncCarrierTarget(stageIndex, 160f), 4000f, 1e-3f,
            "curve endpoint at |f_e|=160 is the last point");
        CheckNear(a.EvaluateAsyncCarrierTarget(stageIndex, 5000f), 4000f, 1e-3f,
            "curve clamps above its defined domain (linear_clamped)");
        CheckNear(a.EvaluateAsyncCarrierTarget(stageIndex, -100f), 2000f, 1e-3f,
            "curve clamps below its defined domain (negative input)");
        Check(float.IsNaN(a.EvaluateAsyncCarrierTarget(a.FindStageIndex("traction_sync15"), 100f)),
            "synchronous stages have no async curve target");

        var harness = new ProgramHarness(a);
        DriveProgramCommand command = harness.Controller.BeginStep(
            ProgramTestSupport.InputForHz(0, 155f, driveNm: 500f));
        CheckNear(command.RequestedCarrierHz, 3950f, 1e-2f,
            "controller curve target is the linear-clamped curve value");
    }

    static void ControllerInstanceIsolation() {
        CompiledTractionProgram a = RequireProgramA();
        var first = new ProgramHarness(a);
        var second = new ProgramHarness(a);
        for (int i = 0; i < 20; i++) {
            first.Step(ProgramTestSupport.InputForHz(i, 120f, driveNm: 500f));
        }

        Check(first.Controller.IsInitialized && second.Controller.IsInitialized == false,
            "two controllers on one compiled program keep independent dispatch state");
        Check(second.Controller.StageIndex == -1 && second.State.StageId == null,
            "the second controller is untouched by the first one");
        string? firstStageBefore = first.State.StageId;
        float firstTimeBefore = first.State.ProgramTimeSeconds;

        DriveProgramState secondState = second.Step(ProgramTestSupport.InputForHz(0, 50f, driveNm: 500f));
        Check(secondState.StageId == "traction_async",
            "the second controller dispatches by its own operating point");
        Check(first.State.StageId == firstStageBefore &&
              ProgramTestSupport.SameBits(first.State.ProgramTimeSeconds, firstTimeBefore),
            "running the second controller does not mutate the first one's runtime state");
        Check(first.Events.Count > 0 && second.Events.Count == 1,
            "transition logs are per vehicle (no shared state)");
        Check(ReferenceEquals(first.Program, second.Program), "the compiled program itself is shared");
    }

    static void ControllerDeterminism() {
        CompiledTractionProgram a = RequireProgramA();
        var first = new ProgramHarness(a);
        var second = new ProgramHarness(a);
        int mismatches = 0;
        for (int i = 0; i < 150; i++) {
            float fe = 20f + (i % 40) * 8f;
            bool motoring = i % 5 != 0;
            DriveProgramInput input = ProgramTestSupport.InputForHz(i, fe,
                driveNm: motoring ? 600f : 0f,
                regenNm: motoring ? 0f : 500f,
                brakePedal01: motoring ? 0f : 0.6f,
                load01: 0.15f + 0.01f * (i % 20));
            DriveProgramState stateA = first.Step(input);
            DriveProgramState stateB = second.Step(input);
            if (!ProgramTestSupport.StatesEqual(stateA, stateB)) {
                mismatches++;
            }
        }

        Check(mismatches == 0, $"identical input sequences produce identical program state (mismatches={mismatches})");
        Check(first.Events.Count == second.Events.Count &&
              first.Events.Zip(second.Events, (left, right) =>
                  left.StepIndex == right.StepIndex && left.Kind == right.Kind &&
                  left.Reason == right.Reason &&
                  string.Equals(left.FromStageId, right.FromStageId, StringComparison.Ordinal) &&
                  string.Equals(left.ToStageId, right.ToStageId, StringComparison.Ordinal) &&
                  ProgramTestSupport.SameBits(left.ProgramTimeSeconds, right.ProgramTimeSeconds))
                  .All(equal => equal),
            "identical input sequences produce identical transition logs");
    }

    static void ControllerAllocation() {
        CompiledTractionProgram a = RequireProgramA();
        var harness = new ProgramHarness(a);
        for (int i = 0; i < 600; i++) {
            harness.Step(ProgramTestSupport.InputForHz(i, 20f + (i % 50) * 6f, driveNm: 500f));
            harness.ClearEvents();
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 2000; i++) {
            harness.Step(ProgramTestSupport.InputForHz(10000 + i, 20f + (i % 50) * 6f, driveNm: 500f));
            harness.ClearEvents();
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Check(allocated < 8192,
            $"per-step program selection publishes no steady managed allocation after warm-up " +
            $"(allocated {allocated} bytes over 2000 steps)");
    }
}
