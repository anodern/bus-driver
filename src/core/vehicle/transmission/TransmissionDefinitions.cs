using System;
using System.Collections.Generic;

namespace BusDriver.Core.Vehicle.Transmission;

// ------------------------------------------------------------------------------------------------
// Engine definition: the torque curve and operating parameters are pure data so the transmission
// core (and the headless bench) can evaluate them without Godot. The Godot EnginePreset is sampled
// into this structure by the loader (docs/transmission-development-plan.md §3.1).
// ------------------------------------------------------------------------------------------------

public struct EngineCurvePoint {
    public float Rpm;
    public float TorqueNm;

    public EngineCurvePoint(float rpm, float torqueNm) {
        Rpm = rpm;
        TorqueNm = torqueNm;
    }
}

/// <summary>Engine torque curve + operating envelope. Torque is the full-load brake torque.</summary>
public sealed class EngineDefinition {
    public string Id = "engine";
    public float MaxTorqueNm = 1600f;
    public float IdleRpm = 600f;
    public float MaxRpm = 2200f;
    public float PeakTorqueRpm = 1200f;
    public float IdleTorqueFraction = 0.55f;
    public float MaxRpmTorqueFraction = 0.70f;
    public float InertiaKgM2 = 2.5f;

    /// <summary>Mechanical + accessory drag at idle, N·m (positive magnitude).</summary>
    public float FrictionTorqueNm = 60f;

    /// <summary>Additional drag per rad/s above idle, N·m/(rad/s).</summary>
    public float BrakingCoeffNmPerRadPerSec = 1.2f;

    /// <summary>Net idle creep torque the governor targets when the pedal is released, N·m.</summary>
    public float IdleCreepTorqueNm = 34f;

    /// <summary>Idle governor proportional gain, N·m/rpm.</summary>
    public float IdleGovernorGainNmPerRpm = 3f;

    /// <summary>Exhaust brake torque at rated speed, N·m.</summary>
    public float ExhaustBrakeTorqueNm = 420f;

    /// <summary>Drag torque while being cranked by the motor (no combustion), N·m.</summary>
    public float CrankingDragTorqueNm = 140f;

    /// <summary>
    /// Starter-motor torque while cranking a diesel that has no integrated starter/generator, N·m.
    /// It has to beat <see cref="CrankingDragTorqueNm"/> plus friction to reach <see cref="StartRpm"/>
    /// within <see cref="StartSeconds"/> (11 L bus starters sit around 600-800 N·m at the flywheel).
    /// </summary>
    public float StarterTorqueNm = 700f;

    /// <summary>Speed at which a cranked engine is considered started, rpm.</summary>
    public float StartRpm = 420f;

    /// <summary>Minimum crank time before the engine may fire, s (physical starter/ignition delay).</summary>
    public float StartSeconds = 0.7f;

    /// <summary>Speed below which a stopping engine is considered off, rpm.</summary>
    public float StopRpm = 150f;

    /// <summary>
    /// Speed at or below which a loaded engine dies (stalls) instead of being held by the idle
    /// governor, rpm. Only used by models that allow stalling (manual gearboxes).
    /// </summary>
    public float StallRpm = 350f;

    /// <summary>
    /// How long the engine has to stay below <see cref="StallRpm"/> before it is considered stalled, s.
    /// A short dwell keeps single-substep numerical dips from killing the engine.
    /// </summary>
    public float StallSeconds = 0.10f;

    /// <summary>
    /// Compression (motoring) drag of a dead engine at <see cref="MotoringReferenceRpm"/>, N·m.
    /// A stalled or shut-down diesel that the wheels keep turning has to pump air through closed
    /// valves, which is far larger than the bearing friction in <see cref="FrictionTorqueNm"/>: an
    /// ~11 L bus engine needs 200-300 N·m to be motored around 1000 rpm. This is the torque a driver
    /// feels as engine braking when a manual bus is dragged in gear with a dead engine.
    /// </summary>
    public float MotoringTorqueNm = 240f;

    /// <summary>
    /// Crankshaft speed at which <see cref="MotoringTorqueNm"/> is reached, rpm. The motoring torque
    /// scales linearly with speed below it and saturates at 1.8x above it.
    /// </summary>
    public float MotoringReferenceRpm = 1000f;

    /// <summary>Optional explicit full-load curve. Empty = use the built-in heavy-diesel shape.</summary>
    public List<EngineCurvePoint> Curve = new();

    /// <summary>Full-load brake torque at <paramref name="rpm"/> (not multiplied by pedal).</summary>
    public float EvaluateFullLoadTorqueNm(float rpm) {
        if (!float.IsFinite(rpm)) {
            return 0f;
        }
        if (Curve.Count >= 2) {
            return InterpolateCurve(rpm);
        }
        float idle = IdleRpm;
        float max = MathF.Max(MaxRpm, idle + 1f);
        float t = Math.Clamp((rpm - idle) / (max - idle), 0f, 1f);
        float peakT = Math.Clamp((PeakTorqueRpm - idle) / (max - idle), 0.05f, 0.95f);
        if (t <= peakT) {
            float rise = TransmissionMath.SmoothStep01(t / peakT);
            return TransmissionMath.Lerp(IdleTorqueFraction, 1f, rise) * MaxTorqueNm;
        }
        float fall = TransmissionMath.SmoothStep01((t - peakT) / (1f - peakT));
        return TransmissionMath.Lerp(1f, MaxRpmTorqueFraction, fall) * MaxTorqueNm;
    }

    private float InterpolateCurve(float rpm) {
        if (rpm <= Curve[0].Rpm) {
            return MathF.Max(Curve[0].TorqueNm, 0f);
        }
        int last = Curve.Count - 1;
        if (rpm >= Curve[last].Rpm) {
            return MathF.Max(Curve[last].TorqueNm, 0f);
        }
        for (int i = 1; i <= last; i++) {
            if (rpm <= Curve[i].Rpm) {
                EngineCurvePoint a = Curve[i - 1];
                EngineCurvePoint b = Curve[i];
                float span = MathF.Max(b.Rpm - a.Rpm, 1e-3f);
                float f = (rpm - a.Rpm) / span;
                return MathF.Max(TransmissionMath.Lerp(a.TorqueNm, b.TorqueNm, f), 0f);
            }
        }
        return MathF.Max(Curve[last].TorqueNm, 0f);
    }

