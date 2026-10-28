using System.Collections.Generic;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// 动力总成总控：发动机 → （自动挡：液力变矩器 / 手动挡：离合器）→ 变速箱 → 各驱动桥差速器 → 车轮。
///
/// <para><b>求解顺序（每物理步）</b>：
/// 1) 由驱动轮平均角速度 × 总传动比反推涡轮（变速箱输入）转速；
/// 2) 换挡规律用 min(轮端转速, 路速转速) 判断，避免空转虚升挡；
/// 3) 自动挡由 <see cref="TorqueConverterComponent"/> 给出本帧发动机目标转速、扭矩放大倍率与
///    倒拖传递系数；手动挡由 <see cref="ClutchComponent"/> 给出离合接合度；
/// 4) 发动机输出扭矩经变矩器/离合器、挡比、主减、机械效率变成轮端扭矩；
/// 5) 按 PowerBias 分配到各驱动桥，再由差速器分左右轮。</para>
///
/// <para><b>稳定性</b>：整个链条是“单次前向求解”而非迭代动力学，发动机转速用一阶平滑跟随，
/// 变矩器扭矩做容量因子封顶，因此不会出现发动机-车轮互相激励的数值发散；空中/换挡/空挡时
/// 轮端扭矩归零由 <see cref="VehicleController"/> 与本类共同保证。</para>
/// </summary>
public sealed class Powertrain {
    public readonly EngineComponent Engine;
    public readonly ClutchComponent Clutch;
    public readonly TransmissionComponent Transmission;
    public readonly TorqueConverterComponent Converter;

    private readonly List<DifferentialComponent> _axleDiffs = new();
    private readonly List<float> _axleBias = new();
    private readonly bool _automatic;
    private readonly bool _useConverter;
    private float _totalBias;
    private float _avgWheelRadius = 0.52f;
    private float _prevForwardSpeed;
    private float _smoothedAccel;

    public Powertrain(VehiclePreset preset, List<VehicleAxle> axles) {
        TransmissionPreset transmissionPreset = preset.Transmission ?? new TransmissionPreset();
        Engine = new EngineComponent(preset.Engine ?? new EnginePreset());
        Clutch = new ClutchComponent();
        Transmission = new TransmissionComponent(transmissionPreset);
        Converter = new TorqueConverterComponent(transmissionPreset, preset.Engine);
        _automatic = transmissionPreset.Automatic;
        // 液力变矩器只用于自动挡：手动挡保留离合器的滑磨起步手感。
        _useConverter = transmissionPreset.Automatic && transmissionPreset.TorqueConverterEnabled;

        float radiusSum = 0f;
        int radiusCount = 0;
        foreach (VehicleAxle axle in axles) {
            if (!axle.Preset.IsPowered) {
                continue;
            }
            var diff = new DifferentialComponent(
                new WheelComponent(axle.Left),
                new WheelComponent(axle.Right),
                axle.Preset.Differential);
            _axleDiffs.Add(diff);
            _axleBias.Add(Mathf.Max(axle.Preset.PowerBias, 0f));
            _totalBias += Mathf.Max(axle.Preset.PowerBias, 0f);
            radiusSum += axle.Left.Radius + axle.Right.Radius;
            radiusCount += 2;
        }
        if (_totalBias <= 0f) {
            _totalBias = 1f;
        }
        if (radiusCount > 0) {
            _avgWheelRadius = radiusSum / radiusCount;
        }
    }

    public float EngineRpm => Engine.Rpm;
    public int Gear => Transmission.Gear;
    public float ClutchEngagement => _useConverter ? (Transmission.IsShifting ? 0f : 1f) : Clutch.Engagement;
    public bool HasDrivenAxles => _axleDiffs.Count > 0;

    /// <summary>本帧排气制动是否在产生倒拖扭矩（HUD/遥测用，由 DrivingSystems 设置开关）。</summary>
    public bool EngineBrakeActive => Engine.ExhaustBrakeActive;

    /// <summary>变矩器当前扭矩放大倍率（调试/遥测用）。</summary>
    public float ConverterTorqueMultiplier => Converter.TorqueMultiplier;

    /// <summary>变矩器锁止离合器是否接合（调试/遥测用）。</summary>
    public bool ConverterLocked => Converter.IsLocked;

    /// <summary>
    /// 设置驾驶员排气制动开关（由 <see cref="VehicleDrivingSystems"/> 根据 EngineBrakeToggle 调用）。
    /// 开关只在收油且车速足够时才会实际产生制动力矩（逻辑在 <see cref="EngineComponent"/>）。
    /// </summary>
    public void SetEngineBrakeActive(bool active) {
        Engine.ExhaustBrakeRequested = active;
    }

