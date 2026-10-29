using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BusDriver.Core.Vehicle.Powertrain;
using BusDriver.Core.Vfs;

namespace BusDriver.Smoke;

/// <summary>
/// Shared fixtures for the TP1/TP2 traction-program test suites: repository VFS access, author-form
/// program builders, a "fake physical bridge" that turns a <see cref="DriveProgramCommand"/> back into
/// an <see cref="ElectricDriveState"/> (so the controller can be driven exactly like the real
/// <c>ElectrifiedPowertrainController</c> does), and state comparison helpers.
///
/// <para>Everything here is deterministic and headless. Only the repository <c>config/</c> directory
/// is read (through <see cref="DirectoryFs"/>, i.e. the same contract the game uses); no Godot.</para>
/// </summary>
internal static class ProgramTestSupport {
    /// <summary>60 Hz physics step used by the existing VVVF suites.</summary>
    public const float Dt = 1f / 60f;

    /// <summary>byDBus3-vvvf hardware carrier limits (profiles.json) used by the committed programs.</summary>
    public static TractionProgramHardwareLimits Limits => new(2000f, 6000f, 140f, 4);

    /// <summary>Repository root (contains <c>project.godot</c>), or null when unavailable.</summary>
    public static string? FindRepoRoot() {
        foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() }) {
            var directory = new DirectoryInfo(start);
            for (int i = 0; i < 10 && directory != null; i++, directory = directory.Parent) {
                if (File.Exists(Path.Combine(directory.FullName, "project.godot"))) {
                    return directory.FullName;
                }
            }
        }

        return null;
    }

    /// <summary>VFS rooted at the committed <c>config/</c> directory (game-relative paths).</summary>
    public static DirectoryFs? OpenConfigVfs() {
        string? root = FindRepoRoot();
        if (root == null) {
            return null;
        }

        string config = Path.Combine(root, "config");
        return Directory.Exists(config) ? new DirectoryFs(config) : null;
    }

    /// <summary>Read a text file through the config VFS (test helper; src/core never does raw file IO).</summary>
    public static string ReadVfsText(DirectoryFs vfs, string vfsPath) {
        using Stream stream = vfs.OpenRead(vfsPath);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    /// <summary>Load one of the committed programs (<c>dev_im_program_a</c> / <c>..._b</c>).</summary>
    public static CompiledTractionProgram? LoadCommitted(string programId, out DriveProgramStatus status,
                                                         out string message) {
        DirectoryFs? vfs = OpenConfigVfs();
        if (vfs == null) {
            status = DriveProgramStatus.InvalidFallback;
            message = "no repository config directory available";
            return null;
        }

        return TractionProgramLoader.Load(vfs, programId, Limits, out status, out message);
    }

    /// <summary>Load a committed program text and return its JSON (for parser-error mutation tests).</summary>
    public static string? ReadCommittedProgramText(string programId) {
        DirectoryFs? vfs = OpenConfigVfs();
        if (vfs == null) {
            return null;
        }

        string path = TractionProgramLoader.VfsPathFor(programId);
        return vfs.Exists(path) ? ReadVfsText(vfs, path) : null;
    }

    // ---------------------------------------------------------------------------------------------
    // Author-form builders
    // ---------------------------------------------------------------------------------------------

    public static TractionStageDefinition AsyncFixed(string id, float frequencyHz, float minHoldSeconds = 0f,
                                                     string? acousticMap = null) => new() {
        Id = id,
        MinHoldSeconds = minHoldSeconds,
        AcousticMap = acousticMap ?? id,
        Carrier = new TractionCarrierDefinition {
            Relation = MotorCarrierRelation.Asynchronous,
            Law = MotorCarrierLaw.Fixed,
            FrequencyHz = frequencyHz,
        },
    };

    public static TractionStageDefinition AsyncCurve(string id, string curveId, float minHoldSeconds = 0f,
                                                     string? acousticMap = null) => new() {
        Id = id,
        MinHoldSeconds = minHoldSeconds,
        AcousticMap = acousticMap ?? id,
        Carrier = new TractionCarrierDefinition {
            Relation = MotorCarrierRelation.Asynchronous,
            Law = MotorCarrierLaw.Curve,
            Curve = curveId,
        },
    };

    public static TractionStageDefinition AsyncPiecewise(string id, float hysteresisHz,
                                                         IReadOnlyList<TractionCarrierSegmentDefinition> segments,
                                                         float minHoldSeconds = 0f) => new() {
        Id = id,
        MinHoldSeconds = minHoldSeconds,
        AcousticMap = id,
        Carrier = new TractionCarrierDefinition {
            Relation = MotorCarrierRelation.Asynchronous,
            Law = MotorCarrierLaw.Piecewise,
            HysteresisHz = hysteresisHz,
            Segments = new List<TractionCarrierSegmentDefinition>(segments),
        },
    };

    public static TractionStageDefinition Synchronous(string id, float pulseRatio, float minHoldSeconds = 0f,
                                                      string? acousticMap = null) => new() {
        Id = id,
        MinHoldSeconds = minHoldSeconds,
        AcousticMap = acousticMap ?? id,
        Carrier = new TractionCarrierDefinition {
            Relation = MotorCarrierRelation.Synchronous,
            Law = MotorCarrierLaw.NotApplicable,
            PulseRatio = pulseRatio,
        },
    };

    public static TractionCurveDefinition CurveDefinition(string id, params (float X, float Y)[] points) {
        var curve = new TractionCurveDefinition { Id = id };
        foreach ((float x, float y) in points) {
            curve.Points.Add(new TractionCurvePoint(x, y));
        }

        return curve;
    }

    public static TractionEntryRegionDefinition Entry(float minHz, float maxHz, string stage) =>
        new(minHz, maxHz, stage);

    public static TractionBranchDefinition Branch(TractionBranchKind kind,
                                                  IReadOnlyList<TractionEntryRegionDefinition> entries,
                                                  IReadOnlyList<TractionTransitionDefinition>? transitions = null) =>
        new() {
            Kind = kind,
            Id = kind.ToString().ToLowerInvariant(),
            EntryRegions = new List<TractionEntryRegionDefinition>(entries),
            Transitions = transitions == null
                ? new List<TractionTransitionDefinition>()
                : new List<TractionTransitionDefinition>(transitions),
        };

    /// <summary>
    /// Guarded transition. Only the specified bounds are set; an empty guard is a compile error on
    /// purpose (unconditional transitions are not supported).
    /// </summary>
    public static TractionTransitionDefinition Transition(string from, string to, int priority,
                                                          float? electricalHzGte = null,
                                                          float? electricalHzLte = null,
                                                          float? absRpmGte = null,
                                                          float? absRpmLte = null,
                                                          float? load01Gte = null,
                                                          float? load01Lte = null,
                                                          float guardHoldSeconds = 0f,
                                                          TractionTransitionKind kind =
                                                              TractionTransitionKind.CarrierChange) => new() {
        From = from,
        To = to,
        Priority = priority,
        GuardHoldSeconds = guardHoldSeconds,
        Kind = kind,
        When = new TractionGuardDefinition {
            ElectricalHzGte = electricalHzGte,
            ElectricalHzLte = electricalHzLte,
            AbsRpmGte = absRpmGte,
            AbsRpmLte = absRpmLte,
            Load01Gte = load01Gte,
            Load01Lte = load01Lte,
        },
    };

    /// <summary>
    /// A small, valid three-branch program used as the mutation base by the compiler validation cases.
    /// Async-only (fits the byDBus3 hardware limits) so each negative test can mutate exactly one thing.
    /// </summary>
    public static TractionProgramDefinition BaseDefinition() {
        var definition = new TractionProgramDefinition {
            SchemaVersion = 1,
            Id = "test_program",
            FallbackStage = "traction_low",
            AudioTransitionSeconds = 0.08f,
            Synchronization = new TractionSynchronizationDefinition {
                CaptureTimeoutSeconds = 0.30f,
                FrequencyRatioTolerance = 0.002f,
                LostLockFallsBack = true,
            },
        };
        definition.Curves.Add(CurveDefinition("async_curve", (0f, 2000f), (60f, 3000f), (160f, 4000f)));
        definition.Stages.Add(AsyncFixed("traction_low", 2400f));
        definition.Stages.Add(AsyncCurve("traction_mid", "async_curve"));
        definition.Stages.Add(Synchronous("traction_high", 15f));
        definition.Stages.Add(AsyncFixed("regen_low", 3000f));
        definition.Stages.Add(AsyncFixed("coast_hold", 2800f));
        definition.Branches.Add(Branch(TractionBranchKind.Motoring,
            new[] { Entry(0f, 100f, "traction_low"), Entry(100f, float.PositiveInfinity, "traction_mid") },
            new[] {
                Transition("traction_low", "traction_mid", 1, electricalHzGte: 100f,
                           guardHoldSeconds: 0.05f),
                Transition("traction_mid", "traction_low", 1, electricalHzLte: 90f,
                           guardHoldSeconds: 0.05f),
            }));
        definition.Branches.Add(Branch(TractionBranchKind.Regenerating,
            new[] { Entry(0f, float.PositiveInfinity, "regen_low") }));
        definition.Branches.Add(Branch(TractionBranchKind.Coasting,
            new[] { Entry(0f, float.PositiveInfinity, "coast_hold") }));
        return definition;
    }

    /// <summary>Replace all branches of a definition (keeps stages/curves/fallback unless replaced).</summary>
    public static void SetBranches(TractionProgramDefinition definition,
                                   params TractionBranchDefinition[] branches) {
        definition.Branches = new List<TractionBranchDefinition>(branches);
    }

    public static void SetMotoring(TractionProgramDefinition definition,
                                   IReadOnlyList<TractionEntryRegionDefinition> entries,
                                   IReadOnlyList<TractionTransitionDefinition>? transitions = null) {
        definition.Branches[0] = Branch(TractionBranchKind.Motoring, entries, transitions);
    }

    /// <summary>Shared motoring/regenerating/coasting branches for a given stage table (async-only).</summary>
    public static void SetSimpleBranches(TractionProgramDefinition definition, string motoringStage,
                                         string regenStage = "regen_low", string coastStage = "coast_hold",
                                         IReadOnlyList<TractionTransitionDefinition>? motoringTransitions = null) {
        SetBranches(definition,
            Branch(TractionBranchKind.Motoring,
                new[] { Entry(0f, float.PositiveInfinity, motoringStage) }, motoringTransitions),
            Branch(TractionBranchKind.Regenerating,
                new[] { Entry(0f, float.PositiveInfinity, regenStage) }),
            Branch(TractionBranchKind.Coasting,
                new[] { Entry(0f, float.PositiveInfinity, coastStage) }));
    }

    // ---------------------------------------------------------------------------------------------
    // Compiler / loader helpers
    // ---------------------------------------------------------------------------------------------

    public static bool TryCompile(TractionProgramDefinition definition, out CompiledTractionProgram? program,
                                  out string error) =>
        TractionProgramCompiler.TryCompile(definition, "test://program.json", 0xA1B2C3D4u, Limits,
                                           out program, out error);

    public static bool TryCompile(TractionProgramDefinition definition, in TractionProgramHardwareLimits limits,
                                  out CompiledTractionProgram? program, out string error) =>
        TractionProgramCompiler.TryCompile(definition, "test://program.json", 0xA1B2C3D4u, limits,
                                           out program, out error);

    public static CompiledTractionProgram? LoadFromText(string? json, string sourcePath, string? expectedId,
                                                        out DriveProgramStatus status, out string message) =>
        TractionProgramLoader.LoadFromText(json, sourcePath, expectedId, Limits, out status, out message);

    // ---------------------------------------------------------------------------------------------
    // State comparison (the controller-freeze tests need bit-exact comparisons)
    // ---------------------------------------------------------------------------------------------

    public static bool StatesEqual(in DriveProgramState a, in DriveProgramState b, bool compareStepIndex = true) {
        if (compareStepIndex && a.StepIndex != b.StepIndex) {
            return false;
        }

        return a.Status == b.Status &&
               string.Equals(a.ProgramId, b.ProgramId, StringComparison.Ordinal) &&
               string.Equals(a.StageId, b.StageId, StringComparison.Ordinal) &&
               string.Equals(a.BranchId, b.BranchId, StringComparison.Ordinal) &&
               string.Equals(a.AcousticMapId, b.AcousticMapId, StringComparison.Ordinal) &&
               a.BranchIndex == b.BranchIndex &&
               a.StageIndex == b.StageIndex &&
               a.RequestedOperatingMode == b.RequestedOperatingMode &&
               a.OperatingMode == b.OperatingMode &&
               a.RotationDirection == b.RotationDirection &&
               a.TransitionKind == b.TransitionKind &&
               a.TransitionReason == b.TransitionReason &&
               a.TransitionSequence == b.TransitionSequence &&
               a.SynchronizationState == b.SynchronizationState &&
               a.CarrierRelation == b.CarrierRelation &&
               a.CarrierLaw == b.CarrierLaw &&
               a.CarrierSource == b.CarrierSource &&
               a.CarrierAvailable == b.CarrierAvailable &&
               a.CarrierLimited == b.CarrierLimited &&
               a.SafetyOverride == b.SafetyOverride &&
               a.ExcitationEnabled == b.ExcitationEnabled &&
               SameBits(a.ProgramTimeSeconds, b.ProgramTimeSeconds) &&
               SameBits(a.RequestedCarrierHz, b.RequestedCarrierHz) &&
               SameBits(a.ResolvedCarrierHz, b.ResolvedCarrierHz) &&
               SameBits(a.RequestedPulseRatio, b.RequestedPulseRatio) &&
               SameBits(a.ResolvedPulseRatio, b.ResolvedPulseRatio) &&
               SameBits(a.VoltageRequestV, b.VoltageRequestV) &&
               SameBits(a.AvailableVoltageV, b.AvailableVoltageV) &&
               SameBits(a.VoltageUtilization, b.VoltageUtilization) &&
               a.VoltageUtilizationAvailable == b.VoltageUtilizationAvailable &&
               SameBits(a.TransitionProgress, b.TransitionProgress);
    }

    public static bool SameBits(float a, float b) =>
        BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);

    /// <summary>Build the controller input exactly like <c>ElectrifiedPowertrainController</c> does.</summary>
    public static DriveProgramInput InputFromCandidate(in InductionMotorVvvfModel.CandidatePoint candidate,
                                                       long step, float dt, float motorOmegaRadPerSec,
                                                       float driveRequestNm, float regenRequestNm,
                                                       float brakePedal01 = 0f,
                                                       bool hvReady = true,
                                                       bool drivePermitted = true,
                                                       bool grounded = true,
                                                       bool mechanicalPath = true,
                                                       bool absActive = false,
                                                       bool shiftInProgress = false,
                                                       bool safetyFault = false,
                                                       float dcBusVoltageV = 645f,
                                                       float previousResolvedCarrierHz = 0f) => new() {
        StepIndex = step,
        Dt = dt,
        ElectricalHz = candidate.ElectricalFrequencyHz,
        MotoringRequestNm = driveRequestNm,
        RegeneratingRequestNm = regenRequestNm,
        Load01 = candidate.Load01,
        BrakePedal01 = brakePedal01,
        PreviousResolvedCarrierHz = previousResolvedCarrierHz,
        MechanicalRpm = motorOmegaRadPerSec * 60f / (2f * MathF.PI),
        DcBusVoltageV = dcBusVoltageV,
        BaseFrequencyHz = 140f,
        CarrierMinHz = 2000f,
        CarrierMaxHz = 6000f,
        MaxSpeedRadPerSec = 6000f * 2f * MathF.PI / 60f,
        HvReady = hvReady,
        DrivePermitted = drivePermitted,
        Grounded = grounded,
        MechanicalPathEngaged = mechanicalPath,
        AbsActive = absActive,
        ShiftInProgress = shiftInProgress,
        SafetyFault = safetyFault,
    };

    /// <summary>Convenience: build a controller input directly from an electrical frequency.</summary>
    public static DriveProgramInput InputForHz(long step, float electricalHz, float dt = Dt,
                                               float driveNm = 0f, float regenNm = 0f,
                                               float brakePedal01 = 0f, float load01 = 0.5f,
                                               bool hvReady = true, bool drivePermitted = true,
                                               bool grounded = true, bool mechanicalPath = true,
                                               bool absActive = false, bool shiftInProgress = false,
                                               bool safetyFault = false,
                                               float previousResolvedCarrierHz = 0f) => new() {
        StepIndex = step,
        Dt = dt,
        ElectricalHz = electricalHz,
        MotoringRequestNm = driveNm,
        RegeneratingRequestNm = regenNm,
        Load01 = load01,
        BrakePedal01 = brakePedal01,
        PreviousResolvedCarrierHz = previousResolvedCarrierHz,
        MechanicalRpm = electricalHz * 60f / 4f,
        DcBusVoltageV = 645f,
        BaseFrequencyHz = 140f,
        CarrierMinHz = 2000f,
        CarrierMaxHz = 6000f,
        MaxSpeedRadPerSec = 6000f * 2f * MathF.PI / 60f,
        HvReady = hvReady,
        DrivePermitted = drivePermitted,
        Grounded = grounded,
        MechanicalPathEngaged = mechanicalPath,
        AbsActive = absActive,
        ShiftInProgress = shiftInProgress,
        SafetyFault = safetyFault,
    };
}