    /// <summary>Mechanical/pumping drag at <paramref name="rpm"/> (positive magnitude).</summary>
    public float DragTorqueNm(float rpm) {
        float overIdleRad = MathF.Max(0f, rpm - IdleRpm) * TransmissionMath.TwoPi / 60f;
        return MathF.Max(0f, FrictionTorqueNm + BrakingCoeffNmPerRadPerSec * overIdleRad);
    }

    /// <summary>
    /// Drag torque of a dead (stalled or shut-down) engine at <paramref name="rpm"/>, positive
    /// magnitude: bearing/accessory friction plus the compression work needed to keep turning a
    /// non-firing engine. Zero at standstill; from there it scales with speed, which is why a bus
    /// rolling in gear with a stalled engine slows down hard instead of free-wheeling.
    /// </summary>
    public float DeadEngineDragTorqueNm(float rpm) {
        if (!float.IsFinite(rpm) || rpm <= 0f) {
            return 0f;
        }
        float reference = MathF.Max(MotoringReferenceRpm, 1f);
        float speedScale = Math.Clamp(rpm / reference, 0f, 1.8f);
        return FrictionTorqueNm + MotoringTorqueNm * speedScale;
    }

    public EngineDefinition Clone() {
        var copy = (EngineDefinition)MemberwiseClone();
        copy.Curve = new List<EngineCurvePoint>(Curve);
        return copy;
    }

    public void Validate(List<string> errors, string path) {
        TransmissionValidation.RequirePositive(errors, $"{path}.max_torque_nm", MaxTorqueNm, 1f);
        TransmissionValidation.RequirePositive(errors, $"{path}.idle_rpm", IdleRpm, 50f);
        TransmissionValidation.RequirePositive(errors, $"{path}.max_rpm", MaxRpm, IdleRpm + 1f);
        TransmissionValidation.RequirePositive(errors, $"{path}.inertia_kg_m2", InertiaKgM2, 1e-3f);
        TransmissionValidation.RequireFinite(errors, $"{path}.friction_torque_nm", FrictionTorqueNm, 0f, MaxTorqueNm);
        TransmissionValidation.RequireFinite(errors, $"{path}.braking_coeff", BrakingCoeffNmPerRadPerSec, 0f, 50f);
        TransmissionValidation.RequireFinite(errors, $"{path}.idle_creep_torque_nm", IdleCreepTorqueNm, 0f, MaxTorqueNm);
        TransmissionValidation.RequireFinite(errors, $"{path}.idle_governor_gain", IdleGovernorGainNmPerRpm, 0f, 100f);
        TransmissionValidation.RequireFinite(errors, $"{path}.exhaust_brake_torque_nm", ExhaustBrakeTorqueNm, 0f, MaxTorqueNm);
        TransmissionValidation.RequireFinite(errors, $"{path}.cranking_drag_torque_nm", CrankingDragTorqueNm, 0f, MaxTorqueNm);
        TransmissionValidation.RequireFinite(errors, $"{path}.starter_torque_nm", StarterTorqueNm, 0f, MaxTorqueNm * 2f);
        TransmissionValidation.RequireFinite(errors, $"{path}.start_seconds", StartSeconds, 0f, 5f);
        TransmissionValidation.RequireFinite(errors, $"{path}.stall_rpm", StallRpm, 0f, IdleRpm);
        TransmissionValidation.RequireFinite(errors, $"{path}.stall_seconds", StallSeconds, 0f, 2f);
        TransmissionValidation.RequireFinite(errors, $"{path}.motoring_torque_nm", MotoringTorqueNm, 0f,
            MaxTorqueNm);
        TransmissionValidation.RequireFinite(errors, $"{path}.motoring_reference_rpm", MotoringReferenceRpm, 50f,
            MaxRpm);
        for (int i = 0; i < Curve.Count; i++) {
            TransmissionValidation.RequireFinite(errors, $"{path}.curve[{i}].rpm", Curve[i].Rpm, 0f, 10000f);
            TransmissionValidation.RequireFinite(errors, $"{path}.curve[{i}].torque_nm", Curve[i].TorqueNm, 0f, 10000f);
            if (i > 0 && Curve[i].Rpm <= Curve[i - 1].Rpm) {
                errors.Add($"{path}.curve[{i}].rpm: curve must be strictly increasing");
            }
        }
    }
}

// ------------------------------------------------------------------------------------------------
// Torque converter / lock-up clutch definition.
// ------------------------------------------------------------------------------------------------

public sealed class ConverterDefinition {
    public float StallTorqueRatio = 2.2f;

    /// <summary>Speed ratio (turbine/pump) above which the torque ratio is 1.0.</summary>
    public float CouplingPoint = 0.90f;

    /// <summary>Capacity factor C: pump torque = C · ω_pump², N·m/(rad/s)².</summary>
    public float CapacityFactor = 0.040f;

    /// <summary>Minimum speed ratio at which the unlocked converter may transmit engine drag.</summary>
    public float DragStartRatio = 0.40f;

    /// <summary>Lock-up clutch friction capacity, N·m.</summary>
    public float LockupCapacityNm = 2600f;

    /// <summary>Capacity ramp time when lock-up is requested, s.</summary>
    public float LockupEngageSeconds = 0.35f;

    /// <summary>Capacity ramp-down time when lock-up is released, s.</summary>
    public float LockupReleaseSeconds = 0.20f;

    /// <summary>Minimum speed ratio for lock-up request.</summary>
    public float LockupSpeedRatio = 0.80f;

    /// <summary>Minimum vehicle speed for lock-up request, m/s.</summary>
    public float LockupMinSpeedMs = 6f;

