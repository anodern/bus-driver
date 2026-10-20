using System.Collections.Generic;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// 气压制动系统：把脚刹踏板当作“压力(bar)命令”，模拟储气筒、制动阀建压/释压速率、
/// 载荷感知前后轴分配、弹簧驻车制动（失压自动抱死）与挂车从动制动。
///
/// <para><b>为什么是压力而不是扭矩</b>：重型车制动踏板通过双回路制动阀给各轴制动气室一个压力，
/// 压力经凸轮/盘式制动器变成轮端制动扭矩。压力有建立/释放速率，所以重车踩刹车会“慢半拍”；
/// 储气筒容量有限，连续制动会消耗空气，空压机再慢慢补气；压力过低时弹簧驻车制动自动抱死。
/// 这些特性是旧版“踏板→扭矩直接插值”模型表现不出来的。</para>
///
/// <para><b>轮端扭矩映射</b>：
/// 服务制动 = 2 × 轴份额 × 压力比例 × <see cref="VehiclePreset.MaxBrakeTorque"/> × 轴制动系数。
/// 系数 2 的含义：<see cref="BrakeSystemPreset.FrontBrakeShare"/>=0.5（前后各半）时，
/// 每个车轮都获得其额定 <see cref="VehiclePreset.MaxBrakeTorque"/>；前轴份额越大，前轮越高。
/// 轴向分配先按固定 <see cref="BrakeSystemPreset.FrontBrakeShare"/> 分前后，再按
/// <see cref="BrakeSystemPreset.LoadSensingProportioning"/> 用实际轴荷修正（后轴减载 → 少给后轮压力，
/// 防止后轮先抱死）。</para>
///
/// <para><b>签名兼容</b>：<see cref="Update"/> 保持 (brakeInput, handbrakeInput, axles, dt)，
/// 挂车/牵引车共用；挂车通过 <see cref="VehiclePreset.IsTrailer"/> 使用均分逻辑，
/// 由 <c>TrailerHitchModule</c> 每帧复制牵引车制动输入。</para>
///
/// <para><b>调参</b>：制动太“硬” → 降 <see cref="BrakeSystemPreset.ApplyRateBarPerSecond"/>；
/// 制动距离太长 → 增大 <see cref="VehiclePreset.MaxBrakeTorque"/> 或
/// <see cref="BrakeSystemPreset.MaxServicePressureBar"/>；前轮抱死太早 → 降
/// <see cref="BrakeSystemPreset.FrontBrakeShare"/> 或调 <see cref="BrakeSystemPreset.LoadSensingStrength"/>。</para>
/// </summary>
public sealed class BrakeController {
    private readonly VehiclePreset _preset;
    private readonly BrakeSystemPreset _air;

    private float _serviceBar;        // 制动管路压力（bar，尚未按储气筒余量限制）
    private float _reservoirBar;      // 储气筒压力（bar）
    private float _springFraction;    // 弹簧驻车制动施加程度 [0..1]
    private float _legacyPressure;    // AirBrakes=false 时的归一化踏板压力

    /// <summary>旧接口：归一化制动压力 [0..1]（气压模式 = 实际管路压力 / 最大服务压力）。</summary>
    public float Pressure => _air.AirBrakes
        ? (_air.MaxServicePressureBar > 1e-3f ? BrakePressureBar / _air.MaxServicePressureBar : 0f)
        : _legacyPressure;

    /// <summary>实际作用到制动气室的服务制动压力 (bar)，受储气筒余量限制。</summary>
    public float BrakePressureBar { get; private set; }

    /// <summary>储气筒压力 (bar)。</summary>
    public float ReservoirPressureBar => _reservoirBar;

    /// <summary>制动系统是否使用气压模型。</summary>
    public bool AirBrakesEnabled => _air.AirBrakes;

    /// <summary>低压报警（储气筒压力低于阈值）。</summary>
    public bool LowPressureWarning => _air.AirBrakes && _reservoirBar < _air.MinimumWarningPressureBar;

