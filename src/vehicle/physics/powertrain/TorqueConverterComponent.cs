using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// 液力变矩器（Torque Converter）模型：处于发动机与变速箱之间，用 3 段特性近似真实变矩器。
///
/// <para><b>模型</b>：
/// ① 速比 SR = 涡轮转速 / 泵轮(发动机)转速；
/// ② 失速扭矩比：SR=0 时涡轮扭矩 = 泵轮扭矩 × <see cref="TransmissionPreset.ConverterStallTorqueRatio"/>，
///    随 SR 增大按抛物线衰减，到 <see cref="TransmissionPreset.ConverterCouplingPoint"/> 后 = 1（液力耦合）；
/// ③ 容量因子：泵轮吸功扭矩上限 ≈ <see cref="TransmissionPreset.ConverterCapacityFactor"/> × ω_泵轮²，
///    限制低转速能传递的扭矩，也决定怠速蠕行扭矩的物理上限；
/// ④ 锁止离合器：车速/速比/油门满足条件时一阶过渡到机械锁止（扭矩放大倍率=1、倒拖扭矩全传递）；
/// ⑤ 倒拖（engine drag）：解锁状态下反向扭矩只在 SR 较高（≥
///    <see cref="TransmissionPreset.ConverterDragStartRatio"/>）时才明显传递，所以停车时发动机
///    拖曳力矩不会把车“拽住”。</para>
///
/// <para><b>失速转速与滑差（2026-10-28 改进）</b>：解锁状态不再把发动机目标转速硬夹在固定的
/// <see cref="TransmissionPreset.ConverterStallRpm"/> 上。发动机转速先由“发动机外特性曲线 × 油门”
/// 与容量因子 C·ω² 的平衡解出失速转速（同一套标定下约 1800–1900 rpm，换更大扭矩的发动机时自动
/// 上移，不再削扭）；随后目标转速随涡轮转速按
/// <see cref="TransmissionPreset.ConverterSlipRisePerTurbineRpm"/> 连续上升，并在接近耦合时过渡到
/// 涡轮转速 / 有效耦合点。因此没有精确的转速平台，滑差比也随负载连续变化。</para>
///
/// <para><b>调参</b>：起步太猛/空转 → 降低 <see cref="TransmissionPreset.ConverterStallTorqueRatio"/>；
/// 高速转速偏高/油耗 → 降低 <see cref="TransmissionPreset.ConverterLockupMinSpeed"/> 或提高
/// <see cref="TransmissionPreset.ConverterLockupSpeedRatio"/>；怠速蠕行太快 → 降低
/// <see cref="EnginePreset.IdleCreepTorque"/> 或容量因子。</para>
/// </summary>
public sealed class TorqueConverterComponent {
    private readonly TransmissionPreset _preset;
    private readonly EnginePreset _enginePreset;
    private float _lockup;

    public TorqueConverterComponent(TransmissionPreset preset, EnginePreset enginePreset = null) {
        _preset = preset ?? new TransmissionPreset();
        _enginePreset = enginePreset;
    }

    /// <summary>变矩器是否启用（手动挡/纯机械变速器时返回 false）。</summary>
    public bool Enabled => _preset.TorqueConverterEnabled;

    /// <summary>当前速比 SR = 涡轮转速 / 发动机转速 [0..1]。</summary>
    public float SpeedRatio { get; private set; }

    /// <summary>当前扭矩放大倍率（失速时 = stall torque ratio，耦合/锁止时 = 1）。</summary>
    public float TorqueMultiplier { get; private set; } = 1f;

    /// <summary>倒拖扭矩传递系数 [0..1]（解锁状态下车速越高传递越多）。</summary>
    public float DragFactor { get; private set; }

    /// <summary>锁止离合器接合程度 [0..1]（0 = 完全解锁，1 = 机械锁止）。</summary>
    public float LockupFactor => _lockup;

    /// <summary>锁止离合器是否已接合（用于 HUD/遥测）。</summary>
    public bool IsLocked => _lockup > 0.5f;

    /// <summary>最近一次解锁目标所用的失速转速 (rpm)：由发动机曲线与容量因子解出（调试/遥测）。</summary>
    public float StallRpm { get; private set; }