/// <summary>
/// Minimal in-memory VFS used to prove loader/parsing semantics without touching the filesystem.
/// </summary>
internal sealed class ProgramMapVfs : IVirtualFileSystem {
    readonly Dictionary<string, string> _files = new(StringComparer.OrdinalIgnoreCase);

    public string this[string path] {
        set => _files[Normalize(path)] = value;
    }

    public bool Exists(string gameRelativePath) => _files.ContainsKey(Normalize(gameRelativePath));

    public Stream OpenRead(string gameRelativePath) {
        string normalized = Normalize(gameRelativePath);
        if (!_files.TryGetValue(normalized, out string? content)) {
            throw new FileNotFoundException($"not found in map VFS: {normalized}", normalized);
        }

        return new MemoryStream(Encoding.UTF8.GetBytes(content), writable: false);
    }

    public IEnumerable<string> EnumerateFiles(string prefix, string searchPattern = "*") =>
        Array.Empty<string>();

    static string Normalize(string path) => path.Replace('\\', '/').TrimStart('/');
}

/// <summary>
/// VFS that fails loudly on any access: an invalid program id must be rejected before any IO happens.
/// </summary>
internal sealed class ProgramThrowingVfs : IVirtualFileSystem {
    public int AccessCount;

    public bool Exists(string gameRelativePath) {
        AccessCount++;
        throw new IOException("unexpected VFS access: id validation should have rejected this path");
    }

