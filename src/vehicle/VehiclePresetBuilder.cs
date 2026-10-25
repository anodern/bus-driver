using System.Collections.Generic;
using BusDriver.Core.Vehicle.Powertrain;
using BusDriver.Core.fs.units;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// 把“代码内置预设 + SII 物理覆盖 + PMG 轴几何”合并成最终 <see cref="VehiclePreset"/>。
///
/// <para><b>SII 标定说明（重要）</b>：原版 Bus Driver (2007) 的 Prism3D 物理参数使用私有单位，
/// 不能直接当成 SI 单位使用。实测 <c>base/</c> 里的数据：
/// <list type="bullet">
/// <item><c>engine.torque</c>：多数车 110（city bus）/ 404（12 m coach）/ 362.9，
/// 另有 1073741824（2³⁰，占位“无限大”）。</item>
/// <item><c>transmission.ratios[0]</c> 是倒挡且为负数，<c>[1..]</c> 才是前进挡；
/// <c>differential_ratio</c> 2.8–5.2；<c>rpm_limit</c> 5000/6400/5.6e9 明显不是柴油机转速。</item>
/// <item><c>brakes.torque</c> 1000 或 999999（“非常强”），<c>balance</c> 0..1（1 = 全前轮）。</item>
/// <item><c>chasis.cdrag</c>≈1.0、<c>frontal_area</c>=100、<c>ccr</c> 50/75。</item>
/// </list>
/// 因此这里按“可解释的锚点 + 合理夹取”转换为本工程单位（详见各 Apply* 方法里的常量）：
/// 发动机扭矩线性标定 110→≈1000 Nm / 404→≈1950 Nm，并夹在 800–3200 Nm；
/// 刹车 legacy 1000 → 22000 Nm/轮（夹 10000–30000）；cdrag×frontal_area/10 夹 4–12 m²；
/// ccr×0.00016 → Crr（50→0.008）。所有映射都写在常量旁，便于按新证据调整。</para>
/// </summary>
public static class VehiclePresetBuilder {
    // ---------------------------------------------------------------------------------------------
    // SII 旧版单位标定常量（原版 2007 年私有单位 → 本工程 SI 单位）
    // ---------------------------------------------------------------------------------------------
    /// <summary>发动机扭矩标定：Nm = 650 + 3.2 × legacy。锚点：110 → 1002 Nm（城市客车），404 → 1943 Nm（12 m 客车）。</summary>
    private const float EngineTorqueOffsetNm = 650f;
    private const float EngineTorquePerLegacyUnit = 3.2f;
    /// <summary>发动机扭矩合理范围：重型商用车 800–3200 Nm。</summary>
    private const float EngineTorqueMinNm = 800f;
    private const float EngineTorqueMaxNm = 3200f;
    /// <summary>超过该值视为“无限大/未设置”占位（如 1073741824 = 2³⁰），保留基础预设扭矩。</summary>
    private const float EngineTorqueBogusAbove = 5000f;

    /// <summary>刹车 legacy 扭矩标定：Nm/轮 = legacy × 22。锚点：1000 → 22000 Nm（与 CityBus2Axle 的量级一致）。</summary>
    private const float BrakeTorqueLegacyScale = 22f;
    private const float BrakeTorqueMinNm = 10000f;
    private const float BrakeTorqueMaxNm = 30000f;
    /// <summary>旧数据 999999 表示“极强刹车”，按上限处理。</summary>
    private const float BrakeTorqueBogusAbove = 100000f;
    /// <summary>brake balance 夹取范围：全前/全后都破坏制动稳定性。</summary>
    private const float FrontBrakeShareMin = 0.25f;
    private const float FrontBrakeShareMax = 0.80f;

    /// <summary> frontal_area 旧单位约为 10 m²（全部数据都写 100）→ 乘 0.1 得真实迎风面积。</summary>
    private const float FrontalAreaLegacyScale = 0.1f;
    /// <summary>CdA 合理范围：12 m 客车/重卡 4–12 m²。</summary>
    private const float DragAreaMin = 4f;
    private const float DragAreaMax = 12f;
    /// <summary>滚动阻力：Crr = ccr × 0.00016。锚点：ccr 50 → 0.008，75 → 0.012。</summary>
    private const float CrrPerCcr = 0.00016f;
    private const float CrrMin = 0.005f;
    private const float CrrMax = 0.02f;