    /// <summary>
    /// 计算本帧发动机目标转速，并更新变矩器状态（速比/扭矩倍率/锁止程度）。
    /// </summary>
    /// <param name="turbineRpm">涡轮（变速箱输入轴）转速，由驱动轮转速 × 总传动比反推。</param>
    /// <param name="throttle">油门 [0..1]。</param>
    /// <param name="gearEngaged">是否挂着挡（空挡/倒挡均为 true，倒挡由 Powertrain 处理符号）。</param>
    /// <param name="shifting">是否正在换挡（此时涡轮与发动机短时断开）。</param>
    /// <param name="forwardSpeed">车速 (m/s)，用于锁止判断。</param>
    /// <param name="idleRpm">怠速转速。</param>
    /// <param name="maxRpm">最高转速。</param>
    /// <param name="dt">物理步长。</param>
    /// <returns>发动机目标转速 (rpm)。</returns>
    public float ComputeEngineRpmTarget(
        float turbineRpm,
        float throttle,
        bool gearEngaged,
        bool shifting,
        float forwardSpeed,
        float idleRpm,
        float maxRpm,
        float dt) {
        float pedal = Mathf.Clamp(throttle, 0f, 1f);
        float idle = Mathf.Max(idleRpm, 1f);
        float max = Mathf.Max(maxRpm, idle + 1f);
        float lockRate = 1f / Mathf.Max(_preset.ConverterLockupTime, 0.02f);

        if (!Enabled) {
            SpeedRatio = 1f;
            TorqueMultiplier = 1f;
            DragFactor = 1f;
            _lockup = 0f;
            StallRpm = idle;
            return Mathf.Clamp(Mathf.Max(idle, turbineRpm), idle, max);
        }

        float stall = ResolveStallRpm(pedal, idle, max);
        StallRpm = stall;

        if (!gearEngaged || shifting) {
            // 换挡/空挡：涡轮与发动机断开，发动机按油门自由加速到失速转速的 60% 左右，
            // 这样换挡时转速不会掉到怠速（避免仪表闪烁和再结合冲击）。
            _lockup = Mathf.MoveToward(_lockup, 0f, lockRate * dt);
            SpeedRatio = 0f;
            TorqueMultiplier = Mathf.Max(_preset.ConverterStallTorqueRatio, 1f);
            DragFactor = 0f;
            float freeRev = idle + (stall - idle) * 0.6f;
            return Mathf.Clamp(freeRev, idle, max);
        }

        // ---- 解锁状态目标转速：失速平衡点 + 随涡轮转速的滑差上升，并过渡到耦合 ----
        // 旧模型 target=max(turbine, 固定失速转速) 会在每个低挡制造精确的转速平台；真实变矩器在
        // 失速区之后发动机转速随涡轮转速连续上升（滑差逐步减小），接近耦合时发动机≈涡轮/耦合点。
        float couplingPoint = Mathf.Clamp(_preset.ConverterCouplingPoint, 0.3f, 1f);
        float slipAllow = Mathf.Clamp(pedal / 0.5f, 0f, 1f); // 轻油门时几乎不强制滑差
        float effectiveCoupling = Mathf.Lerp(1f, couplingPoint, slipAllow);
        float turbinePositive = Mathf.Max(turbineRpm, 0f);
        float slipRise = Mathf.Clamp(_preset.ConverterSlipRisePerTurbineRpm, 0f, 0.6f) * pedal;
        float driveTarget = stall + slipRise * turbinePositive;
        float couplingTarget = turbinePositive / Mathf.Max(effectiveCoupling, 1e-3f);

        float unlockedTarget = Mathf.Clamp(
            Mathf.Max(Mathf.Max(idle, driveTarget), couplingTarget), idle, max);

        // ---- 锁止判定：车速/速比/油门/涡轮转速门槛，带速比与车速释放迟滞 ----
        float srUnlocked = Mathf.Clamp(turbinePositive / Mathf.Max(unlockedTarget, 1f), 0f, 1.2f);
        bool lockActive = _lockup > 0.01f;
        float requiredSr = Mathf.Max(0f, _preset.ConverterLockupSpeedRatio - (lockActive
            ? Mathf.Clamp(_preset.ConverterLockupReleaseRatioDrop, 0f, 0.2f)
            : 0f));
        float requiredSpeed = Mathf.Max(0f, _preset.ConverterLockupMinSpeed - (lockActive
            ? Mathf.Max(_preset.ConverterLockupReleaseSpeedDrop, 0f)
            : 0f));
        float minTurbineForLock = idle * Mathf.Max(_preset.ConverterLockupMinTurbineRpmFraction, 1f);
        bool lockRequested = _preset.ConverterLockupEnabled
                             && pedal < _preset.ConverterLockupMaxThrottle
                             && forwardSpeed >= requiredSpeed
                             && srUnlocked >= requiredSr
                             && turbinePositive >= minTurbineForLock;
        _lockup = Mathf.MoveToward(_lockup, lockRequested ? 1f : 0f, lockRate * dt);

        // 锁止时发动机被涡轮机械带动（不低于怠速）；否则为解锁目标转速。
        float lockedTarget = Mathf.Max(idle, turbineRpm);
        float targetRpm = Mathf.Lerp(unlockedTarget, lockedTarget, _lockup);

        // 用最终目标转速估计稳态速比，进而得到扭矩放大倍率。
        float effectiveEngineRpm = Mathf.Max(idle, targetRpm);
        SpeedRatio = Mathf.Clamp(turbineRpm / effectiveEngineRpm, 0f, 1f);

        if (SpeedRatio < couplingPoint) {
            // 抛物线衰减：SR=0 → stall ratio；SR=coupling → 1。二次曲线与实测变矩器特性接近。
            float t = 1f - SpeedRatio / couplingPoint;
            TorqueMultiplier = 1f + (Mathf.Max(_preset.ConverterStallTorqueRatio, 1f) - 1f) * t * t;
        } else {
            TorqueMultiplier = 1f;
        }

        // 倒拖传递系数：低速时变矩器不能把车轮的倒拖扭矩有效传回发动机。
        float dragStart = Mathf.Clamp(_preset.ConverterDragStartRatio, 0f, 0.99f);
        float dragSpan = Mathf.Max(couplingPoint - dragStart, 1e-3f);
        DragFactor = Mathf.Clamp((SpeedRatio - dragStart) / dragSpan, 0f, 1f);

        return Mathf.Clamp(targetRpm, idle, max);
    }

