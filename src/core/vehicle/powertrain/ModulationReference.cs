using System;
using System.Collections.Generic;

namespace BusDriver.Core.Vehicle.Powertrain;

// ---------------------------------------------------------------------------------------------
// TP5/TP6 reference modulation patterns (docs/vvvf-modulation-development-plan.md §4-§6).
//
// This module defines *reference* modulation algorithms, not vendor calibrations:
//   - sine-triangle synchronous PWM (pulse numbers 21/15/9/5/3): computed reference switching
//     angles from a phase-locked triangular carrier compared against a three-phase sine.
//   - six-step (single-pulse / square wave): standard 120-degree conduction two-level pattern.
//     single_pulse / square_wave / six_step are aliases of this one terminal pattern.
//   - corner-folded six-step: a zero-vector ("fold") interval inserted at each commutation corner,
//     parameterized by the fold angle beta; beta -> 0 converges to the same six-step executor.
//
// Every pattern derives its fundamental, harmonic family, pulse/edge counts and ideal waveforms by
// numerical integration over the *same switching state segments* that are exported for reference,
// so independent tests can integrate the exported segments instead of trusting cached numbers.
//
// The averaged physical model does not sample gates at 60 Hz; it consumes the immutable pattern
// metrics plus a continuous electrical phase. No per-step managed allocation is used here.
// ---------------------------------------------------------------------------------------------

/// <summary>Modulation family of a stage (v2 contract). v1 stages compile to <see cref="LegacyCarrier"/>.</summary>
public enum ModulationKind : byte {
    /// <summary>Schema-v1 legacy carrier path (unchanged numbers: 0.45·Vdc, old slew/losses).</summary>
    LegacyCarrier = 0,

    /// <summary>Asynchronous PWM with a reference capability (sine-triangle linear region).</summary>
    AsynchronousPwm = 1,

    /// <summary>Phase-locked synchronous multi-pulse PWM (reference switching angles).</summary>
    SynchronousPwm = 2,

    /// <summary>Reference corner-folded six-step (zero-vector folds at commutation corners).</summary>
    CornerFold = 3,

    /// <summary>Single-pulse / square-wave / six-step terminal mode (one executor, one baseline).</summary>
    SixStep = 4,
}

/// <summary>Named reference algorithm (versioned by name; not a vendor algorithm claim).</summary>
public enum ModulationAlgorithm : byte {
    Legacy = 0,
    SineTriangleAsynchronousV1 = 1,
    SineTriangleSynchronousV1 = 2,
    ZeroVectorCornerFoldV1 = 3,
    SixStep120ConductionV1 = 4,
}

/// <summary>How the fundamental line-to-line RMS voltage is bounded by the modulation.</summary>
public enum ModulationVoltageLaw : byte {
    /// <summary>Legacy average V/f: 0.45·Vdc (kept exactly for schema v1 and no-program paths).</summary>
    LegacyDcBus045 = 0,

    /// <summary>Sine-triangle linear reference: fundamental RMS ≤ ratio·Vdc (ratio measured per pattern).</summary>
    LinearSineTriangle = 1,

    /// <summary>Corner-fold reference: fixed by the fold angle at the given Vdc.</summary>
    CornerFoldFixed = 2,

    /// <summary>Six-step: fundamental line-line RMS = sqrt(6)/pi · Vdc (not freely reducible).</summary>
    SixStepFixed = 3,
}

/// <summary>Why the requested modulation could not be executed exactly (bit flags).</summary>
[Flags]
public enum ModulationLimitReason : byte {
    None = 0,
    CarrierRangeLimited = 1,
    VoltageDemandIncompatible = 2,
    VoltageLimitedFieldWeakening = 4,
    PhaseInvalid = 8,
    MinimumPulseWidth = 16,
    PatternUnavailable = 32,
    TerminalIncompatible = 64,
}

/// <summary>Phase-lock evidence level. Average carrier locking is separate from pattern phase anchoring.</summary>
public enum PatternLockState : byte {
    NotApplicable = 0,
    /// <summary>Pattern events are derived from the shared electrical phase anchor (ideal reference).</summary>
    PhaseAnchored = 1,
    /// <summary>Only the average carrier relation is known (legacy synchronous approximation).</summary>
    AverageOnly = 2,
    NotLocked = 3,
}

/// <summary>Normalized switching state over one electrical cycle (two-level inverter).</summary>
public struct ModulationStateSegment {
    public float StartRad;
    public float EndRad;
    public bool PhaseA;
    public bool PhaseB;
    public bool PhaseC;
}

/// <summary>One sampled fold-angle point of the reference corner-fold table.</summary>
public sealed class FoldReferencePoint {
    public float BetaRad;
    public float FundamentalRatio;
    public float MinPulseWidthRad;
    public int PulsesPerCycle;
    public int EdgesPerLegPerCycle;
    public float[] HarmonicAmplitudes = Array.Empty<float>();

    /// <summary>Harmonic phase relative to the fundamental (rad, waveform Fourier phase).</summary>
    public float[] HarmonicPhases = Array.Empty<float>();

    /// <summary>Fundamental (1st) Fourier phase, rad.</summary>
    public float FundamentalPhaseRad;
}

/// <summary>
/// Immutable, shareable reference modulation pattern: switching state segments (one electrical cycle),
/// measured fundamental/harmonic reference, pulse/edge counts, and the fold table when applicable.
/// </summary>
public sealed class ModulationPattern {
    /// <summary>Maximum harmonic orders stored for audio/export (fundamental excluded).</summary>
    public const int MaxHarmonics = 12;

    public ModulationKind Kind;
    public ModulationAlgorithm Algorithm;
    public ModulationVoltageLaw VoltageLaw;
    public string PatternId = "";
    public string AlgorithmSource = "";

    /// <summary>Nominal pulse number from configuration (0 for asynchronous modes).</summary>
    public int PulseNumberNominal;

    /// <summary>Measured high pulses per bridge leg per full electrical cycle (cyclic count).</summary>
    public int PulsesPerCycle;

