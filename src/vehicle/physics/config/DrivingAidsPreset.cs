using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// 电子驾驶辅助与辅助制动配置：ABS、ASR（驱动防滑）、可选 ESC（车身稳定）、发动机排气制动、
/// 多挡缓速器。每个辅助都能单独关闭，全部关闭时车辆回到“纯机械”行为，便于对比/训练。
///
/// <para><b>物理依据</b>：重型车 ABS 是逐轮调节制动压力，把纵向滑移率控制在轮胎纵向力峰值附近
/// （干沥青约 10%–15%）；ASR 通过削减发动机扭矩/对空转驱动轮施加制动来限制驱动滑移；
/// 缓速器（液力/电涡流）在传动系上产生与车速相关的制动力矩，车速越低效果越弱。</para>
///
/// <para><b>调参入口</b>：<see cref="AbsSlipTarget"/>（ABS 目标滑移率）、
/// <see cref="AbsApplyRatePerSecond"/> / <see cref="AbsReleaseRatePerSecond"/>（阀的加压/卸压速度）、
/// <see cref="AbsMinSpeedMs"/> 与 <see cref="AbsLowSpeedHandoffSeconds"/>（低速退出速度与回压时间——
/// 回压太急会让服务制动在"快停下"时减速度阶跃、车头猛点）、
/// <see cref="TractionSlipTarget"/> / <see cref="TractionTorqueCut"/>（ASR 介入点与削扭比例）、
/// <see cref="RetarderMaxTorque"/> / <see cref="RetarderLevels"/>（缓速器强度与挡数）。</para>
/// </summary>
[GlobalClass]
public partial class DrivingAidsPreset : Resource {
    [ExportGroup("ABS")]
    /// <summary>防抱死制动：逐轮把制动压力调在目标滑移率附近。</summary>
    [Export] public bool AbsEnabled = true;

    /// <summary>ABS 目标纵向滑移率。干沥青轮胎纵向力峰值约在 0.10–0.15。</summary>
    [Export(PropertyHint.Range, "0.03,0.3,0.005")] public float AbsSlipTarget = 0.12f;

    /// <summary>目标滑移率两侧的滞回带（防止阀在阈值附近高频抖动）。</summary>
    [Export(PropertyHint.Range, "0.01,0.15,0.005")] public float AbsSlipHysteresis = 0.04f;

    /// <summary>ABS 阀循环频率 (Hz)，仅用于遥测/调试；实际加压/卸压由下面两个速率决定。</summary>
    [Export] public float AbsCycleRateHz = 12f;

    /// <summary>
    /// ABS 卸压速率（每秒把制动压力系数减小多少）。抱死时压力下降要快（20–40/s），
    /// 否则车轮来不及恢复转动。
    /// </summary>
    [Export] public float AbsReleaseRatePerSecond = 28f;

    /// <summary>ABS 加压速率（每秒恢复多少压力系数）。5–10/s 模拟柱塞泵/阀的缓慢回压。</summary>
    [Export] public float AbsApplyRatePerSecond = 7f;

    /// <summary>ABS 保压阶段允许的最小压力系数，避免完全失去制动力。</summary>
    [Export(PropertyHint.Range, "0,0.5,0.01")] public float AbsMinPressureFraction = 0.05f;

    /// <summary>ABS 生效的最低车速 (m/s)。低速时轮速信号/滑移率不可靠，不再做滑移率调节。</summary>
    [Export] public float AbsMinSpeedMs = 2.0f;