    public Stream OpenRead(string gameRelativePath) {
        AccessCount++;
        throw new IOException("unexpected VFS access: id validation should have rejected this path");
    }

    public IEnumerable<string> EnumerateFiles(string prefix, string searchPattern = "*") =>
        Array.Empty<string>();
}

/// <summary>
/// Fake physical bridge for controller-level tests: executes the program command the way the average
/// VVVF model does (slew-limited carrier, hardware clamping, a locked sync stage tracks q·f_e directly)
/// and feeds the resulting <see cref="ElectricDriveState"/> back through
/// <see cref="TractionProgramController.ObserveImplementation"/>. This is the same ordering the real
/// <c>ElectrifiedPowertrainController</c> uses: candidate point → BeginStep → model Step → Observe.
/// </summary>
internal sealed class ProgramHarness {
    readonly TractionProgramController _controller;
    readonly List<TractionTransitionEvent> _events = new();
    float _carrierHz;
    bool _modulating;

    public ProgramHarness(CompiledTractionProgram program, float initialCarrierHz = 4000f,
                          float slewHzPerSecond = 6000f) {
        _controller = new TractionProgramController(program);
        _carrierHz = initialCarrierHz;
        SlewHzPerSecond = slewHzPerSecond;
        CarrierMinHz = 2000f;
        CarrierMaxHz = 6000f;
        ExcitationHvReady = true;
    }

