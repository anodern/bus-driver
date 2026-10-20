using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// 柴油机参数。发动机扭矩由归一化扭矩曲线 × <see cref="MaxTorque"/> 得到；曲线未指定时使用
/// 内置的重型柴油机外特性形状。
///
/// <para><b>物理依据</b>：重型柴油机的特点是“低转速大扭矩、扭矩平台宽、额定转速后扭矩快速跌落”。
/// 典型 12–13 t 城市客车：峰值扭矩 1200–1800 Nm @ 1100–1400 rpm，额定 2100–2400 rpm，
/// 额定点扭矩约为峰值的 65%–75%。因此默认曲线在 <see cref="PeakTorqueRpm"/> 处达到 100%，
/// 向前（怠速方向）用 smoothstep 平滑上升，向后平滑跌落到 <see cref="MaxRpmTorqueFraction"/>。</para>
///
/// <para><b>调参入口</b>：<see cref="MaxTorque"/>（外特性幅度）、<see cref="PeakTorqueRpm"/>
/// （峰值位置）、<see cref="IdleTorqueFraction"/> / <see cref="MaxRpmTorqueFraction"/>（曲线两端形状）、
/// <see cref="EngineBrakingCoeff"/> / <see cref="EngineFrictionTorque"/>（收油拖曳）、
/// <see cref="ExhaustBrakeTorque"/>（排气制动）、<see cref="IdleCreepTorque"/>（怠速蠕行扭矩）。
/// 需要特殊车型时也可以直接给 <see cref="TorqueCurve"/> 填 .tres 曲线，覆盖内置形状。</para>
/// </summary>
[GlobalClass]
public partial class EnginePreset : Resource {
    /// <summary>峰值扭矩 (Nm)。重型卡车/客车约 1200–2600 Nm，SII 标定结果会夹在 800–3200 Nm。</summary>
    [Export] public float MaxTorque = 2200f;

    /// <summary>怠速转速 (rpm)。柴油机通常 550–700 rpm。</summary>
    [Export] public float IdleRpm = 600f;

    /// <summary>最高转速 (rpm，调速器/限速器起作用的转速)。</summary>
    [Export] public float MaxRpm = 2200f;

    /// <summary>峰值扭矩转速 (rpm)。重型柴油机一般在 1100–1400 rpm。</summary>
    [Export] public float PeakTorqueRpm = 1200f;

    /// <summary>
    /// 发动机机械损失/泵气损失系数，单位 Nm 每 (rad/s)，用于“带挡收油拖曳”(engine drag)：
    /// 拖曳扭矩 ≈ <see cref="EngineFrictionTorque"/> + 系数 × 高于怠速的角速度。
    /// 1.0–1.5 对应重型柴油机 2000 rpm 附件全开时约 150–250 Nm 的倒拖扭矩。
    /// </summary>
    [Export] public float EngineBrakingCoeff = 1.2f;

    /// <summary>飞轮转动惯量 (kg·m²)。越大转速跟随越慢，用于一阶转速平滑。</summary>
    [Export] public float Inertia = 2.5f;

    /// <summary>
    /// 可选扭矩曲线：X 轴为 [Idle..Max] 的归一化转速 [0..1]，Y 为扭矩比例 [0..1]。
    /// 为空时使用内置柴油机外特性形状。
    /// </summary>
    [Export] public Curve TorqueCurve;

    [ExportGroup("外特性形状（TorqueCurve 为空时生效）")]
    /// <summary>
    /// 怠速点的全负荷扭矩比例（相对 <see cref="MaxTorque"/>）。柴油机怠速时调速器限制供油，
    /// 实际可输出的最大扭矩约为峰值的 45%–60%，这里默认 0.55。
    /// </summary>
    [Export(PropertyHint.Range, "0.2,1,0.01")] public float IdleTorqueFraction = 0.55f;

    /// <summary>额定转速点的全负荷扭矩比例。重型柴油机通常跌到峰值的 70% 左右。</summary>
    [Export(PropertyHint.Range, "0.4,1,0.01")] public float MaxRpmTorqueFraction = 0.70f;

    [ExportGroup("摩擦 / 怠速 / 排气制动")]
    /// <summary>
    /// 怠速时的机械摩擦 + 附件损失扭矩 (Nm)。怠速调速器用它作前馈补偿；60–100 Nm 适合重型柴油机。
    /// </summary>
    [Export] public float EngineFrictionTorque = 60f;

    /// <summary>
    /// 怠速调速器比例增益 (Nm/rpm)：转速低于怠速时按误差补充扭矩，防止负载（变矩器/空调）把转速拖低。
    /// 2–5 Nm/rpm 既能稳住怠速，又不会在换挡落挡时产生扭矩冲击。
    /// </summary>
    [Export] public float IdleGovernorGain = 3.0f;

    /// <summary>
    /// 怠速蠕行净扭矩 (Nm)：发动机在怠速、无油门、带挡时输出的净扭矩。
    /// 经液力变矩器（低速扭矩放大 2 倍左右）与一挡总减速比作用到车轮，形成自动挡客车的 creep。
    ///
    /// <para><b>默认 34 Nm</b>：当前变矩器参数下约产生 1.2 m/s 的 D 挡蠕行车速，符合真实自动挡
    /// 客车的“松刹车即缓慢前行”。13.5 t 客车一挡顶开滚动阻力约需 10–12 Nm 净扭矩；12 Nm 只能
    /// 产生 0.03 m/s 的极缓慢蠕行。静止稳定性测试（<c>VehicleDynamicsTest</c> 的 T1）因此在空挡
    /// 下测，T7 专门验证 D 挡蠕行有界（&lt; 3 m/s），二者不冲突。</para>
    /// </summary>
    [Export] public float IdleCreepTorque = 34f;

    /// <summary>
    /// 排气制动（Exhaust Brake）在额定转速附近的制动力矩 (Nm)。蝶阀关闭后排气背压可产生
    /// 300–600 Nm 的倒拖扭矩，重型客车常用 400–500 Nm。
    /// </summary>
    [Export] public float ExhaustBrakeTorque = 420f;

    /// <summary>返回某转速下的全负荷扭矩 (Nm)，未乘油门。</summary>
    public float GetTorqueAtRpm(float rpm) {
        return GetTorqueFractionAtRpm(rpm) * MaxTorque;
    }

    /// <summary>返回某转速下的全负荷扭矩比例 [0..1]。</summary>
    public float GetTorqueFractionAtRpm(float rpm) {
        float idle = IdleRpm;
        float max = Mathf.Max(MaxRpm, idle + 1f);
        float t = Mathf.Clamp((rpm - idle) / (max - idle), 0f, 1f);

        if (TorqueCurve != null) {
            return Mathf.Clamp(TorqueCurve.Sample(t), 0f, 1f);
        }

        // 内置重型柴油机外特性：怠速→峰值用 smoothstep 上升，峰值→额定用 smoothstep 跌落。
        // 两段均连续可导，避免换挡/收油瞬间的扭矩阶跃引起车身纵向抖动。
        float peakT = Mathf.Clamp((PeakTorqueRpm - idle) / (max - idle), 0.05f, 0.95f);
        if (t <= peakT) {
            float rise = Mathf.SmoothStep(0f, 1f, Mathf.Clamp(t / peakT, 0f, 1f));
            return Mathf.Lerp(IdleTorqueFraction, 1f, rise);
        }
        float fall = Mathf.SmoothStep(0f, 1f, Mathf.Clamp((t - peakT) / (1f - peakT), 0f, 1f));
        return Mathf.Lerp(1f, MaxRpmTorqueFraction, fall);
    }
}
