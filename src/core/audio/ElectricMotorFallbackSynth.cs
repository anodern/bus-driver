using System;

namespace BusDriver.Core.Audio;

/// <summary>
/// 电动车电机声的通用合成器（明确标 generic，不是任何车型的电机声纹；P3 仅提供可听占位层）。
///
/// <para>与 <see cref="EngineFallbackSynth"/> 同构：纯 C#、预分配、固定种子噪声，输出 2 声道交错
/// float（-1..1），由 Godot 层按 <c>AudioStreamGenerator</c> 的块容量切块 <c>PushBuffer</c>。
/// 不依赖任何素材/VFS，因此纯电与混动都能在没有 Profile 音频资源时得到一条电机层。</para>
///
/// <para><b>合成口径</b>（generic，不是任何车型的声纹）：</para>
/// <list type="bullet">
/// <item><description>基频由电机转速的<b>幅值</b>与极对数决定：<c>f1 = |rpm| / 60 × PolePairs</c>
/// （默认 4 对极，6000 rpm → 400 Hz）；叠加 <c>1/2/3/5/7 × f1</c> 的固定权重正弦族，模拟磁致伸缩/开关
/// 频率的谐波结构。</description></item>
/// <item><description><b>倒车</b>：转速输入<b>带符号</b>（负 = 倒车），合成器只取 |rpm| 决定基频/包络/相位增量，
/// 因此 −2000 rpm 与 +2000 rpm 产生<b>逐样本相同</b>的可听输出（此前把负转速钳到 0 导致倒车静音，
/// 这是已修复的回归）；符号只影响外部语义，不改变 generic 声纹。</description></item>
/// <item><description>固定种子 xorshift 噪声 → 一阶低通（约 1.2 kHz）作为逆变器/齿轮宽带纹理，
/// 幅度仅随负载轻微提升，不做每采样随机重置。</description></item>
/// <item><description>幅度 = (0.05 + 0.28 × load) × speedEnvelope，噪声为 (0.01 + 0.02 × load) ×
/// speedEnvelope；<c>speedEnvelope</c> 在 0..300 rpm 淡入，<b>0 rpm 时完全静音</b>，避免冻结相位产生
/// 直流偏移。</description></item>
/// <item><description>rpm 与负载在采样域一阶平滑（约 20 ms / 40 ms），块边界改控制值不产生阶跃；
/// 输出经软限幅（knee 0.55）后再硬限幅 ±0.6，峰值预算远低于削波点。</description></item>
/// <item><description>只用预分配状态，<see cref="Render"/> 内不分配托管内存；相同采样率 + 相同控制
/// 序列 → 逐样本一致（确定性测试见 <c>tools/BusDriver.Smoke --electric-audio-tests</c>）。</description></item>
/// </list>
///
/// <para><b>两种控制入口</b>：</para>
/// <list type="bullet">
/// <item><description><see cref="SetControl(float, float)"/>（P3 旧 API，<c>VehicleAudioController</c> 与
/// <c>--electric-audio-tests</c> 在用）：rpm 带符号（负 = 倒车，只取幅值），load 0..1；等价于
/// <c>Enabled = true</c> 的 <see cref="IMotorSynth"/> 控制。</description></item>
/// <item><description><see cref="IMotorSynth.SetControl(in MotorSynthControl)"/>：使用
/// <see cref="MotorSynthControl.Rpm"/>（带符号）与 <see cref="MotorSynthControl.Load01"/>，并在
/// <see cref="MotorSynthControl.Enabled"/> 为 false 时按约 20 ms 淡出到<b>精确静音</b>（HV 断开不再有
/// 常驻蜂鸣）；generic 后端没有电气模型，忽略电气频率/载波/转差等字段（那是
/// <see cref="VvvfMotorSynth"/> 的输入）。</description></item>
/// </list>
/// </summary>
public sealed class ElectricMotorFallbackSynth : IMotorSynth {
    /// <summary>合成器使用的默认极对数（generic 乘用车/巴士驱动电机量级；只影响音高，不影响物理）。</summary>
    public const float PolePairs = 4f;

    /// <summary>相对基频的阶次族（1 为基频；2/3/5/7 为典型磁/开关谐波）。</summary>
    private static readonly float[] PartialOrder = { 1f, 2f, 3f, 5f, 7f };

    /// <summary>各阶次权重（和为 1，保证合成波形 |Σ| ≤ 1）。</summary>
    private static readonly float[] PartialWeight = { 0.50f, 0.22f, 0.13f, 0.09f, 0.06f };

    /// <summary>右声道各阶次的固定相位偏移（弧度），只做轻微去相关，不引入随机性。</summary>
    private static readonly float[] StereoPhaseOffset = { 0.00f, 0.09f, 0.17f, 0.26f, 0.35f };

