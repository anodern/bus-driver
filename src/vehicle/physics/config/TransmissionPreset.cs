using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// 变速箱 + 主减速器参数。重型商用车通常挡位多、挡间比密，主减速比大；本工程默认自动挡还带
/// 液力变矩器（Torque Converter），其参数也在本文件里。
///
/// <para><b>物理依据（变矩器）</b>：液力变矩器有 3 个工况区：
/// 1) 失速区（涡轮转速≈0）：泵轮扭矩被放大约 2–3 倍（stall torque ratio），这是自动挡客车
///    起步有劲的来源；2) 滑差区：速比 SR=涡轮/泵轮从 0 升到耦合点，扭矩放大倍率按抛物线衰减；
/// 3) 耦合区（SR≥coupling point）：涡轮扭矩≈泵轮扭矩，接近机械连接；锁止离合器在高速巡航时
///    进一步把泵轮/涡轮机械锁死，消除滑差损失。</para>
///
/// <para><b>调参入口</b>：<see cref="ConverterStallTorqueRatio"/>（起步扭矩放大）、
/// <see cref="ConverterStallRpm"/>（失速转速）、<see cref="ConverterCapacityFactor"/>（容量因子，
/// 限制低转速能传递的扭矩）、<see cref="ConverterLockupMinSpeed"/>（锁止车速）、
/// 换挡规律用 <see cref="UpshiftThrottleBoostRpm"/> / <see cref="DownshiftThrottleBoostRpm"/> /
/// <see cref="KickdownThrottle"/> / <see cref="GradeUpshiftPenaltyRpmPerMs2"/> 调。</para>
/// </summary>
[GlobalClass]
public partial class TransmissionPreset : Resource {
    [ExportGroup("挡位 / 主减速比")]
    /// <summary>前进挡传动比（1 挡 .. N 挡）。数值越大扭矩越大、车速越低。</summary>
    [Export] public float[] ForwardGearRatios = { 11.0f, 8.2f, 6.0f, 4.4f, 3.2f, 2.3f, 1.6f, 1.0f };

    /// <summary>倒挡传动比（正数幅值）。</summary>
    [Export] public float ReverseGearRatio = 9.0f;

    /// <summary>主减速器（差速器）传动比。</summary>
    [Export] public float FinalDriveRatio = 3.4f;

    /// <summary>传动系机械效率 [0..1]。</summary>
    [Export(PropertyHint.Range, "0.5,1,0.01")] public float Efficiency = 0.9f;

    [ExportGroup("自动换挡点")]
    /// <summary>小油门时的升挡转速 (rpm)。经济性换挡点，约 1500–1800 rpm。</summary>
    [Export] public float UpshiftRpm = 1700f;

    /// <summary>小油门时的降挡转速 (rpm)。约 900–1100 rpm。</summary>
    [Export] public float DownshiftRpm = 950f;

    /// <summary>
    /// 全油门时升挡转速相对 <see cref="UpshiftRpm"/> 的增量 (rpm)。油门越大换挡点越高，
    /// 这是自动变速箱“油门开度决定换挡规律”的核心：0 油门 = 经济点，全油门 = 动力点。
    /// </summary>
    [Export] public float UpshiftThrottleBoostRpm = 400f;

    /// <summary>全油门时降挡转速相对 <see cref="DownshiftRpm"/> 的增量 (rpm)。</summary>
    [Export] public float DownshiftThrottleBoostRpm = 300f;

    /// <summary>油门-换挡点插值曲线的指数 (&gt;1 = 小油门时更偏经济性)。</summary>
    [Export(PropertyHint.Range, "0.5,2.5,0.05")] public float ThrottleShiftCurve = 1.2f;

    /// <summary>Kickdown 油门阈值：超过此开度且转速偏低时强制降 1 挡（超车/爬坡请求）。</summary>
    [Export(PropertyHint.Range, "0.3,1,0.01")] public float KickdownThrottle = 0.75f;

    /// <summary>Kickdown 触发转速 (rpm)：全油门且转速低于该值时降挡。</summary>
    [Export] public float KickdownDownshiftRpm = 1350f;

    /// <summary>上坡/重载迟滞：纵向加速度为负（爬坡/加速不畅）时，升挡点每 m/s² 抬高多少 rpm。</summary>
    [Export] public float GradeUpshiftPenaltyRpmPerMs2 = 60f;

    /// <summary>下坡/轻载迟滞：纵向加速度为正（下坡滑行）时，降挡点每 m/s² 抬高多少 rpm（推迟降挡）。</summary>
    [Export] public float GradeDownshiftAdvanceRpmPerMs2 = 50f;

    /// <summary>升/降挡点之间的最小间隔 (rpm)，用于防止换挡循环（shift hunting）。</summary>
    [Export] public float UpshiftDownshiftGapRpm = 250f;

    /// <summary>自动换挡时离合器分离的时间 (s)。</summary>
    [Export] public float ShiftTime = 0.4f;

    /// <summary>两次自动换挡之间的最小间隔 (s)，换挡防抖（PostShiftBan）。</summary>
    [Export] public float PostShiftBan = 0.6f;

    /// <summary>允许升挡的最小前进车速 (m/s)，防止原地空转时“虚升挡”。</summary>
    [Export] public float MinUpshiftSpeed = 1.5f;