    /// <summary>Maximum throttle for lock-up request.</summary>
    public float LockupMaxThrottle = 0.9f;

    /// <summary>Torque converter outlet temperature model: heat capacity, J/K.</summary>
    public float OilThermalMassJPerK = 20000f;

    /// <summary>Oil cooling conductance, W/K.</summary>
    public float OilCoolingWPerK = 180f;

    /// <summary>Oil over-temperature threshold, °C.</summary>
    public float MaxOilTemperatureC = 130f;

    public void Validate(List<string> errors, string path) {
        TransmissionValidation.RequireFinite(errors, $"{path}.stall_torque_ratio", StallTorqueRatio, 1f, 5f);
        TransmissionValidation.RequireFinite(errors, $"{path}.coupling_point", CouplingPoint, 0.3f, 1f);
        TransmissionValidation.RequireFinite(errors, $"{path}.capacity_factor", CapacityFactor, 1e-4f, 1f);
        TransmissionValidation.RequireFinite(errors, $"{path}.drag_start_ratio", DragStartRatio, 0f, 1f);
        TransmissionValidation.RequirePositive(errors, $"{path}.lockup_capacity_nm", LockupCapacityNm, 1f);
        TransmissionValidation.RequireFinite(errors, $"{path}.lockup_min_speed_ms", LockupMinSpeedMs, 0f, 60f);
        TransmissionValidation.RequireFinite(errors, $"{path}.lockup_max_throttle", LockupMaxThrottle, 0f, 1f);
        TransmissionValidation.RequirePositive(errors, $"{path}.oil_thermal_mass_j_per_k", OilThermalMassJPerK, 100f);
        TransmissionValidation.RequirePositive(errors, $"{path}.oil_cooling_w_per_k", OilCoolingWPerK, 1f);
    }

    public ConverterDefinition Clone() => (ConverterDefinition)MemberwiseClone();

    /// <summary>Torque ratio for a non-negative speed ratio (turbine/pump).</summary>
    public float TorqueRatio(float speedRatio) {
        if (speedRatio >= CouplingPoint) {
            return 1f;
        }
        if (speedRatio <= 0f) {
            return StallTorqueRatio;
        }
        float f = 1f - speedRatio / CouplingPoint;
        return 1f + (StallTorqueRatio - 1f) * f * f;
    }
}

// ------------------------------------------------------------------------------------------------
// Shift schedule (automatic request generation). This only *requests* a target gear; the model
// decides how the mechanism executes it.
// ------------------------------------------------------------------------------------------------

public sealed class ShiftScheduleDefinition {
    public ShiftControlMode Mode = ShiftControlMode.Automatic;
    public float UpshiftRpm = 1700f;
    public float DownshiftRpm = 950f;
    public float UpshiftThrottleBoostRpm = 400f;
    public float DownshiftThrottleBoostRpm = 300f;
    public float ThrottleShiftCurve = 1.2f;
    public float KickdownThrottle = 0.75f;
    public float KickdownDownshiftRpm = 1350f;
    public float GradeUpshiftPenaltyRpmPerMs2 = 60f;
    public float GradeDownshiftAdvanceRpmPerMs2 = 50f;
    public float UpshiftDownshiftGapRpm = 250f;
    public float PostShiftBanSeconds = 0.8f;
    public float MinUpshiftSpeedMs = 1.5f;
    /// <summary>Minimum time a gear must stay engaged before an automatic request (s).</summary>
    public float MinGearDwellSeconds = 0.6f;

    public void Validate(List<string> errors, string path) {
        TransmissionValidation.RequirePositive(errors, $"{path}.upshift_rpm", UpshiftRpm, 100f);
        TransmissionValidation.RequirePositive(errors, $"{path}.downshift_rpm", DownshiftRpm, 50f);
        if (DownshiftRpm >= UpshiftRpm) {
            errors.Add($"{path}: downshift_rpm must be below upshift_rpm");
        }
        TransmissionValidation.RequireFinite(errors, $"{path}.kickdown_throttle", KickdownThrottle, 0f, 1f);
        TransmissionValidation.RequireFinite(errors, $"{path}.post_shift_ban_s", PostShiftBanSeconds, 0f, 10f);
        TransmissionValidation.RequireFinite(errors, $"{path}.min_upshift_speed_ms", MinUpshiftSpeedMs, 0f, 20f);
    }

    public ShiftScheduleDefinition Clone() => (ShiftScheduleDefinition)MemberwiseClone();
}

// ------------------------------------------------------------------------------------------------
// Planetary AT definition (data-driven topology: gearsets + fixed connections + friction elements).
// ------------------------------------------------------------------------------------------------

public sealed class PlanetaryGearsetDefinition {
    public string Id = "";
    public string SunNode = "";
    public string RingNode = "";
    public string CarrierNode = "";
    public int SunTeeth;
    public int RingTeeth;

    public void Validate(List<string> errors, string path) {
        if (string.IsNullOrWhiteSpace(Id) || string.IsNullOrWhiteSpace(SunNode)
            || string.IsNullOrWhiteSpace(RingNode) || string.IsNullOrWhiteSpace(CarrierNode)) {
            errors.Add($"{path}: gearset needs id/sun/ring/carrier node names");
        }
        if (SunTeeth <= 0) {
            errors.Add($"{path}.sun_teeth: must be > 0");
        }
        if (RingTeeth <= SunTeeth) {
            errors.Add($"{path}.ring_teeth: ring teeth must exceed sun teeth (got {RingTeeth} <= {SunTeeth})");
        }
    }
}

public struct PlanetaryConnection {
    public string NodeA;
    public string NodeB;
    public PlanetaryConnection(string a, string b) {
        NodeA = a;
        NodeB = b;
    }
}

public enum PlanetaryElementType {
    Clutch = 0,
    Brake = 1,
    OneWayClutch = 2,
}