    /// <summary>Measured state transitions per bridge leg per electrical cycle.</summary>
    public int EdgesPerLegPerCycle;

    /// <summary>Measured total three-leg transitions per electrical cycle.</summary>
    public int TotalEdgesPerCycle;

    /// <summary>Smallest high/low state interval in the pattern, rad (minimum pulse width proxy).</summary>
    public float MinPulseWidthRad;

    /// <summary>True when the pattern has a real triangular carrier (async / synchronous PWM).</summary>
    public bool CarrierApplicable;

    /// <summary>Fundamental line-to-line RMS / Vdc (reference capability at the nominal index).</summary>
    public float FundamentalRatio;

    /// <summary>Harmonic orders relative to the electrical fundamental (fundamental excluded).</summary>
    public int[] HarmonicOrders = Array.Empty<int>();

    /// <summary>Harmonic amplitudes relative to the fundamental RMS (same length as orders).</summary>
    public float[] HarmonicAmplitudes = Array.Empty<float>();

    /// <summary>Harmonic phases (rad, waveform Fourier phase, same order as <see cref="HarmonicOrders"/>).</summary>
    public float[] HarmonicPhases = Array.Empty<float>();

    /// <summary>Fundamental (1st) Fourier phase, rad (for the low-level body layer).</summary>
    public float FundamentalPhaseRad;

    /// <summary>State segments over [0, 2π); empty for asynchronous PWM patterns.</summary>
    public ModulationStateSegment[] Segments = Array.Empty<ModulationStateSegment>();

    /// <summary>Fold-angle table (ordered by beta); empty for non-fold patterns.</summary>
    public FoldReferencePoint[] FoldPoints = Array.Empty<FoldReferencePoint>();

    /// <summary>True when <see cref="FoldPoints"/> drives the voltage capability.</summary>
    public bool IsFold => Kind == ModulationKind.CornerFold;

    /// <summary>Total normalized harmonic distortion from the stored family (reference estimate).</summary>
    public float HarmonicDistortion {
        get {
            float sum = 0f;
            for (int i = 0; i < HarmonicAmplitudes.Length; i++) {
                float weight = HarmonicAmplitudes[i];
                sum += weight * weight;
            }

            return MathF.Sqrt(MathF.Max(0f, sum));
        }
    }

    /// <summary>Reference harmonic distortion at the actual fold angle (no allocation).</summary>
    public float HarmonicDistortionAt(float foldAngleRad) {
        float sum = 0f;
        for (int i = 0; i < HarmonicAmplitudes.Length; i++) {
            float weight = HarmonicAmplitudeAt(i, foldAngleRad);
            sum += weight * weight;
        }

        return MathF.Sqrt(MathF.Max(0f, sum));
    }

    /// <summary>Fundamental phase at the actual fold angle (shortest-angle interpolation).</summary>
    public float FundamentalPhaseAt(float foldAngleRad) {
        if (!IsFold || FoldPoints.Length == 0) {
            return FundamentalPhaseRad;
        }

        FoldReferencePoint low = InterpolateFoldPair(foldAngleRad,
            out FoldReferencePoint high, out float t);
        float a = low.FundamentalPhaseRad;
        float b = high.FundamentalPhaseRad;
        float difference = b - a;
        while (difference > MathF.PI) {
            difference -= 2f * MathF.PI;
        }

        while (difference < -MathF.PI) {
            difference += 2f * MathF.PI;
        }

        return a + difference * t;
    }

    /// <summary>Fundamental RMS / Vdc for the actual fold angle (constant for non-fold patterns).</summary>
    public float FundamentalRatioAt(float foldAngleRad) {
        if (!IsFold || FoldPoints.Length == 0) {
            return FundamentalRatio;
        }

        FoldReferencePoint low = InterpolateFoldPair(foldAngleRad,
            out FoldReferencePoint high, out float t);
        return low.FundamentalRatio + (high.FundamentalRatio - low.FundamentalRatio) * t;
    }

    /// <summary>Amplitude of stored harmonic <paramref name="index"/> relative to the fundamental.</summary>
    public float HarmonicAmplitudeAt(int index, float foldAngleRad) {
        if (index < 0 || index >= HarmonicAmplitudes.Length) {
            return 0f;
        }

        if (!IsFold || FoldPoints.Length == 0) {
            return HarmonicAmplitudes[index];
        }

        FoldReferencePoint low = InterpolateFoldPair(foldAngleRad, out FoldReferencePoint high, out float t);
        float a = index < low.HarmonicAmplitudes.Length ? low.HarmonicAmplitudes[index] : 0f;
        float b = index < high.HarmonicAmplitudes.Length ? high.HarmonicAmplitudes[index] : 0f;
        return a + (b - a) * t;
    }

    /// <summary>Measured high pulses per leg per cycle at the actual fold angle (no allocation).</summary>
    public int PulsesPerCycleAt(float foldAngleRad) {
        if (!IsFold || FoldPoints.Length == 0) {
            return PulsesPerCycle;
        }

        FoldReferencePoint point = InterpolateFoldPair(foldAngleRad,
            out FoldReferencePoint high, out float t);
        return t < 0.5f ? point.PulsesPerCycle : high.PulsesPerCycle;
    }

    /// <summary>Measured transitions per leg per cycle at the actual fold angle (no allocation).</summary>
    public int EdgesPerLegPerCycleAt(float foldAngleRad) {
        if (!IsFold || FoldPoints.Length == 0) {
            return EdgesPerLegPerCycle;
        }

        FoldReferencePoint point = InterpolateFoldPair(foldAngleRad,
            out FoldReferencePoint high, out float t);
        return t < 0.5f ? point.EdgesPerLegPerCycle : high.EdgesPerLegPerCycle;
    }

    /// <summary>Total three-leg transitions per cycle at the actual fold angle (no allocation).</summary>
    public int TotalEdgesPerCycleAt(float foldAngleRad) =>
        3 * EdgesPerLegPerCycleAt(foldAngleRad);

