using System;
using System.Collections.Generic;
using System.Numerics;
using BusDriver.Core.Vehicle.Powertrain;

namespace BusDriver.Core.Audio;

/// <summary>
/// 声学后端选择：旧电压/经验谱、VA1-VA4 力响应，以及两个视频参照后端。
/// <see cref="ReferencePwmLine"/> 是带限 PWM 线电压的听觉化；<see cref="ReferencePwmActuator"/>
/// 在同一逆变器层上叠加独立、可关闭的旋转/驱动声层。两者都不是实车标定。
/// </summary>
public enum VvvfAcousticModel : byte {
    LegacySpectral = 0,
    ForceResponseV1 = 1,
    ReferencePwmLine = 2,
    ReferencePwmActuator = 3,
}

/// <summary>参考结构模态：空间阶次（0 = 呼吸模态）、固定固有频率、阻尼与耦合/辐射权重。</summary>
public sealed record MotorStructuralModeSettings {
    public int SpatialOrder { get; init; }
    public float FrequencyHz { get; init; } = 320f;
    public float Q { get; init; } = 4f;
    public float Gain { get; init; } = 0.5f;
    public float Radiation { get; init; } = 0.5f;
}

/// <summary>
/// 参考电机与结构参数。缺少实车 R/L、模态或声纹时使用明确标记的工程参考值；输出是相对声级，
/// 不声称是 Pa/dB SPL、厂家标定声纹或完整 FOC/有限元结果。
/// </summary>
public sealed record MotorAcousticForceSettings {
    public IReadOnlyList<string> ReferenceMapPrefixes { get; init; } =
        Array.AsReadOnly(new[] { "ref_a_", "ref_b_" });

    public float StatorResistanceOhm { get; init; } = 0.012f;
    public float RotorResistanceOhm { get; init; } = 0.010f;
    public float StatorLeakageH { get; init; } = 0.00012f;
    public float RotorLeakageH { get; init; } = 0.00012f;
    public float MagnetizingH { get; init; } = 0.008f;
    public int PolePairs { get; init; } = 4;

    /// <summary>共同气隙磁链基值上的全局输出标定；不再逐谐波归一化（R3）。</summary>
    public float FieldScale { get; init; } = 120f;

    /// <summary>共同磁链基值的参考线电压（RMS），不是实时母线电压；用于保留供电电压缩放。</summary>
    public float ReferenceLineVoltageV { get; init; } = 400f;

    /// <summary>
    /// 共同磁链基值的参考电气频率（Hz）。基值固定在这里，而不是跟随瞬时 fe 或 max(20, fe)：
    /// 否则低速时 1/ω 基值被抬高，正常 V/f 磁通会被重复压小（本次回归的根因之一）。
    /// </summary>
    public float ReferenceElectricalFrequencyHz { get; init; } = 85f;

    /// <summary>相对 Maxwell 压力到音频输出的总增益（工程标定，不是声压标定）。</summary>
    public float ForceGain { get; init; } = 3.0f;

    /// <summary>非共振直达项（有明确含义的小量；主路径仍是结构响应）。</summary>
    public float DirectGain { get; init; } = 0.10f;

    /// <summary>每次控制更新保留的最大力分量（在复数合并之后裁剪）。</summary>
    public int MaxComponents { get; init; } = 32;

    /// <summary>低频截止（Hz）；低于该值的 DC/近 DC 分量不进入声辐射。</summary>
    public float MinFrequencyHz { get; init; } = 20f;

    public IReadOnlyList<MotorStructuralModeSettings> Modes { get; init; } = Array.AsReadOnly(new[] {
        new MotorStructuralModeSettings { SpatialOrder = 0, FrequencyHz = 160f, Q = 3f, Gain = 0.55f, Radiation = 0.45f },
        new MotorStructuralModeSettings { SpatialOrder = 8, FrequencyHz = 320f, Q = 4f, Gain = 0.75f, Radiation = 0.65f },
        new MotorStructuralModeSettings { SpatialOrder = 16, FrequencyHz = 780f, Q = 6f, Gain = 0.50f, Radiation = 0.55f },
        new MotorStructuralModeSettings { SpatialOrder = 24, FrequencyHz = 1600f, Q = 5f, Gain = 0.22f, Radiation = 0.40f },
    });

    public bool MatchesReferenceMap(string? acousticMapId) {
        if (string.IsNullOrWhiteSpace(acousticMapId)) {
            return false;
        }
        for (int i = 0; i < ReferenceMapPrefixes.Count; i++) {
            string prefix = ReferenceMapPrefixes[i];
            if (prefix.Length > 0 && acousticMapId!.StartsWith(prefix, StringComparison.Ordinal)) {
                return true;
            }
        }
        return false;
    }
}

/// <summary>
/// 一个三相复数的气隙场分量。时间频率与空间阶次都有符号：正/反序不是同一个标量；
/// <see cref="SpatialOrder"/> 是带符号绕组空间阶次（由极对数和绕组谐波 bank 决定），
/// 不是时间谐波次数，也不再直接取 p·h。
/// </summary>
public struct MotorAcousticField {
    public int Order;
    public int SpatialOrder;
    public int SignedSpatialOrder;
    public int Sequence;          // +1 positive, -1 negative, 0 zero sequence
    public float FrequencyHz;
    public float SignedFrequencyHz;
    public float Amplitude;
    public float VoltageAmplitude;
    public float CurrentAmplitude;
    public float PhaseRad;
    /// <summary>稳定源身份：异步为载波整数 k、电气整数 n；同步图案为 0 与 ±时间谐波。</summary>
    public int SourceA;
    public int SourceB;
}