public sealed class PlanetaryElementDefinition {
    public string Id = "";
    public PlanetaryElementType Type = PlanetaryElementType.Clutch;
    public string NodeA = "";
    /// <summary>Second node for a clutch; ignored by a brake (brake grounds <see cref="NodeA"/>).</summary>
    public string NodeB = "";
    public float CapacityNm = 1200f;
    /// <summary>Fill (hydraulic dead band) before torque capacity is available, s.</summary>
    public float FillSeconds = 0.10f;
    /// <summary>Full capacity ramp time after fill, s.</summary>
    public float RampSeconds = 0.12f;
    public float ThermalMassJPerK = 12000f;
    public float CoolingWPerK = 25f;
    public float MaxTemperatureC = 140f;
    /// <summary>+1 = accepts only positive impulse (a drives b), -1 = only negative, 0 = both.</summary>
    public int OneWaySign;

    public void Validate(List<string> errors, string path) {
        if (string.IsNullOrWhiteSpace(Id)) {
            errors.Add($"{path}.id: required");
        }
        if (string.IsNullOrWhiteSpace(NodeA)) {
            errors.Add($"{path}.node_a: required");
        }
        if (Type == PlanetaryElementType.Clutch && string.IsNullOrWhiteSpace(NodeB)) {
            errors.Add($"{path}.node_b: required for a clutch");
        }
        if (Type == PlanetaryElementType.Brake) {
            NodeB = "";
        }
        TransmissionValidation.RequirePositive(errors, $"{path}.capacity_nm", CapacityNm, 1f);
        TransmissionValidation.RequireFinite(errors, $"{path}.fill_s", FillSeconds, 0f, 3f);
        TransmissionValidation.RequireFinite(errors, $"{path}.ramp_s", RampSeconds, 0f, 5f);
        TransmissionValidation.RequirePositive(errors, $"{path}.thermal_mass", ThermalMassJPerK, 100f);
        TransmissionValidation.RequirePositive(errors, $"{path}.cooling", CoolingWPerK, 1f);
        TransmissionValidation.RequireFinite(errors, $"{path}.one_way_sign", OneWaySign, -1f, 1f);
    }
}

public sealed class PlanetaryGearDefinition {
    /// <summary>-1 = reverse, 1..N = forward.</summary>
    public int Index;
    /// <summary>Elements that are fully engaged in this range.</summary>
    public List<string> Elements = new();
    /// <summary>Expected input/output speed ratio (negative for reverse). NaN/0 = not checked.</summary>
    public float ExpectedRatio;

    public void Validate(List<string> errors, string path) {
        if (Index == 0) {
            errors.Add($"{path}.index: must be non-zero (-1 reverse, 1..N forward)");
        }
        for (int i = 0; i < Elements.Count; i++) {
            if (string.IsNullOrWhiteSpace(Elements[i])) {
                errors.Add($"{path}.elements[{i}]: empty element id");
            }
        }
    }
}

public sealed class PlanetaryDefinition {
    public string InputNode = "IN";
    public string OutputNode = "OUT";
    public List<PlanetaryGearsetDefinition> Gearsets = new();
    public List<PlanetaryConnection> FixedConnections = new();
    public List<PlanetaryElementDefinition> Elements = new();
    public List<PlanetaryGearDefinition> Gears = new();
    public PlanetaryGearDefinition? Reverse;
    public ConverterDefinition Converter = new();

    /// <summary>Forward gear count (highest forward index).</summary>
    public int ForwardGearCount {
        get {
            int count = 0;
            foreach (PlanetaryGearDefinition gear in Gears) {
                count = Math.Max(count, gear.Index);
            }
            return count;
        }
    }

    public void Validate(List<string> errors, string path) {
        if (Gearsets.Count == 0) {
            errors.Add($"{path}.gearsets: at least one planetary gearset is required");
            return;
        }
        var nodeIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (PlanetaryGearsetDefinition gearset in Gearsets) {
            gearset.Validate(errors, $"{path}.gearsets[{gearset.Id}]");
            nodeIds.Add(gearset.SunNode);
            nodeIds.Add(gearset.RingNode);
            nodeIds.Add(gearset.CarrierNode);
        }
        nodeIds.Add(InputNode);
        nodeIds.Add(OutputNode);
        for (int i = 0; i < FixedConnections.Count; i++) {
            PlanetaryConnection c = FixedConnections[i];
            if (!nodeIds.Contains(c.NodeA) || !nodeIds.Contains(c.NodeB)) {
                errors.Add($"{path}.connections[{i}]: unknown node ({c.NodeA} -> {c.NodeB})");
            }
        }

        var elementIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (PlanetaryElementDefinition element in Elements) {
            element.Validate(errors, $"{path}.elements[{element.Id}]");
            if (!elementIds.Add(element.Id)) {
                errors.Add($"{path}.elements: duplicate element id '{element.Id}'");
            }
            if (!nodeIds.Contains(element.NodeA)) {
                errors.Add($"{path}.elements[{element.Id}].node_a: unknown node '{element.NodeA}'");
            }
            if (element.Type == PlanetaryElementType.Clutch && !nodeIds.Contains(element.NodeB)) {
                errors.Add($"{path}.elements[{element.Id}].node_b: unknown node '{element.NodeB}'");
            }
        }

        var gearsetsByIndex = new HashSet<int>();
        foreach (PlanetaryGearDefinition gear in Gears) {
            gear.Validate(errors, $"{path}.gears[{gear.Index}]");
            if (!gearsetsByIndex.Add(gear.Index)) {
                errors.Add($"{path}.gears: duplicate forward gear index {gear.Index}");
            }
            foreach (string element in gear.Elements) {
                if (!elementIds.Contains(element)) {
                    errors.Add($"{path}.gears[{gear.Index}]: unknown element '{element}'");
                }
            }
        }
        if (Reverse != null) {
            Reverse.Validate(errors, $"{path}.reverse");
            foreach (string element in Reverse.Elements) {
                if (!elementIds.Contains(element)) {
                    errors.Add($"{path}.reverse: unknown element '{element}'");
                }
            }
        }
        // A range must not engage two elements that would rigidly tie two different planetary nodes
        // to ground or to each other in a way the topology solver cannot satisfy. That is checked at
        // load time by solving each range's kinematics (TransmissionCatalog.ValidatePlanetaryRanges),
        // because it needs the assembled constraint graph.
        Converter.Validate(errors, $"{path}.converter");
    }
}

