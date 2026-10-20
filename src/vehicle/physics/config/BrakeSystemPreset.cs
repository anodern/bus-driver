using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// 气压（空气）制动系统参数：储气筒压力、踏板→压力动态、前后轴分配与弹簧驻车制动。
///
/// <para><b>物理依据</b>：重型商用车脚刹不是直接给轮端扭矩，而是给制动气室一个“压力命令(bar)”。
/// 踏板行程 → 双回路制动阀 → 各轴继动阀 → 气室推杆 → 凸轮/盘式制动器。
/// 因此有 3 个明显特征：①压力建立/释放有速率（apply/release rate）；②储气筒压力有限，
/// 连续点刹会消耗压缩空气、由发动机带动的空压机缓慢补充（compressor rate）；
/// ③气压不足时低压警告灯亮，且弹簧驻车制动（spring brake）因失压而自动抱死——这就是
/// “缺压保持制动”的安全设计（fail-safe）。</para>
///
/// <para><b>调参入口</b>：<see cref="MaxServicePressureBar"/>（全踏板压力）、
/// <see cref="ApplyRateBarPerSecond"/> / <see cref="ReleaseRateBarPerSecond"/>（制动滞后手感）、
/// <see cref="FrontBrakeShare"/>（前后轴分配）、<see cref="LoadSensingProportioning"/>
/// （载荷感知比例阀：后轴压力随实际载荷变化）、<see cref="ParkingBrakeReleasePressureBar"/>
/// （弹簧制动解除所需气压）。</para>
/// </summary>
[GlobalClass]
public partial class BrakeSystemPreset : Resource {
    /// <summary>true = 气压制动（踏板是压力命令）；false = 旧式直接扭矩（兼容/街机模式）。</summary>
    [Export] public bool AirBrakes = true;

    /// <summary>储气筒额定压力 (bar)。商用车通常 8–10 bar。</summary>
    [Export] public float NominalPressureBar = 8.0f;

    /// <summary>全踏板时的最大制动管路压力 (bar)。
    /// 6.5–8 bar 对应重型车“全制动”；压力越大越容易抱死，ABS 才有用武之地。</summary>
    [Export] public float MaxServicePressureBar = 7.5f;

    /// <summary>踩下踏板时的压力建立速率 (bar/s)。14 bar/s ≈ 0.5 s 建立全压力。</summary>
    [Export] public float ApplyRateBarPerSecond = 14f;

    /// <summary>松开踏板时的压力释放速率 (bar/s)。释放比建立略慢，符合继动阀/气室回位特性。</summary>
    [Export] public float ReleaseRateBarPerSecond = 9f;

    /// <summary>空压机补充储气筒的速率 (bar/s)。0.3–0.6 对应正常行驶时约 1 bar/2–3 s。</summary>
    [Export] public float CompressorRateBarPerSecond = 0.4f;

    /// <summary>低压报警阈值 (bar)。低于此值 Aids.LowPressureWarning = true。</summary>
    [Export] public float MinimumWarningPressureBar = 4.5f;

    /// <summary>解除弹簧驻车制动所需压力 (bar)。低于此值弹簧制动自动抱死。</summary>
    [Export] public float ParkingBrakeReleasePressureBar = 5.0f;

    /// <summary>前轴在额定载荷下的制动力分配比例（0.5 = 前后各半）。
    /// 城市客车前轴静载约 40%–45%，但制动时载荷前移，故取 0.55–0.65。</summary>
    [Export(PropertyHint.Range, "0,1,0.01")] public float FrontBrakeShare = 0.6f;

    /// <summary>启用载荷感知比例阀：制动压力按各轴实际载荷比例分配（后轴减载时自动少给后轮压力）。</summary>
    [Export] public bool LoadSensingProportioning = true;

    /// <summary>载荷感知强度 [0..1]：0 = 纯固定比例，1 = 完全按瞬时轴荷分配。0.3–0.6 较稳。</summary>
    [Export(PropertyHint.Range, "0,1,0.01")] public float LoadSensingStrength = 0.45f;

    /// <summary>建压时每 1 bar 管路压力消耗的储气筒压力 (bar/bar)。
    /// 连续多次制动会逐渐消耗储气筒，配合空压机补充形成真实的气压管理。</summary>
    [Export] public float ReservoirConsumptionPerBar = 0.12f;

    /// <summary>储气筒压力低于多少 bar 时，实际可用的制动压力开始被限制（安全余量）。</summary>
    [Export] public float ServicePressureSafetyMarginBar = 0.5f;

    /// <summary>弹簧驻车制动从完全释放到完全抱死所需时间 (s)。</summary>
    [Export] public float SpringBrakeApplySeconds = 0.6f;

    /// <summary>弹簧驻车制动从抱死到完全释放所需时间 (s)（需要先充气）。</summary>
    [Export] public float SpringBrakeReleaseSeconds = 0.5f;

    /// <summary>继动阀/挂车制动管路的响应时间常数 (s)，预留给挂车与 ABS 继动阀建模。</summary>
    [Export] public float RelayValveLagSeconds = 0.05f;
}
