using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using BusDriver.Core.Vfs;

namespace BusDriver.Core.Audio;

/// <summary>载波/开关频率的选择方式（VVVF 音频后端自用；物理模型可覆盖）。</summary>
public enum VvvfCarrierMode : byte {
    /// <summary>固定开关频率（<see cref="VvvfCarrierSettings.FixedHz"/>）。</summary>
    Fixed = 0,

    /// <summary>同步 PWM：载波 = <see cref="VvvfCarrierSettings.SyncPulseRatio"/> × 定子电气频率。</summary>
    Synchronous = 1,

    /// <summary>分段载波：按定子电气频率在 <see cref="VvvfCarrierSettings.Segmented"/> 的离散带之间切换（带滞回）。</summary>
    Segmented = 2,
}

/// <summary>分段载波的一个频段：电气频率 ≤ <see cref="MaxElectricalHz"/> 时使用 <see cref="CarrierHz"/>。</summary>
public sealed record VvvfCarrierSegment {
    /// <summary>该频段适用的最高定子电气频率（Hz，含）。最后一段通常给一个很大的值（99999）。</summary>
    public float MaxElectricalHz { get; init; } = 99999f;

    /// <summary>该频段使用的载波/开关频率（Hz）。</summary>
    public float CarrierHz { get; init; } = 4000f;
}

/// <summary>载波配置：模式 + 固定值/同步比/分段表 + 滞回与斜率限制。</summary>
public sealed record VvvfCarrierSettings {
    public VvvfCarrierMode Mode { get; init; } = VvvfCarrierMode.Fixed;

    public float FixedHz { get; init; } = 4000f;

    public float SyncPulseRatio { get; init; } = 15f;

    /// <summary>分段表（按 <see cref="VvvfCarrierSegment.MaxElectricalHz"/> 升序；不可变共享实例）。</summary>
    public IReadOnlyList<VvvfCarrierSegment> Segmented { get; init; } = VvvfAudioProfile.DefaultCarrierSegments;

    /// <summary>分段切换滞回宽度（Hz）：越过边界 ± 该值才切换，防止边界抖动。</summary>
    public float HysteresisHz { get; init; } = 4f;

    /// <summary>载波中心频率平滑斜率上限（Hz/s）。≤0 = 立即跳变。</summary>
    public float SlewHzPerSecond { get; init; } = 8000f;
}

/// <summary>
/// 电磁阶次族：围绕定子电气频率 <c>f_e</c> 的谐波族（order × f_e）+ 转差边带（f_e × (1 ± |slip|)）。
/// </summary>
public sealed record VvvfHarmonicSettings {
    /// <summary>电磁阶次（相对 f_e 的倍数；1 = 基波）。</summary>
    public IReadOnlyList<int> ElectromagneticOrders { get; init; } =
        VvvfAudioProfile.DefaultElectromagneticOrders;

    /// <summary>与 <see cref="ElectromagneticOrders"/> 一一对应的权重（合成时按总和归一化）。</summary>
    public IReadOnlyList<float> Weights { get; init; } = VvvfAudioProfile.DefaultElectromagneticWeights;

    /// <summary>转差边带的相对阶次（f_e × (1 ± |slip|) 的整数倍）。</summary>
    public IReadOnlyList<int> SlipSidebandOrders { get; init; } =
        VvvfAudioProfile.DefaultSlipSidebandOrders;

    /// <summary>转差边带族的总权重（与 <see cref="Weights"/> 同量级；每个边带按阶次数量均分）。</summary>
    public float SlipSidebandWeight { get; init; } = 0.18f;
}

/// <summary>载波频带：f_c ± k·f_e 的离散边带 + 围绕 f_c 的带限噪声。</summary>
public sealed record VvvfCarrierBandSettings {
    /// <summary>载波离散边带权重（含 f_c 本身与 ±1/±2 阶电气调制的边带）。</summary>
    public float SidebandWeight { get; init; } = 0.22f;

    /// <summary>载波周围带限噪声权重。</summary>
    public float NoiseWeight { get; init; } = 0.05f;

    /// <summary>带限噪声的噪声带宽（Hz；一阶低通截止，双边展宽约 2×）。</summary>
    public float NoiseBwHz { get; init; } = 1200f;
}

/// <summary>结构共振：由某个电磁阶次信号驱动的双二阶带通（biquad band-pass）。</summary>
public sealed record VvvfResonanceSettings {
    /// <summary>共振中心频率（Hz）。高于 0.45×Fs 的共振在合成器内禁用。</summary>
    public float FreqHz { get; init; } = 320f;