/// <summary>一个电磁力分量：有符号时间/空间组合，输出时取绝对频率供音频振荡器。</summary>
public struct MotorAcousticForce {
    public float FrequencyHz;
    public float SignedFrequencyHz;
    public int SpatialOrder;
    public int SignedSpatialOrder;
    public float TemporalOrder;
    public float Amplitude;
    public float PhaseRad;
    public int ModeIndex;
}

/// <summary>
/// VA1-VA4 声学链路：实际三相开关图案 → 正/反序复电压谱 → 共同磁链基值下的复数电流/气隙场
/// → 有符号时空 Maxwell 压力 → 固定结构模态响应。只读 <see cref="MotorSynthControl"/>；
/// 不写回动力、电池、扭矩或能量账本。
/// </summary>
public sealed class MotorAcousticForceModel {
    const int MaxFields = 48;
    const int MaxForces = 48;
    const int MaxModes = 8;
    const int MaxCandidates = 2048;
    const int CandidateHashSize = 4096;
    const int MaxSourceOrder = 32;
    const float LinearSineTriangleRatio = 0.6123724f;
    static readonly int[] WindingBankSlots = { 1, 5, 7 };

    readonly int _sampleRate;
    readonly MotorAcousticForceSettings _settings;
    readonly MotorAcousticField[] _fields = new MotorAcousticField[MaxFields];
    readonly MotorAcousticForce[] _forces = new MotorAcousticForce[MaxForces];
    readonly long[] _forceKey = new long[MaxForces];
    readonly long[] _prevKey = new long[MaxForces];
    readonly double[] _prevPhase = new double[MaxForces];
    readonly float[] _prevStaticPhase = new float[MaxForces];
    readonly float[] _prevAmp = new float[MaxForces];
    readonly double[] _oscPhase = new double[MaxForces];
    readonly double[] _oscIncrement = new double[MaxForces];
    readonly double[] _phaseCorrection = new double[MaxForces];
    readonly float[] _forceSamples = new float[MaxForces];
    readonly float[] _forceAmpCurrent = new float[MaxForces];
    readonly double[] _modeInput = new double[MaxModes];
    readonly long[] _candidateKey = new long[MaxCandidates];
    readonly int[] _candidateHash = new int[CandidateHashSize];
    readonly float[] _candidateFrequency = new float[MaxCandidates];
    readonly double[] _candidateReal = new double[MaxCandidates];
    readonly double[] _candidateImag = new double[MaxCandidates];
    readonly int[] _selectedIndex = new int[MaxForces];
    readonly float[] _selectedScore = new float[MaxForces];
    readonly ModeFilter[] _modes;
    readonly int _modeCount;

    int _prevCount;
    int _candidateCount;
    float _sharedPhaseRad;
    float _phaseTargetRad;
    double _audioTimeSeconds;
    double _controlTimeSeconds = -1.0;

    readonly float _ampCoeff;

    public int FieldCount { get; private set; }
    public int ForceCount { get; private set; }
    public string SourceNote { get; private set; } = "unavailable";
    public int PhaseCorrectionCount { get; private set; }

    public MotorAcousticField GetField(int index) => _fields[index];
    public MotorAcousticForce GetForce(int index) => _forces[index];
    public int ModeCount => _modeCount;
    public MotorStructuralModeSettings GetMode(int index) => _settings.Modes[index];

    public MotorAcousticForceModel(int sampleRate, MotorAcousticForceSettings? settings = null) {
        _sampleRate = Math.Max(8000, sampleRate);
        _settings = settings ?? new MotorAcousticForceSettings();
        _modeCount = Math.Min(MaxModes, _settings.Modes.Count);
        _modes = new ModeFilter[_modeCount];
        for (int i = 0; i < _modeCount; i++) {
            _modes[i] = new ModeFilter(_settings.Modes[i], _sampleRate);
        }
        _ampCoeff = 1f - MathF.Exp(-1f / (0.020f * _sampleRate));
    }

    public void Reset() {
        Array.Clear(_oscPhase, 0, _oscPhase.Length);
        Array.Clear(_oscIncrement, 0, _oscIncrement.Length);
        Array.Clear(_prevKey, 0, _prevKey.Length);
        Array.Clear(_prevPhase, 0, _prevPhase.Length);
        Array.Clear(_prevStaticPhase, 0, _prevStaticPhase.Length);
        Array.Clear(_prevAmp, 0, _prevAmp.Length);
        Array.Clear(_forceAmpCurrent, 0, _forceAmpCurrent.Length);
        Array.Clear(_phaseCorrection, 0, _phaseCorrection.Length);
        _phaseTargetRad = 0f;
        _audioTimeSeconds = 0.0;
        _controlTimeSeconds = -1.0;

        PhaseCorrectionCount = 0;
        for (int i = 0; i < _modes.Length; i++) {
            _modes[i].Reset();
        }
        FieldCount = 0;
        ForceCount = 0;
        _prevCount = 0;
        _candidateCount = 0;
        SourceNote = "unavailable";
    }