    private const float TwoPi = 2f * MathF.PI;
    private const double TwoPiDouble = 2.0 * Math.PI;
    private const uint NoiseSeedL = 0x5EED_1234u;
    private const uint NoiseSeedR = 0xC0FF_EE01u;
    private const float RpmResponseSeconds = 0.02f;
    private const float LoadResponseSeconds = 0.04f;
    private const float EnableResponseSeconds = 0.02f;
    private const float NoiseCutoffHz = 1200f;
    private const float SpeedEnvelopeRpm = 300f;
    private const float SoftKnee = 0.55f;
    private const float HardLimit = 0.6f;

    /// <summary>Enable 包络低于该值即吸附到 0，保证禁用后是精确静音（不是指数尾巴）。</summary>
    private const float EnableSilenceThreshold = 1e-4f;

    /// <summary>rpm 绝对值上限（只做输入卫生，不是物理约束）；保留符号。</summary>
    private const float MaxAbsRpm = 40000f;

    private readonly int _sampleRate;
    private readonly double[] _phase = new double[PartialOrder.Length];
    private readonly float _rpmCoeff;
    private readonly float _loadCoeff;
    private readonly float _enableCoeff;
    private readonly float _noiseCoeff;
    private float _rpm;
    private float _load01;
    private float _smoothedRpm;
    private float _smoothedLoad;
    private float _enableGain = 1f;
    private bool _enabled = true;
    private float _noiseLowPassL;
    private float _noiseLowPassR;
    private uint _noiseStateL = NoiseSeedL;
    private uint _noiseStateR = NoiseSeedR;