    /// <summary>品质因数 Q（越大越窄）。</summary>
    public float Q { get; init; } = 6f;

    /// <summary>共振增益（线性；0 = 关闭）。</summary>
    public float Gain { get; init; } = 0.18f;

    /// <summary>激励该共振的电磁阶次（相对 f_e 的倍数）。</summary>
    public int DriveOrder { get; init; } = 2;
}

/// <summary>宽带纹理：低速也能听到的磁致伸缩/风噪类低电平底噪。</summary>
public sealed record VvvfTextureSettings {
    /// <summary>纹理噪声一阶低通截止（Hz）。</summary>
    public float NoiseHz { get; init; } = 900f;

    /// <summary>纹理噪声增益（线性）。</summary>
    public float NoiseGain { get; init; } = 0.05f;
}

/// <summary>牵引/滑行/回收三种工况的增益与阶次/边带加权。</summary>
public sealed record VvvfTractionSettings {
    /// <summary>驱动（正扭矩）工况基础增益。</summary>
    public float DriveGain { get; init; } = 1f;

    /// <summary>滑行（无驱动无回收但有转速）工况基础增益。</summary>
    public float CoastGain { get; init; } = 0.55f;

    /// <summary>回收（负扭矩）工况基础增益。</summary>
    public float RegenGain { get; init; } = 0.8f;

    /// <summary>驱动时电磁阶次族的负载加权提升（1.0 = 满负载时阶次族幅度 +100%）。</summary>
    public float DriveOrderBoost { get; init; } = 1f;

    /// <summary>回收时转差边带与载波边带的加权倍数（1.3 = +30%）。</summary>
    public float RegenSidebandBoost { get; init; } = 1.3f;
}

/// <summary>零速行为：逆变器使能且励磁时，0 rpm 仍有低电平励磁嗡鸣。</summary>
public sealed record VvvfZeroSpeedSettings {
    /// <summary>励磁嗡鸣频率（Hz）。</summary>
    public float ExcitationHumHz { get; init; } = 90f;

    /// <summary>励磁嗡鸣增益（线性；low = 只是可听的存在感）。</summary>
    public float ExcitationHumGain { get; init; } = 0.04f;
}

/// <summary>输出级：软限幅拐点与硬限幅（峰值预算）。</summary>
public sealed record VvvfOutputSettings {
    /// <summary>软限幅 knee（以下线性）。</summary>
    public float SoftKnee { get; init; } = 0.55f;

    /// <summary>硬限幅（|sample| ≤ 该值；必须大于 <see cref="SoftKnee"/>）。</summary>
    public float HardLimit { get; init; } = 0.6f;
}

