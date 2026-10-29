using System;
using System.Collections.Generic;
using System.Globalization;

namespace BusDriver.Core.Vehicle.Powertrain;

// ---------------------------------------------------------------------------------------------
// TP1: authoring form + compiler for a data-driven traction program
// (docs/vvvf-traction-program-design.md §5, §7).
//
// Author form (`TractionProgramDefinition` and friends) is plain data. The compiler validates it
// and produces an immutable `CompiledTractionProgram` with numeric indices: no strings, dictionaries,
// scripts, reflection or expression evaluation are used on the per-step hot path.
//
// Everything here is engine-independent: no VFS, no Godot, no file IO (the VFS loader lives in
// TractionProgramLoader). Invalid/unsupported configurations are rejected with an explicit,
// JSON-path-qualified reason — never silently downgraded or "accepted because the field parsed".
// ---------------------------------------------------------------------------------------------

/// <summary>Maximum supported stage count (bounded configuration, no unbounded hot-path work).</summary>
public static class TractionProgramLimits {
    public const int MaxStages = 64;
    public const int MaxCurves = 16;
    public const int MaxPointsPerCurve = 64;
    public const int MaxEntryRegionsPerBranch = 32;
    public const int MaxTransitionsPerBranch = 128;
    public const int MaxSegmentsPerStage = 16;
    public const int MaxProgramIdLength = 64;
    public const float MaxAudioTransitionSeconds = 2f;
}

/// <summary>Restricted identifier rules shared by program ids, stage ids and acoustic map ids.</summary>
public static class TractionProgramIdentifier {
    /// <summary>
    /// Program id: <c>[A-Za-z0-9_][A-Za-z0-9_.-]{0,63}</c>; traversal/absolute paths are rejected.
    /// </summary>
    public static bool IsValid(string? id) {
        if (string.IsNullOrWhiteSpace(id) || id.Length > TractionProgramLimits.MaxProgramIdLength) {
            return false;
        }

        if (id[0] == '.' || id[0] is '/' or '\\' or ':') {
            return false;
        }

        for (int i = 0; i < id.Length; i++) {
            char c = id[i];
            bool valid = c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '-' or '.';
            if (!valid) {
                return false;
            }
        }

        return !id.Contains("..", StringComparison.Ordinal);
    }

