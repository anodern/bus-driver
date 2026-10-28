using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// 变速箱：自动（带 kickdown / 上下坡迟滞 / PostShiftBan 防抖）或纯手动换挡。
/// 挡位约定：-1 = 倒挡，0 = 空挡，1..N = 前进挡。
///
/// <para><b>换挡规律（自动挡）</b>：
/// 升挡转速 = 经济点 <see cref="TransmissionPreset.UpshiftRpm"/> 在全油门下按油门比例抬高到
/// <see cref="TransmissionPreset.UpshiftThrottleBoostRpm"/> 的“动力点”；降挡转速同理。
/// 这样轻油门早升挡省油、大油门晚升挡保持动力。另外：
/// ① kickdown：油门超过 <see cref="TransmissionPreset.KickdownThrottle"/> 且转速低于
///    <see cref="TransmissionPreset.KickdownDownshiftRpm"/> 时强制降 1 挡（超车/爬坡）；
/// ② 上下坡迟滞：纵向加速度为负（爬坡/重载）时抬高升挡点、降低降挡门槛；下坡滑行时相反；
/// ③ PostShiftBan：两次换挡间最小间隔；同时用“换挡后目标挡位转速不得越界”的双向检查，
///    避免相邻挡位来回跳（shift hunting）。</para>
///
/// <para><b>手动模式</b>（<see cref="TransmissionPreset.Automatic"/>=false）保留原有行为：
/// 由玩家/测试的 ShiftUp/ShiftDown 边沿换挡，自动逻辑不介入；倒挡仍通过逐级降挡进入。</para>
/// </summary>
public sealed class TransmissionComponent : PowertrainComponent {
    private readonly TransmissionPreset _preset;
    private float _shiftTimer;
    private float _postShiftBan;

    public int Gear { get; private set; }

    public bool IsShifting => _shiftTimer > 0f;

    public TransmissionComponent(TransmissionPreset preset) {
        _preset = preset ?? new TransmissionPreset();
        Gear = 1;
        Name = "Transmission";
    }

    /// <summary>当前挡位传动比（带符号；倒挡为负）。</summary>
    public float CurrentRatio {
        get {
            if (Gear > 0 && Gear <= _preset.ForwardGearCount) {
                return _preset.ForwardGearRatios[Gear - 1];
            }
            if (Gear < 0) {
                return -_preset.ReverseGearRatio;
            }
            return 0f;
        }
    }

    /// <summary>发动机到车轮的总传动比（挡比 × 主减速比）。</summary>
    public float TotalRatio => CurrentRatio * _preset.FinalDriveRatio;

    /// <summary>传动系机械效率。</summary>
    public float Efficiency => _preset.Efficiency;

    /// <summary>自动换挡请求升 1 挡（手动模式或测试直接调用）。</summary>
    public void RequestShiftUp() {
        if (IsShifting || _postShiftBan > 0f) {
            return;
        }
        if (Gear < _preset.ForwardGearCount) {
            SetGear(Gear + 1);
        }
    }

    /// <summary>手动降 1 挡；从 1 挡逐级可进入空挡(0)再到倒挡(-1)，保持原有逻辑不变。</summary>
    public void RequestShiftDown() {
        if (IsShifting) {
            return;
        }
        if (Gear > -1) {
            SetGear(Gear - 1);
        }
    }

    private void SetGear(int gear) {
        gear = Mathf.Clamp(gear, -1, _preset.ForwardGearCount);
        if (gear != Gear) {
            Gear = gear;
            _shiftTimer = _preset.ShiftTime;
            _postShiftBan = _preset.PostShiftBan;
        }
    }

    private float GearRatio(int gear) {
        if (gear > 0 && gear <= _preset.ForwardGearCount) {
            return Mathf.Max(_preset.ForwardGearRatios[gear - 1], 1e-3f);
        }
        if (gear < 0) {
            return -Mathf.Max(_preset.ReverseGearRatio, 1e-3f);
        }
        return 0f;
    }