/// <summary>
/// VVVF / 异步电机声音后端的参数配置（纯数据 record-class，不含播放状态）。
///
/// <para><b>来源</b>：<see cref="VvvfAudioProfileLoader.Load"/> 从 VFS 的 <c>audio/vvvf.json</c>
/// （项目 <c>config/audio/vvvf.json</c> 是最低优先级 VFS 层）读取并校验；缺失/损坏/无 VFS 时
/// 回退 <see cref="Default"/> 并给出状态字符串，绝不抛异常。<see cref="Default"/> 与
/// <c>config/audio/vvvf.json</c> 的默认 schema 逐字段一致（由 <c>--vvvf-audio-tests</c> 校验）。</para>
///
/// <para><b>JSON schema（schema_version = 1，snake_case；未知键忽略）</b>：</para>
/// <code>
/// {
///   "schema_version": 1,
///   "carrier": {
///     "mode": "fixed" | "synchronous" | "segmented",  // 缺省 "fixed"
///     "fixed_hz": 4000,                                // 缺省 4000; (0, 20000]
///     "sync_pulse_ratio": 15,                          // 缺省 15; [2, 2000]
///     "segmented": [                                   // mode=segmented 时使用；按 max_electrical_hz 严格升序，
///       {"max_electrical_hz": 45,    "carrier_hz": 2000},  // 1..8 段；max_electrical_hz (0, 1e6]；
///       {"max_electrical_hz": 110,   "carrier_hz": 3200},  // carrier_hz (0, 20000]
///       {"max_electrical_hz": 99999, "carrier_hz": 5000}
///     ],
///     "hysteresis_hz": 4,                              // 缺省 4; [0, 100]
///     "slew_hz_per_second": 8000                       // 缺省 8000; [0, 1e6]；0 = 立即跳变
///   },
///   "harmonics": {
///     "electromagnetic_orders": [1, 2, 3, 6, 12],      // 1..16 个; 每个 [1, 64]
///     "weights": [0.5, 0.2, 0.12, 0.1, 0.08],          // 与 orders 等长; 每个 [0, 2]; 总和 &gt; 0（内部归一化）
///     "slip_sideband_orders": [1, 2],                  // 0..8 个; 每个 [1, 64]
///     "slip_sideband_weight": 0.18                     // 缺省 0.18; [0, 2]
///   },
///   "carrier_band": {
///     "sideband_weight": 0.22,                         // 缺省 0.22; [0, 2]
///     "noise_weight": 0.05,                            // 缺省 0.05; [0, 2]
///     "noise_bw_hz": 1200                              // 缺省 1200; (0, 20000]
///   },
///   "resonances": [                                    // 0..8 个
///     {"freq_hz": 320, "q": 6.0, "gain": 0.18, "drive_order": 2},   // freq (0,24000]; q [0.2,40]; gain [0,2]; order [1,64]
///     {"freq_hz": 780, "q": 8.0, "gain": 0.12, "drive_order": 6}
///   ],
///   "texture": {"noise_hz": 900, "noise_gain": 0.05},  // noise_hz (0,20000]; noise_gain [0,1]
///   "traction": {
///     "drive_gain": 1.0, "coast_gain": 0.55, "regen_gain": 0.8,   // 每个 [0,4]
///     "drive_order_boost": 1.0, "regen_sideband_boost": 1.3       // 每个 [0,4]
///   },
///   "zero_speed": {"excitation_hum_hz": 90, "excitation_hum_gain": 0.04}, // (0,20000]; [0,1]
///   "output": {"soft_knee": 0.55, "hard_limit": 0.6}   // 0 &lt; knee &lt; hard ≤ 1
/// }
/// </code>
///
/// <para><b>非法输入</b>：<c>schema_version</c> 缺失/非 1、类型错误、数值非有限或越界、orders 与 weights
/// 长度不一致、分段表非升序、knee ≥ hard 等均抛 <see cref="FormatException"/>（含 JSON 路径）；
/// <see cref="VvvfAudioProfileLoader"/> 捕获后回退 <see cref="Default"/> 并返回
/// <see cref="VvvfAudioProfileLoadStatus.InvalidFallback"/>。</para>
/// </summary>
public sealed record VvvfAudioProfile {
    public int SchemaVersion { get; init; } = 1;

    public VvvfCarrierSettings Carrier { get; init; } = new();

    public VvvfHarmonicSettings Harmonics { get; init; } = new();

    public VvvfCarrierBandSettings CarrierBand { get; init; } = new();

    public IReadOnlyList<VvvfResonanceSettings> Resonances { get; init; } = DefaultResonances;

    public VvvfTextureSettings Texture { get; init; } = new();

    public VvvfTractionSettings Traction { get; init; } = new();

    public VvvfZeroSpeedSettings ZeroSpeed { get; init; } = new();

    public VvvfOutputSettings Output { get; init; } = new();

    internal static readonly IReadOnlyList<int> DefaultElectromagneticOrders = Array.AsReadOnly(new[] { 1, 2, 3, 6, 12 });
    internal static readonly IReadOnlyList<float> DefaultElectromagneticWeights = Array.AsReadOnly(new[] { 0.50f, 0.20f, 0.12f, 0.10f, 0.08f });
    internal static readonly IReadOnlyList<int> DefaultSlipSidebandOrders = Array.AsReadOnly(new[] { 1, 2 });
    internal static readonly IReadOnlyList<VvvfCarrierSegment> DefaultCarrierSegments = Array.AsReadOnly(new[] {
        new VvvfCarrierSegment { MaxElectricalHz = 45f, CarrierHz = 2000f },
        new VvvfCarrierSegment { MaxElectricalHz = 110f, CarrierHz = 3200f },
        new VvvfCarrierSegment { MaxElectricalHz = 99999f, CarrierHz = 5000f },
    });
    internal static readonly IReadOnlyList<VvvfResonanceSettings> DefaultResonances = Array.AsReadOnly(new[] {
        new VvvfResonanceSettings { FreqHz = 320f, Q = 6f, Gain = 0.18f, DriveOrder = 2 },
        new VvvfResonanceSettings { FreqHz = 780f, Q = 8f, Gain = 0.12f, DriveOrder = 6 },
    });

    /// <summary>内置默认配置（与 <c>config/audio/vvvf.json</c> 一致；共享不可变实例）。</summary>
    public static VvvfAudioProfile Default { get; } = new();
}