    /// <summary>
    /// 低于 <see cref="AbsMinSpeedMs"/> 后，把 ABS 保持的压力系数恢复到驾驶员全压所用的时间 (s)。
    ///
    /// <para><b>为什么不能瞬间放开</b>：ABS 在低速段一直在卸压保滑移，若在 2 m/s 处一步恢复全压，
    /// 制动力/减速度会阶跃上升（实测 40 km/h 全踩从 ~2 m/s² 跳到 ~7.5 m/s²），车身俯仰随之
    /// "像急刹一样"猛地下沉——这是"用 S 键刹车快停下时车头突然大幅下沉、空格式手刹却没有"
    /// 的直接原因（手刹走独立的驻车通道，不经过 ABS）。这里改为在 susp 秒内线性回压，让减速度
    /// 平缓过渡；车停稳时压力已恢复到全压，由驻车/静摩擦接管。</para>
    /// </summary>
    [Export(PropertyHint.Range, "0.05,3,0.05")] public float AbsLowSpeedHandoffSeconds = 0.8f;

    /// <summary>ABS 生效所需的最小制动扭矩 (Nm)，避免仅靠滚动阻力/缓速器时误触发。</summary>
    [Export] public float AbsMinBrakeTorque = 400f;

    [ExportGroup("牵引力 / 稳定控制")]
    /// <summary>ASR 驱动防滑：削减驱动扭矩，必要时对空转的驱动轮施加制动。</summary>
    [Export] public bool TractionControlEnabled = true;

    /// <summary>ASR 介入的驱动轮滑移率阈值（车轮打滑程度）。</summary>
    [Export(PropertyHint.Range, "0.05,0.4,0.01")] public float TractionSlipTarget = 0.15f;

    /// <summary>ASR 完全介入时允许削减的驱动扭矩比例 [0..1]。</summary>
    [Export(PropertyHint.Range, "0,1,0.01")] public float TractionTorqueCut = 0.7f;

    /// <summary>对空转驱动轮施加的制动扭矩（每轮，Nm）。</summary>
    [Export] public float TractionBrakeTorque = 6000f;

    /// <summary>可选车身稳定辅助（ESC）：通过单侧前轮制动抑制过度转向。</summary>
    [Export] public bool StabilityControlEnabled = false;

    /// <summary>ESC 修正强度 [0..1]。</summary>
    [Export(PropertyHint.Range, "0,1,0.01")] public float StabilityGain = 0.5f;

    /// <summary>ESC 起作用的横向/横摆误差阈值 (rad/s)，超过才介入。</summary>
    [Export] public float StabilityYawErrorThreshold = 0.12f;

    /// <summary>ESC 生效的最低车速 (m/s)。</summary>
    [Export] public float StabilityMinSpeedMs = 6f;

    /// <summary>ESC 单轮最大制动扭矩占该车 MaxBrakeTorque 的比例（0.2–0.5）。</summary>
    [Export(PropertyHint.Range, "0.05,1,0.01")] public float StabilityMaxBrakeFraction = 0.35f;

    [ExportGroup("辅助制动")]
    /// <summary>排气/发动机制动可用（收油时由 EngineBrakeToggle 开关控制）。</summary>
    [Export] public bool EngineBrakeEnabled = true;

    /// <summary>排气制动生效的最低车速 (m/s)（静止/蠕行时不产生倒拖）。</summary>
    [Export] public float ExhaustBrakeMinSpeedMs = 1.0f;

    /// <summary>缓速器可用（多挡，位于变速箱之后）。</summary>
    [Export] public bool RetarderEnabled = true;

    /// <summary>缓速器挡数（0 = 关闭，N = 最大）。</summary>
    [Export(PropertyHint.Range, "0,6,1")] public int RetarderLevels = 3;

    /// <summary>缓速器满挡时作用在驱动轮上的总制动力矩 (Nm)。重型客车液力缓速器约 2000–3500 Nm。</summary>
    [Export] public float RetarderMaxTorque = 2600f;

    /// <summary>缓速器开始有效的最低车速 (m/s)。液力缓速器低速几乎不产生制动力。</summary>
    [Export] public float RetarderMinSpeedMs = 2.0f;

    /// <summary>缓速器达到满效果的参考车速 (m/s)。低于该值按线性衰减。</summary>
    [Export] public float RetarderFullEffectSpeedMs = 15f;
}