// ------------------------------------------------------------------------------------------------
// AMT definition.
// ------------------------------------------------------------------------------------------------

public sealed class PidDefinition {
    public float Kp = 1.2f;
    public float Ki = 3.0f;
    public float Kd = 0.02f;
    /// <summary>Derivative low-pass time constant, s.</summary>
    public float DerivativeFilterSeconds = 0.03f;
    /// <summary>Integral clamp as a fraction of the actuator capacity.</summary>
    public float IntegralLimitFraction = 0.6f;

    public void Validate(List<string> errors, string path) {
        TransmissionValidation.RequireFinite(errors, $"{path}.kp", Kp, 0f, 100f);
        TransmissionValidation.RequireFinite(errors, $"{path}.ki", Ki, 0f, 200f);
        TransmissionValidation.RequireFinite(errors, $"{path}.kd", Kd, 0f, 20f);
        TransmissionValidation.RequireFinite(errors, $"{path}.derivative_filter_s", DerivativeFilterSeconds, 1e-4f, 1f);
    }
}

public sealed class AmtDefinition {
    public List<float> ForwardGearRatios = new();
    public float ReverseGearRatio = 6.0f;

    /// <summary>Shift/launch clutch friction capacity, N·m.</summary>
    public float C1CapacityNm = 1800f;
    /// <summary>Target slip during launch, rpm.</summary>
    public float LaunchSlipRpm = 220f;
    /// <summary>Slip control band below which the clutch may lock, rpm.</summary>
    public float LockSlipRpm = 35f;
    public PidDefinition C1Pid = new();

    public float SynchroCapacityNm = 450f;
    public float SynchroLockRpm = 30f;
    public float SynchroTimeoutSeconds = 0.9f;

    public float ClutchOpenSeconds = 0.12f;
    public float ClutchCloseSeconds = 0.18f;
    public float DisengageSeconds = 0.06f;
    public float EngageSeconds = 0.08f;
    public float TorqueReductionSeconds = 0.12f;
    public float TorqueRestoreSeconds = 0.15f;
    public float ShiftTimeoutSeconds = 2.0f;

    public float ClutchThermalMassJPerK = 18000f;
    public float ClutchCoolingWPerK = 30f;
    public float ClutchMaxTemperatureC = 160f;

    /// <summary>P2 hybrid: C0 disconnect clutch between engine and the common (motor) shaft.</summary>
    public bool HasC0;
    public float C0CapacityNm = 1600f;
    public float C0EngageSeconds = 0.16f;
    public float C0DisengageSeconds = 0.10f;

    /// <summary>Engine drag through an open C1 must still respect the motor/battery limits; caller gates it.</summary>
    public bool MotorOnCommonShaft;

    // ---- manual (MT) clutch ------------------------------------------------------------------------
    //
    // A manual gearbox shares the parallel-shaft mechanics with the AMT (bounded C1, synchronisers, dog
    // clutches) but C1 is operated by the driver's clutch pedal instead of the automatic launch/shift
    // controller, and ranges only change on explicit driver requests that are made with the clutch
    // depressed. The pedal capacity curve is: free travel up to ClutchPedalBitePoint (full capacity),
    // a smooth bite ramp down to zero at ClutchPedalEngageThreshold, fully disengaged above it.

    /// <summary>True when this AMT block describes a driver-clutched manual (MT) gearbox.</summary>
    public bool ManualClutch;

    /// <summary>Capacity fraction reached with the pedal fully released (1 = full clutch capacity).</summary>
    public float ClutchPedalFreeCapacityFraction = 1f;

    /// <summary>
    /// Pedal travel (0..1) at which the clutch is fully disengaged and at which a range change is
    /// accepted. Also the end of the bite ramp.
    /// </summary>
    public float ClutchPedalEngageThreshold = 0.35f;

    /// <summary>Pedal travel (0..1) below which the clutch is fully engaged (free play of the linkage).</summary>
    public float ClutchPedalBitePoint = 0.10f;

    public int GearCount => ForwardGearRatios.Count;

    public float RatioForGear(int gear) {
        if (gear > 0 && gear <= ForwardGearRatios.Count) {
            return MathF.Max(ForwardGearRatios[gear - 1], 1e-4f);
        }
        if (gear < 0) {
            return -MathF.Max(ReverseGearRatio, 1e-4f);
        }
        return 0f;
    }

    public void Validate(List<string> errors, string path) {
        if (ForwardGearRatios.Count < 2) {
            errors.Add($"{path}.forward_gear_ratios: AMT needs at least 2 forward gears");
        }
        for (int i = 0; i < ForwardGearRatios.Count; i++) {
            TransmissionValidation.RequirePositive(errors, $"{path}.forward_gear_ratios[{i}]", ForwardGearRatios[i], 0.05f);
            if (i > 0 && ForwardGearRatios[i] >= ForwardGearRatios[i - 1]) {
                errors.Add($"{path}.forward_gear_ratios[{i}]: ratios must decrease with gear");
            }
        }
        TransmissionValidation.RequirePositive(errors, $"{path}.reverse_gear_ratio", ReverseGearRatio, 0.05f);
        TransmissionValidation.RequirePositive(errors, $"{path}.c1_capacity_nm", C1CapacityNm, 1f);
        TransmissionValidation.RequirePositive(errors, $"{path}.synchro_capacity_nm", SynchroCapacityNm, 1f);
        TransmissionValidation.RequireFinite(errors, $"{path}.synchro_lock_rpm", SynchroLockRpm, 1f, 500f);
        C1Pid.Validate(errors, $"{path}.c1_pid");
        if (HasC0) {
            TransmissionValidation.RequirePositive(errors, $"{path}.c0_capacity_nm", C0CapacityNm, 1f);
        }
        TransmissionValidation.RequireFinite(errors, $"{path}.clutch_pedal_free_capacity_fraction",
            ClutchPedalFreeCapacityFraction, 0.01f, 1f);
        TransmissionValidation.RequireFinite(errors, $"{path}.clutch_pedal_bite_point",
            ClutchPedalBitePoint, 0f, 1f);
        TransmissionValidation.RequireFinite(errors, $"{path}.clutch_pedal_engage_threshold",
            ClutchPedalEngageThreshold, 0f, 1f);
        if (ClutchPedalBitePoint >= ClutchPedalEngageThreshold) {
            errors.Add($"{path}.clutch_pedal_bite_point: must be below clutch_pedal_engage_threshold " +
                       $"({ClutchPedalBitePoint} >= {ClutchPedalEngageThreshold})");
        }
        if (ManualClutch && HasC0) {
            errors.Add($"{path}: a manual (MT) clutch cannot carry a P2 C0 disconnect clutch");
        }
    }
}

