using System;

namespace BusDriver.Core.Audio;

/// <summary>一层发动机声音的输出。</summary>
public readonly struct EngineAudioLayerOutput {
    /// <summary>线性幅度 0..1（已含配置增益、转速覆盖与负载调制；缺失素材时为 0）。</summary>
    public readonly float Gain01;
    /// <summary>采样播放音高倍率（1 = 原始音高）。</summary>
    public readonly float PitchScale;
    /// <summary>该层当前是否应发声（增益高于阈值且素材可用）。</summary>
    public readonly bool Audible;
    /// <summary>素材是否可用。</summary>
    public readonly bool Available;

    public EngineAudioLayerOutput(float gain01, float pitchScale, bool audible, bool available) {
        Gain01 = gain01;
        PitchScale = pitchScale;
        Audible = audible;
        Available = available;
    }
}

/// <summary>
/// 纯 C# 的发动机声学模型（P0：RPM 轴分层采样 + 燃烧负载调制 + 采样域平滑）。
///
/// <para>不引用 Godot、不读场景树、不做资源 I/O；输出每层的线性增益与音高倍率，由播放层映射到
/// <c>AudioStreamPlayer</c>。缺失素材的层由播放层通过 <see cref="SetLayerAvailable"/> 标记后自动静音。</para>
///
/// <para><b>实现口径（2026-10-25 起按原版反汇编对齐）</b>：</para>
/// <list type="bullet">
/// <item><description>输入：转速先按线性斜率（升 800 / 降 400 rpm/s）平滑，再乘 <c>RpmScale</c>；
/// 负载取油门，并按 1.7/s 升、1.8/s 降平滑（制动 &gt; 0.05 时释放）。</description></item>
/// <item><description>音高：<c>pitchMode=RpmMapped</c> 时
/// <c>lerp(MinPitch, MaxPitch, clamp((rpm - MinRpm) / (MaxRpm - MinRpm), 0, 1))</c>；
/// <c>Natural</c> 恒 1.0（原版 idle 层从不写音高）。</description></item>
/// <item><description>增益：<c>Constant</c>（low 恒 base）、<c>RpmFadeOut</c>（idle：base×clamp(1−rpm/MaxRpm)）、
/// <c>RpmLoadMix</c>（high/tick：base×clamp(wRpm×clampx + wLoad×load, 0, 1)）；
/// 旧的 <c>PitchWindow</c>/<c>Custom</c> 窗口模式与 <c>LoadSensitivity</c> 保留兼容。</description></item>
/// <item><description>平滑：每层线性增益与音高各自一阶低通，时间常数为该层 <c>ResponseSeconds</c>；
/// 默认 10 ms 控制步长下接近直接应用（原版逐帧写值）。</description></item>
/// <item><description>余量：<c>NormalizeLayerGains=true</c> 时按可用层增益平方和做等功率归一化；
/// 原版 parity 配置为 false（固定 base 增益直接混合，由总线 limiter 兜底）。</description></item>
/// <item><description>不连续（重生/传送/世界重置）：<see cref="UpdateDiscontinuous"/> 直接以当前状态建立基准，
/// 不从旧转速扫频。</description></item>
/// </list>
/// </summary>
public sealed class EngineAudioModel {
    // 转速/负载平滑由原版语义的线性 slew（见 CompiledEngineAudioProfile 的 RpmSlew*/LoadSlew*）实现。
    private const float MinPitchClamp = 0.01f;
    private const float MaxPitchClamp = 8f;

    private readonly CompiledEngineAudioProfile _profile;
    private readonly bool[] _available;
    private readonly float[] _gain;
    private readonly float[] _pitch;
    private readonly float[] _targetGain;
    private readonly float[] _targetPitch;
    private float _slewedRpm;
    private float _slewedLoad;
    private bool _initialized;

    public EngineAudioModel(CompiledEngineAudioProfile profile) {
        _profile = profile ?? throw new ArgumentNullException(nameof(profile));
        int capacity = Math.Max(_profile.Layers.Count, 1);
        _available = new bool[capacity];
        _gain = new float[capacity];
        _pitch = new float[capacity];
        _targetGain = new float[capacity];
        _targetPitch = new float[capacity];
        Array.Fill(_available, true);
        Reset();
    }

    public CompiledEngineAudioProfile Profile => _profile;

    public int LayerCount => _profile.Layers.Count;

    public CompiledEngineAudioLayer GetLayerConfig(int index) => _profile.Layers[index];

    /// <summary>燃烧负载代理 0..1（来自 <see cref="EngineAudioDerivation.CombustionLoad01"/>）。</summary>
    public float CombustionLoad01 { get; private set; }

    /// <summary>反拖负载代理 0..1。</summary>
    public float OverrunLoad01 { get; private set; }

