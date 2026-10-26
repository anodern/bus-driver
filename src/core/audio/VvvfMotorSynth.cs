using System;
using BusDriver.Core.Vehicle.Powertrain;

namespace BusDriver.Core.Audio;

/// <summary>
/// VVVF（异步/感应电机 + 平均 V/f）声音后端：由 <see cref="MotorSynthControl"/> 驱动，
/// 只用<b>平均模型</b>的电气量（<c>f_e</c>、转差、载波），<b>绝不使用 PWM 电压波形</b>。
///
/// <para><b>声学模型</b>（全部参数来自 <see cref="VvvfAudioProfile"/>）：</para>
/// <list type="bullet">
/// <item><description><b>电磁阶次族</b>：围绕定子电气频率 <c>f_e</c> 的谐波族 <c>order × f_e</c>
/// （默认 1/2/3/6/12，权重按 profile 归一化）；转差边带 <c>f_e × (1 ± |slip|)</c> 的
/// <c>slip_sideband_orders</c> 阶（仅当 |slip| &gt; 0 时出现）。</description></item>
/// <item><description><b>载波频带</b>：围绕实际载波 <c>f_c</c> 的离散边带 <c>f_c ± k·f_e</c>
/// （k=0,1,2）与围绕 <c>f_c</c> 的带限噪声（噪声经一阶低通后乘 <c>sin(φ_c)</c> 搬到载波附近，
/// 双边带宽约 2×<c>carrier_band.noise_bw_hz</c>）。</description></item>
/// <item><description><b>结构共振</b>：<c>resonances[]</c> 指定的 2–4 个双二阶带通（biquad band-pass），
/// 由对应电磁阶次信号激励（相位连续；系数在构造时预计算）。</description></item>
/// <item><description><b>宽带纹理</b>：一阶低通白噪声（固定种子），幅度 <c>texture.noise_gain</c>，
/// 速度包络淡入。</description></item>
/// <item><description><b>工况</b>：驱动/滑行/回收使用 <c>traction.drive_gain/coast_gain/regen_gain</c>；
/// 驱动时电磁阶次族随负载按 <c>drive_order_boost</c> 提升，回收时转差边带与载波边带乘
/// <c>regen_sideband_boost</c>（因此牵引与回收的频谱形状可测不同，而不只是响度不同）。</description></item>
/// <item><description><b>零速</b>：<c>Enabled &amp;&amp; ExcitationEnabled &amp;&amp; rpm≈0</c> 时输出
/// <c>zero_speed.excitation_hum_hz</c> 的低电平励磁嗡鸣（平滑淡入）；<c>!Enabled</c> 或未励磁时
/// 该嗡鸣淡出，并在 Enable 包络吸附到 0 后输出<b>精确静音</b>（不会留下常驻蜂鸣）。</description></item>
/// </list>
///
/// <para><b>载波选择</b>：优先遵从控制里的 <see cref="MotorSynthControl.Modulation"/> +
/// <see cref="MotorSynthControl.CarrierFrequencyHz"/>（物理模型已用滞回决定）；当载波不可用/为 0 时，
/// 后端按 profile 的三种模式自行推导：fixed = <c>carrier.fixed_hz</c>；
/// synchronous = <c>sync_pulse_ratio × f_e</c>；segmented = 按 <c>carrier.segmented</c> 频段选择。
/// segmented 的频段切换由后端自己实现<b>滞回状态机</b>（阈值 = 段边界 ± <c>hysteresis_hz</c>），
/// 边界附近的小幅振荡不会产生抖动。载波中心频率再按 <c>slew_hz_per_second</c> 做斜率限制
/// （0 = 立即跳变）。</para>
///
/// <para><b>健康性</b>：任何高于 <c>0.45 × Fs</c> 的分量都不生成（抗混叠）；输出经 profile 的
/// soft-knee 软限幅 + 硬限幅；所有控制量都做有限性/范围消毒；增益/频率/负载/Enable/嗡鸣包络
/// 在采样域一阶平滑（约 15–30 ms），block 边界改控制值不产生阶跃。所有状态在构造时预分配，
/// <see cref="Render"/> 不分配托管内存；相同采样率 + 相同控制序列 → 逐样本一致（确定性）。
/// 相位累加器为 double 且对 2π 取模。</para>
///
/// <para><b>实现细节（可测口径）</b>：<see cref="SmoothedElectricalHz"/>、
/// <see cref="SmoothedCarrierHz"/>、<see cref="CarrierBandIndex"/>、<see cref="EnableEnvelope"/>、
/// <see cref="HumEnvelope"/>、<see cref="GainEnvelope"/> 是只读调试/验收探针，不参与控制回路。</para>
/// </summary>
public sealed class VvvfMotorSynth : IMotorSynth {
    /// <summary>未提供极对数时用于由 |rpm| 推导 <c>f_e</c> 的默认值（4 极异步牵引电机）。</summary>
    public const int DefaultPolePairs = 2;

    /// <summary>额定定子电压参考（V RMS 线电压；仅用于把 StatorVoltageV 归一化成激励因子）。</summary>
    public const float NominalStatorVoltageV = 400f;