    public TractionProgramController Controller => _controller;

    public CompiledTractionProgram Program => _controller.Program;

    public DriveProgramState State => _controller.State;

    public DriveProgramCommand Command => _controller.Command;

    public IReadOnlyList<TractionTransitionEvent> Events => _events;

    public void ClearEvents() => _events.Clear();

    public float SlewHzPerSecond { get; set; }

    public float CarrierMinHz { get; set; }

    public float CarrierMaxHz { get; set; }

    public bool ExcitationHvReady { get; set; }

    /// <summary>Resolved (executed) carrier of the last step, Hz (0 while not modulating).</summary>
    public float ResolvedCarrierHz => _modulating ? _carrierHz : 0f;

    /// <summary>Run one full program step; returns the published state after the simulated observation.</summary>
    public DriveProgramState Step(in DriveProgramInput rawInput) {
        DriveProgramInput input = rawInput;
        input.CarrierMinHz = CarrierMinHz;
        input.CarrierMaxHz = CarrierMaxHz;
        input.PreviousResolvedCarrierHz = _modulating ? _carrierHz : 0f;
        _lastElectricalHz = MathF.Abs(input.ElectricalHz);

        DriveProgramCommand command = _controller.BeginStep(input);
        float requested = 0f;
        bool limited = false;
        bool hv = input.HvReady;
        // Upstream safety is authoritative: only a command that says the carrier hardware is
        // available may modulate (SafetyFault / HV-off steps publish no carrier at all).
        bool modulating = command.Active && hv && command.CarrierHardwareAvailable;
        if (modulating) {
            ExecuteCarrier(command, input.Dt, out requested, out limited);
        }

        _modulating = modulating;

        var drive = new ElectricDriveState {
            Available = true,
            Model = MotorDriveModel.ImVvvf,
            PolePairs = 4,
            ElectricalFrequencyHz = MathF.Abs(input.ElectricalHz),
            StatorVoltageV = 200f,
            FluxPerUnit = 1f,
            CarrierFrequencyHz = _modulating ? _carrierHz : 0f,
            Modulation = _modulating ? ModulationFor(command) : MotorModulationMode.None,
            ExcitationEnabled = _modulating && input.Dt > 0f && ExcitationHvReady,
            Load01 = Math.Clamp(input.Load01, 0f, 1f),
            CurrentProvenance = MotorCurrentProvenance.Estimated,
            StatorCurrentArms = 100f,
            RequestedCarrierHz = _modulating ? requested : 0f,
            CarrierLimited = limited,
            RequestedPulseRatio = command.CarrierRelation == MotorCarrierRelation.Synchronous
                ? command.PulseRatio
                : 0f,
            ResolvedPulseRatio = MathF.Abs(input.ElectricalHz) > 0.1f && _modulating && _carrierHz > 0.1f
                ? _carrierHz / MathF.Abs(input.ElectricalHz)
                : 0f,
            VoltageRequestV = 200f,
            AvailableVoltageV = 290f,
            VoltageUtilizationAvailable = true,
            VoltageUtilization = 200f / 290f,
            PowerRegion = ElectricPowerRegion.ConstantFlux,
            RotationDirection = input.MechanicalRpm > 1f
                ? RotationDirection.Forward
                : input.MechanicalRpm < -1f
                    ? RotationDirection.Reverse
                    : RotationDirection.Standstill,
        };

        _controller.ObserveImplementation(drive, paused: input.Dt <= 0f);
        DrainEvents();
        return _controller.State;
    }