    /// <summary>Harmonic phase at the actual fold angle (shortest-angle interpolation, no allocation).</summary>
    public float HarmonicPhaseAt(int index, float foldAngleRad) {
        if (index < 0 || index >= HarmonicPhases.Length) {
            return 0f;
        }

        if (!IsFold || FoldPoints.Length == 0) {
            return HarmonicPhases[index];
        }

        FoldReferencePoint low = InterpolateFoldPair(foldAngleRad,
            out FoldReferencePoint high, out float t);
        float a = index < low.HarmonicPhases.Length ? low.HarmonicPhases[index] : 0f;
        float b = index < high.HarmonicPhases.Length ? high.HarmonicPhases[index] : 0f;
        float difference = b - a;
        while (difference > MathF.PI) {
            difference -= 2f * MathF.PI;
        }

        while (difference < -MathF.PI) {
            difference += 2f * MathF.PI;
        }

        return a + difference * t;
    }

    /// <summary>Minimum pulse width at the actual fold angle (constant for non-fold patterns).</summary>
    public float MinPulseWidthAt(float foldAngleRad) {
        if (!IsFold || FoldPoints.Length == 0) {
            return MinPulseWidthRad;
        }

        FoldReferencePoint low = InterpolateFoldPair(foldAngleRad, out FoldReferencePoint high, out float t);
        return low.MinPulseWidthRad + (high.MinPulseWidthRad - low.MinPulseWidthRad) * t;
    }

    /// <summary>Measured pulses/edges at the actual fold angle (nearest fold sample).</summary>
    public FoldSample CountsAt(float foldAngleRad) {
        if (!IsFold || FoldPoints.Length == 0) {
            return new FoldSample {
                FundamentalRatio = FundamentalRatio,
                MinPulseWidth = MinPulseWidthRad,
                PulsesPerCycle = PulsesPerCycle,
                EdgesPerLegPerCycle = EdgesPerLegPerCycle,
                Amplitudes = HarmonicAmplitudes,
                Phases = HarmonicPhases,
            };
        }

        return InterpolateFold(foldAngleRad);
    }

    public struct FoldSample {
        public float FundamentalRatio;
        public float MinPulseWidth;
        public int PulsesPerCycle;
        public int EdgesPerLegPerCycle;
        public float[] Amplitudes;
        public float[] Phases;
        public float FundamentalPhaseRad;
    }

    FoldSample InterpolateFold(float beta) {
        FoldReferencePoint low = InterpolateFoldPair(beta, out FoldReferencePoint high, out float t);
        int count = Math.Min(low.HarmonicAmplitudes.Length, high.HarmonicAmplitudes.Length);
        var amps = new float[count];
        var phases = new float[count];
        for (int i = 0; i < count; i++) {
            amps[i] = low.HarmonicAmplitudes[i] +
                      (high.HarmonicAmplitudes[i] - low.HarmonicAmplitudes[i]) * t;
            float a = i < low.HarmonicPhases.Length ? low.HarmonicPhases[i] : 0f;
            float b = i < high.HarmonicPhases.Length ? high.HarmonicPhases[i] : 0f;
            float d = b - a;
            while (d > MathF.PI) {
                d -= 2f * MathF.PI;
            }

            while (d < -MathF.PI) {
                d += 2f * MathF.PI;
            }

            phases[i] = a + d * t;
        }

        return new FoldSample {
            FundamentalRatio = low.FundamentalRatio + (high.FundamentalRatio - low.FundamentalRatio) * t,
            MinPulseWidth = low.MinPulseWidthRad +
                            (high.MinPulseWidthRad - low.MinPulseWidthRad) * t,
            PulsesPerCycle = low.PulsesPerCycle,
            EdgesPerLegPerCycle = low.EdgesPerLegPerCycle,
            Amplitudes = amps,
            Phases = phases,
            FundamentalPhaseRad = low.FundamentalPhaseRad
                                  + (high.FundamentalPhaseRad - low.FundamentalPhaseRad) * t,
        };
    }

    FoldReferencePoint InterpolateFoldPair(float beta, out FoldReferencePoint high, out float t) {
        FoldReferencePoint[] points = FoldPoints;
        if (points.Length == 1) {
            high = points[0];
            t = 0f;
            return points[0];
        }

        int index = 0;
        for (int i = 0; i < points.Length - 1; i++) {
            if (beta <= points[i + 1].BetaRad) {
                index = i;
                break;
            }

            index = i;
        }

        FoldReferencePoint low = points[index];
        high = points[Math.Min(index + 1, points.Length - 1)];
        float span = high.BetaRad - low.BetaRad;
        t = span > 1e-7f ? Math.Clamp((beta - low.BetaRad) / span, 0f, 1f) : 0f;
        return low;
    }

    /// <summary>Line-to-line Vab normalized to Vdc: +1, 0 or -1 at the given electrical phase.</summary>
    public float LineToLineVab(float phaseRad) {
        GetLegStates(phaseRad, out bool a, out bool b, out _);
        return (a ? 1f : 0f) - (b ? 1f : 0f);
    }

    /// <summary>Three normalized bridge-leg states at the given electrical phase.</summary>
    public void GetLegStates(float phaseRad, out bool phaseA, out bool phaseB, out bool phaseC) {
        if (Segments.Length == 0) {
            phaseA = false;
            phaseB = false;
            phaseC = false;
            return;
        }

        float phase = Wrap(phaseRad);
        int low = 0;
        int high = Segments.Length - 1;
        while (low < high) {
            int mid = (low + high + 1) >> 1;
            if (Segments[mid].StartRad <= phase) {
                low = mid;
            } else {
                high = mid - 1;
            }
        }

        ModulationStateSegment segment = Segments[low];
        if (phase >= segment.EndRad && low < Segments.Length - 1) {
            segment = Segments[low + 1];
        }

        phaseA = segment.PhaseA;
        phaseB = segment.PhaseB;
        phaseC = segment.PhaseC;
    }

