using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// 柴油机模型：转速由变矩器/离合器反馈与油门共同决定（一阶飞轮惯量平滑），输出扭矩由
/// 全负荷外特性 × 油门，再叠加怠速调速器、机械/泵气拖曳与排气制动。
///
/// <para><b>物理依据</b>：
/// ① 外特性：<see cref="EnginePreset.GetTorqueAtRpm"/>，油门只做线性缩放（柴油机为量调节，
///    近似成立）；② 怠速调速器：转速低于怠速时按误差补扭矩，并前馈补偿摩擦损失，使带挡怠速
///    不熄火、且输出 <see cref="EnginePreset.IdleCreepTorque"/> 的净蠕行扭矩；
/// ③ engine drag：收油时发动机被车轮倒拖，机械摩擦 + 泵气损失随转速增大，
///    经传动系形成“带挡收油拖曳”；④ 排气制动：蝶阀增加排气背压，在收油时额外提供
///    <see cref="EnginePreset.ExhaustBrakeTorque"/> 的倒拖扭矩（随转速线性增长）。</para>
///
/// <para><b>调参</b>：怠速抖动/熄火 → 调 <see cref="IdleGovernorGain"/> 与
/// <see cref="EnginePreset.EngineFrictionTorque"/>；滑行太“粘” → 调小
/// <see cref="EnginePreset.EngineBrakingCoeff"/>；下长坡辅助制动不够 → 调大
/// <see cref="EnginePreset.ExhaustBrakeTorque"/>。</para>
/// </summary>
public sealed class EngineComponent : PowertrainComponent {
    private readonly EnginePreset _preset;

    /// <summary>当前转速 (rpm)。</summary>
    public float Rpm { get; private set; }

    /// <summary>曲轴净输出扭矩 (Nm)：正 = 驱动，负 = 倒拖。</summary>
    public float OutputTorque { get; private set; }

    /// <summary>油门产生的驱动扭矩 (Nm)，调试/遥测用。</summary>
    public float DriveTorque { get; private set; }

    /// <summary>机械 + 泵气拖曳扭矩（正值，Nm），调试/遥测用。</summary>
    public float DragTorque { get; private set; }

    /// <summary>怠速调速器补偿扭矩（正值，Nm），调试/遥测用。</summary>
    public float GovernorTorque { get; private set; }

    /// <summary>当前排气制动产生的倒拖扭矩（正值，Nm）。</summary>
    public float ExhaustBrakeTorque { get; private set; }

    /// <summary>
    /// 驾驶员排气制动开关（由 <see cref="VehicleDrivingSystems"/> 按 EngineBrakeToggle 设置）。
    /// 只有开关打开、油门松开、转速高于怠速时才真正产生制动力矩。
    /// </summary>
    public bool ExhaustBrakeRequested { get; set; }

    /// <summary>本帧排气制动是否真正在产生制动力矩（HUD/遥测用）。</summary>
    public bool ExhaustBrakeActive { get; private set; }

    public EngineComponent(EnginePreset preset) {
        _preset = preset ?? new EnginePreset();
        Rpm = _preset.IdleRpm;
        Name = "Engine";
    }

    public override float Inertia => _preset.Inertia;
    public float IdleRpm => _preset.IdleRpm;
    public float MaxRpm => _preset.MaxRpm;

    /// <summary>
    /// 推进一个物理步：更新转速与输出扭矩。
    /// </summary>
    /// <param name="throttle">油门开度 [0..1]。</param>
    /// <param name="targetRpm">本帧期望转速 (rpm)：由变矩器（自动挡）或离合器（手动挡）决定。</param>
    /// <param name="dt">物理步长 (s)。</param>
    public void Update(float throttle, float targetRpm, float dt) {
        float idle = _preset.IdleRpm;
        float max = Mathf.Max(_preset.MaxRpm, idle + 1f);
        float pedal = Mathf.Clamp(throttle, 0f, 1f);

        // ---- 转速：飞轮惯量决定的一阶跟随。时间常数 τ = Inertia × 0.06，
        // 2.5 kg·m² → 0.15 s，既不会随车轮瞬态抖动，也不会在换挡时“钉”在旧转速上。----
        float tau = Mathf.Max(0.04f, _preset.Inertia * 0.06f);
        float response = 1f - Mathf.Exp(-dt / tau);
        Rpm = Mathf.Lerp(Rpm, Mathf.Clamp(targetRpm, idle, max), response);
        AngularVelocity = Rpm * Mathf.Tau / 60f;

        // ---- 驱动扭矩：全负荷外特性 × 油门 ----
        DriveTorque = pedal * _preset.GetTorqueAtRpm(Rpm);

        // ---- 机械/泵气拖曳：基础摩擦 + 随高于怠速角速度增长的泵气损失 ----
        float overIdleRad = Mathf.Max(0f, Rpm - idle) * Mathf.Tau / 60f;
        DragTorque = Mathf.Max(0f, _preset.EngineFrictionTorque
                                   + _preset.EngineBrakingCoeff * overIdleRad);

        // ---- 排气制动：只在收油且转速足够高时生效，强度随转速线性上升 ----
        bool exhaustWanted = ExhaustBrakeRequested && pedal < 0.06f && Rpm > idle * 1.15f;
        if (exhaustWanted) {
            float rpmFactor = Mathf.Clamp((Rpm - idle) / (max - idle), 0.25f, 1f);
            ExhaustBrakeTorque = _preset.ExhaustBrakeTorque * rpmFactor;
        } else {
            ExhaustBrakeTorque = 0f;
        }
        ExhaustBrakeActive = ExhaustBrakeTorque > 1f;

        // ---- 怠速调速器：低油门且转速接近怠速时，前馈抵消拖曳并输出净蠕行扭矩，
        //      比例项把转速拉回怠速；换挡落挡/附件负载拖低转速时也不会掉到怠速以下。----
        float error = idle - Rpm;
        if (pedal < 0.1f && Rpm < idle * 1.2f) {
            float governor = DragTorque
                             + _preset.IdleCreepTorque
                             + Mathf.Max(0f, error) * _preset.IdleGovernorGain;
            GovernorTorque = Mathf.Clamp(governor, 0f, _preset.MaxTorque * 0.35f);
        } else {
            GovernorTorque = 0f;
        }

        OutputTorque = DriveTorque + GovernorTorque - DragTorque - ExhaustBrakeTorque;

        // 调速器/限速器：转速到顶后不再吹入更多扭矩，避免“无限加速”的数值发散。
        if (Rpm >= max - 1f) {
            OutputTorque = Mathf.Min(OutputTorque, 0f);
        }
    }
}