    void ExecuteCarrier(in DriveProgramCommand command, float dt, out float requested, out bool limited) {
        float electricalHz = MathF.Abs(_lastElectricalHz);
        if (command.CarrierRelation == MotorCarrierRelation.Synchronous) {
            requested = command.PulseRatio * electricalHz;
            limited = requested < CarrierMinHz - 0.5f || requested > CarrierMaxHz + 0.5f;
            float target = Math.Clamp(requested, CarrierMinHz, CarrierMaxHz);
            if (!limited && command.SynchronizationState == SynchronizationState.Locked) {
                // Locked average synchronization: the executed carrier follows q·f_e directly.
                _carrierHz = target;
            } else if (dt > 0f) {
                SlewTo(target, dt);
            }

            return;
        }

        requested = float.IsFinite(command.RequestedCarrierHz)
            ? command.RequestedCarrierHz
            : (_modulating ? _carrierHz : 0f);
        limited = requested < CarrierMinHz - 0.5f || requested > CarrierMaxHz + 0.5f;
        if (dt > 0f) {
            SlewTo(Math.Clamp(requested, CarrierMinHz, CarrierMaxHz), dt);
        }
    }

    float _lastElectricalHz;

    void SlewTo(float target, float dt) {
        float maxDelta = MathF.Max(0f, SlewHzPerSecond) * dt;
        _carrierHz = Math.Clamp(
            _carrierHz + Math.Clamp(target - _carrierHz, -maxDelta, maxDelta),
            CarrierMinHz, CarrierMaxHz);
    }

    void DrainEvents() {
        while (_controller.TryDequeueTransition(out TractionTransitionEvent item)) {
            _events.Add(item);
        }
    }

    static MotorModulationMode ModulationFor(in DriveProgramCommand command) {
        if (command.CarrierRelation == MotorCarrierRelation.Synchronous) {
            return MotorModulationMode.SynchronousPwm;
        }

        return command.CarrierLaw switch {
            MotorCarrierLaw.Curve => MotorModulationMode.AsynchronousCurve,
            MotorCarrierLaw.Piecewise => MotorModulationMode.SegmentedCarrier,
            _ => MotorModulationMode.FixedCarrier,
        };
    }
}