    /// <summary>发动机最高转速有效范围；旧数据 5000/6400/5.6e9 超出该范围时保留基础预设。</summary>
    private const float RpmLimitMin = 1200f;
    private const float RpmLimitMax = 3200f;
    /// <summary>主减速比有效范围；旧数据 2.8–5.2 均在此范围内。</summary>
    private const float FinalDriveMin = 1.5f;
    private const float FinalDriveMax = 8f;

    public static VehiclePreset BuildFromSii(
        DriveableVehicleData data,
        AxleGeometry[] axles,
        bool isTrailer = false,
        VehiclePreset? basePreset = null) {
        VehiclePreset preset = basePreset != null
            ? (VehiclePreset)basePreset.Duplicate(true)
            : isTrailer
                ? VehiclePresetFactory.SemiTrailer()
                : VehiclePresetFactory.CityBus2Axle();

        // 保证三套“驾驶仿真”资源存在（.tres 基础预设可能没填）。
        preset.TireModel ??= new TireModelPreset();
        preset.BrakeSystem ??= new BrakeSystemPreset();
        preset.DrivingAids ??= new DrivingAidsPreset();

        if (data != null) {
            if (!string.IsNullOrWhiteSpace(data.model)) {
                int slash = data.model.LastIndexOf('/');
                preset.DisplayName = slash >= 0
                    ? data.model[(slash + 1)..].Replace(".pmd", "")
                    : data.model;
            }

            ApplyWheelMass(preset, data.wheelMass);
            ApplyEngine(preset, data.engineData);
            ApplyTransmission(preset, data.transmissionData);
            ApplyBrakes(preset, data.brakesData);
            ApplyChassis(preset, data.chasisData);
            ApplyTireFriction(preset, data.wheelData);
        }

        if (axles != null && axles.Length > 0) {
            ApplyAxleGeometry(preset, axles);
        }

        ScaleSuspensionForMass(preset);
        return preset;
    }

    /// <summary>
    /// 发动机：把旧版 torque 标定成 Nm。映射公式与锚点见本类顶部常量说明。
    /// </summary>
    static void ApplyEngine(VehiclePreset preset, EngineData engine) {
        if (engine == null || preset.Engine == null) {
            return;
        }
        preset.Engine.MaxTorque = CalibrateEngineTorqueNm(engine.torque, preset.Engine.MaxTorque);
    }

    /// <summary>旧版发动机扭矩 → Nm（含占位值与夹取处理）。</summary>
    static float CalibrateEngineTorqueNm(float legacyTorque, float fallbackNm) {
        if (!float.IsFinite(legacyTorque) || legacyTorque <= 0f) {
            return Mathf.Clamp(fallbackNm, EngineTorqueMinNm, EngineTorqueMaxNm);
        }
        if (legacyTorque > EngineTorqueBogusAbove) {
            // 2³⁰ 之类的占位值：没有有效信息，沿用基础预设的物理扭矩（只做安全夹取）。
            return Mathf.Clamp(fallbackNm, EngineTorqueMinNm, EngineTorqueMaxNm);
        }
        float nm = EngineTorqueOffsetNm + EngineTorquePerLegacyUnit * legacyTorque;
        return Mathf.Clamp(nm, EngineTorqueMinNm, EngineTorqueMaxNm);
    }

    /// <summary>
    /// 变速箱：旧数据 ratios[0] = 倒挡（负值），ratios[1..] = 前进挡；differential_ratio 与
    /// rpm_limit 也按有效范围校验。前进挡少于 2 个（如 byd 数据只有 1 个）时保留基础预设。
    /// </summary>
    static void ApplyTransmission(VehiclePreset preset, TransmissionData tx) {
        if (tx == null || preset.Transmission == null) {
            return;
        }

        var forward = new List<float>();
        float reverseMagnitude = 0f;
        if (tx.Ratios != null) {
            foreach (float ratio in tx.Ratios) {
                if (!float.IsFinite(ratio)) {
                    continue;
                }
                if (ratio < -0.25f && ratio > -25f) {
                    // 倒挡：旧数据只给一个负值，取其幅值。
                    if (reverseMagnitude <= 0f) {
                        reverseMagnitude = -ratio;
                    }
                } else if (ratio > 0.25f && ratio < 25f) {
                    forward.Add(ratio);
                }
            }
        }

        if (forward.Count >= 2) {
            preset.Transmission.ForwardGearRatios = forward.ToArray();
            if (reverseMagnitude > 0.25f) {
                preset.Transmission.ReverseGearRatio = reverseMagnitude;
            }
        }

        float finalDrive = tx.DifferentialRatio;
        if (float.IsFinite(finalDrive) && finalDrive >= FinalDriveMin && finalDrive <= FinalDriveMax) {
            preset.Transmission.FinalDriveRatio = finalDrive;
        }

        float rpmLimit = tx.RpmLimit;
        if (preset.Engine != null
            && float.IsFinite(rpmLimit)
            && rpmLimit >= RpmLimitMin
            && rpmLimit <= RpmLimitMax) {
            preset.Engine.MaxRpm = rpmLimit;
        }
    }