/// <summary>VFS 配置加载状态。</summary>
public enum VvvfAudioProfileLoadStatus : byte {
    /// <summary>从 VFS 的 <c>audio/vvvf.json</c> 成功加载并通过校验。</summary>
    LoadedFromVfs = 0,

    /// <summary>VFS 中没有该文件，使用 <see cref="VvvfAudioProfile.Default"/>。</summary>
    BuiltInDefault = 1,

    /// <summary>文件存在但 JSON/校验失败（或读取异常），回退默认并记录原因。</summary>
    InvalidFallback = 2,

    /// <summary>没有挂载 VFS（null 或 <see cref="NullVfs"/>），使用默认配置且不尝试打开文件。</summary>
    NoVfs = 3,
}

/// <summary>
/// <see cref="VvvfAudioProfile"/> 的 VFS 加载入口。只用 <see cref="IVirtualFileSystem"/>，
/// 不直接访问文件系统、不引用 Godot；任何缺失/损坏/权限问题都不抛异常。
/// </summary>
public static class VvvfAudioProfileLoader {
    /// <summary>VVVF 音频配置在 VFS 中的默认路径（项目 <c>config/audio/vvvf.json</c> 可覆盖）。</summary>
    public const string DefaultVfsPath = "audio/vvvf.json";

    /// <summary>配置读取上限；超过按无效回退，避免损坏文件拖垮启动。</summary>
    public const int MaxProfileBytes = 256 * 1024;

    /// <summary>
    /// 从 <paramref name="vfs"/> 的默认路径（<see cref="DefaultVfsPath"/>）读取并校验配置；
    /// 失败回退 <see cref="VvvfAudioProfile.Default"/>。
    /// <paramref name="status"/> 是人类可读的一次性诊断（包含状态与原因）。
    /// </summary>
    public static VvvfAudioProfile Load(IVirtualFileSystem? vfs, out string status) =>
        Load(vfs, DefaultVfsPath, out status);

    /// <summary>
    /// 从 <paramref name="vfs"/> 的指定路径读取并校验配置；失败回退
    /// <see cref="VvvfAudioProfile.Default"/>（<paramref name="path"/> 为 null/空 → 默认路径）。
    /// </summary>
    public static VvvfAudioProfile Load(
        IVirtualFileSystem? vfs,
        string path,
        out string status) {
        VvvfAudioProfile profile = Load(vfs, path, out VvvfAudioProfileLoadStatus loadStatus, out string message);
        status = $"{loadStatus}: {message}";
        return profile;
    }

    /// <summary>同 <see cref="Load"/>，但返回结构化状态与消息（便于测试与调试面板）。</summary>
    public static VvvfAudioProfile Load(
        IVirtualFileSystem? vfs,
        string path,
        out VvvfAudioProfileLoadStatus loadStatus,
        out string message) {
        string vfsPath = NormalizePath(path);
        if (vfs == null || ReferenceEquals(vfs, NullVfs.Instance)) {
            loadStatus = VvvfAudioProfileLoadStatus.NoVfs;
            message = $"no VFS mounted; using built-in default VVVF audio profile (path '{vfsPath}' not read)";
            return VvvfAudioProfile.Default;
        }

        try {
            if (!vfs.Exists(vfsPath)) {
                loadStatus = VvvfAudioProfileLoadStatus.BuiltInDefault;
                message = $"'{vfsPath}' not found in VFS; using built-in default VVVF audio profile";
                return VvvfAudioProfile.Default;
            }

            string json = ReadText(vfs, vfsPath);
            VvvfAudioProfile profile = VvvfAudioProfileJsonParser.Parse(json);
            loadStatus = VvvfAudioProfileLoadStatus.LoadedFromVfs;
            message = $"loaded '{vfsPath}' (schema_version {profile.SchemaVersion}, carrier mode {profile.Carrier.Mode})";
            return profile;
        } catch (FormatException exception) {
            loadStatus = VvvfAudioProfileLoadStatus.InvalidFallback;
            message = $"invalid '{vfsPath}': {exception.Message}; using built-in default VVVF audio profile";
            return VvvfAudioProfile.Default;
        } catch (Exception exception) {
            loadStatus = VvvfAudioProfileLoadStatus.InvalidFallback;
            message = $"failed to read '{vfsPath}': {exception.GetType().Name}: {exception.Message}; "
                      + "using built-in default VVVF audio profile";
            return VvvfAudioProfile.Default;
        }
    }

    private static string NormalizePath(string? path) {
        string trimmed = string.IsNullOrWhiteSpace(path) ? DefaultVfsPath : path!.Trim();
        return trimmed.Replace('\\', '/').TrimStart('/');
    }