    /// <summary>转速接近 0 的判定窗口（rpm，幅值）；用于零速励磁嗡鸣。</summary>
    public const float HumRpmWindow = 20f;

    /// <summary>电气频率接近 0 的判定窗口（Hz）；用于零速励磁嗡鸣。</summary>
    public const float HumElectricalHzWindow = 0.5f;

    /// <summary>总电平预算（把归一化的分音和压到软限幅拐点以下，留动态余量）。</summary>
    private const float MasterGain = 0.30f;

    /// <summary>电气频率平滑时间常数（秒）。</summary>
    private const float ElectricalResponseSeconds = 0.02f;

    /// <summary>负载平滑时间常数（秒）。</summary>
    private const float LoadResponseSeconds = 0.03f;

    /// <summary>工况增益平滑时间常数（秒）。</summary>
    private const float GainResponseSeconds = 0.02f;

    /// <summary>Enable 淡入淡出时间常数（秒）。</summary>
    private const float EnableResponseSeconds = 0.02f;

    /// <summary>零速嗡鸣淡入淡出时间常数（秒）。</summary>
    private const float HumResponseSeconds = 0.03f;

    /// <summary>Enable 包络低于该值吸附到 0 → 精确静音。</summary>
    private const float EnableSilenceThreshold = 1e-4f;

    /// <summary>速度包络淡入的电气频率宽度（Hz）。</summary>
    private const float SpeedEnvelopeHz = 1.5f;

    /// <summary>载波频带在载波频率很低时的淡入宽度（Hz），避免 0 Hz 产生直流。</summary>
    private const float CarrierGateHz = 20f;

    private const double TwoPi = 2.0 * Math.PI;
    private const float TwoPiFloat = 2f * MathF.PI;

    private const uint TextureSeedL = 0xA17E_55D3u;
    private const uint TextureSeedR = 0x5B2C_9E11u;
    private const uint CarrierNoiseSeedL = 0x3C6E_F372u;
    private const uint CarrierNoiseSeedR = 0x91D4_A80Bu;

    // ---- immutable configuration / precomputed coefficients ----
    private readonly int _sampleRate;
    private readonly float _invSampleRate;
    private readonly VvvfAudioProfile _profile;
    private readonly float _softKnee;
    private readonly float _hardLimit;
    private readonly float _softWidth;

    private readonly int[] _order;
    private readonly float[] _orderWeight;
    private readonly float[] _orderStereoOffset;
    private readonly int[] _slipOrder;
    private readonly float[] _slipStereoOffset;
    private readonly float _slipWeightPerOrder;

    private readonly float _carrierSidebandWeight;
    private readonly float _carrierNoiseWeight;
    private readonly float _carrierNoiseNormalization;

    private readonly Biquad[] _resonanceCoefficients;
    private readonly float[] _resonanceGain;
    private readonly int[] _resonanceDriveOrder;

    private readonly float _textureGain;
    private readonly float _textureNormalization;

    private readonly float _driveGain;
    private readonly float _coastGain;
    private readonly float _regenGain;
    private readonly float _driveOrderBoost;
    private readonly float _regenSidebandBoost;

    private readonly float _humHz;
    private readonly float _humGain;

    private readonly float _fixedCarrierHz;
    private readonly float _syncPulseRatio;
    private readonly float _hysteresisHz;
    private readonly float _slewPerSample;
    private readonly VvvfCarrierMode _profileCarrierMode;
    private readonly int _segmentCount;
    private readonly float[] _segmentMaxElectricalHz = Array.Empty<float>();
    private readonly float[] _segmentCarrierHz = Array.Empty<float>();

    // ---- smoothing coefficients ----
    private readonly float _electricalCoeff;
    private readonly float _loadCoeff;
    private readonly float _gainCoeff;
    private readonly float _enableCoeff;
    private readonly float _humCoeff;
    private readonly float _textureCoeff;
    private readonly float _carrierNoiseCoeff;

    // ---- control targets (per block) ----
    private float _targetElectricalHz;
    private float _targetLoad;
    private float _targetSlipMagnitude;
    private float _targetCarrierHz;
    private float _targetModeGain;
    private float _targetHum;
    private float _targetTextureGain;
    private float _fluxFactor = 1f;
    private float _voltageFactor = 1f;
    private float _rpm;
    private int _polePairs = DefaultPolePairs;
    private bool _enabled;
    private bool _excitationEnabled;
    private bool _driving;
    private bool _regenerating;

    // ---- smoothed state ----
    private float _electricalHz;
    private float _load;
    private float _slip;
    private float _carrierHz;
    private float _modeGain;
    private float _enableGain;
    private float _humEnvelope;
    private float _textureGainSmoothed;

    // ---- oscillator phases (double, modulo 2π) ----
    private double _phaseElectrical;
    private double _phaseCarrier;
    private double _phaseSlipPlus;
    private double _phaseSlipMinus;
    private double _phaseHum;