    /// <summary>由当前控制量重建源/场/力；每个音频控制块一次，不分配托管内存。</summary>
    public void Update(in MotorSynthControl control) {
        _prevCount = Math.Min(ForceCount, MaxForces);
        for (int i = 0; i < _prevCount; i++) {
            _prevKey[i] = _forceKey[i];
            _prevPhase[i] = _oscPhase[i];
            _prevStaticPhase[i] = _forces[i].PhaseRad;
            _prevAmp[i] = _forceAmpCurrent[i];
        }
        FieldCount = 0;
        ForceCount = 0;

        PhaseCorrectionCount = 0;
        _controlTimeSeconds = float.IsFinite(control.ControlTimeSeconds)
            ? control.ControlTimeSeconds
            : -1.0;

        float fe = MathF.Abs(control.ElectricalFrequencyHz);
        if (!float.IsFinite(fe) || fe < 0.05f || !control.Enabled) {
            SourceNote = "disabled-or-no-electrical-frequency";
            return;
        }

        float fluxInput = control.FluxPerUnit;
        bool fluxValid = float.IsFinite(fluxInput);
        if (!control.ExcitationEnabled) {
            SourceNote = "de-excited";
            return;
        }
        if (fluxValid && fluxInput <= 0f) {
            SourceNote = "zero-flux";
            return;
        }
        float flux = fluxValid ? Math.Clamp(fluxInput, 0.05f, 1.5f) : 1f;
        float statorVoltage = control.StatorVoltageV;
        if (!float.IsFinite(statorVoltage) || statorVoltage <= 0f) {
            SourceNote = "zero-stator-voltage";
            return;
        }
        float phaseVoltageBase = statorVoltage / MathF.Sqrt(3f);
        _phaseTargetRad = control.PhaseAnchored && float.IsFinite(control.ElectricalPhaseRad)
            ? WrapPhase(control.ElectricalPhaseRad)
            : 0f;
        _sharedPhaseRad = _phaseTargetRad;

        int polePairs = Math.Clamp(_settings.PolePairs, 1, 16);
        ModulationPattern? pattern = control.Pattern;
        float fold = float.IsFinite(control.FoldAngleRad)
            ? Math.Clamp(control.FoldAngleRad, 0f, ModulationReference.MaxCornerFoldAngleRad)
            : 0f;

        bool patternSource = false;
        if (pattern != null && pattern.Kind == ModulationKind.CornerFold) {
            Span<ModulationStateSegment> foldSegments =
                stackalloc ModulationStateSegment[ModulationReference.MaxCornerFoldSegments];
            int count = ModulationReference.FillCornerFoldSegments(fold, foldSegments);
            if (count > 0) {
                SourceNote = "corner-fold-3phase";
                AnalyzeSegments(foldSegments[..count], fe, control, polePairs, phaseVoltageBase, flux);
                patternSource = true;
            }
        } else if (pattern != null && pattern.Segments.Length > 0) {
            SourceNote = "pattern-3phase";
            AnalyzeSegments(pattern.Segments, fe, control, polePairs, phaseVoltageBase, flux);
            patternSource = true;
        } else {
            SourceNote = "async-3phase-grid";
            AnalyzeAsync(control, fe, polePairs, phaseVoltageBase, flux);
        }

        BuildForces(control, patternSource);
        ApplyPhaseCorrections(control, patternSource, fe);
    }