    /// <summary>true = 自动换挡；false = 纯手动（玩家/测试用 ShiftUp/ShiftDown 边沿换挡）。</summary>
    [Export] public bool Automatic = true;

    [ExportGroup("液力变矩器 / 自动离合器")]
    /// <summary>
    /// 自动挡是否使用液力变矩器。true 时自动挡忽略离合踏板（由变矩器承担起步滑差），
    /// 手动挡（<see cref="Automatic"/>=false）仍然使用 <see cref="ClutchComponent"/>。
    /// </summary>
    [Export] public bool TorqueConverterEnabled = true;

    /// <summary>
    /// 失速扭矩比（stall torque ratio）：涡轮静止时涡轮扭矩 / 泵轮扭矩。
    /// 客车用变矩器约 2.0–2.5；数值越大起步越猛，太大容易空转。
    /// </summary>
    [Export(PropertyHint.Range, "1,4,0.05")] public float ConverterStallTorqueRatio = 2.2f;

    /// <summary>耦合点速比 SR（涡轮/泵轮）：超过该速比后扭矩放大倍率 = 1，即纯液力耦合。</summary>
    [Export(PropertyHint.Range, "0.5,1,0.01")] public float ConverterCouplingPoint = 0.90f;

    /// <summary>
    /// 失速转速 (rpm) 的线性回退标定：仅在无法从发动机曲线求平衡（无 EnginePreset 或曲线关闭）
    /// 时使用。运行时优先按“外特性 × 油门 = C·ω²”解出真实平衡失速转速（换更大扭矩的发动机时
    /// 自动上移，不再固定 1800 rpm）。低油门时失速转速按油门比例降低。
    /// </summary>
    [Export] public float ConverterStallRpm = 1800f;

    /// <summary>
    /// true = 用发动机外特性曲线与容量因子求失速平衡转速（推荐）；false = 退回
    /// <see cref="ConverterStallRpm"/> 的线性标定（A/B 对比旧行为）。
    /// </summary>
    [Export] public bool ConverterStallSolveFromEngineCurve = true;

    /// <summary>
    /// 解锁状态发动机目标转速随涡轮转速的上升斜率 (rpm/rpm)。真实变矩器在失速区之后转速会随涡轮
    /// 连续上升，而不是停在固定失速转速；0.12–0.25 接近客车变矩器特性，0 = 旧精确平台行为（仅 A/B）。
    /// </summary>
    [Export(PropertyHint.Range, "0,0.6,0.01")] public float ConverterSlipRisePerTurbineRpm = 0.12f;

    /// <summary>
    /// 容量因子 C (Nm/(rad/s)²)：泵轮吸功扭矩 = C × ω_泵轮²。
    /// 它限制低转速能传递的最大扭矩，是怠速蠕行扭矩和起步扭矩的物理上限；
    /// 0.03–0.05 对应 1600–2000 Nm 级客车变矩器。
    /// </summary>
    [Export] public float ConverterCapacityFactor = 0.035f;

    /// <summary>开始传递倒拖（engine drag）扭矩的速比：低于该速比时变矩器几乎不传递反向扭矩。</summary>
    [Export(PropertyHint.Range, "0,1,0.01")] public float ConverterDragStartRatio = 0.4f;

    /// <summary>是否启用锁止离合器（高速巡航机械锁止，消除滑差）。</summary>
    [Export] public bool ConverterLockupEnabled = true;

    /// <summary>
    /// 锁止所需的最小速比。0.80 左右即可在耦合区较早锁止；旧值 0.92 几乎只在完全耦合后才锁。
    /// </summary>
    [Export(PropertyHint.Range, "0.6,1,0.01")] public float ConverterLockupSpeedRatio = 0.80f;

    /// <summary>允许锁止的最小车速 (m/s)。默认 6 m/s ≈ 21.6 km/h（旧值 12 m/s ≈ 43 km/h 偏高）。</summary>
    [Export] public float ConverterLockupMinSpeed = 6f;

    /// <summary>锁止后允许的速比回落量（迟滞，防止在阈值附近反复锁止/解锁）。</summary>
    [Export(PropertyHint.Range, "0,0.2,0.01")] public float ConverterLockupReleaseRatioDrop = 0.04f;

    /// <summary>锁止后允许的车速回落量 (m/s)，与速比迟滞一起避免抖动。</summary>
    [Export] public float ConverterLockupReleaseSpeedDrop = 1f;

    /// <summary>超过该油门不锁止（大油门请求动力时保持解锁以提供扭矩放大）。</summary>
    [Export(PropertyHint.Range, "0.3,1,0.01")] public float ConverterLockupMaxThrottle = 0.9f;

    /// <summary>锁止所需的最小涡轮转速（怠速的倍数）：避免高挡低速时把发动机锁到怠速以下。</summary>
    [Export(PropertyHint.Range, "1,3,0.05")] public float ConverterLockupMinTurbineRpmFraction = 1.5f;

    /// <summary>锁止/解锁过渡时间 (s)。0.2–0.4 s 可避免锁止冲击。</summary>
    [Export] public float ConverterLockupTime = 0.25f;

    public int ForwardGearCount => ForwardGearRatios?.Length ?? 0;
}