    // ---- noise / filter state ----
    private uint _textureStateL = TextureSeedL;
    private uint _textureStateR = TextureSeedR;
    private uint _carrierNoiseStateL = CarrierNoiseSeedL;
    private uint _carrierNoiseStateR = CarrierNoiseSeedR;
    private float _textureLowPassL;
    private float _textureLowPassR;
    private float _carrierNoiseLowPassL;
    private float _carrierNoiseLowPassR;
    private readonly BiquadState[] _resonanceStateL;
    private readonly BiquadState[] _resonanceStateR;

    private int _carrierBandIndex;
    private bool _carrierBandInitialized;

    public VvvfMotorSynth(int sampleRate, VvvfAudioProfile? profile = null) {
        if (sampleRate <= 0) {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "sample rate must be positive");
        }
        _sampleRate = sampleRate;
        _invSampleRate = 1f / sampleRate;
        _profile = profile ?? VvvfAudioProfile.Default;

        _softKnee = _profile.Output.SoftKnee;
        _hardLimit = _profile.Output.HardLimit;
        _softWidth = MathF.Max(_hardLimit - _softKnee, 1e-4f);

        // ---- electromagnetic orders ----
        VvvfHarmonicSettings harmonics = _profile.Harmonics;
        int orderCount = harmonics.ElectromagneticOrders.Count;
        _order = new int[orderCount];
        _orderWeight = new float[orderCount];
        _orderStereoOffset = new float[orderCount];
        float weightSum = 0f;
        for (int i = 0; i < orderCount; i++) {
            _order[i] = Math.Clamp(harmonics.ElectromagneticOrders[i], 1, 64);
            float weight = MathF.Max(harmonics.Weights[i], 0f);
            _orderWeight[i] = weight;
            weightSum += weight;
            _orderStereoOffset[i] = 0.06f * i;
        }
        if (weightSum > 1e-6f) {
            for (int i = 0; i < orderCount; i++) {
                _orderWeight[i] /= weightSum;
            }
        }

        int slipCount = harmonics.SlipSidebandOrders.Count;
        _slipOrder = new int[slipCount];
        _slipStereoOffset = new float[slipCount];
        for (int i = 0; i < slipCount; i++) {
            _slipOrder[i] = Math.Clamp(harmonics.SlipSidebandOrders[i], 1, 64);
            _slipStereoOffset[i] = 0.045f * (i + 1);
        }
        _slipWeightPerOrder = slipCount > 0 ? harmonics.SlipSidebandWeight / slipCount : 0f;

        // ---- carrier band ----
        _carrierSidebandWeight = MathF.Max(_profile.CarrierBand.SidebandWeight, 0f);
        _carrierNoiseWeight = MathF.Max(_profile.CarrierBand.NoiseWeight, 0f);
        _carrierNoiseCoeff = OnePoleCoefficient(_profile.CarrierBand.NoiseBwHz, sampleRate);
        _carrierNoiseNormalization = OnePoleNoiseNormalization(_carrierNoiseCoeff);

        // ---- resonances (biquad band-pass driven by an electromagnetic order) ----
        int resonanceCount = _profile.Resonances.Count;
        _resonanceCoefficients = new Biquad[resonanceCount];
        _resonanceGain = new float[resonanceCount];
        _resonanceDriveOrder = new int[resonanceCount];
        _resonanceStateL = new BiquadState[resonanceCount];
        _resonanceStateR = new BiquadState[resonanceCount];
        for (int i = 0; i < resonanceCount; i++) {
            VvvfResonanceSettings resonance = _profile.Resonances[i];
            float gain = float.IsFinite(resonance.Gain) ? MathF.Max(resonance.Gain, 0f) : 0f;
            _resonanceGain[i] = gain;
            _resonanceDriveOrder[i] = Math.Clamp(resonance.DriveOrder, 1, 64);
            _resonanceCoefficients[i] = Biquad.BandPass(
                resonance.FreqHz, resonance.Q, sampleRate, gain > 0f);
        }

        // ---- texture ----
        _textureGain = MathF.Max(_profile.Texture.NoiseGain, 0f);
        _textureCoeff = OnePoleCoefficient(_profile.Texture.NoiseHz, sampleRate);
        _textureNormalization = OnePoleNoiseNormalization(_textureCoeff);

        // ---- traction / zero speed ----
        _driveGain = MathF.Max(_profile.Traction.DriveGain, 0f);
        _coastGain = MathF.Max(_profile.Traction.CoastGain, 0f);
        _regenGain = MathF.Max(_profile.Traction.RegenGain, 0f);
        _driveOrderBoost = MathF.Max(_profile.Traction.DriveOrderBoost, 0f);
        _regenSidebandBoost = MathF.Max(_profile.Traction.RegenSidebandBoost, 0f);
        _humHz = Math.Clamp(_profile.ZeroSpeed.ExcitationHumHz, 0.1f, 0.45f * sampleRate);
        _humGain = MathF.Max(_profile.ZeroSpeed.ExcitationHumGain, 0f);