    static float Wrap(float angle) {
        float wrapped = angle % (2f * MathF.PI);
        if (wrapped < 0f) {
            wrapped += 2f * MathF.PI;
        }

        return wrapped;
    }
}

/// <summary>
/// Builders for the reference modulation patterns. All outputs are immutable and shared; builders are
/// called at program compile/load time only (never per physics step).
/// </summary>
public static class ModulationReference {
    /// <summary>Six-step fundamental: ideal fundamental line-line RMS / Vdc = sqrt(6)/pi.</summary>
    public const float SixStepFundamentalRatio = 0.7796959f;

    /// <summary>Linear sine-triangle fundamental limit: sqrt(3)/(2·sqrt(2)).</summary>
    public const float SineTriangleLinearRatio = 0.6123724f;

    /// <summary>Maximum reference corner-fold angle (30 degrees; active vector width reaches 30°).</summary>
    public const float MaxCornerFoldAngleRad = MathF.PI / 6f;

    /// <summary>Pattern id of the single-pulse/square-wave terminal.</summary>
    public const string SixStepPatternId = "sixstep_120deg_v1";

    /// <summary>Pattern id of the reference six-step family (alias for the terminal above).</summary>
    public const string SixStepAlgorithmSource =
        "Reference 120-degree conduction two-level six-step pattern; engineering implementation, " +
        "not a manufacturer calibration.";

    /// <summary>Stage modulation alias normalization: single_pulse/square_wave/six_step all map here.</summary>
    public static bool TryParseSixStepAlias(string? value) {
        if (string.IsNullOrWhiteSpace(value)) {
            return false;
        }

        string normalized = value.Trim().ToLowerInvariant();
        return normalized is "single_pulse" or "single-pulse" or "square_wave" or "square-wave"
            or "six_step" or "six-step";
    }

    /// <summary>Reference six-step / single-pulse / square-wave pattern (one executor, one baseline).</summary>
    public static ModulationPattern BuildSixStep() {
        // Standard 120-degree conduction: 60-degree sectors, one leg changes every sector.
        // States are upper-switch on/off: 101, 100, 110, 010, 011, 001.
        (bool a, bool b, bool c)[] states = {
            (true, false, true),
            (true, false, false),
            (true, true, false),
            (false, true, false),
            (false, true, true),
            (false, false, true),
        };
        var segments = new List<ModulationStateSegment>(6);
        float sector = MathF.PI / 3f;
        for (int i = 0; i < 6; i++) {
            segments.Add(new ModulationStateSegment {
                StartRad = i * sector,
                EndRad = (i + 1) * sector,
                PhaseA = states[i].a,
                PhaseB = states[i].b,
                PhaseC = states[i].c,
            });
        }

        return BuildPattern(
            ModulationKind.SixStep,
            ModulationAlgorithm.SixStep120ConductionV1,
            ModulationVoltageLaw.SixStepFixed,
            SixStepPatternId,
            SixStepAlgorithmSource,
            pulseNumberNominal: 1,
            carrierApplicable: false,
            segments,
            FoldReferencePointEmpty);
    }

    /// <summary>
    /// Reference sine-triangle synchronous PWM with <paramref name="pulses"/> nominal pulses per leg
    /// per electrical cycle. Switching angles are roots of <c>sin(θ+offset) = triangle(q·θ)</c>,
    /// refined by bisection; the carrier frequency is <c>q·fe</c> (average relation, not a vendor table).
    /// </summary>
    public static ModulationPattern BuildSynchronousPwm(int pulses) {
        if (pulses < 2 || pulses > 2000) {
            throw new ArgumentOutOfRangeException(nameof(pulses), "pulse number must be in [2, 2000]");
        }

        List<ModulationStateSegment> segments = BuildComparatorSegments(pulses);
        return BuildPattern(
            ModulationKind.SynchronousPwm,
            ModulationAlgorithm.SineTriangleSynchronousV1,
            ModulationVoltageLaw.LinearSineTriangle,
            $"sine_triangle_sync{pulses}_v1",
            "Reference phase-locked sine-triangle comparator (carrier = q·fe); engineering reference, " +
            "not a measured manufacturer switching table.",
            pulses,
            carrierApplicable: true,
            segments,
            FoldReferencePointEmpty);
    }

    /// <summary>Reference asynchronous PWM description (carrier frequency comes from the program).</summary>
    public static ModulationPattern BuildAsynchronousPwm() => new() {
        Kind = ModulationKind.AsynchronousPwm,
        Algorithm = ModulationAlgorithm.SineTriangleAsynchronousV1,
        VoltageLaw = ModulationVoltageLaw.LinearSineTriangle,
        PatternId = "sine_triangle_async_v1",
        AlgorithmSource = "Reference sine-triangle asynchronous PWM capability; the carrier frequency " +
                          "is scheduled by the program, not by a vendor waveform table.",
        PulseNumberNominal = 0,
        PulsesPerCycle = 0,
        EdgesPerLegPerCycle = 0,
        TotalEdgesPerCycle = 0,
        MinPulseWidthRad = 0f,
        CarrierApplicable = true,
        FundamentalRatio = SineTriangleLinearRatio,
        HarmonicOrders = Array.Empty<int>(),
        HarmonicAmplitudes = Array.Empty<float>(),
        Segments = Array.Empty<ModulationStateSegment>(),
        FoldPoints = Array.Empty<FoldReferencePoint>(),
    };

    /// <summary>Schema-v1 legacy carrier marker (old 0.45·Vdc path; no new waveform capability claimed).</summary>
    public static ModulationPattern BuildLegacyCarrier() => new() {
        Kind = ModulationKind.LegacyCarrier,
        Algorithm = ModulationAlgorithm.Legacy,
        VoltageLaw = ModulationVoltageLaw.LegacyDcBus045,
        PatternId = "legacy_average_pwm",
        AlgorithmSource = "Schema-v1 legacy average V/f carrier path; unchanged.",
        PulseNumberNominal = 0,
        CarrierApplicable = true,
        FundamentalRatio = 0.45f,
    };