    /// <summary>
    /// 驻车制动手柄请求（由 <see cref="VehicleDrivingSystems"/> 在 ParkingBrakeToggle 时翻转；
    /// 气压不足时即使未请求弹簧制动也会自动抱死）。
    /// </summary>
    public bool ParkingBrakeRequested { get; set; }

    /// <summary>弹簧驻车制动实际施加程度 [0..1]（0 = 完全释放，1 = 完全抱死）。</summary>
    public float SpringBrakeFraction => _springFraction;

    /// <summary>弹簧驻车制动是否已抱死（HUD/Aids 用）。</summary>
    public bool ParkingBrakeEngaged => _springFraction > 0.15f;

    /// <summary>本车的制动系统配置（只读，供 HUD/测试查询）。</summary>
    public BrakeSystemPreset Settings => _air;

    public BrakeController(VehiclePreset preset) {
        _preset = preset;
        _air = preset?.BrakeSystem ?? new BrakeSystemPreset();
        _reservoirBar = Mathf.Max(_air.NominalPressureBar, 0f);
    }

    /// <summary>重置空气系统（储气筒充满、管路排空、弹簧制动释放）。测试/重生车辆时使用。</summary>
    public void ResetAirSystem() {
        _serviceBar = 0f;
        _legacyPressure = 0f;
        BrakePressureBar = 0f;
        _reservoirBar = Mathf.Max(_air.NominalPressureBar, 0f);
        _springFraction = 0f;
        ParkingBrakeRequested = false;
    }

    /// <summary>直接设置储气筒压力 (bar)，用于低气压/故障场景与无头测试。</summary>
    public void SetReservoirPressureBar(float bar) {
        _reservoirBar = Mathf.Clamp(bar, 0f, Mathf.Max(_air.NominalPressureBar * 1.2f, bar));
    }

    /// <summary>消耗储气筒压力（bar，正值），例如测试连续点刹造成气压不足。</summary>
    public void DrainReservoir(float bar) {
        _reservoirBar = Mathf.Max(0f, _reservoirBar - Mathf.Max(bar, 0f));
    }

    /// <summary>
    /// 每物理步更新气压系统并向所有轴写制动扭矩。
    /// </summary>
    /// <param name="brakeInput">脚刹踏板 [0..1]（压力命令）。</param>
    /// <param name="handbrakeInput">手刹/驻车手柄 [0..1]（模拟量，兼容旧输入）。</param>
    /// <param name="axles">运行时轴列表（可为空：仅推进气压状态，测试复位用）。</param>
    /// <param name="dt">物理步长 (s)。</param>
    public void Update(float brakeInput, float handbrakeInput, List<VehicleAxle> axles, float dt) {
        if (dt <= 1e-6f) {
            return;
        }

        float brake = Mathf.Clamp(brakeInput, 0f, 1f);
        float hand = Mathf.Clamp(handbrakeInput, 0f, 1f);
        float maxService = Mathf.Max(_air.MaxServicePressureBar, 1e-3f);

        if (_air.AirBrakes) {
            UpdateAirSystem(brake, dt);
        } else {
            // 兼容模式：踏板 → 归一化压力一阶滞后（旧行为），无储气筒/弹簧逻辑。
            _reservoirBar = Mathf.Max(_air.NominalPressureBar, 0f);
            float tau = Mathf.Max(_preset?.BrakeResponseTime ?? 0.15f, 1e-3f);
            _legacyPressure = Mathf.Lerp(_legacyPressure, brake, 1f - Mathf.Exp(-dt / tau));
            BrakePressureBar = _legacyPressure * maxService;
            AdvanceSpringBrake(ParkingBrakeRequested, dt);
        }

        ApplyToAxles(hand, axles, maxService);
    }