    /// <summary>推进一个物理步，把驱动扭矩写到驱动轮上。</summary>
    public void Update(float throttle, float clutchInput, bool shiftUp, bool shiftDown, float forwardSpeed, float dt) {
        if (dt < 1e-6f) {
            dt = 1e-6f;
        }

        // ---- 驱动轮平均角速度（按 PowerBias 加权）----
        float drivetrainW = 0f;
        for (int i = 0; i < _axleDiffs.Count; i++) {
            drivetrainW += _axleDiffs[i].AverageAngularVelocity * _axleBias[i];
        }
        drivetrainW /= _totalBias;

        // ---- 纵向加速度估计（平滑，供换挡规律做上下坡迟滞）----
        float rawAccel = (forwardSpeed - _prevForwardSpeed) / dt;
        _prevForwardSpeed = forwardSpeed;
        _smoothedAccel = Mathf.Lerp(_smoothedAccel, Mathf.Clamp(rawAccel, -4f, 4f),
            1f - Mathf.Exp(-dt / 0.3f));

        // ---- 换挡规律：轮端/路速反推的涡轮转速先用较小值，避免驱动轮空转造成虚升挡； ----
        // 但液力变矩器解锁时发动机转速领先涡轮（滑差），全油门下若只用涡轮转速换挡，会出现
        // “发动机已到限速器、涡轮还没到升挡点”从而掉扭矩的死锁。因此换挡判断取上与发动机转速
        // 的较大值：升挡点回到发动机转速口径（真实自动变速箱也主要按发动机/输出轴转速换挡）。
        float totalRatio = Transmission.TotalRatio;
        float wheelSpinRpm = Mathf.Abs(drivetrainW * totalRatio) * 60f / Mathf.Tau;
        float roadOmega = _avgWheelRadius > 1e-4f ? Mathf.Abs(forwardSpeed) / _avgWheelRadius : 0f;
        float roadSpeedRpm = Mathf.Abs(roadOmega * totalRatio) * 60f / Mathf.Tau;
        float turbineShiftRpm = Mathf.Min(wheelSpinRpm, roadSpeedRpm);
        float shiftRpm = Mathf.Max(turbineShiftRpm, Engine.Rpm);
        Transmission.Update(shiftRpm, forwardSpeed, throttle, _smoothedAccel,
            shiftUp, shiftDown, dt);

        totalRatio = Transmission.TotalRatio;
        float turbineRpm = Mathf.Abs(drivetrainW * totalRatio) * 60f / Mathf.Tau;
        bool gearEngaged = Transmission.Gear != 0 && Mathf.Abs(totalRatio) > 1e-4f;

        // ---- 发动机转速目标 & 扭矩传递 ----
        float transmittedTorque;
        if (_useConverter) {
            // 自动挡：变矩器承担起步滑差，换挡时短时断开（发动机自由降转）。
            float targetRpm = Converter.ComputeEngineRpmTarget(
                turbineRpm, throttle, gearEngaged, Transmission.IsShifting,
                forwardSpeed, Engine.IdleRpm, Engine.MaxRpm, dt);
            Engine.Update(throttle, targetRpm, dt);

            if (!gearEngaged || Transmission.IsShifting) {
                transmittedTorque = 0f;
            } else {
                // 容量因子限制泵轮吸功扭矩，再做变矩（放大/倒拖）。
                float pumpTorque = Converter.ApplyCapacityLimit(Engine.OutputTorque, Engine.Rpm);
                transmittedTorque = Converter.TransformTorque(pumpTorque);
            }
        } else {
            // 手动挡：离合器滑磨起步，发动机转速在自由转速与轮端转速之间按接合度混合。
            Clutch.Update(clutchInput, Transmission.IsShifting, turbineRpm, forwardSpeed,
                Engine.Rpm, Engine.IdleRpm, throttle);
            float freeRevRpm = Mathf.Lerp(Engine.IdleRpm, Engine.MaxRpm, Mathf.Clamp(throttle, 0f, 1f));
            float coupledRpm = Mathf.Max(Engine.IdleRpm, turbineRpm);
            float targetRpm = Mathf.Lerp(freeRevRpm, coupledRpm, Clutch.Engagement);
            Engine.Update(throttle, targetRpm, dt);

            transmittedTorque = gearEngaged && !Transmission.IsShifting
                ? Engine.OutputTorque * Clutch.Engagement
                : 0f;
        }

        // ---- 轮端扭矩 = 涡轮/离合输出 × 挡比 × 主减 × 机械效率 ----
        float wheelTorque = transmittedTorque * totalRatio * Transmission.Efficiency;

        bool neutral = !gearEngaged;
        for (int i = 0; i < _axleDiffs.Count; i++) {
            if (neutral) {
                _axleDiffs[i].OutputA.ApplyMotorTorque(0f);
                _axleDiffs[i].OutputB.ApplyMotorTorque(0f);
            } else {
                float axleTorque = wheelTorque * (_axleBias[i] / _totalBias);
                _axleDiffs[i].Distribute(axleTorque);
            }
        }
    }
}