    /// <summary>
    /// Reference corner-fold table from <paramref name="startBeta"/> down to <paramref name="endBeta"/>
    /// (radians). Each point inserts a zero-vector fold interval at every commutation corner; beta = 0
    /// is the same six-step terminal (same executor, same state sequence).
    /// </summary>
    public static ModulationPattern BuildCornerFold(float startBeta, float endBeta, int samples = 17) {
        if (!float.IsFinite(startBeta) || !float.IsFinite(endBeta) ||
            startBeta < 0f || endBeta < 0f ||
            startBeta > MaxCornerFoldAngleRad || endBeta > MaxCornerFoldAngleRad) {
            throw new ArgumentOutOfRangeException(nameof(startBeta),
                "fold angles must be finite in [0, 30 deg]");
        }

        samples = Math.Clamp(samples, 2, 65);
        var points = new FoldReferencePoint[samples];
        // Canonical odd-harmonic family for the fold table (same order indices for every beta so the
        // audio layer can interpolate amplitudes without per-step allocation or order mismatch).
        int[] orders = { 5, 7, 11, 13, 17, 19, 23, 25, 29, 31, 35, 37 };
        float worstMinWidth = float.MaxValue;
        int maxPulses = 0;
        int maxEdges = 0;
        for (int i = 0; i < samples; i++) {
            float t = samples == 1 ? 0f : i / (float)(samples - 1);
            float beta = startBeta + (endBeta - startBeta) * t;
            ModulationPattern pointPattern = BuildCornerFoldAt(beta);
            var amplitudes = new float[orders.Length];
            var phases = new float[orders.Length];
            for (int h = 0; h < orders.Length; h++) {
                int sourceIndex = Array.IndexOf(pointPattern.HarmonicOrders, orders[h]);
                amplitudes[h] = sourceIndex >= 0 ? pointPattern.HarmonicAmplitudes[sourceIndex] : 0f;
                phases[h] = sourceIndex >= 0 ? pointPattern.HarmonicPhases[sourceIndex] : 0f;
            }

            points[i] = new FoldReferencePoint {
                BetaRad = beta,
                FundamentalRatio = pointPattern.FundamentalRatio,
                MinPulseWidthRad = pointPattern.MinPulseWidthRad,
                PulsesPerCycle = pointPattern.PulsesPerCycle,
                EdgesPerLegPerCycle = pointPattern.EdgesPerLegPerCycle,
                HarmonicAmplitudes = amplitudes,
                HarmonicPhases = phases,
                FundamentalPhaseRad = pointPattern.FundamentalPhaseRad,
            };
            worstMinWidth = MathF.Min(worstMinWidth, pointPattern.MinPulseWidthRad);
            maxPulses = Math.Max(maxPulses, pointPattern.PulsesPerCycle);
            maxEdges = Math.Max(maxEdges, pointPattern.EdgesPerLegPerCycle);
        }

        // Interpolation requires an ascending beta table regardless of whether the schedule maps the
        // fold from high to low (program A) or low to high.
        Array.Sort(points, (left, right) => left.BetaRad.CompareTo(right.BetaRad));

        // Fallback reference pattern at the start beta provides segments/metrics for export; runtime uses
        // the interpolated table for capability/harmonics.
        ModulationPattern reference = BuildCornerFoldAt(startBeta);
        reference.Kind = ModulationKind.CornerFold;
        reference.Algorithm = ModulationAlgorithm.ZeroVectorCornerFoldV1;
        reference.VoltageLaw = ModulationVoltageLaw.CornerFoldFixed;
        reference.PatternId = "polar_zero_vector_corner_fold_v1";
        reference.AlgorithmSource =
            "Reference zero-vector corner-fold pattern (zero vector inserted at each commutation " +
            "corner, beta -> 0 converges to six-step); concept follows public em/hex corner-fold " +
            "literature, not a vendor algorithm or ONIX calibration.";
        reference.PulseNumberNominal = maxPulses;
        reference.PulsesPerCycle = maxPulses;
        reference.EdgesPerLegPerCycle = maxEdges;
        reference.MinPulseWidthRad = worstMinWidth;
        reference.CarrierApplicable = false;
        reference.FoldPoints = points;
        // Harmonic order list should be the union used by the table (fold patterns use odd orders).
        reference.HarmonicOrders = orders;
        reference.HarmonicAmplitudes = points[0].HarmonicAmplitudes;
        reference.HarmonicPhases = points[0].HarmonicPhases;
        reference.FundamentalPhaseRad = points[0].FundamentalPhaseRad;
        reference.FundamentalRatio = points[0].FundamentalRatio;
        return reference;
    }

    /// <summary>Maximum switching segments of a corner-fold pattern at beta &gt; 0.</summary>
    public const int MaxCornerFoldSegments = 13;

    /// <summary>
    /// Fill the actual three-phase switching segments at one fold angle into caller storage without
    /// allocating. Used by the acoustic source analysis; beta = 0 yields the six-step sequence.
    /// Returns the segment count (0 if <paramref name="destination"/> is too small).
    /// </summary>
    public static int FillCornerFoldSegments(float betaRad, Span<ModulationStateSegment> destination) {
        betaRad = Math.Clamp(betaRad, 0f, MaxCornerFoldAngleRad);
        float sector = MathF.PI / 3f;
        (bool a, bool b, bool c)[] states = {
            (true, false, true),
            (true, false, false),
            (true, true, false),
            (false, true, false),
            (false, true, true),
            (false, false, true),
        };
        int required = betaRad > 1e-6f ? 12 : 6;
        if (destination.Length < required) {
            return 0;
        }

        int count = 0;
        for (int i = 0; i < 6; i++) {
            float start = i * sector;
            float activeEnd = start + (sector - betaRad);
            destination[count++] = new ModulationStateSegment {
                StartRad = start,
                EndRad = activeEnd,
                PhaseA = states[i].a,
                PhaseB = states[i].b,
                PhaseC = states[i].c,
            };
            if (betaRad > 1e-6f) {
                destination[count++] = new ModulationStateSegment {
                    StartRad = activeEnd,
                    EndRad = start + sector,
                    PhaseA = false,
                    PhaseB = false,
                    PhaseC = false,
                };
            }
        }
        return count;
    }