    private void UpdateAirSystem(float brake, float dt) {
        float nominal = Mathf.Max(_air.NominalPressureBar, 1e-3f);

        // ---- 空压机补气：始终朝额定压力恢复（真实系统由发动机驱动，这里简化成常开）----
        _reservoirBar = Mathf.MoveToward(_reservoirBar, nominal,
            Mathf.Max(_air.CompressorRateBarPerSecond, 0f) * dt);

        // ---- 管路压力按 apply/release 速率跟随踏板命令 ----
        float targetBar = brake * Mathf.Max(_air.MaxServicePressureBar, 0f);
        float previous = _serviceBar;
        float rate = targetBar > _serviceBar
            ? Mathf.Max(_air.ApplyRateBarPerSecond, 0f)
            : Mathf.Max(_air.ReleaseRateBarPerSecond, 0f);
        _serviceBar = Mathf.MoveToward(_serviceBar, targetBar, rate * dt);

        // ---- 建压消耗压缩空气（释放时排入大气，不再回收）----
        if (_serviceBar > previous && _air.ReservoirConsumptionPerBar > 0f) {
            _reservoirBar = Mathf.Max(0f,
                _reservoirBar - (_serviceBar - previous) * _air.ReservoirConsumptionPerBar);
        }

        // ---- 储气筒余量限制实际可用压力；压力越低制动力越弱 ----
        float available = Mathf.Max(0f, _reservoirBar - Mathf.Max(_air.ServicePressureSafetyMarginBar, 0f));
        BrakePressureBar = Mathf.Min(_serviceBar, available);

        // ---- 弹簧驻车制动：手柄请求或储气筒压力不足时抱死（fail-safe）----
        bool springWanted = ParkingBrakeRequested
                            || _reservoirBar < _air.ParkingBrakeReleasePressureBar;
        AdvanceSpringBrake(springWanted, dt);
    }

    private void AdvanceSpringBrake(bool requested, float dt) {
        float applyTime = Mathf.Max(_air.SpringBrakeApplySeconds, 0.02f);
        float releaseTime = Mathf.Max(_air.SpringBrakeReleaseSeconds, 0.02f);
        float delta = requested ? dt / applyTime : -dt / releaseTime;
        _springFraction = Mathf.Clamp(_springFraction + delta, 0f, 1f);
    }