    /// <summary>排气制动负载代理 0..1。</summary>
    public float ExhaustBrakeLoad01 { get; private set; }

    /// <summary>轴功率（W，带符号）。</summary>
    public float ShaftPowerW { get; private set; }

    /// <summary>平滑后的转速（rpm，未乘 RpmScale），供调试/降级合成使用。</summary>
    public float SmoothedRpm => _slewedRpm;

    /// <summary>平滑后的负载（0..1，原版语义为油门类信号），供调试使用。</summary>
    public float SmoothedLoad01 => _slewedLoad;

    /// <summary>实际送入音高/增益窗口的转速（= SmoothedRpm × Profile.RpmScale）。</summary>
    public float RpmUsed => _slewedRpm * _profile.RpmScale;

    public EngineAudioLayerOutput GetLayerOutput(int index) {
        if (index < 0 || index >= _profile.Layers.Count) {
            return default;
        }
        CompiledEngineAudioLayer layer = _profile.Layers[index];
        bool available = index < _available.Length && _available[index];
        float gain = available ? _gain[index] : 0f;
        if (!float.IsFinite(gain) || gain < 0f) {
            gain = 0f;
        } else if (gain > 1f) {
            gain = 1f;
        }
        float pitch = _pitch[index];
        if (!float.IsFinite(pitch) || pitch <= 0f) {
            pitch = 1f;
        } else {
            pitch = Math.Clamp(pitch, MinPitchClamp, MaxPitchClamp);
        }
        bool audible = available && gain > 0f && gain >= layer.AudibleThreshold;
        return new EngineAudioLayerOutput(gain, pitch, audible, available);
    }

    /// <summary>推进一个音频控制块；<paramref name="dtSeconds"/> 必须是音频块的时间。</summary>
    public void Update(in EngineAudioFrame frame, float dtSeconds) {
        CombustionLoad01 = EngineAudioDerivation.CombustionLoad01(frame);
        OverrunLoad01 = EngineAudioDerivation.OverrunLoad01(frame, _profile.DragTorqueReferenceNm);
        ExhaustBrakeLoad01 =
            EngineAudioDerivation.ExhaustBrakeLoad01(frame, _profile.ExhaustBrakeReferenceNm);
        float shaftPower = EngineAudioDerivation.ShaftPowerW(frame);
        ShaftPowerW = float.IsFinite(shaftPower) ? shaftPower : 0f;

        // 熄火/停机（State = Off）的发动机没有任何燃烧噪声：曲轴可能还被车轮拖着转，但那是泵气与机械阻力，
        // 不是发动机的工作声。目标转速与负载都归零，让各层按自身响应时间淡出——不能继续把“怠速轰鸣”喂给声部。
        bool dead = frame.State == EngineOperatingState.Off;

        float targetRpm = !dead && frame.Rpm.IsAvailable ? frame.Rpm.Value : 0f;
        if (!float.IsFinite(targetRpm) || targetRpm < 0f) {
            targetRpm = 0f;
        }

        bool hasTimeStep = float.IsFinite(dtSeconds) && dtSeconds > 0f;
        bool snap = !_initialized;

        // 原版 FUN_005040c0：转速先按斜率（升 800 / 降 400 rpm/s）线性逼近目标，再乘 RpmScale（0.63）。
        if (snap) {
            _slewedRpm = targetRpm;
        } else if (hasTimeStep) {
            _slewedRpm = SlewTowards(
                _slewedRpm, targetRpm, _profile.RpmSlewUpPerSecond, _profile.RpmSlewDownPerSecond, dtSeconds);
        }

        float rpmUsed = _slewedRpm * _profile.RpmScale;
        if (!float.IsFinite(rpmUsed) || rpmUsed < 0f) {
            rpmUsed = 0f;
        }

        // 原版 FUN_00504180：负载目标取油门；制动 > 0.05 或目标低于当前时按释放速率下降，
        // 否则按加载速率上升（升 1.7/s、降 1.8/s）。
        float loadTarget;
        if (dead) {
            loadTarget = 0f;
        } else if (_profile.UseThrottleLoad && frame.Throttle01.IsAvailable) {
            loadTarget = Math.Clamp(frame.Throttle01.Value, 0f, 1f);
        } else {
            loadTarget = Math.Clamp(CombustionLoad01, 0f, 1f);
        }
        float brake01 = frame.ServiceBrake01.IsAvailable
            ? Math.Clamp(frame.ServiceBrake01.Value, 0f, 1f)
            : 0f;
        if (snap) {
            _slewedLoad = loadTarget;
        } else if (hasTimeStep) {
            bool releasing = brake01 > 0.05f || loadTarget < _slewedLoad;
            if (loadTarget < _slewedLoad) {
                _slewedLoad = MathF.Max(loadTarget, _slewedLoad - _profile.LoadSlewDownPerSecond * dtSeconds);
            } else if (!releasing) {
                _slewedLoad = MathF.Min(loadTarget, _slewedLoad + _profile.LoadSlewUpPerSecond * dtSeconds);
            }
        }
        if (!float.IsFinite(_slewedLoad) || _slewedLoad < 0f) {
            _slewedLoad = 0f;
        }

        float power = ComputeTargets(rpmUsed, _slewedLoad);
        float headroomScale = 1f;
        if (_profile.NormalizeLayerGains && power > 1f) {
            headroomScale = float.IsFinite(power) ? 1f / MathF.Sqrt(power) : 0f;
        }

        int layerCount = _profile.Layers.Count;
        for (int i = 0; i < layerCount; i++) {
            CompiledEngineAudioLayer layer = _profile.Layers[i];
            // 熄火（State = Off）时每一层都必须强制静音：Constant 增益层不随转速/负载变化，
            // 只把目标转速和负载归零无法让它淡出，否则熄火后仍有 0.33 的“底噪”在播放。
            float targetGain = dead ? 0f : _targetGain[i] * headroomScale;
            if (!float.IsFinite(targetGain) || targetGain < 0f) {
                targetGain = 0f;
            } else if (targetGain > 1f) {
                targetGain = 1f;
            }
            float targetPitch = _targetPitch[i];
            if (!float.IsFinite(targetPitch) || targetPitch <= 0f) {
                targetPitch = 1f;
            }

            float alpha = 0f;
            if (snap) {
                alpha = 1f;
            } else if (hasTimeStep) {
                float tau = layer.ResponseSeconds;
                if (float.IsFinite(tau) && tau > 0f) {
                    alpha = 1f - MathF.Exp(-dtSeconds / tau);
                    alpha = Math.Clamp(alpha, 0f, 1f);
                }
            }

            if (alpha >= 1f) {
                _gain[i] = targetGain;
                _pitch[i] = targetPitch;
            } else if (alpha > 0f) {
                _gain[i] += (targetGain - _gain[i]) * alpha;
                _pitch[i] += (targetPitch - _pitch[i]) * alpha;
            }

            if (!float.IsFinite(_gain[i]) || _gain[i] < 0f) {
                _gain[i] = targetGain;
            } else if (_gain[i] > 1f) {
                _gain[i] = 1f;
            }
            if (!float.IsFinite(_pitch[i]) || _pitch[i] <= 0f) {
                _pitch[i] = targetPitch;
            } else {
                _pitch[i] = Math.Clamp(_pitch[i], MinPitchClamp, MaxPitchClamp);
            }
        }

        _initialized = true;
    }