    /// <summary>
    /// Build the exact reference pattern at one fold angle (used by the table builder, exports and
    /// tests). beta = 0 returns the six-step state sequence and fundamental.
    /// </summary>
    public static ModulationPattern BuildCornerFoldAt(float betaRad) {
        betaRad = Math.Clamp(betaRad, 0f, MaxCornerFoldAngleRad);
        var segments = new List<ModulationStateSegment>();
        float sector = MathF.PI / 3f;
        (bool a, bool b, bool c)[] states = {
            (true, false, true),
            (true, false, false),
            (true, true, false),
            (false, true, false),
            (false, true, true),
            (false, false, true),
        };

        for (int i = 0; i < 6; i++) {
            float start = i * sector;
            float activeEnd = start + (sector - betaRad);
            segments.Add(new ModulationStateSegment {
                StartRad = start,
                EndRad = activeEnd,
                PhaseA = states[i].a,
                PhaseB = states[i].b,
                PhaseC = states[i].c,
            });
            if (betaRad > 1e-6f) {
                // Zero vector (all lower switches on) at the commutation corner.
                segments.Add(new ModulationStateSegment {
                    StartRad = activeEnd,
                    EndRad = start + sector,
                    PhaseA = false,
                    PhaseB = false,
                    PhaseC = false,
                });
            }
        }

        if (betaRad <= 1e-6f) {
            // Exact terminal: keep the same six-step segment list shape.
            return BuildSixStep();
        }

        ModulationPattern pattern = BuildPattern(
            ModulationKind.CornerFold,
            ModulationAlgorithm.ZeroVectorCornerFoldV1,
            ModulationVoltageLaw.CornerFoldFixed,
            $"polar_zero_vector_corner_fold_beta{betaRad * 180f / MathF.PI:F1}",
            "Reference zero-vector corner-fold pattern; beta -> 0 converges to six-step.",
            pulseNumberNominal: 0,
            carrierApplicable: false,
            segments,
            FoldReferencePointEmpty);
        return pattern;
    }

    /// <summary>Reference sine-triangle comparator switching intervals for one electrical cycle.</summary>
    static List<ModulationStateSegment> BuildComparatorSegments(int q) {
        // Collect precise leg state transitions for all three phases from the comparator roots.
        var angles = new List<float>(q * 6 + 16);
        for (int leg = 0; leg < 3; leg++) {
            float offset = -2f * MathF.PI * leg / 3f;
            CollectComparatorRoots(q, offset, angles);
        }

        angles.Sort();
        var unique = new List<float>(angles.Count);
        const float mergeRad = 1e-5f;
        for (int i = 0; i < angles.Count; i++) {
            if (unique.Count == 0 || angles[i] - unique[^1] > mergeRad) {
                unique.Add(angles[i]);
            }
        }

        if (unique.Count < 2) {
            return new List<ModulationStateSegment>();
        }

        var segments = new List<ModulationStateSegment>(unique.Count + 1);
        for (int i = 0; i < unique.Count; i++) {
            float start = unique[i];
            float end = i + 1 < unique.Count ? unique[i + 1] : unique[0] + 2f * MathF.PI;
            if (end - start <= 1e-6f) {
                continue;
            }

            float mid = 0.5f * (start + end);
            segments.Add(new ModulationStateSegment {
                StartRad = start % (2f * MathF.PI),
                EndRad = end % (2f * MathF.PI),
                PhaseA = ComparatorHigh(mid, q, 0f),
                PhaseB = ComparatorHigh(mid, q, -2f * MathF.PI / 3f),
                PhaseC = ComparatorHigh(mid, q, -4f * MathF.PI / 3f),
            });
        }

        // Normalize to a contiguous [0,2π) list; wrap the first segment if needed.
        var normalized = new List<ModulationStateSegment>(segments.Count);
        foreach (ModulationStateSegment segment in segments) {
            float start = segment.StartRad < 0f ? segment.StartRad + 2f * MathF.PI : segment.StartRad;
            float end = segment.EndRad;
            if (end <= start) {
                end += 2f * MathF.PI;
            }

            normalized.Add(new ModulationStateSegment {
                StartRad = start,
                EndRad = System.Math.Min(end, 2f * MathF.PI),
                PhaseA = segment.PhaseA,
                PhaseB = segment.PhaseB,
                PhaseC = segment.PhaseC,
            });
        }

        normalized.Sort((left, right) => left.StartRad.CompareTo(right.StartRad));
        // Ensure coverage starts at 0 and ends at 2π: clamp first start / last end.
        if (normalized.Count > 0) {
            ModulationStateSegment first = normalized[0];
            first.StartRad = 0f;
            normalized[0] = first;
            ModulationStateSegment last = normalized[^1];
            last.EndRad = 2f * MathF.PI;
            normalized[^1] = last;
        }

        return normalized;
    }

    static void CollectComparatorRoots(int q, float offset, List<float> roots) {
        // Dense enough to catch the narrowest sine-triangle pulses at pulse number 21. Builders run at
        // program load time only; this does not affect the per-step hot path.
        int scan = Math.Max(65536, q * 4096);
        float previousAngle = 0f;
        float previousValue = ComparatorDifference(0f, q, offset);
        for (int i = 1; i <= scan; i++) {
            float angle = 2f * MathF.PI * i / scan;
            float value = ComparatorDifference(angle, q, offset);
            if ((previousValue == 0f || MathF.Sign(value) != MathF.Sign(previousValue)) &&
                MathF.Abs(previousValue) + MathF.Abs(value) > 1e-7f) {
                float root = BisectComparator(previousAngle, angle, q, offset, previousValue);
                roots.Add(root);
            }

            previousAngle = angle;
            previousValue = value;
        }
    }

    static bool ComparatorHigh(float angle, int q, float offset) =>
        ComparatorDifference(angle, q, offset) >= 0f;