    /// <summary>Stage / acoustic-map identifier: same restricted character set, must be non-empty.</summary>
    public static bool IsValidLocalId(string? id) {
        if (string.IsNullOrWhiteSpace(id) || id.Length > TractionProgramLimits.MaxProgramIdLength) {
            return false;
        }

        for (int i = 0; i < id.Length; i++) {
            char c = id[i];
            bool valid = c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '-';
            if (!valid) {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// Hardware limits a compiled program must stay compatible with. Static compilation cannot replace
/// per-step runtime clamping; it only rejects programs whose declared targets are provably outside
/// the hardware range.
/// </summary>
public readonly struct TractionProgramHardwareLimits {
    public readonly float CarrierMinHz;
    public readonly float CarrierMaxHz;
    public readonly float BaseFrequencyHz;
    public readonly int PolePairs;
    public readonly bool Provided;

    public TractionProgramHardwareLimits(float carrierMinHz, float carrierMaxHz, float baseFrequencyHz,
                                         int polePairs) {
        CarrierMinHz = carrierMinHz;
        CarrierMaxHz = carrierMaxHz;
        BaseFrequencyHz = baseFrequencyHz;
        PolePairs = polePairs;
        Provided = float.IsFinite(carrierMinHz) && float.IsFinite(carrierMaxHz) &&
                   carrierMaxHz > carrierMinHz;
    }

    /// <summary>No hardware limits supplied: static hardware-compatibility checks are skipped.</summary>
    public static TractionProgramHardwareLimits Unspecified => default;

    /// <summary>Derive limits from the induction-motor hardware definition (null-safe).</summary>
    public static TractionProgramHardwareLimits FromInduction(InductionMotorDefinition? induction) {
        if (induction == null) {
            return default;
        }

        return new TractionProgramHardwareLimits(
            induction.CarrierMinHz,
            induction.CarrierMaxHz,
            induction.BaseFrequencyHz,
            induction.PolePairs);
    }
}

// ---------------------------------------------------------------------------------------------
// Author form
// ---------------------------------------------------------------------------------------------

/// <summary>Authoring form of a complete traction program (one VFS JSON file).</summary>
public sealed class TractionProgramDefinition {
    public int SchemaVersion = 1;
    public string Id = "";
    public MotorControlStrategy ControlStrategy = MotorControlStrategy.LegacyAverageVf;
    public MotorWaveformFamily WaveformFamily = MotorWaveformFamily.LegacyAveragePwm;
    public MotorModulationRegion ModulationRegion = MotorModulationRegion.Linear;
    public MotorIdlePolicy IdlePolicy = MotorIdlePolicy.LegacyExcitation;
    public List<TractionCurveDefinition> Curves = new();
    public List<TractionStageDefinition> Stages = new();
    public List<TractionBranchDefinition> Branches = new();
    public string FallbackStage = "";
    public TractionSynchronizationDefinition Synchronization = new();
    public float AudioTransitionSeconds = 0.08f;

    // ---- schema v2 ----
    public TractionScheduleDefinition Schedule = new();
    public TractionSourceMetadataDefinition Source = new();
}

/// <summary>Schema-v2 schedule: explicit axis, unit and narrow-window redispatch policy.</summary>
public sealed class TractionScheduleDefinition {
    public TractionScheduleAxis Axis = TractionScheduleAxis.ElectricalHzAbs;
    public string Unit = "Hz";
    public float EntryHysteresis;
    public TractionRedispatchMode Redispatch = TractionRedispatchMode.None;
}

/// <summary>Schema-v2 source/assumption metadata (documented, never silently a vendor calibration).</summary>
public sealed class TractionSourceMetadataDefinition {
    public string SourceType = "";
    public string KnownParameters = "";
    public string AssumptionParameters = "";
    public string AlgorithmVersion = "";
    public bool VendorCalibrated;
}

/// <summary>Authoring form of one carrier curve (input is always |f_e|, output Hz).</summary>
public sealed class TractionCurveDefinition {
    public string Id = "";
    public string Input = "electrical_hz_abs";
    public string OutputUnit = "hz";
    public string Interpolation = "linear_clamped";
    public List<TractionCurvePoint> Points = new();
}

/// <summary>One curve point (x = |f_e| Hz, y = carrier Hz).</summary>
public struct TractionCurvePoint {
    public float X;
    public float Y;

    public TractionCurvePoint(float x, float y) {
        X = x;
        Y = y;
    }
}

/// <summary>Authoring form of one modulation stage.</summary>
public sealed class TractionStageDefinition {
    public string Id = "";
    public TractionCarrierDefinition Carrier = new();

    /// <summary>Schema-v2 per-stage modulation description (null for schema v1).</summary>
    public TractionStageModulationDefinition? Modulation;
    public float MinHoldSeconds;
    public string AcousticMap = "";

    /// <summary>Schema-v2 carrier transition policy (v1 keeps the legacy slew).</summary>
    public CarrierTransitionKind CarrierTransition = CarrierTransitionKind.Slew;
}

/// <summary>Schema-v2 per-stage modulation contract (discriminated by <see cref="Kind"/>).</summary>
public sealed class TractionStageModulationDefinition {
    /// <summary>Modulation kind text (asynchronous_pwm/synchronous_pwm/corner_fold/six_step + aliases).</summary>
    public string Kind = "";

    /// <summary>Named reference algorithm (validated against the implementation).</summary>
    public string Algorithm = "";

    /// <summary>Asynchronous carrier description (kind=asynchronous_pwm).</summary>
    public TractionCarrierDefinition Carrier = new();

    /// <summary>Synchronous pulse number (kind=synchronous_pwm); q itself is not a waveform.</summary>
    public int PulseNumber;

    /// <summary>Corner-fold start angle in degrees at the entry-region low edge (kind=corner_fold).</summary>
    public float FoldAngleStartDeg;

    /// <summary>Corner-fold end angle in degrees at the entry-region high edge (kind=corner_fold).</summary>
    public float FoldAngleEndDeg;
}

/// <summary>Authoring form of a stage's carrier description.</summary>
public sealed class TractionCarrierDefinition {
    public MotorCarrierRelation Relation = MotorCarrierRelation.Asynchronous;
    public MotorCarrierLaw Law = MotorCarrierLaw.Fixed;
    public string Curve = "";
    public float FrequencyHz;
    public float PulseRatio;
    public float HysteresisHz = 4f;
    public List<TractionCarrierSegmentDefinition> Segments = new();
}

/// <summary>One piecewise carrier band (applies while |f_e| &lt;= <see cref="MaxElectricalHz"/>).</summary>
public struct TractionCarrierSegmentDefinition {
    public float MaxElectricalHz;
    public float CarrierHz;

    public TractionCarrierSegmentDefinition(float maxElectricalHz, float carrierHz) {
        MaxElectricalHz = maxElectricalHz;
        CarrierHz = carrierHz;
    }
}

/// <summary>Authoring form of one branch (entry regions + transitions).</summary>
public sealed class TractionBranchDefinition {
    public TractionBranchKind Kind = TractionBranchKind.Motoring;
    public string Id = "";
    public List<TractionEntryRegionDefinition> EntryRegions = new();
    public List<TractionTransitionDefinition> Transitions = new();
}

/// <summary>Half-open entry region <c>[MinElectricalHz, MaxElectricalHz)</c>; max may be +infinity.</summary>
public struct TractionEntryRegionDefinition {
    public float MinElectricalHz;
    public float MaxElectricalHz;
    public string Stage;

    public TractionEntryRegionDefinition(float minElectricalHz, float maxElectricalHz, string stage) {
        MinElectricalHz = minElectricalHz;
        MaxElectricalHz = maxElectricalHz;
        Stage = stage;
    }
}

/// <summary>Authoring form of one typed-AND guard transition.</summary>
public sealed class TractionTransitionDefinition {
    public string From = "";
    public string To = "";
    public int Priority = 1;
    public TractionGuardDefinition When = new();
    public float GuardHoldSeconds;
    public TractionTransitionKind Kind = TractionTransitionKind.StageChange;
}

/// <summary>
/// Authoring form of a transition guard: a typed AND of optional bounds. OR requirements must be
/// expressed as separate transition entries (no expression evaluation).
/// </summary>
public sealed class TractionGuardDefinition {
    public float? ElectricalHzGte;
    public float? ElectricalHzLte;
    public float? ScheduleGte;
    public float? ScheduleLte;
    public float? AbsRpmGte;
    public float? AbsRpmLte;
    public float? Load01Gte;
    public float? Load01Lte;

    public bool IsEmpty =>
        ElectricalHzGte == null && ElectricalHzLte == null &&
        ScheduleGte == null && ScheduleLte == null &&
        AbsRpmGte == null && AbsRpmLte == null &&
        Load01Gte == null && Load01Lte == null;
}

/// <summary>Authoring form of synchronization capture / lock-loss policy.</summary>
public sealed class TractionSynchronizationDefinition {
    public float CaptureTimeoutSeconds = 0.30f;
    public float FrequencyRatioTolerance = 0.002f;

    /// <summary>True = fall back to the declared fallback stage on capture timeout / lock loss.</summary>
    public bool LostLockFallsBack = true;
}

// ---------------------------------------------------------------------------------------------
// Compiled form (immutable after compilation)
// ---------------------------------------------------------------------------------------------

/// <summary>Compiled linear-clamped curve.</summary>
public sealed class TractionCurve {
    public string Id = "";
    public float[] X = Array.Empty<float>();
    public float[] Y = Array.Empty<float>();

    /// <summary>Linear interpolation clamped to the first/last point (explicit linear_clamped rule).</summary>
    public float Evaluate(float x) {
        int count = X.Length;
        if (count == 0) {
            return 0f;
        }

        if (!float.IsFinite(x) || x <= X[0]) {
            return Y[0];
        }

        if (x >= X[count - 1]) {
            return Y[count - 1];
        }

        int low = 0;
        int high = count - 1;
        while (high - low > 1) {
            int mid = (low + high) >> 1;
            if (X[mid] <= x) {
                low = mid;
            } else {
                high = mid;
            }
        }

        float span = X[high] - X[low];
        if (!(span > 1e-6f)) {
            return Y[low];
        }

        float t = (x - X[low]) / span;
        return Y[low] + (Y[high] - Y[low]) * t;
    }
}

/// <summary>Compiled modulation stage.</summary>
public sealed class TractionStage {
    public string Id = "";
    public int Index;
    public string AcousticMapId = "";
    public MotorCarrierRelation Relation;
    public MotorCarrierLaw Law;
    public float MinHoldSeconds;
    public float FixedCarrierHz;
    public TractionCurve? Curve;
    public float PulseRatio;
    public float[] SegmentMaxElectricalHz = Array.Empty<float>();
    public float[] SegmentCarrierHz = Array.Empty<float>();
    public float SegmentHysteresisHz;

    // ---- schema v2 ----
    public ModulationPattern Pattern = ModulationReference.BuildLegacyCarrier();
    public CarrierTransitionKind CarrierTransition = CarrierTransitionKind.Slew;
    public float FoldAngleStartRad;
    public float FoldAngleEndRad;
    public float FoldRangeMin;
    public float FoldRangeMax = float.PositiveInfinity;

    public bool IsSynchronous => Relation == MotorCarrierRelation.Synchronous;
    public bool IsSixStep => Pattern.Kind == ModulationKind.SixStep;
    public bool IsCornerFold => Pattern.Kind == ModulationKind.CornerFold;
    public bool IsNewModulation => Pattern.Kind != ModulationKind.LegacyCarrier;
}

/// <summary>Compiled typed-AND guard.</summary>
public readonly struct TractionGuardCondition {
    public readonly bool HasElectricalHzGte;
    public readonly float ElectricalHzGte;
    public readonly bool HasElectricalHzLte;
    public readonly float ElectricalHzLte;
    public readonly bool HasScheduleGte;
    public readonly float ScheduleGte;
    public readonly bool HasScheduleLte;
    public readonly float ScheduleLte;
    public readonly bool HasAbsRpmGte;
    public readonly float AbsRpmGte;
    public readonly bool HasAbsRpmLte;
    public readonly float AbsRpmLte;
    public readonly bool HasLoad01Gte;
    public readonly float Load01Gte;
    public readonly bool HasLoad01Lte;
    public readonly float Load01Lte;

    public TractionGuardCondition(bool hasElectricalHzGte, float electricalHzGte,
                                  bool hasElectricalHzLte, float electricalHzLte,
                                  bool hasScheduleGte, float scheduleGte,
                                  bool hasScheduleLte, float scheduleLte,
                                  bool hasAbsRpmGte, float absRpmGte,
                                  bool hasAbsRpmLte, float absRpmLte,
                                  bool hasLoad01Gte, float load01Gte,
                                  bool hasLoad01Lte, float load01Lte) {
        HasElectricalHzGte = hasElectricalHzGte;
        ElectricalHzGte = electricalHzGte;
        HasElectricalHzLte = hasElectricalHzLte;
        ElectricalHzLte = electricalHzLte;
        HasScheduleGte = hasScheduleGte;
        ScheduleGte = scheduleGte;
        HasScheduleLte = hasScheduleLte;
        ScheduleLte = scheduleLte;
        HasAbsRpmGte = hasAbsRpmGte;
        AbsRpmGte = absRpmGte;
        HasAbsRpmLte = hasAbsRpmLte;
        AbsRpmLte = absRpmLte;
        HasLoad01Gte = hasLoad01Gte;
        Load01Gte = load01Gte;
        HasLoad01Lte = hasLoad01Lte;
        Load01Lte = load01Lte;
    }

    public bool IsEmpty =>
        !HasElectricalHzGte && !HasElectricalHzLte && !HasScheduleGte && !HasScheduleLte &&
        !HasAbsRpmGte && !HasAbsRpmLte && !HasLoad01Gte && !HasLoad01Lte;

    /// <summary>Evaluate the typed AND for the candidate point (schedule value + electrical context).</summary>
    public bool IsSatisfied(float electricalHzAbs, float scheduleValue, float absRpm, float load01) {
        if (HasElectricalHzGte && !(electricalHzAbs >= ElectricalHzGte)) {
            return false;
        }

        if (HasElectricalHzLte && !(electricalHzAbs <= ElectricalHzLte)) {
            return false;
        }

        if (HasScheduleGte && !(scheduleValue >= ScheduleGte)) {
            return false;
        }

        if (HasScheduleLte && !(scheduleValue <= ScheduleLte)) {
            return false;
        }

        if (HasAbsRpmGte && !(absRpm >= AbsRpmGte)) {
            return false;
        }

        if (HasAbsRpmLte && !(absRpm <= AbsRpmLte)) {
            return false;
        }

        if (HasLoad01Gte && !(load01 >= Load01Gte)) {
            return false;
        }

        if (HasLoad01Lte && !(load01 <= Load01Lte)) {
            return false;
        }

        return true;
    }

    /// <summary>
    /// True when some operating point satisfies both guards. Used to reject zero-residency
    /// reciprocal transitions that could oscillate every step.
    /// </summary>
    public bool Overlaps(in TractionGuardCondition other) {
        return BoundsOverlap(HasElectricalHzGte, ElectricalHzGte, HasElectricalHzLte, ElectricalHzLte,
                             other.HasElectricalHzGte, other.ElectricalHzGte,
                             other.HasElectricalHzLte, other.ElectricalHzLte) &&
               BoundsOverlap(HasScheduleGte, ScheduleGte, HasScheduleLte, ScheduleLte,
                             other.HasScheduleGte, other.ScheduleGte,
                             other.HasScheduleLte, other.ScheduleLte) &&
               BoundsOverlap(HasAbsRpmGte, AbsRpmGte, HasAbsRpmLte, AbsRpmLte,
                             other.HasAbsRpmGte, other.AbsRpmGte,
                             other.HasAbsRpmLte, other.AbsRpmLte) &&
               BoundsOverlap(HasLoad01Gte, Load01Gte, HasLoad01Lte, Load01Lte,
                             other.HasLoad01Gte, other.Load01Gte,
                             other.HasLoad01Lte, other.Load01Lte);
    }

    static bool BoundsOverlap(bool hasGteA, float gteA, bool hasLteA, float lteA,
                              bool hasGteB, float gteB, bool hasLteB, float lteB) {
        float lower = hasGteA && hasGteB ? MathF.Max(gteA, gteB) : hasGteA ? gteA : hasGteB ? gteB : float.NegativeInfinity;
        float upper = hasLteA && hasLteB ? MathF.Min(lteA, lteB) : hasLteA ? lteA : hasLteB ? lteB : float.PositiveInfinity;
        return lower <= upper;
    }
}

/// <summary>Compiled transition of one branch.</summary>
public sealed class TractionTransition {
    public int Index;
    public int FromStage;
    public int ToStage;
    public int Priority;
    public TractionGuardCondition Guard;
    public float GuardHoldSeconds;
    public TractionTransitionKind Kind;
}

/// <summary>Compiled half-open entry region.</summary>
public struct TractionEntryRegion {
    public float MinElectricalHz;
    public float MaxElectricalHz;
    public int StageIndex;
}

/// <summary>Compiled branch.</summary>
public sealed class TractionBranch {
    public TractionBranchKind Kind;
    public string Id = "";
    public TractionEntryRegion[] EntryRegions = Array.Empty<TractionEntryRegion>();
    public int[] TransitionIndices = Array.Empty<int>();

    /// <summary>Select the (unique, non-overlapping) entry region for |f_e|; -1 if none.</summary>
    public int ResolveEntryStage(float electricalHzAbs) {
        for (int i = 0; i < EntryRegions.Length; i++) {
            TractionEntryRegion region = EntryRegions[i];
            if (electricalHzAbs >= region.MinElectricalHz && electricalHzAbs < region.MaxElectricalHz) {
                return region.StageIndex;
            }
        }

        // The last region has an infinite upper bound, so the only gap is a NaN/negative input;
        // fall back to the lowest region (valid entry) instead of returning an invalid stage.
        return EntryRegions.Length > 0 ? EntryRegions[0].StageIndex : -1;
    }
}

/// <summary>Validated, immutable, shareable program (per-vehicle runtime state lives in the controller).</summary>
public sealed class CompiledTractionProgram {
    public string Id = "";
    public uint Revision;
    public string SourcePath = "";
    public int SchemaVersion = 1;
    public TractionScheduleAxis ScheduleAxis = TractionScheduleAxis.ElectricalHzAbs;
    public string ScheduleUnit = "Hz";
    public float EntryHysteresis;
    public TractionRedispatchMode RedispatchMode = TractionRedispatchMode.None;
    public string SourceType = "";
    public string KnownParameters = "";
    public string AssumptionParameters = "";
    public string AlgorithmVersion = "";
    public bool VendorCalibrated;
    public MotorControlStrategy ControlStrategy = MotorControlStrategy.LegacyAverageVf;
    public MotorWaveformFamily WaveformFamily = MotorWaveformFamily.LegacyAveragePwm;
    public MotorModulationRegion ModulationRegion = MotorModulationRegion.Linear;
    public MotorIdlePolicy IdlePolicy = MotorIdlePolicy.LegacyExcitation;
    public TractionCurve[] Curves = Array.Empty<TractionCurve>();
    public TractionStage[] Stages = Array.Empty<TractionStage>();
    public TractionBranch[] Branches = Array.Empty<TractionBranch>();
    public TractionTransition[] Transitions = Array.Empty<TractionTransition>();
    public int FallbackStageIndex = -1;
    public float CaptureTimeoutSeconds = 0.30f;
    public float FrequencyRatioTolerance = 0.002f;
    public bool LostLockFallsBack = true;
    public float AudioTransitionSeconds = 0.08f;

    public int StageCount => Stages.Length;

    /// <summary>Stage index by id (case-insensitive), or -1.</summary>
    public int FindStageIndex(string? id) {
        if (string.IsNullOrEmpty(id)) {
            return -1;
        }

        for (int i = 0; i < Stages.Length; i++) {
            if (string.Equals(Stages[i].Id, id, StringComparison.OrdinalIgnoreCase)) {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Branch by kind (compiled array is ordered Motoring, Regenerating, Coasting).</summary>
    public TractionBranch GetBranch(TractionBranchKind kind) => Branches[(int)kind];

    /// <summary>
    /// Requested async carrier for a fixed/curve stage at |f_e|; NaN for piecewise stages (the model
    /// evaluates the stateful band table) or non-async stages.
    /// </summary>
    public float EvaluateAsyncCarrierTarget(int stageIndex, float electricalHzAbs) {
        if (stageIndex < 0 || stageIndex >= Stages.Length) {
            return float.NaN;
        }

        TractionStage stage = Stages[stageIndex];
        if (stage.Relation != MotorCarrierRelation.Asynchronous) {
            return float.NaN;
        }

        switch (stage.Law) {
            case MotorCarrierLaw.Fixed:
                return stage.FixedCarrierHz;
            case MotorCarrierLaw.Curve:
                return stage.Curve?.Evaluate(electricalHzAbs) ?? float.NaN;
            default:
                return float.NaN;
        }
    }

    /// <summary>Translate a relative deviation from a pulse ratio into the declared tolerance test.</summary>
    public bool PulseRatioWithinTolerance(float resolvedPulseRatio, float requestedPulseRatio) {
        if (!float.IsFinite(resolvedPulseRatio) || !(requestedPulseRatio > 0f)) {
            return false;
        }

        float tolerance = MathF.Max(0f, FrequencyRatioTolerance);
        return MathF.Abs(resolvedPulseRatio - requestedPulseRatio) <= tolerance * requestedPulseRatio +
            tolerance;
    }
}

// ---------------------------------------------------------------------------------------------
// Compiler
// ---------------------------------------------------------------------------------------------

/// <summary>
/// Validates and compiles an author-form program. Compilation never mutates the author form and
/// never shares runtime state: the result is safe to attach to every vehicle using the program.
/// </summary>
public static class TractionProgramCompiler {
    const float Epsilon = 1e-4f;

    /// <summary>
    /// Compile and validate <paramref name="definition"/>. Returns false with a semicolon-joined list
    /// of problems (each qualified by its JSON path / field) when the program is unusable.
    /// </summary>
    public static bool TryCompile(TractionProgramDefinition? definition, string sourcePath,
                                  uint revision, in TractionProgramHardwareLimits limits,
                                  out CompiledTractionProgram? program, out string error) {
        program = null;
        var failures = new List<string>();
        string path = string.IsNullOrWhiteSpace(sourcePath) ? "<program>" : sourcePath.Trim();

        if (definition == null) {
            error = $"{path}: program definition is null";
            return false;
        }

        if (definition.SchemaVersion is not (1 or 2)) {
            failures.Add($"$.schema_version: unsupported version {definition.SchemaVersion} (expected 1 or 2)");
        }

        bool schema2 = definition.SchemaVersion == 2;
        if (schema2) {
            ValidateSchedule(failures, definition.Schedule);
        }

        if (!TractionProgramIdentifier.IsValid(definition.Id)) {
            failures.Add($"$.id: '{definition.Id}' is not a valid restricted program id");
        }

        if (definition.ControlStrategy != MotorControlStrategy.LegacyAverageVf) {
            failures.Add("$.control_strategy: only 'legacy_average_vf' is implemented " +
                         $"('{definition.ControlStrategy}' requested)");
        }

        if (!schema2 && definition.WaveformFamily != MotorWaveformFamily.LegacyAveragePwm) {
            failures.Add("$.waveform_family: only 'legacy_average_pwm' is implemented " +
                         $"('{definition.WaveformFamily}' requested)");
        }

        if (schema2 && definition.WaveformFamily != MotorWaveformFamily.LegacyAveragePwm) {
            failures.Add("$.waveform_family: schema v2 selects the waveform per stage; remove the " +
                         "program-level waveform_family (only 'legacy_average_pwm' is accepted as an " +
                         "explicit legacy marker)");
        }

        if (definition.ModulationRegion != MotorModulationRegion.Linear) {
            failures.Add("$.modulation_region: only 'linear' is implemented " +
                         $"('{definition.ModulationRegion}' requested); overmodulation/six-step are " +
                         "future capabilities and must not be claimed by configuration");
        }

        if (definition.IdlePolicy != MotorIdlePolicy.LegacyExcitation) {
            failures.Add("$.idle_policy: only 'legacy_excitation' is implemented " +
                         $"('{definition.IdlePolicy}' requested)");
        }

        ValidateFinite(failures, "$.audio_transition_seconds", definition.AudioTransitionSeconds,
                       0f, TractionProgramLimits.MaxAudioTransitionSeconds);
        if (!(definition.Synchronization.CaptureTimeoutSeconds > 0f) ||
            definition.Synchronization.CaptureTimeoutSeconds > 10f ||
            !float.IsFinite(definition.Synchronization.CaptureTimeoutSeconds)) {
            failures.Add("$.synchronization.capture_timeout_seconds: must be in (0, 10]");
        }

        ValidateFinite(failures, "$.synchronization.frequency_ratio_tolerance",
                       definition.Synchronization.FrequencyRatioTolerance, 0f, 0.5f);

        // ---- curves ----
        if (definition.Curves == null || definition.Curves.Count > TractionProgramLimits.MaxCurves) {
            failures.Add($"$.curves: at most {TractionProgramLimits.MaxCurves} curves are supported");
        }

        var curvesById = new Dictionary<string, TractionCurve>(StringComparer.OrdinalIgnoreCase);
        var compiledCurves = new List<TractionCurve>();
        int curveCount = definition.Curves?.Count ?? 0;
        for (int i = 0; i < curveCount; i++) {
            TractionCurveDefinition curve = definition.Curves![i];
            string curvePath = $"$.curves[{i}]";
            if (curve == null) {
                failures.Add($"{curvePath}: must be an object");
                continue;
            }

            if (!TractionProgramIdentifier.IsValidLocalId(curve.Id)) {
                failures.Add($"{curvePath}.id: '{curve.Id}' is not a valid curve id");
                continue;
            }

            if (curvesById.ContainsKey(curve.Id)) {
                failures.Add($"{curvePath}.id: duplicate curve id '{curve.Id}'");
                continue;
            }

            bool curveInputOk = schema2
                ? string.Equals(curve.Input, ScheduleAxisText(definition.Schedule.Axis),
                                StringComparison.OrdinalIgnoreCase)
                : string.Equals(curve.Input, "electrical_hz_abs", StringComparison.OrdinalIgnoreCase);
            if (!curveInputOk) {
                failures.Add($"{curvePath}.input: " + (schema2
                    ? $"must match the program schedule axis '{ScheduleAxisText(definition.Schedule.Axis)}'"
                    : "only 'electrical_hz_abs' is supported for schema v1"));
            }

            if (!string.Equals(curve.OutputUnit, "hz", StringComparison.OrdinalIgnoreCase)) {
                failures.Add($"{curvePath}.output_unit: only 'hz' is supported");
            }

            if (!string.Equals(curve.Interpolation, "linear_clamped", StringComparison.OrdinalIgnoreCase)) {
                failures.Add($"{curvePath}.interpolation: only 'linear_clamped' is supported");
            }

            List<TractionCurvePoint> points = curve.Points ?? new List<TractionCurvePoint>();
            if (points.Count < 2 || points.Count > TractionProgramLimits.MaxPointsPerCurve) {
                failures.Add($"{curvePath}.points: must contain 2..{TractionProgramLimits.MaxPointsPerCurve} points");
                continue;
            }

            var xs = new float[points.Count];
            var ys = new float[points.Count];
            bool valid = true;
            for (int p = 0; p < points.Count; p++) {
                float x = points[p].X;
                float y = points[p].Y;
                if (!float.IsFinite(x) || x < 0f || !float.IsFinite(y) || y < 0f) {
                    failures.Add($"{curvePath}.points[{p}]: x and y must be finite and >= 0");
                    valid = false;
                    break;
                }

                if (p > 0 && !(x > xs[p - 1])) {
                    failures.Add($"{curvePath}.points[{p}].x: x must be strictly ascending");
                    valid = false;
                    break;
                }

                xs[p] = x;
                ys[p] = y;
            }

            if (!valid) {
                continue;
            }

            var compiled = new TractionCurve { Id = curve.Id, X = xs, Y = ys };
            curvesById.Add(curve.Id, compiled);
            compiledCurves.Add(compiled);
        }

        // ---- stages ----
        if (definition.Stages == null || definition.Stages.Count == 0) {
            failures.Add("$.stages: at least one stage is required");
        }

        if (definition.Stages != null && definition.Stages.Count > TractionProgramLimits.MaxStages) {
            failures.Add($"$.stages: at most {TractionProgramLimits.MaxStages} stages are supported");
        }

        var stagesById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var compiledStages = new List<TractionStage>();
        int stageCount = definition.Stages?.Count ?? 0;
        for (int i = 0; i < stageCount; i++) {
            TractionStageDefinition stage = definition.Stages![i];
            string stagePath = $"$.stages[{i}]";
            if (stage == null) {
                failures.Add($"{stagePath}: must be an object");
                continue;
            }

            if (!TractionProgramIdentifier.IsValidLocalId(stage.Id)) {
                failures.Add($"{stagePath}.id: '{stage.Id}' is not a valid stage id");
                continue;
            }

            if (stagesById.ContainsKey(stage.Id)) {
                failures.Add($"{stagePath}.id: duplicate stage id '{stage.Id}'");
                continue;
            }

            if (!float.IsFinite(stage.MinHoldSeconds) || stage.MinHoldSeconds < 0f || stage.MinHoldSeconds > 10f) {
                failures.Add($"{stagePath}.min_hold_seconds: must be finite in [0, 10]");
            }

            string acousticMap = string.IsNullOrWhiteSpace(stage.AcousticMap) ? stage.Id : stage.AcousticMap.Trim();
            if (!TractionProgramIdentifier.IsValidLocalId(acousticMap)) {
                failures.Add($"{stagePath}.acoustic_map: '{acousticMap}' is not a valid acoustic map id");
            }

            var compiled = new TractionStage {
                Id = stage.Id,
                Index = i,
                AcousticMapId = acousticMap,
                MinHoldSeconds = stage.MinHoldSeconds,
                CarrierTransition = schema2 ? stage.CarrierTransition : CarrierTransitionKind.Slew,
                Pattern = ModulationReference.BuildLegacyCarrier(),
            };

            if (schema2) {
                ValidateV2Stage(failures, definition, stagePath, stage, compiled, curvesById);
            } else {
                CompileV1Stage(failures, stagePath, stage, compiled, curvesById);
            }

            stagesById.Add(stage.Id, compiledStages.Count);
            compiledStages.Add(compiled);
        }

        // Fold-angle mapping range: the entry region that first references a corner-fold stage.
        foreach (TractionBranchDefinition branch in definition.Branches ?? new List<TractionBranchDefinition>()) {
            foreach (TractionEntryRegionDefinition region in branch.EntryRegions ?? new List<TractionEntryRegionDefinition>()) {
                if (region.Stage == null || !stagesById.TryGetValue(region.Stage, out int stageIndex)) {
                    continue;
                }

                TractionStage compiledStage = compiledStages[stageIndex];
                if (compiledStage.IsCornerFold && float.IsPositiveInfinity(compiledStage.FoldRangeMax)) {
                    compiledStage.FoldRangeMin = region.MinElectricalHz;
                    compiledStage.FoldRangeMax = region.MaxElectricalHz;
                }
            }
        }

        // ---- branches ----
        var compiledBranches = new TractionBranch[3];
        var branchPresence = new bool[3];
        var compiledTransitions = new List<TractionTransition>();
        int branchCount = definition.Branches?.Count ?? 0;
        if (branchCount != 3) {
            failures.Add("$.branches: exactly three branches are required " +
                         "(motoring, regenerating, coasting with independent stage tables)");
        }

        for (int b = 0; b < branchCount; b++) {
            TractionBranchDefinition branch = definition.Branches![b];
            string branchPath = $"$.branches[{b}]";
            if (branch == null) {
                failures.Add($"{branchPath}: must be an object");
                continue;
            }

            int kindIndex = (int)branch.Kind;
            if (kindIndex < 0 || kindIndex > 2) {
                failures.Add($"{branchPath}: unknown branch kind");
                continue;
            }

            if (branchPresence[kindIndex]) {
                failures.Add($"{branchPath}: duplicate branch kind '{branch.Kind}'");
                continue;
            }

            branchPresence[kindIndex] = true;
            var compiled = new TractionBranch {
                Kind = branch.Kind,
                Id = string.IsNullOrWhiteSpace(branch.Id) ? branch.Kind.ToString().ToLowerInvariant()
                                                          : branch.Id.Trim(),
            };

            // Entry regions: cover [0, +inf) with no gaps and no overlaps.
            List<TractionEntryRegionDefinition> regions = branch.EntryRegions ?? new List<TractionEntryRegionDefinition>();
            if (regions.Count == 0 || regions.Count > TractionProgramLimits.MaxEntryRegionsPerBranch) {
                failures.Add($"{branchPath}.entry_regions: must contain 1.." +
                             $"{TractionProgramLimits.MaxEntryRegionsPerBranch} regions");
            } else {
                var compiledRegions = new List<TractionEntryRegion>(regions.Count);
                float expectedMin = 0f;
                bool regionsValid = true;
                for (int r = 0; r < regions.Count; r++) {
                    string regionPath = $"{branchPath}.entry_regions[{r}]";
                    TractionEntryRegionDefinition region = regions[r];
                    if (region.Stage == null || !stagesById.TryGetValue(region.Stage, out int stageIndex)) {
                        failures.Add($"{regionPath}.stage: unknown stage '{region.Stage}'");
                        regionsValid = false;
                        continue;
                    }

                    if (!float.IsFinite(region.MinElectricalHz) || region.MinElectricalHz < 0f) {
                        failures.Add($"{regionPath}.electrical_hz[0]: must be finite and >= 0");
                        regionsValid = false;
                        continue;
                    }

                    if (float.IsNaN(region.MaxElectricalHz) || region.MaxElectricalHz < 0f ||
                        (float.IsFinite(region.MaxElectricalHz) && !(region.MaxElectricalHz > region.MinElectricalHz))) {
                        failures.Add($"{regionPath}.electrical_hz[1]: must be null/+inf or > the lower bound");
                        regionsValid = false;
                        continue;
                    }

                    if (MathF.Abs(region.MinElectricalHz - expectedMin) > Epsilon) {
                        failures.Add($"{regionPath}.electrical_hz[0]: entry regions must cover the whole " +
                                     $"domain with no gap/overlap (expected {expectedMin:G9})");
                        regionsValid = false;
                        continue;
                    }

                    compiledRegions.Add(new TractionEntryRegion {
                        MinElectricalHz = region.MinElectricalHz,
                        MaxElectricalHz = region.MaxElectricalHz,
                        StageIndex = stageIndex,
                    });
                    if (float.IsPositiveInfinity(region.MaxElectricalHz)) {
                        expectedMin = float.PositiveInfinity;
                    } else {
                        expectedMin = region.MaxElectricalHz;
                    }
                }

                if (regionsValid && !float.IsPositiveInfinity(expectedMin)) {
                    failures.Add($"{branchPath}.entry_regions: the last region must have a null/+inf upper bound");
                }

                compiled.EntryRegions = compiledRegions.ToArray();
            }

            // Transitions: unique priority per source stage, known/reachable stages, no zero-time loop.
            List<TractionTransitionDefinition> transitions = branch.Transitions ?? new List<TractionTransitionDefinition>();
            if (transitions.Count > TractionProgramLimits.MaxTransitionsPerBranch) {
                failures.Add($"{branchPath}.transitions: at most " +
                             $"{TractionProgramLimits.MaxTransitionsPerBranch} transitions are supported");
            }

            var priorities = new Dictionary<long, int>();
            var transitionIndices = new List<int>();
            for (int t = 0; t < transitions.Count; t++) {
                TractionTransitionDefinition transition = transitions[t];
                string transitionPath = $"{branchPath}.transitions[{t}]";
                if (transition == null) {
                    failures.Add($"{transitionPath}: must be an object");
                    continue;
                }

                if (!stagesById.TryGetValue(transition.From ?? "", out int fromStage)) {
                    failures.Add($"{transitionPath}.from: unknown stage '{transition.From}'");
                    continue;
                }

                if (!stagesById.TryGetValue(transition.To ?? "", out int toStage)) {
                    failures.Add($"{transitionPath}.to: unknown stage '{transition.To}'");
                    continue;
                }

                if (fromStage == toStage) {
                    failures.Add($"{transitionPath}: from and to must be different stages");
                    continue;
                }

                if (transition.Priority < 1 || transition.Priority > 1000) {
                    failures.Add($"{transitionPath}.priority: must be in [1, 1000]");
                }

                // Priorities must be unique per source stage, so equal conditions never depend on
                // JSON enumeration order (design §5.2 rule 5).
                long priorityKey = ((long)fromStage << 32) | (uint)transition.Priority;
                if (priorities.TryGetValue(priorityKey, out int duplicateAt)) {
                    failures.Add($"{transitionPath}.priority: priorities must be unique per source " +
                                 $"stage (transition #{duplicateAt} from '{transition.From}' already " +
                                 $"uses priority {transition.Priority})");
                } else {
                    priorities[priorityKey] = t;
                }

                if (!float.IsFinite(transition.GuardHoldSeconds) || transition.GuardHoldSeconds < 0f ||
                    transition.GuardHoldSeconds > 10f) {
                    failures.Add($"{transitionPath}.guard_hold_seconds: must be finite in [0, 10]");
                }

                TractionGuardDefinition guard = transition.When ?? new TractionGuardDefinition();
                if (guard.IsEmpty) {
                    failures.Add($"{transitionPath}.when: a typed AND guard is required " +
                                 "(unconditional transitions and expression eval are not supported)");
                }

                ValidateGuard(failures, transitionPath, guard);

                int transitionIndex = compiledTransitions.Count;
                compiledTransitions.Add(new TractionTransition {
                    Index = transitionIndex,
                    FromStage = fromStage,
                    ToStage = toStage,
                    Priority = transition.Priority,
                    Guard = CompileGuard(guard),
                    GuardHoldSeconds = transition.GuardHoldSeconds,
                    Kind = transition.Kind,
                });
                transitionIndices.Add(transitionIndex);
            }

            transitionIndices.Sort((left, right) => {
                int byPriority = compiledTransitions[left].Priority
                    .CompareTo(compiledTransitions[right].Priority);
                return byPriority != 0 ? byPriority : left.CompareTo(right);
            });

            compiled.TransitionIndices = transitionIndices.ToArray();
            compiledBranches[kindIndex] = compiled;
        }

        for (int k = 0; k < 3; k++) {
            if (!branchPresence[k]) {
                failures.Add("$.branches: missing required branch '" +
                             $"{(TractionBranchKind)k}'");
            }
        }

        // Reachability: every transition source must be reachable from the branch entry regions,
        // and every transition target must be a stage of that branch.
        for (int k = 0; k < 3; k++) {
            if (!branchPresence[k]) {
                continue;
            }

            var reachable = new HashSet<int>();
            foreach (TractionEntryRegion region in compiledBranches[k].EntryRegions) {
                reachable.Add(region.StageIndex);
            }

            bool changed = true;
            while (changed) {
                changed = false;
                foreach (int index in compiledBranches[k].TransitionIndices) {
                    TractionTransition transition = compiledTransitions[index];
                    if (reachable.Contains(transition.FromStage) && reachable.Add(transition.ToStage)) {
                        changed = true;
                    }
                }
            }

            foreach (int index in compiledBranches[k].TransitionIndices) {
                TractionTransition transition = compiledTransitions[index];
                if (!reachable.Contains(transition.FromStage)) {
                    failures.Add($"$.branches[{k}].transitions[{index}].from: stage " +
                                 $"'{compiledStages[transition.FromStage].Id}' is not reachable in this branch");
                }
            }
        }

        // Reciprocal zero-hold transitions with overlapping guards could oscillate every step.
        for (int a = 0; a < compiledTransitions.Count; a++) {
            TractionTransition forward = compiledTransitions[a];
            for (int b = a + 1; b < compiledTransitions.Count; b++) {
                TractionTransition backward = compiledTransitions[b];
                if (forward.FromStage != backward.ToStage || forward.ToStage != backward.FromStage) {
                    continue;
                }

                TractionStage fromStage = compiledStages[forward.FromStage];
                TractionStage toStage = compiledStages[forward.ToStage];
                if (forward.GuardHoldSeconds > 0f || backward.GuardHoldSeconds > 0f ||
                    fromStage.MinHoldSeconds > 0f || toStage.MinHoldSeconds > 0f) {
                    continue;
                }

                if (forward.Guard.Overlaps(backward.Guard)) {
                    failures.Add($"$.branches: reciprocal transitions '{fromStage.Id}' <-> '{toStage.Id}' " +
                                 "have overlapping guards with zero hold and zero residency; " +
                                 "add hysteresis (disjoint bounds) or a hold time");
                }
            }
        }

        // ---- stage transition kind vs carrier relation consistency ----
        foreach (TractionTransition transition in compiledTransitions) {
            TractionStage from = compiledStages[transition.FromStage];
            TractionStage to = compiledStages[transition.ToStage];
            switch (transition.Kind) {
                case TractionTransitionKind.Synchronize:
                    if (from.IsSynchronous || !to.IsSynchronous) {
                        failures.Add($"stage transition '{from.Id}' -> '{to.Id}': 'synchronize' requires " +
                                     "an async source and a synchronous target");
                    }

                    break;
                case TractionTransitionKind.ReleaseSynchronization:
                    if (!from.IsSynchronous || to.IsSynchronous) {
                        failures.Add($"stage transition '{from.Id}' -> '{to.Id}': " +
                                     "'release_synchronization' requires a synchronous source and an async target");
                    }

                    break;
                case TractionTransitionKind.ChangePulseRatio:
                    if (!from.IsSynchronous || !to.IsSynchronous) {
                        failures.Add($"stage transition '{from.Id}' -> '{to.Id}': 'change_pulse_ratio' " +
                                     "requires synchronous source and target");
                    }

                    break;
            }
        }

        // ---- fallback stage ----
        int fallbackIndex = -1;
        if (!string.IsNullOrWhiteSpace(definition.FallbackStage)) {
            if (!stagesById.TryGetValue(definition.FallbackStage, out fallbackIndex)) {
                failures.Add($"$.fallback_stage: unknown stage '{definition.FallbackStage}'");
            } else if (schema2) {
                TractionStage fallbackStage = compiledStages[fallbackIndex];
                if (fallbackStage.IsSixStep || fallbackStage.IsCornerFold) {
                    failures.Add("$.fallback_stage: schema-v2 fallback must be a carrier PWM stage " +
                                 "(six-step/corner-fold cannot be the safe voltage fallback)");
                }
            } else if (compiledStages[fallbackIndex].IsSynchronous) {
                failures.Add("$.fallback_stage: the fallback must be an asynchronous stage " +
                             "(it is the declared safe modulation fallback)");
            }
        }

        bool anySynchronous = false;
        bool anyFixedWaveform = false;
        foreach (TractionStage stage in compiledStages) {
            anySynchronous |= stage.IsSynchronous;
            anyFixedWaveform |= stage.IsSixStep || stage.IsCornerFold;
        }

        if ((anySynchronous || anyFixedWaveform) && fallbackIndex < 0) {
            failures.Add(schema2
                ? "$.fallback_stage: synchronous/fixed-waveform stages require a declared " +
                  "carrier-PWM fallback stage"
                : "$.fallback_stage: synchronous stages require an asynchronous fallback stage");
        }

        // Narrow-window programs: the entry hysteresis must not cover a whole narrow region.
        if (schema2 && (definition.Schedule?.Redispatch ?? TractionRedispatchMode.None) ==
            TractionRedispatchMode.Window) {
            float minimumWidth = float.PositiveInfinity;
            foreach (TractionBranch branch in compiledBranches) {
                if (branch == null) {
                    continue;
                }

                for (int r = 0; r < branch.EntryRegions.Length; r++) {
                    TractionEntryRegion region = branch.EntryRegions[r];
                    if (float.IsFinite(region.MaxElectricalHz)) {
                        minimumWidth = MathF.Min(minimumWidth, region.MaxElectricalHz - region.MinElectricalHz);
                    }
                }
            }

            float hysteresis = definition.Schedule?.EntryHysteresis ?? 0f;
            if (float.IsFinite(minimumWidth) && hysteresis >= 0.5f * minimumWidth) {
                failures.Add($"$.schedule.entry_hysteresis: {hysteresis:G9} must be below half of the " +
                             $"narrowest entry region ({0.5f * minimumWidth:G9}) so it cannot swallow a " +
                             "0.2/0.3-unit reference window");
            }
        }

        // ---- static hardware compatibility (runtime clamping still applies every step) ----
        if (limits.Provided) {
            ValidateHardwareCompatibility(failures, compiledStages, compiledBranches, compiledTransitions,
                                          stagesById, limits, schema2, definition.Schedule?.Axis ??
                                          TractionScheduleAxis.ElectricalHzAbs);
        }

        if (failures.Count > 0) {
            error = $"{path}: " + string.Join("; ", failures);
            return false;
        }

        program = new CompiledTractionProgram {
            Id = definition.Id,
            Revision = revision,
            SourcePath = path,
            SchemaVersion = definition.SchemaVersion,
            ScheduleAxis = schema2 ? definition.Schedule.Axis : TractionScheduleAxis.ElectricalHzAbs,
            ScheduleUnit = schema2 ? ScheduleAxisUnit(definition.Schedule.Axis)
                                   : "Hz",
            EntryHysteresis = schema2 ? definition.Schedule.EntryHysteresis : 0f,
            RedispatchMode = schema2 ? definition.Schedule.Redispatch : TractionRedispatchMode.None,
            SourceType = definition.Source?.SourceType ?? "",
            KnownParameters = definition.Source?.KnownParameters ?? "",
            AssumptionParameters = definition.Source?.AssumptionParameters ?? "",
            AlgorithmVersion = definition.Source?.AlgorithmVersion ?? "",
            VendorCalibrated = definition.Source?.VendorCalibrated ?? false,
            ControlStrategy = definition.ControlStrategy,
            WaveformFamily = definition.WaveformFamily,
            ModulationRegion = definition.ModulationRegion,
            IdlePolicy = definition.IdlePolicy,
            Curves = compiledCurves.ToArray(),
            Stages = compiledStages.ToArray(),
            Branches = compiledBranches,
            Transitions = compiledTransitions.ToArray(),
            FallbackStageIndex = fallbackIndex,
            CaptureTimeoutSeconds = definition.Synchronization.CaptureTimeoutSeconds,
            FrequencyRatioTolerance = definition.Synchronization.FrequencyRatioTolerance,
            LostLockFallsBack = definition.Synchronization.LostLockFallsBack,
            AudioTransitionSeconds = definition.AudioTransitionSeconds,
        };
        error = "";
        return true;
    }

    static void ValidateSchedule(List<string> failures, TractionScheduleDefinition? schedule) {
        if (schedule == null) {
            failures.Add("$.schedule: schema v2 requires an explicit schedule object");
            return;
        }

        if (schedule.Axis is not (TractionScheduleAxis.ElectricalHzAbs
            or TractionScheduleAxis.VehicleSpeedKphAbs)) {
            failures.Add("$.schedule.axis: must be 'electrical_hz_abs' or 'vehicle_speed_kph_abs'");
        }

        string expectedUnit = ScheduleAxisUnit(schedule.Axis);
        if (!string.Equals((schedule.Unit ?? "").Trim(), expectedUnit,
                           StringComparison.OrdinalIgnoreCase)) {
            failures.Add($"$.schedule.unit: must be '{expectedUnit}' for axis " +
                         $"'{ScheduleAxisText(schedule.Axis)}'");
        }

        if (!float.IsFinite(schedule.EntryHysteresis) || schedule.EntryHysteresis < 0f) {
            failures.Add("$.schedule.entry_hysteresis: must be finite and >= 0");
        }

        if (schedule.Redispatch is not (TractionRedispatchMode.None or TractionRedispatchMode.Window)) {
            failures.Add("$.schedule.redispatch: must be 'none' or 'window'");
        }
    }

    static string ScheduleAxisText(TractionScheduleAxis axis) => axis switch {
        TractionScheduleAxis.VehicleSpeedKphAbs => "vehicle_speed_kph_abs",
        _ => "electrical_hz_abs",
    };

    static string ScheduleAxisUnit(TractionScheduleAxis axis) => axis switch {
        TractionScheduleAxis.VehicleSpeedKphAbs => "km/h",
        _ => "Hz",
    };

    /// <summary>Compile the schema-v1 carrier description exactly as before (unchanged numbers).</summary>
    static void CompileV1Stage(List<string> failures, string stagePath, TractionStageDefinition stage,
                               TractionStage compiled, Dictionary<string, TractionCurve> curvesById) {
        TractionCarrierDefinition carrier = stage.Carrier ?? new TractionCarrierDefinition();
        compiled.Relation = carrier.Relation;
        compiled.Law = carrier.Law;
        compiled.FixedCarrierHz = carrier.FrequencyHz;
        compiled.PulseRatio = carrier.PulseRatio;
        compiled.SegmentHysteresisHz = carrier.HysteresisHz;
        compiled.Pattern = ModulationReference.BuildLegacyCarrier();
        compiled.CarrierTransition = CarrierTransitionKind.Slew;

        switch (carrier.Relation) {
            case MotorCarrierRelation.Synchronous:
                if (carrier.Law != MotorCarrierLaw.NotApplicable) {
                    failures.Add($"{stagePath}.carrier.law: synchronous stages use pulse_ratio, " +
                                 "not a carrier law");
                }

                if (!float.IsFinite(carrier.PulseRatio) || carrier.PulseRatio < 2f ||
                    carrier.PulseRatio > 2000f) {
                    failures.Add($"{stagePath}.carrier.pulse_ratio: must be in [2, 2000]");
                }

                break;
            case MotorCarrierRelation.Asynchronous:
                switch (carrier.Law) {
                    case MotorCarrierLaw.Fixed:
                        if (!float.IsFinite(carrier.FrequencyHz) || carrier.FrequencyHz <= 0f ||
                            carrier.FrequencyHz > 20000f) {
                            failures.Add($"{stagePath}.carrier.frequency_hz: must be in (0, 20000]");
                        }

                        break;
                    case MotorCarrierLaw.Curve:
                        if (!curvesById.TryGetValue(carrier.Curve ?? "", out TractionCurve? curve)) {
                            failures.Add($"{stagePath}.carrier.curve: unknown curve '{carrier.Curve}'");
                        } else {
                            compiled.Curve = curve;
                        }

                        break;
                    case MotorCarrierLaw.Piecewise:
                        ValidateSegments(failures, stagePath, carrier, compiled);
                        break;
                    default:
                        failures.Add($"{stagePath}.carrier.law: async stages require a fixed, curve " +
                                     "or piecewise law");
                        break;
                }

                break;
            default:
                failures.Add($"{stagePath}.carrier.relation: must be 'asynchronous' or 'synchronous'");
                break;
        }
    }

    /// <summary>Compile one schema-v2 stage modulation contract into a reference pattern.</summary>
    static void ValidateV2Stage(List<string> failures, TractionProgramDefinition definition,
                                string stagePath, TractionStageDefinition stage,
                                TractionStage compiled,
                                Dictionary<string, TractionCurve> curvesById) {
        TractionStageModulationDefinition? modulation = stage.Modulation;
        if (modulation == null) {
            failures.Add($"{stagePath}.modulation: schema v2 requires a per-stage modulation object");
            return;
        }

        string kind = (modulation.Kind ?? "").Trim().ToLowerInvariant();
        string algorithm = (modulation.Algorithm ?? "").Trim().ToLowerInvariant();
        string modulationPath = $"{stagePath}.modulation";
        compiled.CarrierTransition = stage.CarrierTransition;

        if (ModulationReference.TryParseSixStepAlias(kind) || kind == "sixstep") {
            if (!AlgorithmAccepted(algorithm, "six_step_reference_v1", "sixstep_reference_v1")) {
                failures.Add($"{modulationPath}.algorithm: unknown six-step reference algorithm " +
                             $"'{modulation.Algorithm}'");
            }

            compiled.Pattern = ModulationReference.BuildSixStep();
            compiled.Relation = MotorCarrierRelation.NotApplicable;
            compiled.Law = MotorCarrierLaw.NotApplicable;
            return;
        }

        if (kind == "synchronous_pwm") {
            if (!AlgorithmAccepted(algorithm, "sine_triangle_sync_v1", "sine_triangle_sync")) {
                failures.Add($"{modulationPath}.algorithm: unknown synchronous reference algorithm " +
                             $"'{modulation.Algorithm}'");
            }

            int pulses = modulation.PulseNumber;
            if (pulses < 2 || pulses > 2000) {
                failures.Add($"{modulationPath}.pulse_number: must be in [2, 2000]");
                return;
            }

            compiled.Pattern = ModulationReference.BuildSynchronousPwm(pulses);
            compiled.Relation = MotorCarrierRelation.Synchronous;
            compiled.Law = MotorCarrierLaw.NotApplicable;
            compiled.PulseRatio = pulses;
            return;
        }

        if (kind == "asynchronous_pwm") {
            if (!AlgorithmAccepted(algorithm, "sine_triangle_async_v1", "sine_triangle_async")) {
                failures.Add($"{modulationPath}.algorithm: unknown asynchronous reference algorithm " +
                             $"'{modulation.Algorithm}'");
            }

            TractionCarrierDefinition carrier = modulation.Carrier ?? new TractionCarrierDefinition();
            carrier.Relation = MotorCarrierRelation.Asynchronous;
            compiled.Relation = MotorCarrierRelation.Asynchronous;
            compiled.Law = carrier.Law;
            compiled.FixedCarrierHz = carrier.FrequencyHz;
            compiled.SegmentHysteresisHz = carrier.HysteresisHz;
            compiled.Pattern = ModulationReference.BuildAsynchronousPwm();

            switch (carrier.Law) {
                case MotorCarrierLaw.Fixed:
                    if (!float.IsFinite(carrier.FrequencyHz) || carrier.FrequencyHz <= 0f ||
                        carrier.FrequencyHz > 20000f) {
                        failures.Add($"{modulationPath}.carrier.frequency_hz: must be in (0, 20000]");
                    }

                    break;
                case MotorCarrierLaw.Curve:
                    if (!curvesById.TryGetValue(carrier.Curve ?? "", out TractionCurve? curve)) {
                        failures.Add($"{modulationPath}.carrier.curve: unknown curve '{carrier.Curve}'");
                    } else {
                        compiled.Curve = curve;
                    }

                    break;
                case MotorCarrierLaw.Piecewise:
                    ValidateSegments(failures, modulationPath, carrier, compiled);
                    break;
                default:
                    failures.Add($"{modulationPath}.carrier.law: async stages require fixed, curve or " +
                                 "piecewise carrier law");
                    break;
            }

            return;
        }

        if (kind == "corner_fold") {
            if (!AlgorithmAccepted(algorithm, "polar_em_reference_v1", "polar_corner_fold_v1")) {
                failures.Add($"{modulationPath}.algorithm: unknown corner-fold reference algorithm " +
                             $"'{modulation.Algorithm}'");
            }

            float startDeg = modulation.FoldAngleStartDeg;
            float endDeg = modulation.FoldAngleEndDeg;
            float maxDeg = ModulationReference.MaxCornerFoldAngleRad * 180f / MathF.PI;
            if (!float.IsFinite(startDeg) || !float.IsFinite(endDeg) ||
                startDeg < 0f || startDeg > maxDeg || endDeg < 0f || endDeg > maxDeg) {
                failures.Add($"{modulationPath}.fold_angle: start/end must be finite in [0, {maxDeg:F1}] deg");
                return;
            }

            compiled.Pattern = ModulationReference.BuildCornerFold(
                startDeg * MathF.PI / 180f, endDeg * MathF.PI / 180f);
            compiled.FoldAngleStartRad = startDeg * MathF.PI / 180f;
            compiled.FoldAngleEndRad = endDeg * MathF.PI / 180f;
            compiled.Relation = MotorCarrierRelation.NotApplicable;
            compiled.Law = MotorCarrierLaw.NotApplicable;
            return;
        }

        failures.Add($"{modulationPath}.kind: unsupported modulation kind '{modulation.Kind}' " +
                     "(expected asynchronous_pwm, synchronous_pwm, corner_fold or six_step aliases)");
    }

    static bool AlgorithmAccepted(string algorithm, params string[] accepted) {
        if (string.IsNullOrEmpty(algorithm)) {
            return true;
        }

        foreach (string value in accepted) {
            if (string.Equals(algorithm, value, StringComparison.OrdinalIgnoreCase)) {
                return true;
            }
        }

        return false;
    }

    static void ValidateSegments(List<string> failures, string stagePath,
                                 TractionCarrierDefinition carrier, TractionStage compiled) {
        List<TractionCarrierSegmentDefinition> segments = carrier.Segments ?? new List<TractionCarrierSegmentDefinition>();
        if (segments.Count == 0 || segments.Count > TractionProgramLimits.MaxSegmentsPerStage) {
            failures.Add($"{stagePath}.carrier.segments: must contain 1.." +
                         $"{TractionProgramLimits.MaxSegmentsPerStage} bands");
            return;
        }

        if (!float.IsFinite(carrier.HysteresisHz) || carrier.HysteresisHz < 0f || carrier.HysteresisHz > 100f) {
            failures.Add($"{stagePath}.carrier.hysteresis_hz: must be finite in [0, 100]");
        }

        var edges = new float[segments.Count];
        var carriers = new float[segments.Count];
        float previous = -1f;
        for (int i = 0; i < segments.Count; i++) {
            float edge = segments[i].MaxElectricalHz;
            float carrierHz = segments[i].CarrierHz;
            if (!float.IsFinite(edge) || edge <= 0f) {
                failures.Add($"{stagePath}.carrier.segments[{i}].max_electrical_hz: must be finite and > 0");
                return;
            }

            if (!(edge > previous)) {
                failures.Add($"{stagePath}.carrier.segments[{i}].max_electrical_hz: must be strictly ascending");
                return;
            }

            if (!float.IsFinite(carrierHz) || carrierHz <= 0f || carrierHz > 20000f) {
                failures.Add($"{stagePath}.carrier.segments[{i}].carrier_hz: must be in (0, 20000]");
                return;
            }

            previous = edge;
            edges[i] = edge;
            carriers[i] = carrierHz;
        }

        compiled.SegmentMaxElectricalHz = edges;
        compiled.SegmentCarrierHz = carriers;
        compiled.SegmentHysteresisHz = carrier.HysteresisHz;
    }

    static void ValidateGuard(List<string> failures, string transitionPath, TractionGuardDefinition guard) {
        ValidateGuardBound(failures, $"{transitionPath}.when.electrical_hz_gte", guard.ElectricalHzGte, 0f);
        ValidateGuardBound(failures, $"{transitionPath}.when.electrical_hz_lte", guard.ElectricalHzLte, 0f);
        ValidateGuardBound(failures, $"{transitionPath}.when.schedule_gte", guard.ScheduleGte, 0f);
        ValidateGuardBound(failures, $"{transitionPath}.when.schedule_lte", guard.ScheduleLte, 0f);
        ValidateGuardBound(failures, $"{transitionPath}.when.abs_rpm_gte", guard.AbsRpmGte, 0f);
        ValidateGuardBound(failures, $"{transitionPath}.when.abs_rpm_lte", guard.AbsRpmLte, 0f);
        ValidateGuardBound(failures, $"{transitionPath}.when.load01_gte", guard.Load01Gte, 0f);
        ValidateGuardBound(failures, $"{transitionPath}.when.load01_lte", guard.Load01Lte, 0f);

        if (guard.ElectricalHzGte is { } eg && guard.ElectricalHzLte is { } el && eg > el) {
            failures.Add($"{transitionPath}.when: electrical_hz_gte must be <= electrical_hz_lte");
        }

        if (guard.ScheduleGte is { } sg && guard.ScheduleLte is { } sl && sg > sl) {
            failures.Add($"{transitionPath}.when: schedule_gte must be <= schedule_lte");
        }

        if (guard.AbsRpmGte is { } rg && guard.AbsRpmLte is { } rl && rg > rl) {
            failures.Add($"{transitionPath}.when: abs_rpm_gte must be <= abs_rpm_lte");
        }

        if (guard.Load01Gte is { } lg && guard.Load01Lte is { } ll && lg > ll) {
            failures.Add($"{transitionPath}.when: load01_gte must be <= load01_lte");
        }
    }

    static void ValidateGuardBound(List<string> failures, string path, float? value, float minimum) {
        if (value is not { } bound) {
            return;
        }

        if (!float.IsFinite(bound) || bound < minimum) {
            failures.Add($"{path}: must be finite and >= {minimum:G3}");
        }
    }

    static TractionGuardCondition CompileGuard(TractionGuardDefinition guard) => new(
        guard.ElectricalHzGte.HasValue, guard.ElectricalHzGte ?? 0f,
        guard.ElectricalHzLte.HasValue, guard.ElectricalHzLte ?? 0f,
        guard.ScheduleGte.HasValue, guard.ScheduleGte ?? 0f,
        guard.ScheduleLte.HasValue, guard.ScheduleLte ?? 0f,
        guard.AbsRpmGte.HasValue, guard.AbsRpmGte ?? 0f,
        guard.AbsRpmLte.HasValue, guard.AbsRpmLte ?? 0f,
        guard.Load01Gte.HasValue, guard.Load01Gte ?? 0f,
        guard.Load01Lte.HasValue, guard.Load01Lte ?? 0f);

    static void ValidateHardwareCompatibility(
        List<string> failures,
        List<TractionStage> stages,
        TractionBranch[] branches,
        List<TractionTransition> transitions,
        Dictionary<string, int> stagesById,
        in TractionProgramHardwareLimits limits,
        bool schema2,
        TractionScheduleAxis scheduleAxis) {
        float minHz = limits.CarrierMinHz;
        float maxHz = limits.CarrierMaxHz;

        for (int i = 0; i < stages.Count; i++) {
            TractionStage stage = stages[i];
            string path = $"$.stages[{i}].carrier";
            switch (stage.Relation) {
                case MotorCarrierRelation.Asynchronous when stage.Law == MotorCarrierLaw.Fixed:
                    if (stage.FixedCarrierHz < minHz - Epsilon || stage.FixedCarrierHz > maxHz + Epsilon) {
                        failures.Add($"{path}.frequency_hz: {stage.FixedCarrierHz:G9} Hz is outside the " +
                                     $"hardware carrier range [{minHz:G9}, {maxHz:G9}]");
                    }

                    break;
                case MotorCarrierRelation.Asynchronous when stage.Law == MotorCarrierLaw.Piecewise:
                    for (int s = 0; s < stage.SegmentCarrierHz.Length; s++) {
                        float carrier = stage.SegmentCarrierHz[s];
                        if (carrier < minHz - Epsilon || carrier > maxHz + Epsilon) {
                            failures.Add($"{path}.segments[{s}].carrier_hz: {carrier:G9} Hz is outside the " +
                                         $"hardware carrier range [{minHz:G9}, {maxHz:G9}]");
                        }
                    }

                    break;
            }
        }

        // Synchronous stages that appear as entry stages must be usable at the entry edge(s).
        for (int b = 0; b < branches.Length; b++) {
            TractionBranch branch = branches[b];
            if (branch == null) {
                continue;
            }

            for (int r = 0; r < branch.EntryRegions.Length; r++) {
                TractionEntryRegion region = branch.EntryRegions[r];
                TractionStage stage = stages[region.StageIndex];
                if (!stage.IsSynchronous) {
                    continue;
                }

                if (schema2 && scheduleAxis == TractionScheduleAxis.VehicleSpeedKphAbs) {
                    // A speed axis cannot be statically converted to electrical frequency; runtime
                    // carrier-range checks and fallback remain authoritative.
                    continue;
                }

                float q = stage.PulseRatio;
                float low = q * region.MinElectricalHz;
                if (low < minHz - Epsilon || low > maxHz + Epsilon) {
                    failures.Add($"$.branches[{b}].entry_regions[{r}]: synchronous entry with q={q:G9} " +
                                 $"maps |f_e|={region.MinElectricalHz:G9} Hz to {low:G9} Hz, outside the " +
                                 $"hardware carrier range [{minHz:G9}, {maxHz:G9}]");
                }

                if (float.IsFinite(region.MaxElectricalHz)) {
                    float high = q * region.MaxElectricalHz;
                    if (high < minHz - Epsilon || high > maxHz + Epsilon) {
                        failures.Add($"$.branches[{b}].entry_regions[{r}]: synchronous entry with q={q:G9} " +
                                     $"maps the region upper bound |f_e|={region.MaxElectricalHz:G9} Hz to " +
                                     $"{high:G9} Hz, outside the hardware carrier range [{minHz:G9}, {maxHz:G9}]");
                    }
                }
            }
        }

        // Synchronous stages reached by a transition: the firing threshold must be usable.
        foreach (TractionTransition transition in transitions) {
            TractionStage stage = stages[transition.ToStage];
            if (!stage.IsSynchronous) {
                continue;
            }

            if (schema2 && scheduleAxis == TractionScheduleAxis.VehicleSpeedKphAbs) {
                continue;
            }

            float threshold;
            if (transition.Guard.HasElectricalHzGte) {
                threshold = transition.Guard.ElectricalHzGte;
            } else if (transition.Guard.HasElectricalHzLte) {
                threshold = transition.Guard.ElectricalHzLte;
            } else {
                continue;
            }

            float carrier = stage.PulseRatio * threshold;
            if (carrier < minHz - Epsilon || carrier > maxHz + Epsilon) {
                failures.Add($"stage transition '{stages[transition.FromStage].Id}' -> '{stage.Id}': " +
                             $"q={stage.PulseRatio:G9} at |f_e|={threshold:G9} Hz gives {carrier:G9} Hz, " +
                             $"outside the hardware carrier range [{minHz:G9}, {maxHz:G9}]");
            }
        }
    }

    static void ValidateFinite(List<string> failures, string path, float value, float min, float max) {
        if (!float.IsFinite(value) || value < min || value > max) {
            failures.Add(FormattableString.Invariant($"{path}: must be finite in [{min:G3}, {max:G3}]"));
        }
    }
}