    /// <summary>
    /// 重生/传送/世界重置后推进：重置平滑状态，直接从当前状态建立基准（避免从旧转速缓慢扫频）。
    /// </summary>
    public void UpdateDiscontinuous(in EngineAudioFrame frame, float dtSeconds) {
        Reset();
        Update(frame, dtSeconds);
    }

    /// <summary>标记某层素材是否可用；不可用的层输出增益 0（播放层据此停止该声部）。</summary>
    public void SetLayerAvailable(int index, bool available) {
        if (index >= 0 && index < _available.Length) {
            _available[index] = available;
        }
    }

    public void Reset() {
        CombustionLoad01 = 0f;
        OverrunLoad01 = 0f;
        ExhaustBrakeLoad01 = 0f;
        ShaftPowerW = 0f;
        _slewedRpm = 0f;
        _slewedLoad = 0f;
        Array.Clear(_gain);
        Array.Clear(_pitch);
        Array.Clear(_targetGain);
        Array.Clear(_targetPitch);
        for (int i = 0; i < _pitch.Length; i++) {
            _pitch[i] = 1f;
        }
        _initialized = false;
    }

    /// <summary>计算每层目标增益（含覆盖、负载、等功率余量前）并返回可用层增益平方和。</summary>
    private float ComputeTargets(float rpm, float load) {
        int layerCount = _profile.Layers.Count;
        float power = 0f;
        for (int i = 0; i < layerCount; i++) {
            CompiledEngineAudioLayer layer = _profile.Layers[i];
            float coverage;
            switch (layer.GainMode) {
                case EngineAudioGainMode.Constant:
                    // 原版 low 层：全工况恒为 base（实测 0.330）。
                    coverage = 1f;
                    break;
                case EngineAudioGainMode.RpmFadeOut:
                    // 原版 idle 层：base × clamp(1 − rpm/max_rpm, 0, 1)。
                    coverage = layer.MaxRpm > 0f && float.IsFinite(layer.MaxRpm)
                        ? Math.Clamp(1f - rpm / layer.MaxRpm, 0f, 1f)
                        : 0f;
                    break;
                case EngineAudioGainMode.RpmLoadMix: {
                    // 原版 high/tick：base × clamp(w_rpm×clampx + w_load×load, 0, 1)。
                    float clampx = NormalizedWindow(layer, rpm);
                    float mix = layer.GainRpmWeight * clampx + layer.GainLoadWeight * load;
                    coverage = Math.Clamp(mix, 0f, 1f);
                    break;
                }
                case EngineAudioGainMode.Custom:
                    coverage = WindowCoverage(
                        layer.GainMinRpm, layer.GainMaxRpm, layer.GainEdgeFadeRpm, rpm);
                    break;
                default:
                    coverage = CoverageWeight(layer, rpm);
                    break;
            }

            float gain = EngineAudioDerivation.DbToLinear(layer.GainDb) * coverage;
            // 旧模式的额外负载项（RpmLoadMix 已把负载算进公式，避免二次施加）。
            float sensitivity = layer.GainMode == EngineAudioGainMode.RpmLoadMix
                ? 0f
                : (float.IsFinite(layer.LoadSensitivity)
                    ? Math.Clamp(layer.LoadSensitivity, 0f, 1f)
                    : 0f);
            if (sensitivity > 0f) {
                float floorDb = float.IsFinite(layer.LoadGainFloorDb)
                    ? Math.Clamp(layer.LoadGainFloorDb, -96f, 0f)
                    : 0f;
                float loadDb = floorDb * sensitivity * (1f - load);
                gain *= EngineAudioDerivation.DbToLinear(loadDb);
            }
            if (!float.IsFinite(gain) || gain < 0f) {
                gain = 0f;
            }

            float pitch = 1f;
            if (layer.PitchMode == EngineAudioPitchMode.RpmMapped) {
                float clampx = NormalizedWindow(layer, rpm);
                pitch = layer.MinPitch + (layer.MaxPitch - layer.MinPitch) * clampx;
            }
            // PitchMode=Natural：保持 1.0（原版 idle 层实测行为）。
            if (!float.IsFinite(pitch) || pitch <= 0f) {
                pitch = 1f;
            }

            _targetGain[i] = gain;
            _targetPitch[i] = pitch;
            if (i < _available.Length && _available[i]) {
                power += gain * gain;
            }
        }
        return power;
    }