    static float ComparatorDifference(float angle, int q, float offset) =>
        MathF.Sin(angle + offset) - Triangle(q * angle);

    /// <summary>Unit triangle carrier (period 2π, range [-1,1]) at normalized carrier angle.</summary>
    static float Triangle(float angle) {
        float frac = angle / (2f * MathF.PI);
        frac -= MathF.Floor(frac);
        return frac < 0.5f ? -1f + 4f * frac : 3f - 4f * frac;
    }

    static float BisectComparator(float low, float high, int q, float offset, float lowValue) {
        float lowAngle = low;
        float highAngle = high;
        float lowDiff = lowValue;
        for (int i = 0; i < 40; i++) {
            float mid = 0.5f * (lowAngle + highAngle);
            float midDiff = ComparatorDifference(mid, q, offset);
            if (MathF.Sign(midDiff) == MathF.Sign(lowDiff)) {
                lowAngle = mid;
                lowDiff = midDiff;
            } else {
                highAngle = mid;
            }
        }

        return 0.5f * (lowAngle + highAngle);
    }

    static readonly FoldReferencePoint[] FoldReferencePointEmpty = Array.Empty<FoldReferencePoint>();

    static readonly int[] EmptyOrders = Array.Empty<int>();

    static ModulationPattern BuildPattern(
        ModulationKind kind,
        ModulationAlgorithm algorithm,
        ModulationVoltageLaw voltageLaw,
        string patternId,
        string algorithmSource,
        int pulseNumberNominal,
        bool carrierApplicable,
        List<ModulationStateSegment> segments,
        FoldReferencePoint[] foldPoints) {
        ModulationStateSegment[] segmentArray = segments.ToArray();
        Measurements measured = Measure(segmentArray);
        HarmonicSet harmonics = ComputeHarmonics(segmentArray);
        return new ModulationPattern {
            Kind = kind,
            Algorithm = algorithm,
            VoltageLaw = voltageLaw,
            PatternId = patternId,
            AlgorithmSource = algorithmSource,
            PulseNumberNominal = pulseNumberNominal,
            PulsesPerCycle = measured.PulsesPerCycle,
            EdgesPerLegPerCycle = measured.EdgesPerLegPerCycle,
            TotalEdgesPerCycle = measured.TotalEdgesPerCycle,
            MinPulseWidthRad = measured.MinPulseWidthRad,
            CarrierApplicable = carrierApplicable,
            FundamentalRatio = harmonics.FundamentalRatio,
            HarmonicOrders = harmonics.Orders,
            HarmonicAmplitudes = harmonics.Amplitudes,
            HarmonicPhases = harmonics.Phases,
            FundamentalPhaseRad = harmonics.FundamentalPhase,
            Segments = segmentArray,
            FoldPoints = foldPoints,
        };
    }

    // ---------------------------------------------------------------------------------------------
    // Measurement / reference harmonic extraction
    // ---------------------------------------------------------------------------------------------

    struct Measurements {
        public int PulsesPerCycle;
        public int EdgesPerLegPerCycle;
        public int TotalEdgesPerCycle;
        public float MinPulseWidthRad;
    }

    struct HarmonicSet {
        public float FundamentalRatio;
        public float FundamentalPhase;
        public int[] Orders;
        public float[] Amplitudes;
        public float[] Phases;
    }

    static Measurements Measure(ModulationStateSegment[] segments) {
        if (segments.Length == 0) {
            return default;
        }

        bool[] startA = ExtractLegStarts(segments, 0);
        bool[] startB = ExtractLegStarts(segments, 1);
        bool[] startC = ExtractLegStarts(segments, 2);
        LegCounts counts = CountLeg(segments, startA);
        LegCounts b = CountLeg(segments, startB);
        LegCounts c = CountLeg(segments, startC);
        float minWidth = MathF.Min(counts.MinWidth, MathF.Min(b.MinWidth, c.MinWidth));
        return new Measurements {
            PulsesPerCycle = Math.Max(counts.Pulses, Math.Max(b.Pulses, c.Pulses)),
            EdgesPerLegPerCycle = Math.Max(counts.Edges, Math.Max(b.Edges, c.Edges)),
            TotalEdgesPerCycle = counts.Edges + b.Edges + c.Edges,
            MinPulseWidthRad = minWidth,
        };
    }

    static bool[] ExtractLegStarts(ModulationStateSegment[] segments, int leg) {
        var starts = new bool[segments.Length];
        for (int i = 0; i < segments.Length; i++) {
            starts[i] = leg switch {
                0 => segments[i].PhaseA,
                1 => segments[i].PhaseB,
                _ => segments[i].PhaseC,
            };
        }

        return starts;
    }

    struct LegCounts {
        public int Pulses;
        public int Edges;
        public float MinWidth;
    }

    static LegCounts CountLeg(ModulationStateSegment[] segments, bool[] states) {
        int edges = 0;
        int pulses = 0;
        float minWidth = float.MaxValue;
        int count = segments.Length;
        for (int i = 0; i < count; i++) {
            int previous = (i - 1 + count) % count;
            if (states[i] != states[previous]) {
                edges++;
            }

            if (states[i] && !states[previous]) {
                pulses++;
            }

            float width = segments[i].EndRad - segments[i].StartRad;
            if (width > 1e-7f) {
                minWidth = MathF.Min(minWidth, width);
            }
        }

        if (!float.IsFinite(minWidth)) {
            minWidth = 0f;
        }

        return new LegCounts { Pulses = pulses, Edges = edges, MinWidth = minWidth };
    }

