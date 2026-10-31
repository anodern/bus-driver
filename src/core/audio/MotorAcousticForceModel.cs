using System;
using System.Collections.Generic;
using System.Numerics;
using BusDriver.Core.Vehicle.Powertrain;

namespace BusDriver.Core.Audio;

/// <summary>声学后端选择：旧电压/经验谱，或 VA1-VA4 的简化电磁力—结构响应模型。</summary>
public enum VvvfAcousticModel : byte {
    LegacySpectral = 0,
    ForceResponseV1 = 1,
}

/// <summary>参考结构模态：空间阶次、固定固有频率、阻尼与耦合/辐射权重。</summary>
public sealed record MotorStructuralModeSettings {
    public int SpatialOrder { get; init; } = 4;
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
    /// <summary>只有这些 AcousticMapId 前缀走 force_response_v1；旧 dev/bybus3 maps 保持 legacy。</summary>
    public IReadOnlyList<string> ReferenceMapPrefixes { get; init; } =
        Array.AsReadOnly(new[] { "ref_a_", "ref_b_" });

    public float StatorResistanceOhm { get; init; } = 0.012f;
    public float RotorResistanceOhm { get; init; } = 0.010f;
    public float StatorLeakageH { get; init; } = 0.00012f;
    public float RotorLeakageH { get; init; } = 0.00012f;
    public float MagnetizingH { get; init; } = 0.008f;
    public int PolePairs { get; init; } = 4;

    /// <summary>把参考等效电路的相对磁链归一化到约 1.0 的工程增益（非实测标定）。</summary>
    public float FieldScale { get; init; } = 120f;

    /// <summary>相对 Maxwell 压力到音频输出的总增益（工程标定，不是声压标定）。</summary>
    public float ForceGain { get; init; } = 8.0f;
    /// <summary>非共振直达项（有明确含义的小量；主路径仍是结构响应）。</summary>
    public float DirectGain { get; init; } = 0.10f;
    /// <summary>每次控制更新保留的最大力分量。</summary>
    public int MaxComponents { get; init; } = 32;
    /// <summary>低频截止（Hz）；低于该值的 DC/近 DC 分量不进入声辐射。</summary>
    public float MinFrequencyHz { get; init; } = 20f;