    /// <summary>
    /// 计算并写入每轴左右轮的制动扭矩（服务制动 + 手刹/弹簧驻车制动）。
    /// 挂车与无转向轴的车全部按轴均分；牵引车按 FrontBrakeShare + 载荷感知比例阀分配。
    /// </summary>
    private void ApplyToAxles(float handbrake, List<VehicleAxle> axles, float maxService) {
        if (axles == null || axles.Count == 0) {
            return;
        }

        float pressureFraction = Mathf.Clamp(BrakePressureBar / maxService, 0f, 1f);
        float parkFraction = Mathf.Max(handbrake, _springFraction);
        float baseBrakeTorque = Mathf.Max(_preset?.MaxBrakeTorque ?? 0f, 0f);
        float handbrakeTorque = Mathf.Max(_preset?.HandbrakeTorque ?? 0f, 0f);
        bool trailer = _preset != null && _preset.IsTrailer;
        bool legacy = !_air.AirBrakes;

        int count = axles.Count;

        // 前轴组：优先取转向轴；没有转向轴时（挂车、全驱车）不区分前后。
        var frontMask = new bool[count];
        int frontCount = 0;
        for (int i = 0; i < count; i++) {
            if (!trailer && axles[i].Preset.IsSteering) {
                frontMask[i] = true;
                frontCount++;
            }
        }

        if (legacy) {
            // 兼容模式：旧式“每轮 = 压力 × 最大扭矩 × 轴系数”，不做 2× 份额缩放。
            foreach (VehicleAxle axle in axles) {
                float service = _legacyPressure * baseBrakeTorque * Mathf.Max(axle.Preset.BrakeCoefficient, 0f);
                float park = parkFraction * handbrakeTorque * Mathf.Max(axle.Preset.HandbrakeCoefficient, 0f);
                float torque = Mathf.Max(service + park, 0f);
                axle.Left.BrakeTorque = torque;
                axle.Right.BrakeTorque = torque;
            }
            return;
        }

        // ---- 轴向份额（沿左右各轮共享；sum(share)=1）----
        float[] share = new float[count];
        if (trailer || frontCount == 0) {
            // 挂车 / 无转向轴：各轴平均分配
            float equal = 1f / count;
            for (int i = 0; i < count; i++) {
                share[i] = equal;
            }
        } else {
            float frontShare = Mathf.Clamp(_air.FrontBrakeShare, 0f, 1f);
            int rearCount = count - frontCount;

            // 载荷感知比例阀：按后轴实际载荷 / 额定后轴载荷修正后轴份额，再归一化。
            float rearLoad = 0f;
            for (int i = 0; i < count; i++) {
                if (!frontMask[i]) {
                    rearLoad += Mathf.Max(axles[i].Load, 0f);
                }
            }
            float loadFactor = 1f;
            if (_air.LoadSensingProportioning && _air.LoadSensingStrength > 0f && rearLoad > 1f) {
                float nominalRearLoad = EstimateNominalRearLoad(axles, frontMask);
                if (nominalRearLoad > 1f) {
                    // 后轴实际载荷偏离额定值 → 后轴份额相应增减，强度由 LoadSensingStrength 控制
                    float ratio = Mathf.Clamp(rearLoad / nominalRearLoad, 0.5f, 1.15f);
                    loadFactor = Mathf.Lerp(1f, ratio, Mathf.Clamp(_air.LoadSensingStrength, 0f, 1f));
                }
            }

            float sensedRear = Mathf.Max(1f - frontShare, 0f) * loadFactor;
            float sum = frontShare + sensedRear;
            if (sum < 1e-4f) {
                frontShare = 1f;
                sensedRear = 0f;
                sum = 1f;
            }
            float frontPer = frontShare / sum / frontCount;
            float rearPer = rearCount > 0 ? sensedRear / sum / rearCount : 0f;
            for (int i = 0; i < count; i++) {
                share[i] = frontMask[i] ? frontPer : rearPer;
            }
        }

        for (int i = 0; i < count; i++) {
            VehicleAxle axle = axles[i];
            // 2 × 轴份额：份额 0.5/0.5 时每个车轮拿到其额定 MaxBrakeTorque。
            float servicePerWheel = 2f * share[i] * pressureFraction * baseBrakeTorque
                                    * Mathf.Max(axle.Preset.BrakeCoefficient, 0f);
            float park = parkFraction * handbrakeTorque
                         * Mathf.Max(axle.Preset.HandbrakeCoefficient, 0f);
            float torque = Mathf.Max(servicePerWheel + park, 0f);
            axle.Left.BrakeTorque = torque;
            axle.Right.BrakeTorque = torque;
        }
    }

    /// <summary>
    /// 由质量/质心/轴位估计“额定后轴载荷”(N)：用于载荷感知比例阀的参考值。
    /// 把转向轴视为前组、其余视为后组，用两组平均 Z 与质心 Z 的杠杆关系分配总重。
    /// </summary>
    private float EstimateNominalRearLoad(List<VehicleAxle> axles, bool[] frontMask) {
        float totalWeight = Mathf.Max(_preset?.Mass ?? 0f, 1f) * 9.81f;
        float zCom = _preset?.CenterOfMass.Z ?? 0f;

        float frontZ = 0f;
        int frontCount = 0;
        float rearZ = 0f;
        int rearCount = 0;
        for (int i = 0; i < axles.Count; i++) {
            if (frontMask[i]) {
                frontZ += axles[i].Preset.PositionZ;
                frontCount++;
            } else {
                rearZ += axles[i].Preset.PositionZ;
                rearCount++;
            }
        }
        if (frontCount == 0 || rearCount == 0) {
            return totalWeight * 0.5f;
        }
        frontZ /= frontCount;
        rearZ /= rearCount;
        float span = frontZ - rearZ;
        if (Mathf.Abs(span) < 0.2f) {
            return totalWeight * 0.5f;
        }
        // 质心越靠后，后轴分担越多（杠杆比）。
        float frontFraction = Mathf.Clamp((zCom - rearZ) / span, 0.2f, 0.8f);
        return totalWeight * (1f - frontFraction);
    }
}