    /// <summary>
    /// 制动：旧版刹车 torque 标定成 Nm/轮；balance（0=全后 … 1=全前）→ FrontBrakeShare。
    /// </summary>
    static void ApplyBrakes(VehiclePreset preset, BrakesData brakes) {
        preset.BrakeSystem ??= new BrakeSystemPreset();
        if (brakes == null) {
            return;
        }

        if (float.IsFinite(brakes.torque) && brakes.torque > 0f) {
            float perWheel = brakes.torque > BrakeTorqueBogusAbove
                ? BrakeTorqueMaxNm
                : brakes.torque * BrakeTorqueLegacyScale;
            preset.MaxBrakeTorque = Mathf.Clamp(perWheel, BrakeTorqueMinNm, BrakeTorqueMaxNm);
        }

        if (float.IsFinite(brakes.balance) && brakes.balance >= 0f && brakes.balance <= 1f) {
            preset.BrakeSystem.FrontBrakeShare =
                Mathf.Clamp(brakes.balance, FrontBrakeShareMin, FrontBrakeShareMax);
        }
    }

    /// <summary>
    /// 底盘阻力：cdrag × frontal_area 换算成 CdA（夹 4–12 m²）；ccr 换算成滚动阻力系数 Crr。
    /// </summary>
    static void ApplyChassis(VehiclePreset preset, ChasisData chassis) {
        preset.TireModel ??= new TireModelPreset();
        if (chassis == null) {
            return;
        }

        if (float.IsFinite(chassis.cdrag) && float.IsFinite(chassis.frontalArea)
            && chassis.cdrag > 0f && chassis.frontalArea > 0f) {
            float dragArea = chassis.cdrag * chassis.frontalArea * FrontalAreaLegacyScale;
            preset.DragArea = Mathf.Clamp(dragArea, DragAreaMin, DragAreaMax);
        }

        if (float.IsFinite(chassis.ccr) && chassis.ccr > 0f) {
            float crr = chassis.ccr * CrrPerCcr;
            preset.TireModel.RollingResistanceCoefficient =
                Mathf.Clamp(crr, CrrMin, CrrMax);
        }
    }

    /// <summary>
    /// Adds an extra mass (e.g. battery pack + motor from an electrified profile) to the chassis mass
    /// exactly once and re-scales the per-wheel spring/load capacity for the new axle loads.
    /// </summary>
    /// <param name="preset">Preset to mutate.</param>
    /// <param name="extraMassKg">Mass to add, kg (negative values remove mass).</param>
    public static void ApplyMassDelta(VehiclePreset preset, float extraMassKg) {
        if (preset == null || !float.IsFinite(extraMassKg) || Mathf.Abs(extraMassKg) < 1e-4f) {
            return;
        }
        preset.Mass = Mathf.Max(preset.Mass + extraMassKg, 1f);
        ScaleSuspensionForMass(preset);
    }

    /// <summary>
    /// Binds an already-validated electrified profile to a merged preset: copies the profile,
    /// removes the diesel engine/transmission for a battery-electric profile and accounts the
    /// profile masses exactly once. Call after <see cref="BuildFromSii"/>; the caller reports
    /// validation failures (a profile is never silently replaced by a diesel powertrain).
    /// </summary>
    public static void ApplyElectrifiedProfile(
        VehiclePreset preset,
        ElectrifiedPowertrainPreset profile,
        bool includeProfileMass = true) {
        if (preset == null || profile == null) {
            return;
        }

        // A base preset that already carries an electrified profile has already counted the
        // battery/motor mass (factory-built BEV presets); never add it a second time.
        bool massAlreadyCounted = preset.Electrified != null;
        preset.Electrified = profile;

        if (profile.Kind == PowertrainKind.BatteryElectric) {
            preset.Engine = null;
            preset.Transmission = null;
        }

        if (includeProfileMass && !massAlreadyCounted) {
            ApplyMassDelta(preset, profile.BatteryMassKg + profile.MotorMassKg);
        }
    }