    public ElectricMotorFallbackSynth(int sampleRate) {
        if (sampleRate <= 0) {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "sample rate must be positive");
        }
        _sampleRate = sampleRate;
        _rpmCoeff = 1f - MathF.Exp(-1f / (sampleRate * RpmResponseSeconds));
        _loadCoeff = 1f - MathF.Exp(-1f / (sampleRate * LoadResponseSeconds));
        _enableCoeff = 1f - MathF.Exp(-1f / (sampleRate * EnableResponseSeconds));
        _noiseCoeff = 1f - MathF.Exp(-TwoPi * NoiseCutoffHz / sampleRate);
    }

    public int SampleRate => _sampleRate;

    /// <summary>当前平滑后的转速（rpm，<b>带符号</b>：负 = 倒车），供调试/测试读取。</summary>
    public float SmoothedRpm => _smoothedRpm;

    /// <summary>当前平滑后的负载（0..1），供调试/测试读取。</summary>
    public float SmoothedLoad01 => _smoothedLoad;

    /// <summary>当前使能（<see cref="IMotorSynth"/> 控制入口写入；旧 2 参数入口始终为 true）。</summary>
    public bool Enabled => _enabled;

    /// <summary>使能淡入淡出包络（0..1）；禁用后收敛到 0 → 精确静音。</summary>
    public float EnableEnvelope => _enableGain;

    /// <summary>
    /// 给定 rpm（带符号，只取幅值）时的基频（Hz）。测试与调试使用；与合成内部公式一致。
    /// </summary>
    public static float FundamentalFrequencyHz(float rpm) {
        if (!float.IsFinite(rpm)) {
            return 0f;
        }
        float absRpm = MathF.Abs(rpm);
        if (absRpm <= 0f) {
            return 0f;
        }
        return absRpm / 60f * PolePairs;
    }

    /// <summary>
    /// 控制输入：电机转速 (rpm，<b>带符号</b>：负 = 倒车，内部只取幅值) 与负载 (0..1，由
    /// |扭矩|/|功率| 归一化)。可在任意 block 边界调用。该入口等价于 Enabled = true。
    /// </summary>
    public void SetControl(float rpm, float load01) {
        ApplyRpmLoad(rpm, load01);
        _enabled = true;
    }

    /// <summary>
    /// <see cref="IMotorSynth"/> 控制入口：使用带符号 <see cref="MotorSynthControl.Rpm"/> 与
    /// <see cref="MotorSynthControl.Load01"/>；<see cref="MotorSynthControl.Enabled"/> 为 false 时淡出到精确静音。
    /// generic 后端忽略电气频率/载波/转差等 VVVF 专用字段。
    /// </summary>
    public void SetControl(in MotorSynthControl control) {
        ApplyRpmLoad(control.Rpm, control.Load01);
        _enabled = control.Enabled;
    }

    private void ApplyRpmLoad(float rpm, float load01) {
        // 带符号接受：倒车（负 rpm）不再被钳成 0（回归修复）；幅值只用于音高/包络。
        _rpm = float.IsFinite(rpm) ? Math.Clamp(rpm, -MaxAbsRpm, MaxAbsRpm) : 0f;
        _load01 = float.IsFinite(load01) ? Math.Clamp(load01, 0f, 1f) : 0f;
    }

    /// <summary>渲染 2 声道交错样本（长度必须是偶数）。不分配、不加锁。</summary>
    public void Render(Span<float> interleavedStereo) {
        if ((interleavedStereo.Length & 1) != 0) {
            throw new ArgumentException(
                "stereo interleaved buffer length must be even", nameof(interleavedStereo));
        }

        int frames = interleavedStereo.Length / 2;
        if (frames == 0) {
            return;
        }

        float invSampleRate = 1f / _sampleRate;
        for (int frame = 0; frame < frames; frame++) {
            _smoothedRpm += (_rpm - _smoothedRpm) * _rpmCoeff;
            _smoothedLoad += (_load01 - _smoothedLoad) * _loadCoeff;
            _enableGain += ((_enabled ? 1f : 0f) - _enableGain) * _enableCoeff;
            if (!float.IsFinite(_smoothedRpm)) {
                _smoothedRpm = _rpm;
            }
            if (!float.IsFinite(_smoothedLoad)) {
                _smoothedLoad = _load01;
            }
            if (!float.IsFinite(_enableGain)) {
                _enableGain = _enabled ? 1f : 0f;
            }
            if (_enableGain < EnableSilenceThreshold) {
                _enableGain = 0f;
            }

            // 音高/包络/相位增量都只看 |rpm|：倒车与前进在同一转速下逐样本一致。
            float absRpm = MathF.Abs(_smoothedRpm);
            float fundamentalHz = absRpm * (PolePairs / 60f);
            float speedEnvelope = Math.Clamp(absRpm / SpeedEnvelopeRpm, 0f, 1f);
            // Amplitude budget: 0.05 base whine + 0.28 at full load = 0.33 peak, plus noise 0.03.
            float partialAmp = (0.05f + 0.28f * _smoothedLoad) * speedEnvelope;
            float noiseAmp = (0.01f + 0.02f * _smoothedLoad) * speedEnvelope;
            float partialNyquistLimit = 0.45f * _sampleRate;

            float left = 0f;
            float right = 0f;
            for (int partial = 0; partial < PartialOrder.Length; partial++) {
                // Per-partial band limit: harmonics above 0.45×Fs are not generated (aliasing guard).
                if (fundamentalHz * PartialOrder[partial] >= partialNyquistLimit) {
                    continue;
                }
                double increment = TwoPiDouble * (fundamentalHz * PartialOrder[partial]) * invSampleRate;
                double phase = _phase[partial] + increment;
                if (phase >= TwoPiDouble) {
                    phase %= TwoPiDouble;
                }
                _phase[partial] = phase;

                float radians = (float)phase;
                left += PartialWeight[partial] * MathF.Sin(radians);
                right += PartialWeight[partial] * MathF.Sin(radians + StereoPhaseOffset[partial]);
            }

            float noiseLeft = NextNoise(ref _noiseStateL);
            float noiseRight = NextNoise(ref _noiseStateR);
            _noiseLowPassL += _noiseCoeff * (noiseLeft - _noiseLowPassL);
            _noiseLowPassR += _noiseCoeff * (noiseRight - _noiseLowPassR);

            float enable = _enableGain;
            float sampleLeft = (partialAmp * left + noiseAmp * _noiseLowPassL) * enable;
            float sampleRight = (partialAmp * right + noiseAmp * _noiseLowPassR) * enable;
            interleavedStereo[frame * 2] = SoftLimit(sampleLeft);
            interleavedStereo[frame * 2 + 1] = SoftLimit(sampleRight);
        }
    }

    /// <summary>清空相位/滤波器/噪声状态（重生/恢复播放时用）。不改变已有控制值。</summary>
    public void Reset() {
        _smoothedRpm = 0f;
        _smoothedLoad = 0f;
        _enableGain = _enabled ? 1f : 0f;
        _noiseLowPassL = 0f;
        _noiseLowPassR = 0f;
        _noiseStateL = NoiseSeedL;
        _noiseStateR = NoiseSeedR;
        Array.Clear(_phase);
    }

    /// <summary>knee 以下线性，以上平滑压缩；非有限值视为静音。</summary>
    private static float SoftLimit(float sample) {
        if (!float.IsFinite(sample)) {
            return 0f;
        }
        if (sample > SoftKnee) {
            sample = SoftKnee + (HardLimit - SoftKnee) * MathF.Tanh((sample - SoftKnee) / (HardLimit - SoftKnee));
        } else if (sample < -SoftKnee) {
            sample = -SoftKnee - (HardLimit - SoftKnee) * MathF.Tanh((-sample - SoftKnee) / (HardLimit - SoftKnee));
        }
        return Math.Clamp(sample, -HardLimit, HardLimit);
    }

    /// <summary>xorshift32 → [-1, 1) 的确定性白噪声；状态由调用方持有（L/R 各一条）。</summary>
    private static float NextNoise(ref uint state) {
        uint value = state;
        value ^= value << 13;
        value ^= value >> 17;
        value ^= value << 5;
        state = value;
        return (value >> 8) * (1f / 8_388_608f) - 1f;
    }
}