    /// <summary>clamp((rpm − MinRpm)/(MaxRpm − MinRpm))；窗口无效时返回 0。</summary>
    private static float NormalizedWindow(CompiledEngineAudioLayer layer, float rpm) {
        float span = layer.MaxRpm - layer.MinRpm;
        if (!float.IsFinite(span) || span <= 0f) {
            return 0f;
        }
        return Math.Clamp((rpm - layer.MinRpm) / span, 0f, 1f);
    }

    /// <summary>线性斜率逼近（原版转速/负载的 slew 语义）；dt 无效时保持不变。</summary>
    private static float SlewTowards(float current, float target, float upRate, float downRate, float dt) {
        if (!float.IsFinite(current) || !float.IsFinite(target)) {
            return target;
        }
        if (!float.IsFinite(dt) || dt <= 0f) {
            return current;
        }
        if (target > current) {
            float rate = float.IsFinite(upRate) && upRate > 0f ? upRate : 0f;
            return MathF.Min(target, current + rate * dt);
        }
        if (target < current) {
            float rate = float.IsFinite(downRate) && downRate > 0f ? downRate : 0f;
            return MathF.Max(target, current - rate * dt);
        }
        return current;
    }

    private static float WindowCoverage(float minRpm, float maxRpm, float fadeRpm, float rpm) {
        float span = maxRpm - minRpm;
        if (!float.IsFinite(span) || span <= 0f) {
            return 0f;
        }
        float fade = float.IsFinite(fadeRpm) ? fadeRpm : 0f;
        if (fade > 0f) {
            float low = SmoothStep01((rpm - minRpm) / fade);
            float high = SmoothStep01((maxRpm - rpm) / fade);
            return low * high;
        }
        return rpm >= minRpm && rpm <= maxRpm ? 1f : 0f;
    }

    private static float CoverageWeight(CompiledEngineAudioLayer layer, float rpm) {
        return WindowCoverage(layer.MinRpm, layer.MaxRpm, layer.EdgeFadeRpm, rpm);
    }

    private static float SmoothStep01(float value) {
        if (!float.IsFinite(value)) {
            // 数值异常时按“区间外”处理，避免 NaN 传播到增益。
            return float.IsNaN(value) ? 0f : (value > 0f ? 1f : 0f);
        }
        if (value <= 0f) {
            return 0f;
        }
        if (value >= 1f) {
            return 1f;
        }
        return value * value * (3f - 2f * value);
    }
}