    /// <summary>
    /// 按质量与轴荷布局抬高每轮弹簧容量：牵引车默认值假设多轮分担，而两轴客车约 60% 重量在后轴。
    /// </summary>
    static void ScaleSuspensionForMass(VehiclePreset preset) {
        if (preset?.Axles == null || preset.Axles.Count == 0 || preset.Mass <= 0f) {
            return;
        }

        const float gravity = 9.81f;
        const float springHeadroom = 2.6f;
        const float loadRatingHeadroom = 2.0f;
        float totalWeight = preset.Mass * gravity;

        for (int i = 0; i < preset.Axles.Count; i++) {
            AxlePreset axle = preset.Axles[i];
            if (axle.Wheel == null) {
                continue;
            }

            float axleWeight = EstimateAxleWeight(preset, i, totalWeight);
            float perWheel = axleWeight * 0.5f;
            axle.Wheel.SpringMaxForce = Mathf.Max(axle.Wheel.SpringMaxForce, perWheel * springHeadroom);
            axle.Wheel.LoadRating = Mathf.Max(axle.Wheel.LoadRating, perWheel * loadRatingHeadroom);
        }
    }

    static float EstimateAxleWeight(VehiclePreset preset, int axleIndex, float totalWeight) {
        int count = preset.Axles.Count;
        if (count <= 1) {
            return totalWeight;
        }

        if (count == 2) {
            float zCom = preset.CenterOfMass.Z;
            float z0 = preset.Axles[0].PositionZ;
            float z1 = preset.Axles[1].PositionZ;
            float zFront = z0 > z1 ? z0 : z1;
            float zRear = z0 > z1 ? z1 : z0;
            float span = zFront - zRear;
            if (span < 0.1f) {
                return totalWeight * 0.5f;
            }

            float rearWeight = totalWeight * (zFront - zCom) / span;
            float frontWeight = totalWeight - rearWeight;
            bool isFrontAxle = preset.Axles[axleIndex].PositionZ >= (zFront + zRear) * 0.5f;
            return isFrontAxle ? frontWeight : rearWeight;
        }

        return totalWeight / count;
    }

    static void ApplyAxleGeometry(VehiclePreset preset, AxleGeometry[] axles) {
        while (preset.Axles.Count < axles.Length) {
            AxlePreset template = preset.Axles.Count > 0
                ? preset.Axles[preset.Axles.Count - 1]
                : new AxlePreset();
            preset.Axles.Add((AxlePreset)template.Duplicate(true));
        }

        for (int i = 0; i < axles.Length; i++) {
            AxleGeometry geo = axles[i];
            AxlePreset axle = preset.Axles[i];
            axle.Name = geo.Name;
            axle.PositionZ = geo.PositionZ;
            axle.MountHeight = geo.MountHeight;
            axle.TrackWidth = geo.TrackWidth;
            axle.IsSteering = geo.IsSteering;
            axle.IsPowered = geo.IsPowered;
        }

        while (preset.Axles.Count > axles.Length) {
            preset.Axles.RemoveAt(preset.Axles.Count - 1);
        }
    }

    static void ApplyWheelMass(VehiclePreset preset, float wheelMass) {
        if (wheelMass <= 0f) {
            return;
        }
        foreach (AxlePreset axle in preset.Axles) {
            if (axle.Wheel != null) {
                axle.Wheel.Mass = wheelMass;
            }
        }
    }

    static void ApplyTireFriction(VehiclePreset preset, WheelData wheel) {
        if (wheel?.PacejkaLongitudinal?.a == null || wheel.PacejkaLongitudinal.a.Length == 0) {
            return;
        }
        preset.DefaultFriction = FrictionPreset.FromPacejkaCoefficients(wheel.PacejkaLongitudinal.a);
    }
}