// ------------------------------------------------------------------------------------------------
// DCT definition.
// ------------------------------------------------------------------------------------------------

public sealed class DctDefinition {
    public List<float> OddGearRatios = new();
    public List<float> EvenGearRatios = new();
    public float ReverseGearRatio = 5.0f;
    /// <summary>1 = reverse on the odd shaft, 2 = even shaft.</summary>
    public int ReverseShaft = 2;

    public float K1CapacityNm = 1900f;
    public float K2CapacityNm = 1900f;
    public float LaunchSlipRpm = 220f;
    public float LockSlipRpm = 30f;
    public PidDefinition LaunchPid = new();

    public float SynchroCapacityNm = 400f;
    public float SynchroLockRpm = 25f;
    public float SynchroTimeoutSeconds = 0.8f;

    public float PreselectSeconds = 0.35f;
    public float HandoverSeconds = 0.35f;
    public float ClutchOpenSeconds = 0.10f;
    public float ClutchCloseSeconds = 0.16f;
    public float TorqueReductionSeconds = 0.10f;
    public float TorqueRestoreSeconds = 0.12f;
    public float ShiftTimeoutSeconds = 2.0f;

    public float ClutchThermalMassJPerK = 16000f;
    public float ClutchCoolingWPerK = 28f;
    public float ClutchMaxTemperatureC = 160f;

    /// <summary>Gear index to ratio for the odd shaft (1,3,5,...).</summary>
    public float RatioForGear(int gear, out int shaft) {
        shaft = 0;
        if (gear < 0) {
            shaft = ReverseShaft;
            return -MathF.Max(ReverseGearRatio, 1e-4f);
        }
        if (gear == 0) {
            return 0f;
        }
        if ((gear & 1) == 1) {
            shaft = 1;
            int index = (gear - 1) / 2;
            return index < OddGearRatios.Count ? MathF.Max(OddGearRatios[index], 1e-4f) : 0f;
        }
        shaft = 2;
        int evenIndex = gear / 2 - 1;
        return evenIndex < EvenGearRatios.Count ? MathF.Max(EvenGearRatios[evenIndex], 1e-4f) : 0f;
    }

    public int GearCount => Math.Max(OddGearRatios.Count * 2 - 1, EvenGearRatios.Count * 2);

    public void Validate(List<string> errors, string path) {
        if (OddGearRatios.Count == 0 || EvenGearRatios.Count == 0) {
            errors.Add($"{path}: both odd and even gear ratio lists are required");
            return;
        }
        for (int i = 0; i < OddGearRatios.Count; i++) {
            TransmissionValidation.RequirePositive(errors, $"{path}.odd_ratios[{i}]", OddGearRatios[i], 0.05f);
            if (i > 0 && OddGearRatios[i] >= OddGearRatios[i - 1]) {
                errors.Add($"{path}.odd_ratios[{i}]: ratios must decrease");
            }
        }
        for (int i = 0; i < EvenGearRatios.Count; i++) {
            TransmissionValidation.RequirePositive(errors, $"{path}.even_ratios[{i}]", EvenGearRatios[i], 0.05f);
            if (i > 0 && EvenGearRatios[i] >= EvenGearRatios[i - 1]) {
                errors.Add($"{path}.even_ratios[{i}]: ratios must decrease");
            }
        }
        if (ReverseShaft is not (1 or 2)) {
            errors.Add($"{path}.reverse_shaft: must be 1 or 2");
        }
        TransmissionValidation.RequirePositive(errors, $"{path}.k1_capacity_nm", K1CapacityNm, 1f);
        TransmissionValidation.RequirePositive(errors, $"{path}.k2_capacity_nm", K2CapacityNm, 1f);
        TransmissionValidation.RequirePositive(errors, $"{path}.synchro_capacity_nm", SynchroCapacityNm, 1f);
        LaunchPid.Validate(errors, $"{path}.launch_pid");
    }
}

// ------------------------------------------------------------------------------------------------
// CVT definition.
// ------------------------------------------------------------------------------------------------

public struct CvtTargetPoint {
    /// <summary>Vehicle speed, m/s.</summary>
    public float SpeedMs;
    /// <summary>Target engine speed, rpm.</summary>
    public float EngineRpm;
    public CvtTargetPoint(float speedMs, float engineRpm) {
        SpeedMs = speedMs;
        EngineRpm = engineRpm;
    }
}