    /// <summary>
    /// 推进换挡计时并执行自动/手动换挡。
    /// </summary>
    /// <param name="shiftRpm">
    /// 换挡判断用转速：取“轮端反推转速”和“路速反推转速”的较小值，避免驱动轮空转时虚升挡。
    /// </param>
    /// <param name="forwardSpeed">纵向车速 (m/s)，带符号。</param>
    /// <param name="throttle">油门 [0..1]。</param>
    /// <param name="longitudinalAccel">平滑后的纵向加速度 (m/s²)，用于上下坡迟滞。</param>
    /// <param name="manualUp">手动升挡边沿。</param>
    /// <param name="manualDown">手动降挡边沿。</param>
    /// <param name="dt">物理步长。</param>
    public void Update(
        float shiftRpm,
        float forwardSpeed,
        float throttle,
        float longitudinalAccel,
        bool manualUp,
        bool manualDown,
        float dt) {
        if (_shiftTimer > 0f) {
            _shiftTimer -= dt;
            if (_shiftTimer < 0f) {
                _shiftTimer = 0f;
            }
        }
        if (_postShiftBan > 0f) {
            _postShiftBan -= dt;
            if (_postShiftBan < 0f) {
                _postShiftBan = 0f;
            }
        }

        // 手动换挡边沿始终有效（手动模式；自动模式下也可作为临时干预）。
        if (manualUp) {
            RequestShiftUp();
        }
        if (manualDown) {
            RequestShiftDown();
        }

        if (!_preset.Automatic || IsShifting || _postShiftBan > 0f) {
            return;
        }

        float pedal = Mathf.Clamp(throttle, 0f, 1f);
        float absSpeed = Mathf.Abs(forwardSpeed);

        // 空挡 → 1 挡（踩油门且不处于倒车中），保持原有“自动从空挡起步”逻辑。
        if (Gear == 0 && pedal > 0.05f && forwardSpeed > -0.5f) {
            SetGear(1);
            return;
        }
        if (Gear <= 0) {
            // 倒挡/空挡在自动模式下不自动切换，保持原逻辑（倒挡需手动逐级进入）。
            return;
        }

        // ---- 油门开度决定的换挡点 ----
        float throttleCurve = Mathf.Pow(pedal, Mathf.Max(_preset.ThrottleShiftCurve, 0.2f));
        float upRpm = Mathf.Lerp(
            _preset.UpshiftRpm,
            _preset.UpshiftRpm + Mathf.Max(_preset.UpshiftThrottleBoostRpm, 0f),
            throttleCurve);
        float downRpm = Mathf.Lerp(
            _preset.DownshiftRpm,
            _preset.DownshiftRpm + Mathf.Max(_preset.DownshiftThrottleBoostRpm, 0f),
            throttleCurve);

        // ---- 上下坡/重载迟滞 ----
        // 加速度为负（爬坡、加速不畅）→ 升挡点抬高、降挡点抬高（保持动力，不频繁升挡）；
        // 加速度为正（下坡滑行）→ 升挡点降低（早升挡控速）、降挡点降低（晚降挡）。
        float uphill = Mathf.Clamp(-longitudinalAccel, 0f, 3f);
        float downhill = Mathf.Clamp(longitudinalAccel, 0f, 3f);
        upRpm += uphill * _preset.GradeUpshiftPenaltyRpmPerMs2;
        upRpm -= downhill * _preset.GradeUpshiftPenaltyRpmPerMs2 * 0.5f;
        downRpm += uphill * _preset.GradeDownshiftAdvanceRpmPerMs2 * 0.5f;
        downRpm -= downhill * _preset.GradeDownshiftAdvanceRpmPerMs2 * 0.5f;
        upRpm = Mathf.Max(upRpm, _preset.DownshiftRpm + _preset.UpshiftDownshiftGapRpm);

        float currentRatio = Mathf.Max(CurrentRatio, 1e-3f);
        float gap = Mathf.Max(_preset.UpshiftDownshiftGapRpm, 1f);

        // ---- Kickdown：大油门 + 转速偏低 → 降挡 ----
        bool kickdown = pedal > _preset.KickdownThrottle
                        && shiftRpm < _preset.KickdownDownshiftRpm
                        && Gear > 1;

        // ---- 降挡（含 kickdown）----
        if (Gear > 1 && (shiftRpm < downRpm || kickdown)) {
            float prevRatio = Mathf.Abs(GearRatio(Gear - 1));
            float rpmInPrevGear = shiftRpm * prevRatio / currentRatio;
            // 降挡后转速不应立刻又超过升挡点（否则会马上升挡 → 抖动）。
            if (rpmInPrevGear < upRpm - gap) {
                SetGear(Gear - 1);
                return;
            }
        }

        // ---- 升挡 ----
        if (Gear < _preset.ForwardGearCount
            && shiftRpm > upRpm
            && absSpeed > _preset.MinUpshiftSpeed
            && pedal > 0.05f) {
            float nextRatio = Mathf.Abs(GearRatio(Gear + 1));
            float rpmInNextGear = shiftRpm * nextRatio / currentRatio;
            // 升挡后转速不应立刻低于降挡点（否则会马上降挡）。旧实现要求高于
            // downRpm + gap*0.5，对 1→2 这种大传动比跨度会把升挡推迟到发动机限速器之后
            // （发动机已切扭、车速反而下降 → 永远够不到升挡转速）。只需保留一个小的迟滞余量。
            float minRpmAfterUpshift = downRpm + Mathf.Max(25f, gap * 0.1f);
            if (rpmInNextGear > minRpmAfterUpshift) {
                SetGear(Gear + 1);
            }
        }
    }
}