    public IReadOnlyList<MotorStructuralModeSettings> Modes { get; init; } = Array.AsReadOnly(new[] {
        new MotorStructuralModeSettings { SpatialOrder = 2, FrequencyHz = 320f, Q = 4f, Gain = 0.75f, Radiation = 0.65f },
        new MotorStructuralModeSettings { SpatialOrder = 6, FrequencyHz = 780f, Q = 6f, Gain = 0.50f, Radiation = 0.55f },
        new MotorStructuralModeSettings { SpatialOrder = 12, FrequencyHz = 1600f, Q = 5f, Gain = 0.22f, Radiation = 0.40f },
        new MotorStructuralModeSettings { SpatialOrder = 4, FrequencyHz = 160f, Q = 3f, Gain = 0.30f, Radiation = 0.45f },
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

/// <summary>一个三相电压/磁场分量（只读诊断值；复数相位已转为幅值+相位）。</summary>
public struct MotorAcousticField {
    public int Order;
    public int SpatialOrder;
    public int Sequence;          // +1 positive, -1 negative, 0 zero sequence (never forms a rotating air-gap field)
    public float FrequencyHz;
    public float Amplitude;       // normalized air-gap field amplitude
    public float VoltageAmplitude; // relative phase-voltage source amplitude
    public float CurrentAmplitude; // relative harmonic current amplitude
    public float PhaseRad;
}

/// <summary>一个电磁力分量：时间频率 + 空间阶次 + 相对幅值/相位。</summary>
public struct MotorAcousticForce {
    public float FrequencyHz;
    public int SpatialOrder;
    public float Amplitude;
    public float PhaseRad;
    public int ModeIndex;         // -1 = direct radiation only
}

/// <summary>
/// VA1-VA4 简化声学链路：三相图案/解析源 → 复数等效电路电流/气隙场 →
/// Maxwell 压力（磁场乘积的和/差频、空间和/差阶次）→ 固定结构模态响应。
/// 只读 <see cref="MotorSynthControl"/>，不写回动力、能量或调制状态。
/// </summary>
public sealed class MotorAcousticForceModel {
    const int MaxFields = 32;
    const int MaxForces = 48;
    const int MaxModes = 8;

    readonly int _sampleRate;
    readonly MotorAcousticForceSettings _settings;
    readonly MotorAcousticField[] _fields = new MotorAcousticField[MaxFields];
    readonly MotorAcousticForce[] _forces = new MotorAcousticForce[MaxForces];
    readonly double[] _oscPhase = new double[MaxForces];
    readonly double[] _oscIncrement = new double[MaxForces];
    readonly float[] _forceSamples = new float[MaxForces];
    readonly int[] _forceMode = new int[MaxForces];
    double _currentReference = 1.0;
    readonly double[] _modeInput = new double[MaxModes];
    readonly ModeFilter[] _modes;
    readonly int _modeCount;

    public int FieldCount { get; private set; }
    public int ForceCount { get; private set; }
    public string SourceNote { get; private set; } = "unavailable";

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
    }

    /// <summary>清空相位/滤波状态（重生/传送），不改变参考参数或模态频率。</summary>
    public void Reset() {
        Array.Clear(_oscPhase, 0, _oscPhase.Length);
        Array.Clear(_oscIncrement, 0, _oscIncrement.Length);
        for (int i = 0; i < _modes.Length; i++) {
            _modes[i].Reset();
        }
        FieldCount = 0;
        ForceCount = 0;
        SourceNote = "unavailable";
    }

    /// <summary>
    /// 由当前控制量重建源/场/力（每个音频控制块一次）。不分配托管内存；只在有图案时读取
    /// <see cref="ModulationPattern"/> 的只读谱，不改变物理图案。
    /// </summary>
    public void Update(in MotorSynthControl control) {
        FieldCount = 0;
        ForceCount = 0;
        float fe = MathF.Abs(control.ElectricalFrequencyHz);
        if (!float.IsFinite(fe) || fe < 0.5f || !control.Enabled) {
            SourceNote = "disabled-or-no-electrical-frequency";
            return;
        }

        _ = FieldResponse(fe, 1, control.Rpm, polePairs: Math.Clamp(_settings.PolePairs, 1, 16),
            out double referenceCurrent);
        _currentReference = referenceCurrent > 1e-9 ? 1.0 / referenceCurrent : 1.0;

        float fold = float.IsFinite(control.FoldAngleRad)
            ? Math.Clamp(control.FoldAngleRad, 0f, ModulationReference.MaxCornerFoldAngleRad)
            : 0f;
        var pattern = control.Pattern;
        int polePairs = Math.Clamp(_settings.PolePairs, 1, 16);
        bool usedPattern = pattern != null && pattern.HarmonicOrders.Length > 0;

        if (usedPattern!) {
            SourceNote = "pattern";
            AddSource(1, 1, pattern.FundamentalPhaseAt(fold), 1f, fe, control, polePairs);
            for (int i = 0; i < pattern.HarmonicOrders.Length && FieldCount < MaxFields; i++) {
                int order = pattern.HarmonicOrders[i];
                if (order <= 1) {
                    continue;
                }
                float amplitude = pattern.HarmonicAmplitudeAt(i, fold);
                if (!(amplitude > 0f) || !float.IsFinite(amplitude)) {
                    continue;
                }
                float phase = pattern.HarmonicPhaseAt(i, fold);
                AddSource(order, SequenceOf(order), phase, amplitude, fe, control, polePairs);
            }
        } else {
            // 异步（以及没有单周期图案的诊断源）：基波 + 载波边带的双频率近似，随后进入同一
            // 电流/磁场/力/结构链；不是把旧固定五条边带直接送扬声器。
            SourceNote = "async-analytic";
            AddSource(1, 1, 0f, 1f, fe, control, polePairs);
            float fc = MathF.Abs(control.CarrierFrequencyHz);
            if (float.IsFinite(fc) && fc > 0f) {
                for (int k = 0; k <= 2 && FieldCount < MaxFields; k++) {
                    float amplitude = 0.16f / (1f + 0.7f * k);
                    int sequence = (k & 1) == 0 ? 1 : -1;
                    if (fc + k * fe < 0.45f * _sampleRate) {
                        AddSource(1 + k, sequence, 0f, amplitude, fe, control, polePairs,
                            frequencyOverride: fc + k * fe);
                    }
                    if (k > 0 && fc - k * fe > 0f) {
                        AddSource(1 + k, -sequence, 0f, amplitude, fe, control, polePairs,
                            frequencyOverride: fc - k * fe);
                    }
                }
            }
        }

        BuildForces(control);
    }

    void AddSource(
        int order,
        int sequence,
        float phase,
        float amplitude,
        float fe,
        in MotorSynthControl control,
        int polePairs,
        float frequencyOverride = 0f) {
        float frequency = frequencyOverride > 0f ? frequencyOverride : order * fe;
        if (!(frequency > 1f) || frequency >= 0.45f * _sampleRate || FieldCount >= MaxFields) {
            return;
        }

        // 三相平衡图案的相电压：线电压谱幅值 / sqrt(3)，按 h mod 6 判正/反序。零序不进入气隙场。
        if (sequence == 0) {
            return;
        }

        Complex response = FieldResponse(frequency, sequence, control.Rpm, polePairs,
            out double currentMagnitude);
        float fieldAmplitude = (float)response.Magnitude * amplitude / MathF.Sqrt(3f);
        if (!(fieldAmplitude > 0f) || !float.IsFinite(fieldAmplitude)) {
            return;
        }
        float flux = float.IsFinite(control.FluxPerUnit) && control.FluxPerUnit > 0f
            ? Math.Clamp(control.FluxPerUnit, 0.1f, 1.5f)
            : 1f;
        fieldAmplitude = Math.Clamp(fieldAmplitude * flux * Math.Max(0.01f, _settings.FieldScale), 0f, 32f);
        float fieldPhase = (float)Math.Atan2(response.Imaginary, response.Real) + phase;
        _fields[FieldCount] = new MotorAcousticField {
            Order = order,
            // Space-harmonic order of the field component (fundamental 1, 5th 5, 7th 7). The
            // pole-pair count still enters the rotor-relative frequency/slip, not a frequency knob.
            SpatialOrder = Math.Clamp(Math.Abs(order), 1, 128),
            Sequence = sequence,
            FrequencyHz = frequency,
            Amplitude = fieldAmplitude,
            VoltageAmplitude = amplitude,
            CurrentAmplitude = (float)(currentMagnitude * _currentReference) * amplitude / MathF.Sqrt(3f),
            PhaseRad = WrapPhase(fieldPhase),
        };
        FieldCount++;
    }

    /// <summary>简化转差相关等效电路：返回定子电流/气隙磁场的复数相对响应。</summary>
    Complex FieldResponse(float frequency, int sequence, float rpm, int polePairs,
        out double currentMagnitude) {
        currentMagnitude = 0.0;
        double w = 2.0 * Math.PI * frequency;
        double rotorHz = rpm * polePairs / 60.0;
        double slip = sequence > 0
            ? (frequency - rotorHz) / frequency
            : (frequency + rotorHz) / frequency;
        if (Math.Abs(slip) < 0.02) {
            slip = slip < 0 ? -0.02 : 0.02;
        }
        // 远离额定工作点的极端滑差做有界处理，避免巨大虚拟电流交给限幅器。
        slip = Math.Clamp(slip, -8.0, 8.0);
        if (Math.Abs(slip) < 0.02) {
            slip = 0.02;
        }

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
            currentMagnitude = 0.0;
            return Complex.Zero;
        }
        Complex current = Complex.One / z;
        currentMagnitude = current.Magnitude;
        // 气隙磁链：V_m/(jω) = I * (Zm||Zr)/(jω)；归一化为参考基波磁链。
        Complex flux = current * parallel / new Complex(0.0, w);
        double baseFlux = 1.0 / (w * lm);
        double magnitude = baseFlux > 1e-12 ? flux.Magnitude / baseFlux : 0.0;
        if (!double.IsFinite(magnitude)) {
            return Complex.Zero;
        }
        return new Complex(magnitude, 0.0) * Complex.FromPolarCoordinates(1.0, flux.Phase);
    }

    void BuildForces(in MotorSynthControl control) {
        int max = Math.Clamp(_settings.MaxComponents, 1, MaxForces);
        for (int i = 0; i < FieldCount; i++) {
            for (int j = i; j < FieldCount; j++) {
                MotorAcousticField first = _fields[i];
                MotorAcousticField second = _fields[j];
                float product = first.Amplitude * second.Amplitude;
                if (!(product > 0f)) {
                    continue;
                }
                float pairScale = i == j ? 0.5f : 1f;
                AddForce(MathF.Abs(second.FrequencyHz - first.FrequencyHz),
                    Math.Abs(second.SpatialOrder - first.SpatialOrder),
                    product * pairScale, first.PhaseRad - second.PhaseRad, max);
                AddForce(first.FrequencyHz + second.FrequencyHz,
                    first.SpatialOrder + second.SpatialOrder,
                    product * pairScale, first.PhaseRad + second.PhaseRad, max);
            }
        }

        // Assign each force to the best spatially matching fixed mode (ties -> lower index). The modal
        // filter responds at its own fixed resonance; spatial mismatch is attenuated, not retuned.
        for (int i = 0; i < ForceCount; i++) {
            MotorAcousticForce force = _forces[i];
            int best = -1;
            float bestWeight = 0f;
            for (int m = 0; m < _modeCount; m++) {
                MotorStructuralModeSettings mode = _settings.Modes[m];
                int difference = Math.Abs(mode.SpatialOrder - force.SpatialOrder);
                float weight = 1f / (1f + 0.6f * difference);
                if (weight > bestWeight) {
                    bestWeight = weight;
                    best = m;
                }
            }
            force.ModeIndex = best;
            force.Amplitude *= bestWeight;
            _forces[i] = force;
            _forceMode[i] = best;
            _oscIncrement[i] = 2.0 * Math.PI * force.FrequencyHz / _sampleRate;
        }
        for (int i = ForceCount; i < MaxForces; i++) {
            _oscIncrement[i] = 0.0;
        }
    }

    void AddForce(float frequency, int spatialOrder, float amplitude, float phase, int max) {
        if (!(frequency >= _settings.MinFrequencyHz) || frequency >= 0.45f * _sampleRate ||
            !(amplitude > 0f) || !float.IsFinite(amplitude)) {
            return;
        }
        var component = new MotorAcousticForce {
            FrequencyHz = frequency,
            SpatialOrder = Math.Clamp(spatialOrder, 0, 128),
            Amplitude = amplitude,
            PhaseRad = WrapPhase(phase),
            ModeIndex = -1,
        };
        if (ForceCount < max) {
            _forces[ForceCount++] = component;
            return;
        }
        int weakest = 0;
        float weakestAmplitude = float.MaxValue;
        for (int i = 0; i < ForceCount; i++) {
            if (_forces[i].Amplitude < weakestAmplitude) {
                weakestAmplitude = _forces[i].Amplitude;
                weakest = i;
            }
        }
        if (component.Amplitude > weakestAmplitude) {
            _forces[weakest] = component;
        }
    }

    /// <summary>渲染到交错双声道；不分配托管内存，结构模态状态跨控制块保持。</summary>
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
                float sample = _forces[i].Amplitude * MathF.Sin((float)_oscPhase[i] + _forces[i].PhaseRad);
                _forceSamples[i] = sample;
                _oscPhase[i] += _oscIncrement[i];
                if (_oscPhase[i] >= 2.0 * Math.PI) {
                    _oscPhase[i] %= 2.0 * Math.PI;
                }
            }
            for (int m = 0; m < _modeCount; m++) {
                _modeInput[m] = 0.0;
            }
            for (int i = 0; i < count; i++) {
                int mode = _forceMode[i];
                if (mode >= 0 && mode < _modeCount) {
                    _modeInput[mode] += _forceSamples[i];
                }
            }

            double direct = 0.0;
            for (int i = 0; i < count; i++) {
                direct += _forceSamples[i];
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
    }

    static int SequenceOf(int order) {
        int remainder = order % 6;
        if (remainder == 1) {
            return 1;
        }
        if (remainder == 5) {
            return -1;
        }
        return 0;
    }

    static float WrapPhase(float phase) {
        float wrapped = phase % (2f * MathF.PI);
        return wrapped < 0f ? wrapped + 2f * MathF.PI : wrapped;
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
            // A small inter-channel phase/delay difference keeps the model from collapsing to a mono
            // point source while preserving the same fixed modal response.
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