    static HarmonicSet ComputeHarmonics(ModulationStateSegment[] segments) {
        const int samples = 8192;
        const int maxOrder = 64;
        const int storeCount = ModulationPattern.MaxHarmonics;
        if (segments.Length == 0) {
            return new HarmonicSet {
                FundamentalRatio = 0f,
                FundamentalPhase = 0f,
                Orders = EmptyOrders,
                Amplitudes = Array.Empty<float>(),
                Phases = Array.Empty<float>(),
            };
        }

        var cosCoefficients = new double[maxOrder + 1];
        var sinCoefficients = new double[maxOrder + 1];
        for (int i = 0; i < samples; i++) {
            float phase = 2f * MathF.PI * (i + 0.5f) / samples;
            float vab = EvaluateVab(segments, phase);
            for (int n = 1; n <= maxOrder; n++) {
                cosCoefficients[n] += vab * MathF.Cos(n * phase);
                sinCoefficients[n] += vab * MathF.Sin(n * phase);
            }
        }

        // Midpoint sums approximate the Fourier coefficients: a_n = 2/N·Σ v cos, b_n = 2/N·Σ v sin,
        // peak amplitude = sqrt(a_n² + b_n²). Using only the cosine term under-reports phase-shifted
        // waveforms (e.g. a six-step line voltage), so both quadratures are required.
        double fundamentalCos = 2.0 * cosCoefficients[1] / samples;
        double fundamentalSin = 2.0 * sinCoefficients[1] / samples;
        double fundamentalPeak = Math.Sqrt(fundamentalCos * fundamentalCos +
                                         fundamentalSin * fundamentalSin);
        float fundamentalPhase = (float)Math.Atan2(fundamentalCos, fundamentalSin);
        double fundamentalRms = fundamentalPeak / Math.Sqrt(2.0);
        if (fundamentalRms < 1e-9) {
            return new HarmonicSet {
                FundamentalRatio = 0f,
                FundamentalPhase = 0f,
                Orders = EmptyOrders,
                Amplitudes = Array.Empty<float>(),
                Phases = Array.Empty<float>(),
            };
        }

        var candidates = new List<(int Order, double Amplitude, double Phase)>(maxOrder);
        for (int n = 2; n <= maxOrder; n++) {
            double cos = 2.0 * cosCoefficients[n] / samples;
            double sin = 2.0 * sinCoefficients[n] / samples;
            double peak = Math.Sqrt(cos * cos + sin * sin);
            double relative = peak / fundamentalPeak;
            if (relative > 1e-5) {
                // a*cos(n*theta)+b*sin(n*theta) = A*sin(n*theta+phi), phi=atan2(a,b).
                double phase = Math.Atan2(cos, sin);
                candidates.Add((n, relative, phase));
            }
        }

        candidates.Sort((left, right) => right.Amplitude.CompareTo(left.Amplitude));
        int count = Math.Min(storeCount, candidates.Count);
        var orders = new int[count];
        var amplitudes = new float[count];
        var phases = new float[count];
        for (int i = 0; i < count; i++) {
            orders[i] = candidates[i].Order;
            amplitudes[i] = (float)candidates[i].Amplitude;
            phases[i] = (float)candidates[i].Phase;
        }

        return new HarmonicSet {
            FundamentalRatio = (float)fundamentalRms,
            FundamentalPhase = fundamentalPhase,
            Orders = orders,
            Amplitudes = amplitudes,
            Phases = phases,
        };
    }

    static float EvaluateVab(ModulationStateSegment[] segments, float phase) {
        if (segments.Length == 0) {
            return 0f;
        }

        float wrapped = phase % (2f * MathF.PI);
        if (wrapped < 0f) {
            wrapped += 2f * MathF.PI;
        }

        int low = 0;
        int high = segments.Length - 1;
        while (low < high) {
            int mid = (low + high + 1) >> 1;
            if (segments[mid].StartRad <= wrapped) {
                low = mid;
            } else {
                high = mid - 1;
            }
        }

        ModulationStateSegment segment = segments[low];
        return (segment.PhaseA ? 1f : 0f) - (segment.PhaseB ? 1f : 0f);
    }

    /// <summary>
    /// Independent reference integration: fundamental and harmonic amplitudes from state segments by
    /// direct piecewise-segment integration (used by tests/tools as an independent cross-check).
    /// </summary>
    public static void IntegrateLineToLineReference(ModulationStateSegment[] segments, int maxOrder,
                                                    Span<float> fundamentalRmsPerVdc,
                                                    Span<float> harmonicAmplitudeRatio) {
        if (segments == null || segments.Length == 0) {
            fundamentalRmsPerVdc[0] = 0f;
            return;
        }

        int max = Math.Max(1, maxOrder);
        var cos = new double[max + 1];
        var sin = new double[max + 1];
        foreach (ModulationStateSegment segment in segments) {
            float a = segment.StartRad;
            float b = segment.EndRad;
            if (b <= a) {
                b += 2f * MathF.PI;
            }

            float vab = (segment.PhaseA ? 1f : 0f) - (segment.PhaseB ? 1f : 0f);
            if (MathF.Abs(vab) < 1e-6f) {
                continue;
            }

            for (int n = 1; n <= max; n++) {
                cos[n] += vab * (MathF.Sin(n * b) - MathF.Sin(n * a)) / n;
                sin[n] += vab * (MathF.Cos(n * a) - MathF.Cos(n * b)) / n;
            }
        }

        double fundamentalCos = cos[1] / Math.PI;
        double fundamentalSin = sin[1] / Math.PI;
        double fundamentalPeak = Math.Sqrt(fundamentalCos * fundamentalCos +
                                           fundamentalSin * fundamentalSin);
        double fundamentalRms = fundamentalPeak / Math.Sqrt(2.0);
        fundamentalRmsPerVdc[0] = (float)fundamentalRms;
        if (harmonicAmplitudeRatio.Length > 0) {
            harmonicAmplitudeRatio[0] = 1f;
        }

        for (int n = 2; n <= max && n - 1 < harmonicAmplitudeRatio.Length; n++) {
            double peak = Math.Sqrt((cos[n] / Math.PI) * (cos[n] / Math.PI) +
                                    (sin[n] / Math.PI) * (sin[n] / Math.PI));
            harmonicAmplitudeRatio[n - 1] = fundamentalPeak > 1e-9 ? (float)(peak / fundamentalPeak) : 0f;
        }
    }
}