        // ---- carrier selection ----
        VvvfCarrierSettings carrier = _profile.Carrier;
        _profileCarrierMode = carrier.Mode;
        _fixedCarrierHz = Math.Clamp(carrier.FixedHz, 0f, 0.45f * sampleRate);
        _syncPulseRatio = MathF.Max(carrier.SyncPulseRatio, 1f);
        _hysteresisHz = MathF.Max(carrier.HysteresisHz, 0f);
        _slewPerSample = carrier.SlewHzPerSecond > 0f
            ? carrier.SlewHzPerSecond * _invSampleRate
            : 0f;
        _segmentCount = carrier.Segmented.Count;
        if (_segmentCount > 0) {
            _segmentMaxElectricalHz = new float[_segmentCount];
            _segmentCarrierHz = new float[_segmentCount];
            for (int i = 0; i < _segmentCount; i++) {
                _segmentMaxElectricalHz[i] = MathF.Max(carrier.Segmented[i].MaxElectricalHz, 0f);
                _segmentCarrierHz[i] = Math.Clamp(carrier.Segmented[i].CarrierHz, 0f, 0.45f * sampleRate);
            }
        }

        // ---- smoothing ----
        _electricalCoeff = SmoothingCoefficient(ElectricalResponseSeconds, sampleRate);
        _loadCoeff = SmoothingCoefficient(LoadResponseSeconds, sampleRate);
        _gainCoeff = SmoothingCoefficient(GainResponseSeconds, sampleRate);
        _enableCoeff = SmoothingCoefficient(EnableResponseSeconds, sampleRate);
        _humCoeff = SmoothingCoefficient(HumResponseSeconds, sampleRate);