    /// <summary>
    /// 由“发动机外特性 × 油门”与容量因子 C·ω² 的平衡求失速转速：泵轮吸功上限随转速平方增长，
    /// 发动机扭矩曲线先升后降，二者交点即全油门/部分油门的稳定失速转速（随发动机标定变化）。
    /// 没有可靠发动机曲线时退回 <see cref="TransmissionPreset.ConverterStallRpm"/> 的线性标定。
    /// </summary>
    private float ResolveStallRpm(float pedal, float idle, float max) {
        float fallback = idle + pedal * Mathf.Max(_preset.ConverterStallRpm - idle, 0f);
        if (!_preset.ConverterStallSolveFromEngineCurve
            || _enginePreset == null
            || _preset.ConverterCapacityFactor <= 0f
            || pedal <= 1e-4f) {
            return idle + Mathf.Clamp(pedal, 0f, 1f) *
                   Mathf.Max(_preset.ConverterStallRpm - idle, 0f);
        }

        float capacityFactor = _preset.ConverterCapacityFactor;
        // 失速点一定在扭矩峰值之后（峰值前 C·ω² 增长慢于扭矩增长）；若峰值处容量已能吸收油门
        // 扭矩，则平衡点在峰值之前/怠速附近，需要从怠速向上扫。
        float peakRpm = Mathf.Clamp(_enginePreset.PeakTorqueRpm, idle, max);
        float peakCapacity = capacityFactor * Mathf.Pow(peakRpm * Mathf.Tau / 60f, 2f);
        float peakTorque = pedal * _enginePreset.GetTorqueAtRpm(peakRpm);
        float scanFrom = peakCapacity >= peakTorque ? idle : peakRpm;
        float scanTo = max;
        const float step = 20f;
        float previous = scanFrom;
        for (float rpm = scanFrom; rpm <= scanTo; rpm += step) {
            float capacity = capacityFactor * Mathf.Pow(rpm * Mathf.Tau / 60f, 2f);
            float torque = pedal * _enginePreset.GetTorqueAtRpm(rpm);
            if (torque <= capacity) {
                // 在线性区间内二分细化，避免目标转速按 20 rpm 量化成台阶。
                float low = previous;
                float high = rpm;
                for (int i = 0; i < 8; i++) {
                    float mid = 0.5f * (low + high);
                    float midCapacity = capacityFactor * Mathf.Pow(mid * Mathf.Tau / 60f, 2f);
                    float midTorque = pedal * _enginePreset.GetTorqueAtRpm(mid);
                    if (midTorque <= midCapacity) {
                        high = mid;
                    } else {
                        low = mid;
                    }
                }
                return Mathf.Clamp(0.5f * (low + high), idle, max);
            }

            previous = rpm;
        }

        // 容量始终吸收不了油门扭矩（例如容量因子被调得极小）：用外特性标定的回退值。
        return Mathf.Clamp(fallback, idle, max);
    }

    /// <summary>
    /// 容量因子限制：泵轮在转速 ω 时最多吸收 C×ω² 的扭矩。超过后变矩器失速转速会继续上升，
    /// 这里直接对可传递扭矩封顶，防止低挡大油门时数值发散（也代表变矩器“打滑”保护）。
    /// </summary>
    /// <param name="engineTorque">曲轴扭矩 (Nm，可为负)。</param>
    /// <param name="engineRpm">发动机转速 (rpm)。</param>
    public float ApplyCapacityLimit(float engineTorque, float engineRpm) {
        if (!Enabled || engineTorque <= 0f || _preset.ConverterCapacityFactor <= 0f) {
            return engineTorque;
        }
        float omega = Mathf.Max(engineRpm, 1f) * Mathf.Tau / 60f;
        float capacity = _preset.ConverterCapacityFactor * omega * omega;
        return Mathf.Min(engineTorque, capacity);
    }

    /// <summary>
    /// 把曲轴扭矩变换到涡轮输出轴：正扭矩乘扭矩放大倍率，负扭矩（engine drag / 排气制动）
    /// 乘倒拖传递系数；再用锁止程度与机械直连线性混合。
    /// </summary>
    public float TransformTorque(float engineTorque) {
        if (!Enabled) {
            return engineTorque;
        }
        float converted = engineTorque > 0f
            ? engineTorque * TorqueMultiplier
            : engineTorque * DragFactor;
        return Mathf.Lerp(converted, engineTorque, _lockup);
    }
}