public sealed class CvtDefinition {
    public float RatioMin = 0.45f;
    public float RatioMax = 2.4f;
    /// <summary>Maximum variator ratio rate, 1/s.</summary>
    public float RatioRatePerSec = 0.9f;
    /// <summary>Maximum torque the variator can carry at RatioMin, N·m (input side).</summary>
    public float CapacityNm = 1500f;
    /// <summary>Torque capacity multiplier at RatioMax relative to RatioMin.</summary>
    public float CapacityAtMaxRatioFraction = 0.65f;
    /// <summary>Belt slip heat coefficient: heat = coeff · |slip| · torque.</summary>
    public float BeltSlipHeatFraction = 0.9f;
    /// <summary>Launch clutch capacity, N·m.</summary>
    public float LaunchClutchCapacityNm = 1700f;
    public float LaunchSlipRpm = 180f;
    public PidDefinition LaunchPid = new();
    /// <summary>Direction clutch capacity, N·m.</summary>
    public float DirectionClutchCapacityNm = 1400f;
    public float DirectionEngageSeconds = 0.12f;
    public float PrimaryInertiaKgM2 = 0.35f;
    public float SecondaryInertiaKgM2 = 0.25f;
    /// <summary>Oil pump torque at input, N·m (parasitic).</summary>
    public float OilPumpTorqueNm = 25f;
    public float OilThermalMassJPerK = 14000f;
    public float OilCoolingWPerK = 24f;
    public float MaxOilTemperatureC = 125f;
    /// <summary>Target engine speed map (speed, rpm). Empty = built-in economy map.</summary>
    public List<CvtTargetPoint> TargetMap = new();
    /// <summary>Pedal contribution to the target engine speed, rpm.</summary>
    public float TargetRpmPedalBoost = 900f;
    /// <summary>Minimum target engine speed, rpm.</summary>
    public float TargetRpmMin = 700f;
    /// <summary>Maximum target engine speed, rpm.</summary>
    public float TargetRpmMax = 2200f;

    public float ClampCapacity(float ratio) {
        float span = MathF.Max(RatioMax - RatioMin, 1e-3f);
        float f = Math.Clamp((ratio - RatioMin) / span, 0f, 1f);
        return CapacityNm * TransmissionMath.Lerp(1f, CapacityAtMaxRatioFraction, f);
    }

    public float TargetEngineRpm(float speedMs, float throttle) {
        float target;
        if (TargetMap.Count >= 2) {
            float speed = MathF.Abs(speedMs);
            if (speed <= TargetMap[0].SpeedMs) {
                target = TargetMap[0].EngineRpm;
            } else if (speed >= TargetMap[TargetMap.Count - 1].SpeedMs) {
                target = TargetMap[TargetMap.Count - 1].EngineRpm;
            } else {
                target = TargetMap[TargetMap.Count - 1].EngineRpm;
                for (int i = 1; i < TargetMap.Count; i++) {
                    if (speed <= TargetMap[i].SpeedMs) {
                        float span = MathF.Max(TargetMap[i].SpeedMs - TargetMap[i - 1].SpeedMs, 1e-3f);
                        float f = (speed - TargetMap[i - 1].SpeedMs) / span;
                        target = TransmissionMath.Lerp(TargetMap[i - 1].EngineRpm, TargetMap[i].EngineRpm, f);
                        break;
                    }
                }
            }
        } else {
            target = TransmissionMath.Lerp(TargetRpmMin, TargetRpmMin + 500f, Math.Clamp(MathF.Abs(speedMs) / 20f, 0f, 1f));
        }
        target += TargetRpmPedalBoost * Math.Clamp(throttle, 0f, 1f) * 0.5f;
        return Math.Clamp(target, TargetRpmMin, TargetRpmMax);
    }

    public void Validate(List<string> errors, string path) {
        TransmissionValidation.RequireFinite(errors, $"{path}.ratio_min", RatioMin, 0.1f, 10f);
        TransmissionValidation.RequireFinite(errors, $"{path}.ratio_max", RatioMax, 0.1f, 10f);
        if (RatioMax <= RatioMin) {
            errors.Add($"{path}: ratio_max must exceed ratio_min (inverted range)");
        }
        TransmissionValidation.RequirePositive(errors, $"{path}.ratio_rate_per_s", RatioRatePerSec, 0.01f);
        TransmissionValidation.RequirePositive(errors, $"{path}.capacity_nm", CapacityNm, 1f);
        TransmissionValidation.RequirePositive(errors, $"{path}.launch_clutch_capacity_nm", LaunchClutchCapacityNm, 1f);
        TransmissionValidation.RequirePositive(errors, $"{path}.direction_clutch_capacity_nm", DirectionClutchCapacityNm, 1f);
        TransmissionValidation.RequirePositive(errors, $"{path}.primary_inertia_kg_m2", PrimaryInertiaKgM2, 1e-4f);
        TransmissionValidation.RequirePositive(errors, $"{path}.secondary_inertia_kg_m2", SecondaryInertiaKgM2, 1e-4f);
        LaunchPid.Validate(errors, $"{path}.launch_pid");
        for (int i = 1; i < TargetMap.Count; i++) {
            if (TargetMap[i].SpeedMs <= TargetMap[i - 1].SpeedMs) {
                errors.Add($"{path}.target_map[{i}]: speeds must strictly increase");
            }
        }
    }
}

// ------------------------------------------------------------------------------------------------
// Fixed-ratio electric drive.
// ------------------------------------------------------------------------------------------------

public sealed class SingleSpeedDefinition {
    /// <summary>Motor-to-output reduction ratio (must match the BEV drivetrain reduction).</summary>
    public float Ratio = 6.2f;
    public float Efficiency = 0.96f;
    public float RegenEfficiency = 0.95f;
    public float MaxMotorTorqueNm = 2200f;
    public float MaxRegenTorqueNm = 2200f;
    public float MaxMotorRpm = 6000f;
    /// <summary>Final drive included here? Single-speed BEV keeps final drive outside (see plan §3.2).</summary>
    public bool ReductionIncludesFinalDrive = true;

    public void Validate(List<string> errors, string path) {
        TransmissionValidation.RequirePositive(errors, $"{path}.ratio", Ratio, 0.1f);
        TransmissionValidation.RequireFinite(errors, $"{path}.efficiency", Efficiency, 0.5f, 1f);
        TransmissionValidation.RequireFinite(errors, $"{path}.regen_efficiency", RegenEfficiency, 0.5f, 1f);
        TransmissionValidation.RequirePositive(errors, $"{path}.max_motor_torque_nm", MaxMotorTorqueNm, 1f);
        TransmissionValidation.RequirePositive(errors, $"{path}.max_regen_torque_nm", MaxRegenTorqueNm, 1f);
        TransmissionValidation.RequirePositive(errors, $"{path}.max_motor_rpm", MaxMotorRpm, 100f);
    }
}