    /// <summary>
    /// Correct the integrated oscillator phase to the physical phase at the snapshot timestamp.
    /// The correction is computed once per control block and held constant while the oscillator is
    /// advanced in the audio sample clock; it is never re-added on top of an already integrated
    /// phase. Only phase-anchored pattern sources take part; asynchronous carrier/electrical grids
    /// free-run because their k*fc+n*fe lines cannot be mapped onto one electrical anchor.
    /// </summary>
    void ApplyPhaseCorrections(in MotorSynthControl control, bool patternSource, float fe) {
        if (!patternSource || !control.PhaseAnchored || !(fe > 1e-6f)
            || _controlTimeSeconds < 0.0 || _audioTimeSeconds < 0.0) {
            return;
        }

        double elapsed = _controlTimeSeconds - _audioTimeSeconds;
        // Guard against a stale/replayed timestamp: the snapshot must be close to the audio clock
        // for the prediction to be meaningful. A larger gap is corrected by resetting the clock
        // in the audio layer, not by applying an arbitrary phase jump here.
        if (elapsed > 0.25 || elapsed < -0.25) {
            return;
        }

        for (int i = 0; i < ForceCount; i++) {
            MotorAcousticForce force = _forces[i];
            if (MathF.Abs(force.TemporalOrder) < 0.5f) {
                _phaseCorrection[i] = 0.0;
                continue;
            }
            double desired = WrapSigned(_phaseTargetRad * force.TemporalOrder + force.PhaseRad);
            double predicted = WrapSigned(_oscPhase[i] + force.PhaseRad
                + 2.0 * Math.PI * force.SignedFrequencyHz * elapsed);
            double correction = WrapSigned(desired - predicted);
            _phaseCorrection[i] = Math.Clamp(correction, -0.6, 0.6);
            if (Math.Abs(_phaseCorrection[i]) > 1e-3) {
                PhaseCorrectionCount++;
            }
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Three-phase source analysis (actual switch segments → positive/negative sequence)
    // ---------------------------------------------------------------------------------------------
    void AnalyzeSegments(
        ReadOnlySpan<ModulationStateSegment> segments,
        float fe,
        in MotorSynthControl control,
        int polePairs,
        float phaseVoltageBase,
        float flux) {
        float fundamental = FundamentalSequenceMagnitude(segments);
        if (!(fundamental > 1e-8f)) {
            return;
        }

        for (int h = 1; h <= MaxSourceOrder && FieldCount < MaxFields; h++) {
            Complex va = PhaseCoefficient(segments, 0, h);
            Complex vb = PhaseCoefficient(segments, 1, h);
            Complex vc = PhaseCoefficient(segments, 2, h);
            Complex zero = (va + vb + vc) / 3.0;
            va -= zero;
            vb -= zero;
            vc -= zero;

            Complex a = Complex.FromPolarCoordinates(1.0, 2.0 * Math.PI / 3.0);
            Complex positive = (va + a * vb + a * a * vc) / 3.0;
            Complex negative = (va + a * a * vb + a * vc) / 3.0;
            float positiveAmp = (float)(positive.Magnitude / fundamental);
            float negativeAmp = (float)(negative.Magnitude / fundamental);
            if (positiveAmp > 1e-4f) {
                AddPatternWindingFields(h, 1, positiveAmp, (float)positive.Phase, fe,
                    control, polePairs, phaseVoltageBase, flux);
            }
            if (negativeAmp > 1e-4f) {
                AddPatternWindingFields(h, -1, negativeAmp, (float)negative.Phase, fe,
                    control, polePairs, phaseVoltageBase, flux);
            }
        }
    }

    /// <summary>
    /// 时间谐波 h 只决定时间频率和正/反序；绕组空间阶次来自 p·(6k±1) bank。
    /// 低次 h 保留 1/5/7 三个空间槽（p=4 时 4/20/28），高次 h 只保留主槽 p；
    /// 槽权重是明确标记的工程参考，不是实测绕组系数。没有继续把 p·h 当作空间阶次。
    /// </summary>
    void AddPatternWindingFields(
        int timeOrder,
        int sequence,
        float relativeVoltage,
        float phase,
        float fe,
        in MotorSynthControl control,
        int polePairs,
        float phaseVoltageBase,
        float flux) {
        int slots = timeOrder <= 7 ? WindingBankSlots.Length : 1;
        for (int s = 0; s < slots && FieldCount < MaxFields; s++) {
            int slot = WindingBankSlots[s];
            int windingOrder = polePairs * slot;
            float windingWeight = WindingWeight(slot);
            float signedFrequency = -timeOrder * fe;
            float signedPhaseVoltage = phaseVoltageBase * relativeVoltage * windingWeight;
            AddField(timeOrder, sequence, sequence * windingOrder, signedFrequency, timeOrder * fe,
                signedPhaseVoltage, phase, 0, sequence > 0 ? -timeOrder : timeOrder,
                control, polePairs, flux);
        }
    }

    static float WindingWeight(int slot) => slot switch {
        1 => 1.00f,
        5 => 0.20f,
        7 => 0.14f,
        _ => 0f,
    };

    static float FundamentalSequenceMagnitude(ReadOnlySpan<ModulationStateSegment> segments) {
        Complex va = PhaseCoefficient(segments, 0, 1);
        Complex vb = PhaseCoefficient(segments, 1, 1);
        Complex vc = PhaseCoefficient(segments, 2, 1);
        Complex zero = (va + vb + vc) / 3.0;
        va -= zero;
        vb -= zero;
        vc -= zero;
        Complex a = Complex.FromPolarCoordinates(1.0, 2.0 * Math.PI / 3.0);
        Complex positive = (va + a * vb + a * a * vc) / 3.0;
        Complex negative = (va + a * a * vb + a * vc) / 3.0;
        return (float)Math.Max(positive.Magnitude, negative.Magnitude);
    }

    /// <summary>Complex Fourier coefficient of one phase pole voltage (common-mode removed).</summary>
    static Complex PhaseCoefficient(
        ReadOnlySpan<ModulationStateSegment> segments,
        int phase,
        int harmonic) {
        if (harmonic <= 0) {
            return Complex.Zero;
        }
        Complex sum = Complex.Zero;
        for (int i = 0; i < segments.Length; i++) {
            ModulationStateSegment segment = segments[i];
            double start = segment.StartRad;
            double end = segment.EndRad;
            if (end <= start) {
                end += 2.0 * Math.PI;
            }
            double stateA = segment.PhaseA ? 1.0 : -1.0;
            double stateB = segment.PhaseB ? 1.0 : -1.0;
            double stateC = segment.PhaseC ? 1.0 : -1.0;
            double common = (stateA + stateB + stateC) / 3.0;
            double value = phase switch {
                0 => stateA - common,
                1 => stateB - common,
                _ => stateC - common,
            };
            double k = harmonic;
            Complex integral = (Complex.FromPolarCoordinates(1.0, -k * end)
                                - Complex.FromPolarCoordinates(1.0, -k * start))
                               / new Complex(0.0, -k);
            sum += value * integral / Math.PI;
        }
        return sum;
    }

    // ---------------------------------------------------------------------------------------------
    // Asynchronous source: sampled three-phase comparator + bounded two-frequency grid
    // ---------------------------------------------------------------------------------------------
    void AnalyzeAsync(in MotorSynthControl control, float fe, int polePairs,
        float phaseVoltageBase, float flux) {
        // Fundamental is the actual V/f phase voltage; carrier sidebands are absolute voltages
        // referenced to the DC bus, not multiplied again by the already-collapsed V/f voltage.
        AddField(1, 1, +polePairs, -fe, fe, phaseVoltageBase, 0f, 0, 1,
            control, polePairs, flux);

        float fc = MathF.Abs(control.CarrierFrequencyHz);
        if (!float.IsFinite(fc) || fc < 20f) {
            return;
        }
        const int harmonics = 3;
        const int carrierOrder = 2;
        // The line-to-line carrier fundamental cancels in a three-phase inverter; the audible
        // carrier-region lines are the sidebands at fc ± 2fe (and higher). At low fe those lines
        // are only a few Hz apart, so an 8/fc window cannot resolve them and the DFT collapses them
        // into near-zero coefficients. Extend the analysis window until the lowest sideband pair is
        // resolved, with a hard 0.5 s cap so a stopped/very slow rotor cannot stall the audio update.
        const int samples = 8192;
        float fold = float.IsFinite(control.FoldAngleRad)
            ? Math.Clamp(control.FoldAngleRad, 0f, ModulationReference.MaxCornerFoldAngleRad)
            : 0f;
        float capabilityRatio = LinearSineTriangleRatio;
        if (control.Pattern != null) {
            float patternRatio = control.Pattern.FundamentalRatioAt(fold);
            if (float.IsFinite(patternRatio) && patternRatio > 1e-4f) {
                capabilityRatio = patternRatio;
            }
        }
        float dcBusVoltage = 600f;
        if (float.IsFinite(control.AvailableFundamentalV)
            && control.AvailableFundamentalV > 1f
            && capabilityRatio > 1e-4f) {
            dcBusVoltage = control.AvailableFundamentalV / capabilityRatio;
        } else if (float.IsFinite(control.ModulationIndex) && control.ModulationIndex > 1e-4f) {
            dcBusVoltage = control.StatorVoltageV / (capabilityRatio * control.ModulationIndex);
        }
        dcBusVoltage = Math.Clamp(dcBusVoltage, 50f, 2000f);

        float modulation = float.IsFinite(control.ModulationIndex) && control.ModulationIndex > 0f
            ? Math.Clamp(control.ModulationIndex, 0.005f, 0.98f)
            : Math.Clamp(control.StatorVoltageV / (capabilityRatio * dcBusVoltage), 0.005f, 0.98f);
        float windowSeconds = MathF.Max(8f / fc,
            MathF.Min(0.5f, 4f / MathF.Max(0.25f, fe)));
        float dt = windowSeconds / samples;
        const float baseAmplitude = 0.5f;
        float sidebandPhaseVoltageScale = dcBusVoltage / (2f * MathF.Sqrt(2f));
        // Acoustic carrier excitation does not vanish as the fundamental modulation index goes to
        // zero: the inverter still applies narrow pulses and the winding current ripple/force at the
        // carrier family remains measurable. A pure averaged sine-triangle DFT predicts Bessel
        // sidebands that collapse as m^2 and makes low-speed motoring inaudible. Keep a small
        // excitation floor for the carrier source only; the fundamental field still uses the actual
        // V/f voltage, so this is not a global gain change.
        float carrierModulation = MathF.Max(modulation, 0.06f);

        for (int k = -carrierOrder; k <= carrierOrder && FieldCount < MaxFields; k++) {
            for (int n = -harmonics; n <= harmonics && FieldCount < MaxFields; n++) {
                float frequency = k * fc + n * fe;
                if (frequency <= 1f || frequency >= 0.45f * _sampleRate
                    || MathF.Abs(frequency - fe) < 0.2f * fe) {
                    continue;
                }
                Complex va = Complex.Zero;
                Complex vb = Complex.Zero;
                Complex vc = Complex.Zero;
                double wc = 2.0 * Math.PI * fc;
                double we = 2.0 * Math.PI * fe;
                double w = 2.0 * Math.PI * frequency;
                for (int s = 0; s < samples; s++) {
                    double t = (s + 0.5) * dt;
                    double carrier = Triangle(wc * t);
                    double modA = carrierModulation * Math.Sin(we * t);
                    double modB = carrierModulation * Math.Sin(we * t - 2.0 * Math.PI / 3.0);
                    double modC = carrierModulation * Math.Sin(we * t + 2.0 * Math.PI / 3.0);
                    double a = modA > carrier ? 1.0 : -1.0;
                    double b = modB > carrier ? 1.0 : -1.0;
                    double c = modC > carrier ? 1.0 : -1.0;
                    double common = (a + b + c) / 3.0;
                    Complex e = Complex.FromPolarCoordinates(dt / windowSeconds, -w * t);
                    va += (a - common) * e;
                    vb += (b - common) * e;
                    vc += (c - common) * e;
                }

                Complex aPhase = Complex.FromPolarCoordinates(1.0, 2.0 * Math.PI / 3.0);
                Complex positive = (va + aPhase * vb + aPhase * aPhase * vc) / 3.0;
                Complex negative = (va + aPhase * aPhase * vb + aPhase * vc) / 3.0;
                float positiveAmp = (float)positive.Magnitude / baseAmplitude;
                float negativeAmp = (float)negative.Magnitude / baseAmplitude;
                float positiveVoltage = positiveAmp * sidebandPhaseVoltageScale;
                float negativeVoltage = negativeAmp * sidebandPhaseVoltageScale;
                if (positiveVoltage > 0.05f) {
                    AddField(Math.Max(1, Math.Abs(n)), 1, +polePairs,
                        -frequency, frequency, positiveVoltage,
                        (float)positive.Phase, k, n, control, polePairs, flux);
                }
                if (negativeVoltage > 0.05f) {
                    AddField(Math.Max(1, Math.Abs(n)), -1, -polePairs,
                        -frequency, frequency, negativeVoltage,
                        (float)negative.Phase, k, n, control, polePairs, flux);
                }
            }
        }
    }

    static double Triangle(double phase) {
        double wrapped = phase % (2.0 * Math.PI);
        if (wrapped < 0.0) {
            wrapped += 2.0 * Math.PI;
        }
        double x = wrapped / (2.0 * Math.PI);
        return x < 0.25 ? 4.0 * x : x < 0.75 ? 2.0 - 4.0 * x : 4.0 * x - 4.0;
    }

    // ---------------------------------------------------------------------------------------------
    // Common-base complex current/flux response
    // ---------------------------------------------------------------------------------------------
    Complex FieldResponse(float frequency, int sequence, float rpm, int polePairs,
        out double currentMagnitude) {
        currentMagnitude = 0.0;
        if (!(frequency > 0f)) {
            return Complex.Zero;
        }
        double w = 2.0 * Math.PI * frequency;
        double rotorHz = rpm * polePairs / 60.0;
        double slip = sequence > 0
            ? (frequency - rotorHz) / frequency
            : (frequency + rotorHz) / frequency;
        if (Math.Abs(slip) < 0.02) {
            slip = slip < 0 ? -0.02 : 0.02;
        }
        slip = Math.Clamp(slip, -8.0, 8.0);

        double rs = Math.Max(1e-5, _settings.StatorResistanceOhm);
        double rr = Math.Max(1e-5, _settings.RotorResistanceOhm);
        double ls = Math.Max(1e-6, _settings.StatorLeakageH);
        double lr = Math.Max(1e-6, _settings.RotorLeakageH);
        double lm = Math.Max(1e-5, _settings.MagnetizingH);
        Complex zs = new(rs, w * ls);
        Complex zm = new(0.0, w * lm);
        Complex zr = new(rr / slip, w * lr);
        Complex parallel = zm * zr / (zm + zr);
        Complex z = zs + parallel;
        if (z.Magnitude < 1e-9 || !double.IsFinite(z.Magnitude)) {
            return Complex.Zero;
        }
        Complex current = Complex.One / z;
        currentMagnitude = current.Magnitude;
        Complex fluxPerVolt = current * parallel / new Complex(0.0, w);
        return double.IsFinite(fluxPerVolt.Real) && double.IsFinite(fluxPerVolt.Imaginary)
            ? fluxPerVolt
            : Complex.Zero;
    }

    void AddField(
        int order,
        int sequence,
        int signedSpatial,
        float signedFrequency,
        float frequency,
        float actualPhaseVoltage,
        float phase,
        int sourceA,
        int sourceB,
        in MotorSynthControl control,
        int polePairs,
        float flux) {
        if (sequence == 0 || FieldCount >= MaxFields) {
            return;
        }
        // Keep sub-1 Hz source fields: they carry no audible line themselves, but their
        // cross-products with the carrier (fc ± fe) are the low-speed PWM whine. Output forces
        // are still filtered by MinFrequencyHz, so this does not add DC/rumble.
        if (!(frequency > 0.05f) || frequency >= 0.45f * _sampleRate
            || !(actualPhaseVoltage > 0f)) {
            return;
        }

        Complex fluxPerVolt = FieldResponse(frequency, sequence, control.Rpm, polePairs,
            out double currentMagnitude);
        double lm = Math.Max(1e-5, _settings.MagnetizingH);
        double referencePhaseVoltage = Math.Max(1f, _settings.ReferenceLineVoltageV) / MathF.Sqrt(3f);
        double referenceAngular = 2.0 * Math.PI
            * Math.Clamp(_settings.ReferenceElectricalFrequencyHz, 1f, 1000f);
        double baseFlux = referencePhaseVoltage / (referenceAngular * lm);
        if (!(baseFlux > 1e-12)) {
            return;
        }
        double fieldAmplitude = fluxPerVolt.Magnitude * actualPhaseVoltage / baseFlux;
        if (!double.IsFinite(fieldAmplitude) || !(fieldAmplitude > 0.0)) {
            return;
        }
        fieldAmplitude = Math.Min(fieldAmplitude * Math.Max(0.01f, _settings.FieldScale), 64.0);
        _fields[FieldCount++] = new MotorAcousticField {
            Order = order,
            SpatialOrder = signedSpatial,
            SignedSpatialOrder = signedSpatial,
            Sequence = sequence,
            FrequencyHz = frequency,
            SignedFrequencyHz = signedFrequency,
            Amplitude = (float)fieldAmplitude,
            VoltageAmplitude = actualPhaseVoltage,
            CurrentAmplitude = (float)(currentMagnitude * actualPhaseVoltage),
            PhaseRad = WrapPhase((float)(Math.Atan2(fluxPerVolt.Imaginary, fluxPerVolt.Real) + phase)),
            SourceA = sourceA,
            SourceB = sourceB,
        };
    }

    // ---------------------------------------------------------------------------------------------
    // Signed spatio-temporal Maxwell forces: complex merge first, structural crop second
    // ---------------------------------------------------------------------------------------------
    void BuildForces(in MotorSynthControl control, bool patternSource) {
        _candidateCount = 0;
        Array.Fill(_candidateHash, -1);
        float fe = MathF.Abs(control.ElectricalFrequencyHz);
        // Pattern sources are identified by their resulting time-harmonic order, not by the
        // (sourceA, sourceB) sequence pair: h=5 and h=7 sum to the same sequence id as h=1+h=1,
        // but they are different spectral lines. Async sources use the (k,n) inverter grid, whose
        // sum is already the line identity because every (k,n) pair maps to one physical frequency.
        for (int i = 0; i < FieldCount; i++) {
            MotorAcousticField first = _fields[i];
            Complex b1 = Complex.FromPolarCoordinates(first.Amplitude, first.PhaseRad);
            float sf1 = first.SignedFrequencyHz != 0f
                ? first.SignedFrequencyHz
                : -first.Sequence * first.FrequencyHz;
            int ss1 = first.SignedSpatialOrder != 0
                ? first.SignedSpatialOrder
                : first.SpatialOrder;
            int t1 = patternSource ? TemporalOrder(sf1, fe) : 0;
            int idA1 = patternSource ? 0 : first.SourceA;
            int idB1 = patternSource ? 0 : first.SourceB;

            AddCandidate(t1 * 2, idA1 * 2, idB1 * 2, ss1 * 2, sf1 * 2f, 0.5 * b1 * b1);
            for (int j = i + 1; j < FieldCount; j++) {
                MotorAcousticField second = _fields[j];
                Complex b2 = Complex.FromPolarCoordinates(second.Amplitude, second.PhaseRad);
                float sf2 = second.SignedFrequencyHz != 0f
                    ? second.SignedFrequencyHz
                    : -second.Sequence * second.FrequencyHz;
                int ss2 = second.SignedSpatialOrder != 0
                    ? second.SignedSpatialOrder
                    : second.SpatialOrder;
                int t2 = patternSource ? TemporalOrder(sf2, fe) : 0;
                int idA2 = patternSource ? 0 : second.SourceA;
                int idB2 = patternSource ? 0 : second.SourceB;
                AddCandidate(t1 + t2, idA1 + idA2, idB1 + idB2, ss1 + ss2, sf1 + sf2,
                    b1 * b2);
                AddCandidate(t1 - t2, idA1 - idA2, idB1 - idB2, ss1 - ss2, sf1 - sf2,
                    b1 * Complex.Conjugate(b2));
            }
        }

        int max = Math.Clamp(_settings.MaxComponents, 1, MaxForces);
        SelectForces(max);
        ForceCount = 0;
        for (int s = 0; s < _selectedIndex.Length && ForceCount < max; s++) {
            if (_selectedIndex[s] < 0 || !(_selectedScore[s] > 0f)) {
                continue;
            }
            int candidate = _selectedIndex[s];
            double re = _candidateReal[candidate];
            double im = _candidateImag[candidate];
            double magnitude = Math.Sqrt(re * re + im * im);
            if (!(magnitude > 1e-9)) {
                continue;
            }
            long key64 = _candidateKey[candidate];
            float signedFrequency = _candidateFrequency[candidate];
            int signedSpatial = UnpackSpatial(key64);
            float absoluteFrequency = MathF.Abs(signedFrequency);
            if (absoluteFrequency < _settings.MinFrequencyHz
                || absoluteFrequency >= 0.45f * _sampleRate) {
                continue;
            }
            float phaseRad = WrapPhase((float)Math.Atan2(im, re));
            int index = ForceCount;
            _forces[index] = new MotorAcousticForce {
                FrequencyHz = absoluteFrequency,
                SignedFrequencyHz = signedFrequency,
                SpatialOrder = Math.Abs(signedSpatial),
                SignedSpatialOrder = signedSpatial,
                TemporalOrder = MathF.Abs(control.ElectricalFrequencyHz) > 1e-6f
                    ? signedFrequency / MathF.Abs(control.ElectricalFrequencyHz)
                    : 0f,
                Amplitude = (float)Math.Min(magnitude, 64.0),
                PhaseRad = phaseRad,
                ModeIndex = -1,
            };
            _oscIncrement[index] = 2.0 * Math.PI * signedFrequency / _sampleRate;
            _oscPhase[index] = 0.0;
            _forceAmpCurrent[index] = 0f;
            _forceKey[index] = key64;
            for (int p = 0; p < _prevCount; p++) {
                if (_prevKey[p] != key64) {
                    continue;
                }
                // Frequency is continuous state, not identity: inherit the oscillator and
                // envelope even when fe/fc move, and absorb only the static phase change.
                _oscPhase[index] = _prevPhase[p] + WrapSigned(_prevStaticPhase[p] - phaseRad);
                _forceAmpCurrent[index] = _prevAmp[p];
                break;
            }
            ForceCount++;
        }

        for (int i = ForceCount; i < MaxForces; i++) {
            _oscIncrement[i] = 0.0;
        }
    }

    static int TemporalOrder(float signedFrequency, float fe) {
        if (!(fe > 1e-6f)) {
            return 0;
        }
        return (int)MathF.Round(signedFrequency / fe);
    }

    void AddCandidate(int temporalOrder, int sourceA, int sourceB, int signedSpatial,
        float signedFrequency, Complex value) {
        if (!(MathF.Abs(signedFrequency) >= _settings.MinFrequencyHz)
            || MathF.Abs(signedFrequency) >= 0.45f * _sampleRate
            || !double.IsFinite(value.Real) || !double.IsFinite(value.Imaginary)) {
            return;
        }
        long key = PackKey(temporalOrder, sourceA, sourceB, signedSpatial);
        int slot = (int)(key ^ (key >> 32)) & (CandidateHashSize - 1);
        while (true) {
            int existing = _candidateHash[slot];
            if (existing < 0) {
                if (_candidateCount >= MaxCandidates) {
                    return;
                }
                int index = _candidateCount++;
                _candidateHash[slot] = index;
                _candidateKey[index] = key;
                _candidateFrequency[index] = signedFrequency;
                _candidateReal[index] = value.Real;
                _candidateImag[index] = value.Imaginary;
                return;
            }
            if (_candidateKey[existing] == key) {
                _candidateReal[existing] += value.Real;
                _candidateImag[existing] += value.Imaginary;
                _candidateFrequency[existing] = signedFrequency;
                return;
            }
            slot = (slot + 1) & (CandidateHashSize - 1);
        }
    }

    void SelectForces(int max) {
        for (int i = 0; i < _selectedScore.Length; i++) {
            _selectedScore[i] = 0f;
            _selectedIndex[i] = -1;
        }
        for (int i = 0; i < _candidateCount; i++) {
            double re = _candidateReal[i];
            double im = _candidateImag[i];
            float magnitude = (float)Math.Sqrt(re * re + im * im);
            if (!(magnitude > 1e-9f)) {
                continue;
            }
            int spatial = Math.Abs(UnpackSpatial(_candidateKey[i]));
            float score = magnitude * StructuralWeight(spatial);
            int insert = -1;
            for (int s = 0; s < max; s++) {
                if (score > _selectedScore[s]) {
                    insert = s;
                    break;
                }
            }
            if (insert < 0) {
                continue;
            }
            for (int s = max - 1; s > insert; s--) {
                _selectedScore[s] = _selectedScore[s - 1];
                _selectedIndex[s] = _selectedIndex[s - 1];
            }
            _selectedScore[insert] = score;
            _selectedIndex[insert] = i;
        }
    }

    float StructuralWeight(int spatial) {
        float best = 0.05f;
        for (int m = 0; m < _modeCount; m++) {
            MotorStructuralModeSettings mode = _settings.Modes[m];
            int difference = Math.Abs(mode.SpatialOrder - spatial);
            float weight = (1f / (1f + 0.6f * difference)) * (0.25f + 0.75f * mode.Radiation);
            best = MathF.Max(best, weight);
        }
        return best;
    }

    static long PackKey(int temporalOrder, int sourceA, int sourceB, int spatial) {
        long key = (uint)((temporalOrder + 512) & 0x3FF);
        key |= (long)((sourceA + 8) & 0xF) << 10;
        key |= (long)((sourceB + 128) & 0x1FF) << 14;
        key |= (long)((spatial + 1024) & 0x7FF) << 23;
        return key;
    }

    static int UnpackSpatial(long key) => (int)((key >> 23) & 0x7FF) - 1024;

    // ---------------------------------------------------------------------------------------------
    // Render
    // ---------------------------------------------------------------------------------------------
    public void Render(Span<float> interleavedStereo) {
        if ((interleavedStereo.Length & 1) != 0) {
            throw new ArgumentException("stereo interleaved buffer length must be even", nameof(interleavedStereo));
        }
        int frames = interleavedStereo.Length / 2;
        if (frames == 0) {
            return;
        }

        for (int frame = 0; frame < frames; frame++) {
            int count = ForceCount;
            for (int i = 0; i < count; i++) {
                MotorAcousticForce force = _forces[i];
                _forceAmpCurrent[i] += (force.Amplitude - _forceAmpCurrent[i]) * _ampCoeff;
                double phase = _oscPhase[i] + force.PhaseRad + _phaseCorrection[i];
                float sample = _forceAmpCurrent[i] * MathF.Sin((float)phase);
                _forceSamples[i] = sample;
                _oscPhase[i] += _oscIncrement[i];
                if (_oscPhase[i] >= 2.0 * Math.PI || _oscPhase[i] <= -2.0 * Math.PI) {
                    _oscPhase[i] %= 2.0 * Math.PI;
                }
            }
            for (int m = 0; m < _modeCount; m++) {
                _modeInput[m] = 0.0;
            }
            double direct = 0.0;
            for (int i = 0; i < count; i++) {
                double sample = _forceSamples[i];
                direct += sample;
                int spatial = _forces[i].SignedSpatialOrder;
                for (int m = 0; m < _modeCount; m++) {
                    int difference = Math.Abs(_settings.Modes[m].SpatialOrder - spatial);
                    double coupling = 1.0 / (1.0 + 0.6 * difference);
                    _modeInput[m] += sample * coupling;
                }
            }
            double output = direct * _settings.DirectGain;
            for (int m = 0; m < _modeCount; m++) {
                output += _modes[m].Process(_modeInput[m]) * _settings.Modes[m].Gain
                          * _settings.Modes[m].Radiation;
            }
            float value = (float)(output * _settings.ForceGain);
            if (!float.IsFinite(value)) {
                value = 0f;
            }
            interleavedStereo[frame * 2] = value;
            interleavedStereo[frame * 2 + 1] = value;
        }
        _audioTimeSeconds += (double)frames / _sampleRate;
    }

    static float WrapPhase(float phase) {
        float wrapped = phase % (2f * MathF.PI);
        return wrapped < 0f ? wrapped + 2f * MathF.PI : wrapped;
    }

    static double WrapSigned(double phase) {
        double wrapped = phase % (2.0 * Math.PI);
        if (wrapped > Math.PI) wrapped -= 2.0 * Math.PI;
        if (wrapped < -Math.PI) wrapped += 2.0 * Math.PI;
        return wrapped;
    }

    sealed class ModeFilter {
        readonly double _b0, _b1, _b2, _a1, _a2;
        double _x1L, _x2L, _y1L, _y2L;
        double _x1R, _x2R, _y1R, _y2R;

        public ModeFilter(MotorStructuralModeSettings settings, int sampleRate) {
            double frequency = Math.Clamp(settings.FrequencyHz, 20.0, 0.45 * sampleRate);
            double q = Math.Max(0.25, settings.Q);
            double w0 = 2.0 * Math.PI * frequency / sampleRate;
            double alpha = Math.Sin(w0) / (2.0 * q);
            double a0 = 1.0 + alpha;
            _b0 = alpha / a0;
            _b1 = 0.0;
            _b2 = -alpha / a0;
            _a1 = -2.0 * Math.Cos(w0) / a0;
            _a2 = (1.0 - alpha) / a0;
        }

        public double Process(double input) {
            double yL = _b0 * input + _b1 * _x1L + _b2 * _x2L - _a1 * _y1L - _a2 * _y2L;
            _x2L = _x1L;
            _x1L = input;
            _y2L = _y1L;
            _y1L = yL;
            double yR = _b0 * input + _b1 * _x1R + _b2 * _x2R - _a1 * _y1R - _a2 * _y2R;
            _x2R = _x1R;
            _x1R = input * 0.98;
            _y2R = _y1R;
            _y1R = yR;
            return 0.5 * (yL + yR);
        }

        public void Reset() {
            _x1L = _x2L = _y1L = _y2L = 0.0;
            _x1R = _x2R = _y1R = _y2R = 0.0;
        }
    }
}