        Reset();
    }

    /// <summary>使用的采样率（Hz）。</summary>
    public int SampleRate => _sampleRate;

    /// <summary>使用的参数配置（只读；构造后不变）。</summary>
    public VvvfAudioProfile Profile => _profile;

    /// <summary>平滑后的定子电气频率（Hz），调试/验收探针。</summary>
    public float SmoothedElectricalHz => _electricalHz;

    /// <summary>平滑后的载波/开关频率（Hz），调试/验收探针。</summary>
    public float SmoothedCarrierHz => _carrierHz;

    /// <summary>平滑后的负载（0..1），调试/验收探针。</summary>
    public float SmoothedLoad01 => _load;

    /// <summary>当前工况增益包络（drive/coast/regen 平滑值），调试/验收探针。</summary>
    public float GainEnvelope => _modeGain;

    /// <summary>Enable 淡入淡出包络（0..1）；0 = 精确静音，调试/验收探针。</summary>
    public float EnableEnvelope => _enableGain;

    /// <summary>零速励磁嗡鸣包络（0..1），调试/验收探针。</summary>
    public float HumEnvelope => _humEnvelope;

    /// <summary>
    /// 当前分段载波频段索引（profile <c>carrier.segmented</c> 的下标）；无分段表时为 -1。
    /// 该状态机带滞回，供载波抖动验收读取。
    /// </summary>
    public int CarrierBandIndex => _segmentCount > 0 ? _carrierBandIndex : -1;

    /// <summary>本 block 期望的载波频率（Hz，未平滑；物理命令或后端模式推导值）。</summary>
    public float TargetCarrierHz => _targetCarrierHz;

    /// <summary>
    /// 写入本 block 的控制量。可在任意 block 边界调用；内部只记录目标值，平滑在采样域进行。
    /// </summary>
    public void SetControl(in MotorSynthControl control) {
        float rpm = FiniteOr(control.Rpm, 0f);
        _rpm = Math.Clamp(rpm, -30000f, 30000f);
        _polePairs = control.PolePairs > 0 ? Math.Clamp(control.PolePairs, 1, 16) : DefaultPolePairs;

        float electricalHz = FiniteOr(control.ElectricalFrequencyHz, 0f);
        if (electricalHz <= 0f) {
            // 只有转速时按 f_e = |rpm| / 60 × pole pairs 推导（含转差的近似在物理侧完成）。
            electricalHz = MathF.Abs(_rpm) / 60f * _polePairs;
        }
        _targetElectricalHz = Math.Clamp(electricalHz, 0f, 0.45f * _sampleRate);

        _targetLoad = Math.Clamp(FiniteOr(control.Load01, 0f), 0f, 1f);
        _targetSlipMagnitude = Math.Clamp(MathF.Abs(FiniteOr(control.Slip, 0f)), 0f, 0.5f);

        _enabled = control.Enabled;
        _excitationEnabled = control.ExcitationEnabled;
        _driving = control.Enabled && control.Driving;
        _regenerating = control.Enabled && control.Regenerating;
        _targetModeGain = _driving ? _driveGain : _regenerating ? _regenGain : _coastGain;

        // 磁通/电压只做有界激励因子；不可用（0/非有限）时视为额定 1.0。
        float flux = FiniteOr(control.FluxPerUnit, 0f);
        _fluxFactor = flux > 0f ? Math.Clamp(flux, 0.25f, 1.5f) : 1f;
        float voltage = FiniteOr(control.StatorVoltageV, 0f);
        _voltageFactor = voltage > 0f ? Math.Clamp(voltage / NominalStatorVoltageV, 0.25f, 1.5f) : 1f;

        bool atZeroSpeed = MathF.Abs(_rpm) < HumRpmWindow && _targetElectricalHz < HumElectricalHzWindow;
        _targetHum = _enabled && _excitationEnabled && atZeroSpeed ? 1f : 0f;
        _targetTextureGain = _targetLoad;

        UpdateCarrierTarget(control);
    }

    /// <summary>渲染 2 声道交错样本（长度必须是偶数）。不分配托管内存、不加锁。</summary>
    public void Render(Span<float> interleavedStereo) {
        if ((interleavedStereo.Length & 1) != 0) {
            throw new ArgumentException(
                "stereo interleaved buffer length must be even", nameof(interleavedStereo));
        }
        int frames = interleavedStereo.Length / 2;
        if (frames == 0) {
            return;
        }

        float nyquistGuard = 0.45f * _sampleRate;
        float slew = _slewPerSample;

        for (int frame = 0; frame < frames; frame++) {
            // ---- smoothing (sampledomain one-pole, all targets are sanitized) ----
            _electricalHz += (_targetElectricalHz - _electricalHz) * _electricalCoeff;
            _load += (_targetLoad - _load) * _loadCoeff;
            _slip += (_targetSlipMagnitude - _slip) * _loadCoeff;
            _modeGain += (_targetModeGain - _modeGain) * _gainCoeff;
            _enableGain += ((_enabled ? 1f : 0f) - _enableGain) * _enableCoeff;
            _humEnvelope += (_targetHum - _humEnvelope) * _humCoeff;
            _textureGainSmoothed += (_targetTextureGain - _textureGainSmoothed) * _loadCoeff;
            if (!float.IsFinite(_electricalHz)) _electricalHz = _targetElectricalHz;
            if (!float.IsFinite(_load)) _load = _targetLoad;
            if (!float.IsFinite(_slip)) _slip = _targetSlipMagnitude;
            if (!float.IsFinite(_modeGain)) _modeGain = _targetModeGain;
            if (!float.IsFinite(_enableGain)) _enableGain = _enabled ? 1f : 0f;
            if (!float.IsFinite(_humEnvelope)) _humEnvelope = _targetHum;
            if (!float.IsFinite(_textureGainSmoothed)) _textureGainSmoothed = _targetTextureGain;
            if (_enableGain < EnableSilenceThreshold) {
                _enableGain = 0f;
            }

            // ---- carrier slew ----
            if (slew <= 0f) {
                _carrierHz = _targetCarrierHz;
            } else {
                float delta = _targetCarrierHz - _carrierHz;
                if (delta > slew) {
                    _carrierHz += slew;
                } else if (delta < -slew) {
                    _carrierHz -= slew;
                } else {
                    _carrierHz = _targetCarrierHz;
                }
            }
            _carrierHz = Math.Clamp(_carrierHz, 0f, nyquistGuard);

            float electricalHz = Math.Clamp(_electricalHz, 0f, nyquistGuard);
            float speedEnvelope = SmoothStep01(electricalHz / SpeedEnvelopeHz);
            float excitation = Math.Clamp(_fluxFactor * _voltageFactor, 0.3f, 1.8f);

            float amp = MasterGain * _modeGain * excitation;
            float orderAmp = amp * (1f + (_driving ? _driveOrderBoost * _load : 0f));
            float sidebandBoost = _regenerating ? _regenSidebandBoost : 1f;
            float sideAmp = amp * _slipWeightPerOrder * sidebandBoost * (0.55f + 0.45f * _load);
            float carrierGate = SmoothStep01(_carrierHz / CarrierGateHz);
            float carrierMod = carrierGate * (0.40f + 0.60f * _load);
            float carrierAmp = amp * _carrierSidebandWeight * sidebandBoost * carrierMod;
            float carrierNoiseAmp = amp * _carrierNoiseWeight * sidebandBoost * carrierMod;
            float noiseBandGate = Math.Clamp(
                (nyquistGuard - _carrierHz) / MathF.Max(_profile.CarrierBand.NoiseBwHz, 1f), 0f, 1f);
            float textureAmp = MasterGain * _textureGain * _textureNormalization
                               * (0.5f + 0.5f * _textureGainSmoothed);

            // ---- phase increments (modulo 2π, double accumulators) ----
            AdvancePhase(ref _phaseElectrical, electricalHz, nyquistGuard);
            AdvancePhase(ref _phaseCarrier, _carrierHz, nyquistGuard);
            float slipPlusHz = Math.Clamp(electricalHz * (1f + _slip), 0f, nyquistGuard);
            float slipMinusHz = Math.Clamp(electricalHz * (1f - _slip), 0f, nyquistGuard);
            AdvancePhase(ref _phaseSlipPlus, slipPlusHz, nyquistGuard);
            AdvancePhase(ref _phaseSlipMinus, slipMinusHz, nyquistGuard);
            AdvancePhase(ref _phaseHum, _humHz, nyquistGuard);

            float phaseE = (float)_phaseElectrical;
            float phaseC = (float)_phaseCarrier;
            float phaseSP = (float)_phaseSlipPlus;
            float phaseSM = (float)_phaseSlipMinus;
            float phaseHum = (float)_phaseHum;

            // ---- electromagnetic order family (per channel, fixed stereo offsets) ----
            float orderSumL = 0f;
            float orderSumR = 0f;
            for (int i = 0; i < _order.Length; i++) {
                float frequency = electricalHz * _order[i];
                if (frequency >= nyquistGuard || frequency <= 0f) {
                    continue;
                }
                // Phase continuity: every order is an integer multiple of the same electrical phase.
                float radians = phaseE * _order[i];
                orderSumL += _orderWeight[i] * MathF.Sin(radians);
                orderSumR += _orderWeight[i] * MathF.Sin(radians + _orderStereoOffset[i]);
            }

            // ---- slip sidebands (f_e × (1 ± |slip|)), only when a slip is present ----
            float slipSumL = 0f;
            float slipSumR = 0f;
            if (_slip > 1e-5f) {
                for (int i = 0; i < _slipOrder.Length; i++) {
                    int order = _slipOrder[i];
                    if (slipPlusHz * order < nyquistGuard) {
                        float radians = phaseSP * order;
                        slipSumL += MathF.Sin(radians);
                        slipSumR += MathF.Sin(radians + _slipStereoOffset[i]);
                    }
                    if (slipMinusHz * order < nyquistGuard) {
                        float radians = phaseSM * order;
                        slipSumL += MathF.Sin(radians);
                        slipSumR += MathF.Sin(radians + _slipStereoOffset[i]);
                    }
                }
            }

            // ---- carrier band: discrete f_c ± k·f_e sidebands (anti-aliased) ----
            float carrierSumL = 0f;
            float carrierSumR = 0f;
            if (carrierAmp > 0f) {
                carrierSumL += 0.55f * MathF.Sin(phaseC);
                carrierSumR += 0.55f * MathF.Sin(phaseC + 0.11f);
                if (_carrierHz + electricalHz < nyquistGuard) {
                    carrierSumL += 0.45f * MathF.Sin(phaseC + phaseE);
                    carrierSumR += 0.45f * MathF.Sin(phaseC + phaseE + 0.11f);
                }
                if (_carrierHz - electricalHz > 0f && _carrierHz - electricalHz < nyquistGuard) {
                    carrierSumL += 0.45f * MathF.Sin(phaseC - phaseE);
                    carrierSumR += 0.45f * MathF.Sin(phaseC - phaseE + 0.11f);
                }
                if (_carrierHz + 2f * electricalHz < nyquistGuard) {
                    carrierSumL += 0.20f * MathF.Sin(phaseC + 2f * phaseE);
                    carrierSumR += 0.20f * MathF.Sin(phaseC + 2f * phaseE + 0.11f);
                }
                if (_carrierHz - 2f * electricalHz > 0f && _carrierHz - 2f * electricalHz < nyquistGuard) {
                    carrierSumL += 0.20f * MathF.Sin(phaseC - 2f * phaseE);
                    carrierSumR += 0.20f * MathF.Sin(phaseC - 2f * phaseE + 0.11f);
                }
            }

            // ---- band-limited noise around f_c: low-passed noise × sin(φ_c) ----
            float carrierNoiseL = 0f;
            float carrierNoiseR = 0f;
            float carrierNoiseAmpEffective = carrierNoiseAmp * noiseBandGate;
            if (carrierNoiseAmpEffective > 0f) {
                float noiseL = NextNoise(ref _carrierNoiseStateL);
                float noiseR = NextNoise(ref _carrierNoiseStateR);
                _carrierNoiseLowPassL += _carrierNoiseCoeff * (noiseL - _carrierNoiseLowPassL);
                _carrierNoiseLowPassR += _carrierNoiseCoeff * (noiseR - _carrierNoiseLowPassR);
                carrierNoiseL = _carrierNoiseLowPassL * _carrierNoiseNormalization * MathF.Sin(phaseC);
                carrierNoiseR = _carrierNoiseLowPassR * _carrierNoiseNormalization * MathF.Sin(phaseC + 0.11f);
            }

            // ---- structural resonances: biquad band-pass excited by the order family ----
            float resonanceSumL = 0f;
            float resonanceSumR = 0f;
            for (int i = 0; i < _resonanceCoefficients.Length; i++) {
                if (_resonanceGain[i] <= 0f) {
                    continue;
                }
                float gain = _resonanceGain[i];
                resonanceSumL += gain * Biquad.Process(
                    in _resonanceCoefficients[i], ref _resonanceStateL[i], orderSumL);
                resonanceSumR += gain * Biquad.Process(
                    in _resonanceCoefficients[i], ref _resonanceStateR[i], orderSumR);
            }

            // ---- broadband texture (low-passed seeded noise) ----
            float textureL = 0f;
            float textureR = 0f;
            if (textureAmp > 0f) {
                float noiseL = NextNoise(ref _textureStateL);
                float noiseR = NextNoise(ref _textureStateR);
                _textureLowPassL += _textureCoeff * (noiseL - _textureLowPassL);
                _textureLowPassR += _textureCoeff * (noiseR - _textureLowPassR);
                textureL = _textureLowPassL * _textureNormalization;
                textureR = _textureLowPassR * _textureNormalization;
            }

            float hum = _humGain * _humEnvelope * MathF.Sin(phaseHum);

            float tonalL = orderAmp * orderSumL
                           + sideAmp * slipSumL
                           + carrierAmp * carrierSumL
                           + carrierNoiseAmpEffective * carrierNoiseL
                           + resonanceSumL * orderAmp
                           + textureAmp * textureL;
            float tonalR = orderAmp * orderSumR
                           + sideAmp * slipSumR
                           + carrierAmp * carrierSumR
                           + carrierNoiseAmpEffective * carrierNoiseR
                           + resonanceSumR * orderAmp
                           + textureAmp * textureR;

            float enable = _enableGain;
            interleavedStereo[frame * 2] = SoftLimit((speedEnvelope * tonalL + hum) * enable);
            interleavedStereo[frame * 2 + 1] = SoftLimit((speedEnvelope * tonalR + hum) * enable);
        }
    }

    /// <summary>
    /// 清空相位/滤波器/噪声状态（重生、传送、恢复播放时用）。相位归零、谐振状态与噪声种子复位；
    /// 载波/电气频率/负载/Enable/嗡鸣包络<b>吸附到当前控制目标</b>（避免重生后载波从 0 扫到工作点）。
    /// </summary>
    public void Reset() {
        _phaseElectrical = 0.0;
        _phaseCarrier = 0.0;
        _phaseSlipPlus = 0.0;
        _phaseSlipMinus = 0.0;
        _phaseHum = 0.0;

        _textureStateL = TextureSeedL;
        _textureStateR = TextureSeedR;
        _carrierNoiseStateL = CarrierNoiseSeedL;
        _carrierNoiseStateR = CarrierNoiseSeedR;
        _textureLowPassL = 0f;
        _textureLowPassR = 0f;
        _carrierNoiseLowPassL = 0f;
        _carrierNoiseLowPassR = 0f;

        Array.Clear(_resonanceStateL);
        Array.Clear(_resonanceStateR);

        _electricalHz = _targetElectricalHz;
        _load = _targetLoad;
        _slip = _targetSlipMagnitude;
        _carrierHz = _targetCarrierHz;
        _modeGain = _targetModeGain;
        _enableGain = _enabled ? 1f : 0f;
        _humEnvelope = _targetHum;
        _textureGainSmoothed = _targetTextureGain;

        _carrierBandInitialized = false;
        RecomputeCarrierBand(force: true);
    }

    // ---------------------------------------------------------------------------------------------
    // Carrier mode / hysteresis state machine
    // ---------------------------------------------------------------------------------------------

    private void UpdateCarrierTarget(in MotorSynthControl control) {
        RecomputeCarrierBand(force: false);

        float profileCarrier;
        switch (_profileCarrierMode) {
            case VvvfCarrierMode.Synchronous:
                profileCarrier = _syncPulseRatio * MathF.Max(_targetElectricalHz, 0.5f);
                break;
            case VvvfCarrierMode.Segmented:
                profileCarrier = _segmentCount > 0 ? _segmentCarrierHz[_carrierBandIndex] : _fixedCarrierHz;
                break;
            default:
                profileCarrier = _fixedCarrierHz;
                break;
        }

        float commandedCarrier = FiniteOr(control.CarrierFrequencyHz, 0f);
        float target;
        switch (control.Modulation) {
            case MotorModulationMode.FixedCarrier:
                target = commandedCarrier > 0f ? commandedCarrier : _fixedCarrierHz;
                break;
            case MotorModulationMode.SynchronousPwm:
                target = commandedCarrier > 0f
                    ? commandedCarrier
                    : _syncPulseRatio * MathF.Max(_targetElectricalHz, 0.5f);
                break;
            case MotorModulationMode.SegmentedCarrier:
                target = commandedCarrier > 0f
                    ? commandedCarrier
                    : (_segmentCount > 0 ? _segmentCarrierHz[_carrierBandIndex] : _fixedCarrierHz);
                break;
            default:
                // No modulation model published: fall back to the configured profile mode.
                target = profileCarrier;
                break;
        }

        _targetCarrierHz = Math.Clamp(target, 0f, 0.45f * _sampleRate);
    }

    /// <summary>
    /// 分段载波频段状态机（自身带滞回）：向上越过「当前段上界 + hysteresis」才升段，
    /// 向下越过「下一段上界 - hysteresis」才降段；边界附近的小幅 f_e 振荡不会换段。
    /// </summary>
    private void RecomputeCarrierBand(bool force) {
        if (_segmentCount <= 0) {
            _carrierBandIndex = 0;
            _carrierBandInitialized = true;
            return;
        }

        if (force || !_carrierBandInitialized) {
            _carrierBandIndex = 0;
            while (_carrierBandIndex < _segmentCount - 1
                   && _targetElectricalHz > _segmentMaxElectricalHz[_carrierBandIndex]) {
                _carrierBandIndex++;
            }
            _carrierBandInitialized = true;
            return;
        }

        while (_carrierBandIndex < _segmentCount - 1
               && _targetElectricalHz > _segmentMaxElectricalHz[_carrierBandIndex] + _hysteresisHz) {
            _carrierBandIndex++;
        }
        while (_carrierBandIndex > 0
               && _targetElectricalHz < _segmentMaxElectricalHz[_carrierBandIndex - 1] - _hysteresisHz) {
            _carrierBandIndex--;
        }
    }

    // ---------------------------------------------------------------------------------------------
    // DSP helpers
    // ---------------------------------------------------------------------------------------------

    private void AdvancePhase(ref double phase, float frequencyHz, float nyquistGuard) {
        if (!float.IsFinite(frequencyHz) || frequencyHz <= 0f) {
            return;
        }
        double increment = TwoPi * Math.Clamp(frequencyHz, 0f, nyquistGuard) * _invSampleRate;
        phase += increment;
        if (phase >= TwoPi) {
            phase %= TwoPi;
        }
    }

    /// <summary>knee 以下线性，以上 tanh 平滑压缩；硬限幅 ±hard_limit；非有限值视为静音。</summary>
    private float SoftLimit(float sample) {
        if (!float.IsFinite(sample)) {
            return 0f;
        }
        if (sample > _softKnee) {
            sample = _softKnee + _softWidth * MathF.Tanh((sample - _softKnee) / _softWidth);
        } else if (sample < -_softKnee) {
            sample = -_softKnee - _softWidth * MathF.Tanh((-sample - _softKnee) / _softWidth);
        }
        return Math.Clamp(sample, -_hardLimit, _hardLimit);
    }

    private static float SmoothStep01(float value) {
        float t = Math.Clamp(value, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static float SmoothingCoefficient(float seconds, int sampleRate) {
        if (!(seconds > 0f)) {
            return 1f;
        }
        return 1f - MathF.Exp(-1f / (sampleRate * seconds));
    }

    private static float OnePoleCoefficient(float cutoffHz, int sampleRate) {
        float cutoff = Math.Clamp(cutoffHz, 1e-4f, 0.45f * sampleRate);
        return 1f - MathF.Exp(-TwoPiFloat * cutoff / sampleRate);
    }

    /// <summary>
    /// 一阶低通后的白噪声 RMS 会被带宽压低（RMS ≈ (1/√3)·√(α/(2-α))）；这里给出归一化系数，
    /// 让不同 noise_hz / noise_bw_hz 的噪声层在合成里都是可比的 RMS 0.5。
    /// </summary>
    private static float OnePoleNoiseNormalization(float alpha) {
        float a = Math.Clamp(alpha, 1e-6f, 0.999999f);
        float rms = (1f / MathF.Sqrt(3f)) * MathF.Sqrt(a / (2f - a));
        return rms > 1e-6f ? 0.5f / rms : 0f;
    }

    private static float FiniteOr(float value, float fallback) =>
        float.IsFinite(value) ? value : fallback;

    /// <summary>xorshift32 → [-1, 1) 的确定性白噪声（每声道一条独立状态）。</summary>
    private static float NextNoise(ref uint state) {
        uint value = state;
        value ^= value << 13;
        value ^= value >> 17;
        value ^= value << 5;
        state = value;
        return (value >> 8) * (1f / 8_388_608f) - 1f;
    }

    /// <summary>归一化的双二阶带通（0 dB 峰值版本；DF-II transposed，单采样处理）。</summary>
    private readonly struct Biquad {
        public readonly float B0;
        public readonly float B1;
        public readonly float B2;
        public readonly float A1;
        public readonly float A2;

        private Biquad(float b0, float b1, float b2, float a1, float a2) {
            B0 = b0;
            B1 = b1;
            B2 = b2;
            A1 = a1;
            A2 = a2;
        }

        /// <summary>RBJ band-pass（constant 0 dB peak gain）；中心/带宽不合法或 active=false 时返回全零。</summary>
        public static Biquad BandPass(float centerHz, float q, int sampleRate, bool active) {
            if (!active || !(centerHz > 0f) || centerHz >= 0.45f * sampleRate || !(q > 0f)) {
                return default;
            }
            float w0 = TwoPiFloat * centerHz / sampleRate;
            float cosW0 = MathF.Cos(w0);
            float alpha = MathF.Sin(w0) / (2f * q);
            float a0 = 1f + alpha;
            float invA0 = 1f / a0;
            return new Biquad(
                alpha * invA0,
                0f,
                -alpha * invA0,
                -2f * cosW0 * invA0,
                (1f - alpha) * invA0);
        }

        public static float Process(in Biquad coefficients, ref BiquadState state, float input) {
            float output = coefficients.B0 * input + state.Z1;
            state.Z1 = coefficients.B1 * input - coefficients.A1 * output + state.Z2;
            state.Z2 = coefficients.B2 * input - coefficients.A2 * output;
            return output;
        }
    }

    private struct BiquadState {
        public float Z1;
        public float Z2;
    }
}
