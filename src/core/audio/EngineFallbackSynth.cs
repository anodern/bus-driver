using System;

namespace BusDriver.Core.Audio;

/// <summary>
/// 缺失素材时的通用合成引擎声（明确标 generic，不是电驱/实车声纹）。也是
/// <c>AudioStreamGenerator</c> 运行探针的 DSP 源：纯 C#、预分配、固定种子噪声，
/// 输出 2 声道交错 float（-1..1），由 Godot 层切块 <c>PushBuffer</c>。
///
/// <para><b>合成口径</b>（generic，不是任何车型的声纹）：</para>
/// <list type="bullet">
/// <item><description>点火基频按 6 缸四冲程：<c>f_fire = 6 * rpm / 120 = rpm / 20</c> Hz；
/// 叠加有限阶次 <c>0.5/1/2/3/4/5 × f_fire</c> 的固定幅度正弦（燃烧脉冲的谐波族起点）。</description></item>
/// <item><description>固定种子 xorshift 噪声 → 一阶低通（约 700 Hz 起始）→ 作为燃烧/进气宽带纹理；
/// 幅度随负载提升，不做每采样随机重置。</description></item>
/// <item><description>rpm 与负载在采样域一阶平滑（约 30 ms / 50 ms），块边界改控制值也不产生阶跃；
/// 转速为 0 时整体静音，避免低频相位冻结产生直流偏移。</description></item>
/// <item><description>输出峰值上界 0.5（幅度预算 0.44 + 噪声 0.04，并做最终硬限幅）；
/// 只用预分配状态，<see cref="Render"/> 内不分配托管内存；相同采样率 + 相同控制序列 → 逐样本一致。</description></item>
/// </list>
/// </summary>
public sealed class EngineFallbackSynth {
    /// <summary>6 缸四冲程的点火阶次族相对点火基频的倍率（0.5 为半阶次/怠速不均匀感）。</summary>
    private static readonly float[] PartialOrder = { 0.5f, 1f, 2f, 3f, 4f, 5f };
    /// <summary>各阶次权重（和为 1，保证合成波形 |Σ| ≤ 1）。</summary>
    private static readonly float[] PartialWeight = { 0.30f, 0.24f, 0.18f, 0.12f, 0.09f, 0.07f };
    /// <summary>右声道各阶次的固定相位偏移（弧度），只做轻微去相关，不引入随机性。</summary>
    private static readonly float[] StereoPhaseOffset = { 0.00f, 0.07f, 0.13f, 0.21f, 0.29f, 0.37f };

    private const float TwoPi = 2f * MathF.PI;
    private const double TwoPiDouble = 2.0 * Math.PI;
    private const uint NoiseSeedL = 0x1234_5678u;
    private const uint NoiseSeedR = 0x9E37_79B9u;
    private const float RpmResponseSeconds = 0.03f;
    private const float LoadResponseSeconds = 0.05f;
    private const float NoiseCutoffHz = 700f;

    private readonly int _sampleRate;
    private readonly double[] _phase = new double[PartialOrder.Length];
    private readonly float _rpmCoeff;
    private readonly float _loadCoeff;
    private readonly float _noiseCoeff;
    private float _rpm;
    private float _load01;
    private float _smoothedRpm;
    private float _smoothedLoad;
    private float _noiseLowPassL;
    private float _noiseLowPassR;
    private uint _noiseStateL = NoiseSeedL;
    private uint _noiseStateR = NoiseSeedR;

    public EngineFallbackSynth(int sampleRate) {
        if (sampleRate <= 0) {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "sample rate must be positive");
        }
        _sampleRate = sampleRate;
        _rpmCoeff = 1f - MathF.Exp(-1f / (sampleRate * RpmResponseSeconds));
        _loadCoeff = 1f - MathF.Exp(-1f / (sampleRate * LoadResponseSeconds));
        _noiseCoeff = 1f - MathF.Exp(-TwoPi * NoiseCutoffHz / sampleRate);
    }

    public int SampleRate => _sampleRate;

    /// <summary>控制输入：转速 (rpm) 与燃烧负载 (0..1)。可在任意 block 边界调用。</summary>
    public void SetControl(float rpm, float load01) {
        _rpm = float.IsFinite(rpm) ? Math.Clamp(rpm, 0f, 20000f) : 0f;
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
            if (!float.IsFinite(_smoothedRpm)) {
                _smoothedRpm = _rpm;
            }
            if (!float.IsFinite(_smoothedLoad)) {
                _smoothedLoad = _load01;
            }

            // 6 缸四冲程点火基频；低速时按 0..300 rpm 淡入，避免冻结相位形成直流分量。
            float fireHz = _smoothedRpm * (1f / 20f);
            float speedEnvelope = Math.Clamp(_smoothedRpm * (1f / 300f), 0f, 1f);
            float rpmNormalized = Math.Clamp(_smoothedRpm * (1f / 2200f), 0f, 1f);
            // 幅度随负载和转速上升：0.26(基础) + 0.10*load + 0.08*rpm/2200，峰值预算 0.44。
            float partialAmp = (0.26f + 0.10f * _smoothedLoad + 0.08f * rpmNormalized) * speedEnvelope;
            float noiseAmp = (0.02f + 0.02f * _smoothedLoad) * speedEnvelope;
            float partialNyquistLimit = 0.45f * _sampleRate;

            float left = 0f;
            float right = 0f;
            for (int partial = 0; partial < PartialOrder.Length; partial++) {
                // 逐分量带宽检查：超过 0.45*Fs 的阶次不生成（44.1/48 kHz 下正常转速不会触发）。
                if (fireHz * PartialOrder[partial] >= partialNyquistLimit) {
                    continue;
                }
                double increment = TwoPiDouble * (fireHz * PartialOrder[partial]) * invSampleRate;
                double phase = _phase[partial] + increment;
                if (phase >= TwoPiDouble) {
                    phase %= TwoPiDouble;
                } else if (phase < 0.0) {
                    phase = 0.0;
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

            float sampleLeft = partialAmp * left + noiseAmp * _noiseLowPassL;
            float sampleRight = partialAmp * right + noiseAmp * _noiseLowPassR;
            interleavedStereo[frame * 2] = ClampSample(sampleLeft);
            interleavedStereo[frame * 2 + 1] = ClampSample(sampleRight);
        }
    }

    /// <summary>清空相位/滤波器/噪声状态（重生/恢复播放时用）。</summary>
    public void Reset() {
        _rpm = 0f;
        _load01 = 0f;
        _smoothedRpm = 0f;
        _smoothedLoad = 0f;
        _noiseLowPassL = 0f;
        _noiseLowPassR = 0f;
        _noiseStateL = NoiseSeedL;
        _noiseStateR = NoiseSeedR;
        Array.Clear(_phase);
    }

    private static float ClampSample(float sample) {
        if (!float.IsFinite(sample)) {
            return 0f;
        }
        return Math.Clamp(sample, -0.5f, 0.5f);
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