    private static string ReadText(IVirtualFileSystem vfs, string vfsPath) {
        using Stream stream = vfs.OpenRead(vfsPath);
        using var memory = new MemoryStream();
        byte[] buffer = new byte[8192];
        int total = 0;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0) {
            total += read;
            if (total > MaxProfileBytes) {
                throw new FormatException($"'{vfsPath}' exceeds the {MaxProfileBytes} byte read limit");
            }
            memory.Write(buffer, 0, read);
        }
        string json = Encoding.UTF8.GetString(memory.GetBuffer(), 0, (int)memory.Length);
        if (json.Length > 0 && json[0] == '\uFEFF') {
            json = json[1..];
        }
        return json;
    }
}

/// <summary>
/// <c>audio/vvvf.json</c> 的解析/校验（schema 见 <see cref="VvvfAudioProfile"/>）。
/// 失败抛 <see cref="FormatException"/>（消息带 JSON 路径），由 loader 统一回退。
/// </summary>
internal static class VvvfAudioProfileJsonParser {
    private const int MaxSegments = 8;
    private const int MaxResonances = 8;
    private const int MaxOrders = 16;
    private const int MaxSlipOrders = 8;

    public static VvvfAudioProfile Parse(string jsonText) {
        if (string.IsNullOrWhiteSpace(jsonText)) {
            throw Error("$", "audio/vvvf.json content is empty");
        }

        JsonDocument document;
        try {
            document = JsonDocument.Parse(jsonText, new JsonDocumentOptions {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
        } catch (JsonException exception) {
            throw new FormatException($"$: invalid JSON: {exception.Message}");
        }

        using (document) {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) {
                throw Error("$", "root must be a JSON object");
            }

            if (!root.TryGetProperty("schema_version", out JsonElement schemaElement)) {
                throw Error("$.schema_version", "is required and must be 1");
            }
            int schemaVersion = ReadInt(schemaElement, "$.schema_version", 1, int.MaxValue);
            if (schemaVersion != 1) {
                throw Error("$.schema_version", $"unsupported schema version {schemaVersion} (expected 1)");
            }

            VvvfCarrierSettings carrier = ParseCarrier(root);
            VvvfHarmonicSettings harmonics = ParseHarmonics(root);
            VvvfCarrierBandSettings carrierBand = ParseCarrierBand(root);
            IReadOnlyList<VvvfResonanceSettings> resonances = ParseResonances(root);
            VvvfTextureSettings texture = ParseTexture(root);
            VvvfTractionSettings traction = ParseTraction(root);
            VvvfZeroSpeedSettings zeroSpeed = ParseZeroSpeed(root);
            VvvfOutputSettings output = ParseOutput(root);

            return new VvvfAudioProfile {
                SchemaVersion = schemaVersion,
                Carrier = carrier,
                Harmonics = harmonics,
                CarrierBand = carrierBand,
                Resonances = resonances,
                Texture = texture,
                Traction = traction,
                ZeroSpeed = zeroSpeed,
                Output = output,
            };
        }
    }

    private static VvvfCarrierSettings ParseCarrier(JsonElement root) {
        VvvfCarrierSettings defaults = new();
        if (!TryOptionalObject(root, "carrier", "$.carrier", out JsonElement carrier)) {
            return defaults;
        }

        VvvfCarrierMode mode = defaults.Mode;
        if (carrier.TryGetProperty("mode", out JsonElement modeElement)) {
            mode = ReadMode(modeElement, "$.carrier.mode");
        }

        float fixedHz = ReadOptionalFloat(carrier, "fixed_hz", 4000f, "$.carrier", 0.0001f, 20000f, defaults.FixedHz);
        float ratio = ReadOptionalFloat(carrier, "sync_pulse_ratio", 15f, "$.carrier", 2f, 2000f, defaults.SyncPulseRatio);
        float hysteresis = ReadOptionalFloat(carrier, "hysteresis_hz", 4f, "$.carrier", 0f, 100f, defaults.HysteresisHz);
        float slew = ReadOptionalFloat(carrier, "slew_hz_per_second", 8000f, "$.carrier", 0f, 1_000_000f, defaults.SlewHzPerSecond);
        IReadOnlyList<VvvfCarrierSegment> segments = ParseSegments(carrier, defaults.Segmented);

        return new VvvfCarrierSettings {
            Mode = mode,
            FixedHz = fixedHz,
            SyncPulseRatio = ratio,
            Segmented = segments,
            HysteresisHz = hysteresis,
            SlewHzPerSecond = slew,
        };
    }

    private static IReadOnlyList<VvvfCarrierSegment> ParseSegments(
        JsonElement carrier,
        IReadOnlyList<VvvfCarrierSegment> defaults) {
        if (!carrier.TryGetProperty("segmented", out JsonElement array)) {
            return defaults;
        }
        if (array.ValueKind != JsonValueKind.Array) {
            throw Error("$.carrier.segmented", "must be an array of carrier segments");
        }
        int count = array.GetArrayLength();
        if (count == 0 || count > MaxSegments) {
            throw Error("$.carrier.segmented", $"must contain 1..{MaxSegments} segments (got {count})");
        }

        var segments = new VvvfCarrierSegment[count];
        float previousEdge = 0f;
        int index = 0;
        foreach (JsonElement element in array.EnumerateArray()) {
            string path = $"$.carrier.segmented[{index}]";
            if (element.ValueKind != JsonValueKind.Object) {
                throw Error(path, "must be a JSON object");
            }
            float edge = ReadRequiredFloat(element, "max_electrical_hz", path, 0.0001f, 1_000_000f);
            float carrierHz = ReadRequiredFloat(element, "carrier_hz", path, 0.0001f, 20000f);
            if (index > 0 && edge <= previousEdge) {
                throw Error(path + ".max_electrical_hz",
                    $"must be strictly ascending (previous segment ends at {previousEdge})");
            }
            previousEdge = edge;
            segments[index] = new VvvfCarrierSegment { MaxElectricalHz = edge, CarrierHz = carrierHz };
            index++;
        }
        return Array.AsReadOnly(segments);
    }

    private static VvvfHarmonicSettings ParseHarmonics(JsonElement root) {
        VvvfHarmonicSettings defaults = new();
        if (!TryOptionalObject(root, "harmonics", "$.harmonics", out JsonElement harmonics)) {
            return defaults;
        }

        IReadOnlyList<int> orders = ParseOrders(
            harmonics, "electromagnetic_orders", "$.harmonics", 1, 64, MaxOrders, defaults.ElectromagneticOrders,
            required: true);
        IReadOnlyList<float> weights = ParseWeights(harmonics, orders.Count, defaults.Weights);
        IReadOnlyList<int> slipOrders = ParseOrders(
            harmonics, "slip_sideband_orders", "$.harmonics", 1, 64, MaxSlipOrders, defaults.SlipSidebandOrders,
            required: false);
        float slipWeight = ReadOptionalFloat(
            harmonics, "slip_sideband_weight", 0.18f, "$.harmonics", 0f, 2f, defaults.SlipSidebandWeight);

        return new VvvfHarmonicSettings {
            ElectromagneticOrders = orders,
            Weights = weights,
            SlipSidebandOrders = slipOrders,
            SlipSidebandWeight = slipWeight,
        };
    }

    private static IReadOnlyList<int> ParseOrders(
        JsonElement parent,
        string name,
        string path,
        int min,
        int max,
        int maxCount,
        IReadOnlyList<int> defaults,
        bool required) {
        if (!parent.TryGetProperty(name, out JsonElement array)) {
            if (required && defaults.Count == 0) {
                throw Error($"{path}.{name}", "is required");
            }
            return defaults;
        }
        if (array.ValueKind != JsonValueKind.Array) {
            throw Error($"{path}.{name}", "must be an array of positive integers");
        }
        int count = array.GetArrayLength();
        if (count > maxCount) {
            throw Error($"{path}.{name}", $"must contain at most {maxCount} entries (got {count})");
        }

        var values = new int[count];
        int index = 0;
        foreach (JsonElement element in array.EnumerateArray()) {
            values[index] = ReadInt(element, $"{path}.{name}[{index}]", min, max);
            index++;
        }
        return Array.AsReadOnly(values);
    }

    private static IReadOnlyList<float> ParseWeights(
        JsonElement harmonics,
        int expectedCount,
        IReadOnlyList<float> defaults) {
        if (!harmonics.TryGetProperty("weights", out JsonElement array)) {
            return defaults;
        }
        if (array.ValueKind != JsonValueKind.Array) {
            throw Error("$.harmonics.weights", "must be an array of numbers");
        }
        int count = array.GetArrayLength();
        if (count != expectedCount) {
            throw Error("$.harmonics.weights",
                $"must have the same length as electromagnetic_orders ({expectedCount}), got {count}");
        }

        var weights = new float[count];
        float sum = 0f;
        int index = 0;
        foreach (JsonElement element in array.EnumerateArray()) {
            float value = ReadFloat(element, $"$.harmonics.weights[{index}]", 0f, 2f);
            weights[index] = value;
            sum += value;
            index++;
        }
        if (!(sum > 0f)) {
            throw Error("$.harmonics.weights", "weights must not all be zero");
        }
        return Array.AsReadOnly(weights);
    }

    private static VvvfCarrierBandSettings ParseCarrierBand(JsonElement root) {
        VvvfCarrierBandSettings defaults = new();
        if (!TryOptionalObject(root, "carrier_band", "$.carrier_band", out JsonElement band)) {
            return defaults;
        }
        return new VvvfCarrierBandSettings {
            SidebandWeight = ReadOptionalFloat(
                band, "sideband_weight", 0.22f, "$.carrier_band", 0f, 2f, defaults.SidebandWeight),
            NoiseWeight = ReadOptionalFloat(
                band, "noise_weight", 0.05f, "$.carrier_band", 0f, 2f, defaults.NoiseWeight),
            NoiseBwHz = ReadOptionalFloat(
                band, "noise_bw_hz", 1200f, "$.carrier_band", 0.0001f, 20000f, defaults.NoiseBwHz),
        };
    }

    private static IReadOnlyList<VvvfResonanceSettings> ParseResonances(JsonElement root) {
        if (!root.TryGetProperty("resonances", out JsonElement array)) {
            return VvvfAudioProfile.DefaultResonances;
        }
        if (array.ValueKind != JsonValueKind.Array) {
            throw Error("$.resonances", "must be an array of resonance objects");
        }
        int count = array.GetArrayLength();
        if (count > MaxResonances) {
            throw Error("$.resonances", $"must contain at most {MaxResonances} entries (got {count})");
        }

        var resonances = new VvvfResonanceSettings[count];
        int index = 0;
        foreach (JsonElement element in array.EnumerateArray()) {
            string path = $"$.resonances[{index}]";
            if (element.ValueKind != JsonValueKind.Object) {
                throw Error(path, "must be a JSON object");
            }
            resonances[index] = new VvvfResonanceSettings {
                FreqHz = ReadRequiredFloat(element, "freq_hz", path, 0.0001f, 24000f),
                Q = ReadOptionalFloat(element, "q", 6f, path, 0.2f, 40f, 6f),
                Gain = ReadOptionalFloat(element, "gain", 0.18f, path, 0f, 2f, 0.18f),
                DriveOrder = ReadOptionalInt(element, "drive_order", 2, path, 1, 64, 2),
            };
            index++;
        }
        return Array.AsReadOnly(resonances);
    }

    private static VvvfTextureSettings ParseTexture(JsonElement root) {
        VvvfTextureSettings defaults = new();
        if (!TryOptionalObject(root, "texture", "$.texture", out JsonElement texture)) {
            return defaults;
        }
        return new VvvfTextureSettings {
            NoiseHz = ReadOptionalFloat(
                texture, "noise_hz", 900f, "$.texture", 0.0001f, 20000f, defaults.NoiseHz),
            NoiseGain = ReadOptionalFloat(
                texture, "noise_gain", 0.05f, "$.texture", 0f, 1f, defaults.NoiseGain),
        };
    }

    private static VvvfTractionSettings ParseTraction(JsonElement root) {
        VvvfTractionSettings defaults = new();
        if (!TryOptionalObject(root, "traction", "$.traction", out JsonElement traction)) {
            return defaults;
        }
        return new VvvfTractionSettings {
            DriveGain = ReadOptionalFloat(traction, "drive_gain", 1f, "$.traction", 0f, 4f, defaults.DriveGain),
            CoastGain = ReadOptionalFloat(traction, "coast_gain", 0.55f, "$.traction", 0f, 4f, defaults.CoastGain),
            RegenGain = ReadOptionalFloat(traction, "regen_gain", 0.8f, "$.traction", 0f, 4f, defaults.RegenGain),
            DriveOrderBoost = ReadOptionalFloat(
                traction, "drive_order_boost", 1f, "$.traction", 0f, 4f, defaults.DriveOrderBoost),
            RegenSidebandBoost = ReadOptionalFloat(
                traction, "regen_sideband_boost", 1.3f, "$.traction", 0f, 4f, defaults.RegenSidebandBoost),
        };
    }

    private static VvvfZeroSpeedSettings ParseZeroSpeed(JsonElement root) {
        VvvfZeroSpeedSettings defaults = new();
        if (!TryOptionalObject(root, "zero_speed", "$.zero_speed", out JsonElement zeroSpeed)) {
            return defaults;
        }
        return new VvvfZeroSpeedSettings {
            ExcitationHumHz = ReadOptionalFloat(
                zeroSpeed, "excitation_hum_hz", 90f, "$.zero_speed", 0.0001f, 20000f, defaults.ExcitationHumHz),
            ExcitationHumGain = ReadOptionalFloat(
                zeroSpeed, "excitation_hum_gain", 0.04f, "$.zero_speed", 0f, 1f, defaults.ExcitationHumGain),
        };
    }

    private static VvvfOutputSettings ParseOutput(JsonElement root) {
        VvvfOutputSettings defaults = new();
        if (!TryOptionalObject(root, "output", "$.output", out JsonElement output)) {
            return defaults;
        }
        float knee = ReadOptionalFloat(output, "soft_knee", 0.55f, "$.output", 0.0001f, 0.95f, defaults.SoftKnee);
        float hard = ReadOptionalFloat(output, "hard_limit", 0.6f, "$.output", 0.0001f, 1f, defaults.HardLimit);
        if (hard <= knee) {
            throw Error("$.output.hard_limit", $"must be greater than soft_knee ({knee}); got {hard}");
        }
        return new VvvfOutputSettings { SoftKnee = knee, HardLimit = hard };
    }

    // ---------------------------------------------------------------------------------------------
    // JSON helpers: strict finite numbers, explicit ranges and JSON paths in every error message.
    // ---------------------------------------------------------------------------------------------

    private static bool TryOptionalObject(
        JsonElement parent,
        string name,
        string path,
        out JsonElement value) {
        if (!parent.TryGetProperty(name, out value)) {
            return false;
        }
        if (value.ValueKind != JsonValueKind.Object) {
            throw Error(path, "must be a JSON object");
        }
        return true;
    }

    private static VvvfCarrierMode ReadMode(JsonElement element, string path) {
        if (element.ValueKind != JsonValueKind.String) {
            throw Error(path, "must be one of \"fixed\", \"synchronous\" or \"segmented\"");
        }
        string text = (element.GetString() ?? "").Trim();
        if (text.Equals("fixed", StringComparison.OrdinalIgnoreCase)) {
            return VvvfCarrierMode.Fixed;
        }
        if (text.Equals("synchronous", StringComparison.OrdinalIgnoreCase)) {
            return VvvfCarrierMode.Synchronous;
        }
        if (text.Equals("segmented", StringComparison.OrdinalIgnoreCase)) {
            return VvvfCarrierMode.Segmented;
        }
        throw Error(path, $"unknown carrier mode '{text}' (expected \"fixed\", \"synchronous\" or \"segmented\")");
    }

    private static float ReadRequiredFloat(
        JsonElement parent,
        string name,
        string path,
        float min,
        float max) {
        if (!parent.TryGetProperty(name, out JsonElement element)) {
            throw Error($"{path}.{name}", "is required");
        }
        return ReadFloat(element, $"{path}.{name}", min, max);
    }

    private static float ReadOptionalFloat(
        JsonElement parent,
        string name,
        float fallback,
        string path,
        float min,
        float max,
        float defaultValue) {
        if (!parent.TryGetProperty(name, out JsonElement element)) {
            return defaultValue;
        }
        _ = fallback;
        return ReadFloat(element, $"{path}.{name}", min, max);
    }

    private static int ReadOptionalInt(
        JsonElement parent,
        string name,
        int fallback,
        string path,
        int min,
        int max,
        int defaultValue) {
        if (!parent.TryGetProperty(name, out JsonElement element)) {
            return defaultValue;
        }
        _ = fallback;
        return ReadInt(element, $"{path}.{name}", min, max);
    }    private static float ReadFloat(JsonElement element, string path, float min, float max) {
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetDouble(out double value)) {
            throw Error(path, "must be a finite JSON number");
        }
        float result = (float)value;
        if (!float.IsFinite(result)) {
            throw Error(path, "must be a finite number");
        }
        if (result < min || result > max) {
            throw Error(path, FormattableString.Invariant(
                $"must be in [{min}, {max}], got {result.ToString("G9", CultureInfo.InvariantCulture)}"));
        }
        return result;
    }

    private static int ReadInt(JsonElement element, string path, int min, int max) {
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out int value)) {
            throw Error(path, "must be a JSON integer");
        }
        if (value < min || value > max) {
            throw Error(path, $"must be in [{min}, {max}], got {value}");
        }
        return value;
    }

    private static FormatException Error(string path, string message) =>
        new($"{path}: {message}");
}