// ------------------------------------------------------------------------------------------------
// Aggregate definition.
// ------------------------------------------------------------------------------------------------

public enum FinalDriveSource {
    /// <summary>Use the catalog value; the SII/preset value is recorded as provenance only.</summary>
    Catalog = 0,
    /// <summary>Use the SII/preset final drive at binding time.</summary>
    FromSii = 1,
}

public sealed class TransmissionDefinition {
    public string Id = "";
    public TransmissionKind Kind = TransmissionKind.PlanetaryAt;
    public string DisplayName = "";
    public string SourceNote = "";
    public string BindingSource = "";

    /// <summary>Inertia of the input-side shaft(s), kg·m² (excluding the engine flywheel).</summary>
    public float InputInertiaKgM2 = 0.25f;

    /// <summary>Inertia of the output shaft, kg·m² (bench/stand-alone mode only).</summary>
    public float OutputInertiaKgM2 = 0.08f;

    /// <summary>Forward mechanical efficiency [0..1].</summary>
    public float Efficiency = 0.92f;

    /// <summary>Reverse mechanical efficiency [0..1].</summary>
    public float ReverseEfficiency = 0.90f;

    /// <summary>Parasitic (oil pump, drag) torque referred to the input, N·m.</summary>
    public float ParasiticTorqueNm = 8f;

    public float FinalDriveRatio = 4.0f;
    public FinalDriveSource FinalDriveSource = FinalDriveSource.Catalog;

    public ShiftScheduleDefinition Schedule = new();
    public EngineDefinition? Engine;
    public PlanetaryDefinition? Planetary;
    public AmtDefinition? Amt;
    public DctDefinition? Dct;
    public CvtDefinition? Cvt;
    public SingleSpeedDefinition? SingleSpeed;

    public int ForwardGearCount {
        get {
            return Kind switch {
                TransmissionKind.PlanetaryAt => Planetary?.ForwardGearCount ?? 0,
                TransmissionKind.Amt => Amt?.GearCount ?? 0,
                TransmissionKind.Manual => Amt?.GearCount ?? 0,
                TransmissionKind.Dct => Dct?.GearCount ?? 0,
                TransmissionKind.SingleSpeed => 1,
                _ => 0,
            };
        }
    }

    public void Validate(List<string> errors) {
        if (string.IsNullOrWhiteSpace(Id)) {
            errors.Add("definition.id: required");
        }
        if (Kind == TransmissionKind.LegacyDiscrete) {
            errors.Add($"{Id}: legacy_discrete is a migration-only mode and cannot enter the physical catalog");
        }
        TransmissionValidation.RequirePositive(errors, $"{Id}.input_inertia_kg_m2", InputInertiaKgM2, 1e-4f);
        TransmissionValidation.RequireFinite(errors, $"{Id}.output_inertia_kg_m2", OutputInertiaKgM2, 0f, 100f);
        TransmissionValidation.RequireFinite(errors, $"{Id}.efficiency", Efficiency, 0.3f, 1f);
        TransmissionValidation.RequireFinite(errors, $"{Id}.reverse_efficiency", ReverseEfficiency, 0.3f, 1f);
        TransmissionValidation.RequireFinite(errors, $"{Id}.parasitic_torque_nm", ParasiticTorqueNm, 0f, 1000f);
        TransmissionValidation.RequireFinite(errors, $"{Id}.final_drive_ratio", FinalDriveRatio, 0.5f, 20f);
        Schedule.Validate(errors, $"{Id}.schedule");

        switch (Kind) {
            case TransmissionKind.PlanetaryAt:
                if (Planetary == null) {
                    errors.Add($"{Id}: planetary_at definition requires a 'planetary' block");
                    break;
                }
                if (Engine == null) {
                    errors.Add($"{Id}: planetary_at requires an engine block");
                }
                Planetary.Validate(errors, $"{Id}.planetary");
                break;
            case TransmissionKind.Amt:
                if (Amt == null) {
                    errors.Add($"{Id}: amt definition requires an 'amt' block");
                    break;
                }
                if (Engine == null) {
                    errors.Add($"{Id}: amt requires an engine block");
                }
                Amt.Validate(errors, $"{Id}.amt");
                break;
            case TransmissionKind.Manual:
                if (Amt == null) {
                    errors.Add($"{Id}: manual definition requires a 'manual' (or 'amt') block");
                    break;
                }
                if (Engine == null) {
                    errors.Add($"{Id}: manual requires an engine block");
                }
                if (Amt.HasC0 || Amt.MotorOnCommonShaft) {
                    errors.Add($"{Id}: manual (MT) must not carry a P2 C0 / motor-on-common-shaft configuration");
                }
                Amt.Validate(errors, $"{Id}.amt");
                break;
            case TransmissionKind.Dct:
                if (Dct == null) {
                    errors.Add($"{Id}: dct definition requires a 'dct' block");
                    break;
                }
                if (Engine == null) {
                    errors.Add($"{Id}: dct requires an engine block");
                }
                Dct.Validate(errors, $"{Id}.dct");
                break;
            case TransmissionKind.Cvt:
                if (Cvt == null) {
                    errors.Add($"{Id}: cvt definition requires a 'cvt' block");
                    break;
                }
                if (Engine == null) {
                    errors.Add($"{Id}: cvt requires an engine block");
                }
                Cvt.Validate(errors, $"{Id}.cvt");
                break;
            case TransmissionKind.SingleSpeed:
                if (SingleSpeed == null) {
                    errors.Add($"{Id}: single_speed definition requires a 'single_speed' block");
                    break;
                }
                if (Engine != null) {
                    errors.Add($"{Id}: single_speed must not carry a diesel engine block");
                }
                SingleSpeed.Validate(errors, $"{Id}.single_speed");
                break;
        }

        if (Engine != null) {
            Engine.Validate(errors, $"{Id}.engine");
        }
    }
}
