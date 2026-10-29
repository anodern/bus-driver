using BusDriver.Core.Vehicle.Powertrain;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Godot-side configuration for the P2 parallel-AMT hybrid (engine + motor on the common shaft,
/// C0 clutch between them, AMT after the shaft). It extends <see cref="ElectrifiedPowertrainPreset"/>
/// with the engine / C0 / SOC-threshold / AMT fields of the engine-independent
/// <see cref="HybridDefinition"/> (implementation contract §3.5, §5.7).
///
/// <para>Configuration only: the runtime state (engine run state, C0 slip, SOC, temperatures,
/// energy) lives in the per-vehicle <see cref="HybridPowertrain"/> adapter, never in this shared
/// resource. Values are copied into <see cref="HybridDefinition"/> through
/// <see cref="ToHybridDefinition"/>; gear ratios themselves stay in the vehicle's
/// <see cref="TransmissionPreset"/> (AMT), so the electrified drivetrain reduction is a shaft
/// reference (1.0) for the hybrid topology.</para>
/// </summary>
[GlobalClass]
public partial class HybridPowertrainPreset : ElectrifiedPowertrainPreset {
    [ExportGroup("Engine / starter")]
    /// <summary>Engine idle speed, rpm.</summary>
    [Export] public float EngineIdleRpm = 600f;

    /// <summary>Engine speed considered "fired" during cranking, rpm.</summary>
    [Export] public float EngineStartRpm = 500f;

    /// <summary>Motor-driven crank (C0 slipping) duration before the engine fires, s.</summary>
    [Export] public float EngineStartSeconds = 0.7f;

    /// <summary>Engine torque ramp-down / C0 disengage duration for a commanded stop, s.</summary>
    [Export] public float EngineStopSeconds = 0.5f;

    /// <summary>Motor-shaft reaction torque used to crank the engine through C0, N·m.</summary>
    [Export] public float EngineCrankTorqueNm = 700f;

    /// <summary>Engine + flywheel inertia, kg·m² (crank energy scale).</summary>
    [Export] public float EngineInertiaKgM2 = 2.5f;

    [ExportGroup("C0 clutch")]
    /// <summary>C0 clutch torque capacity, N·m. Also caps the generator load at the motor shaft.</summary>
    [Export] public float C0CapacityNm = 1800f;

    [ExportGroup("Energy management (SOC thresholds)")]
    /// <summary>Start the engine when SOC drops below this threshold.</summary>
    [Export(PropertyHint.Range, "0,1,0.01")] public float SocStartEngineBelow = 0.55f;

    /// <summary>Stop the engine when SOC rises above this threshold (hysteresis upper edge).</summary>
    [Export(PropertyHint.Range, "0,1,0.01")] public float SocStopEngineAbove = 0.70f;

    /// <summary>Unconditional (forced) engine start below this SOC; overrides the min-off timer.</summary>
    [Export(PropertyHint.Range, "0,1,0.01")] public float SocForceStartBelow = 0.22f;

    /// <summary>Minimum engine run time before a SOC-driven stop is allowed, s.</summary>
    [Export] public float MinEngineRunSeconds = 60f;

    /// <summary>Minimum engine-off time before a SOC-driven start is allowed, s.</summary>
    [Export] public float MinEngineOffSeconds = 10f;

    /// <summary>Vehicle speed below which the road-load start trigger may be ignored, m/s.</summary>
    [Export] public float EngineStartMinSpeedMs = 0f;

    /// <summary>Motor assist is only available above this SOC.</summary>
    [Export(PropertyHint.Range, "0,1,0.01")] public float AssistSocFloor = 0.25f;

    /// <summary>Generator charging is only requested below this SOC.</summary>
    [Export(PropertyHint.Range, "0,1,0.01")] public float ChargeSocCeiling = 0.85f;

    [ExportGroup("AMT")]
    /// <summary>AMT torque-interrupt / ratio-change duration, s.</summary>
    [Export] public float AmtShiftSeconds = 0.45f;

    /// <summary>C0 engagement / torque ramp duration, s.</summary>
    [Export] public float AmtTorqueRampSeconds = 0.6f;

    public HybridPowertrainPreset() {
        Kind = PowertrainKind.ParallelHybrid;
        ProfileId = "dev-hybrid-citybus";
        SourceNote = "project dev calibration (development substitute parallel-hybrid vehicle, not a manufacturer spec)";
    }

    /// <summary>
    /// Copies every base and hybrid field into the engine-independent <see cref="HybridDefinition"/>.
    /// The electrified drivetrain reduction is set to a shaft reference (1.0) because the hybrid's
    /// gear ratio comes from the AMT <see cref="TransmissionPreset"/>; the adapter feeds the common
    /// shaft angular velocity directly.
    /// </summary>
    public HybridDefinition ToHybridDefinition() {
        ElectricPowertrainDefinition baseDefinition = ToDefinition();
        return new HybridDefinition {
            Kind = PowertrainKind.ParallelHybrid,
            AudioModel = baseDefinition.AudioModel,
            SourceNote = baseDefinition.SourceNote,
            Motor = baseDefinition.Motor,
            Battery = baseDefinition.Battery,
            HighVoltage = baseDefinition.HighVoltage,
            Accessories = baseDefinition.Accessories,
            Drivetrain = new ElectricDrivetrainDefinition {
                ReductionRatio = 1f,
                DriveEfficiency = baseDefinition.Drivetrain.DriveEfficiency,
                RegenEfficiency = baseDefinition.Drivetrain.RegenEfficiency,
                DrivenAxleCount = baseDefinition.Drivetrain.DrivenAxleCount,
                WheelRadiusM = baseDefinition.Drivetrain.WheelRadiusM,
            },
            Traction = baseDefinition.Traction,
            Charging = baseDefinition.Charging,
            BatteryMassKg = baseDefinition.BatteryMassKg,
            MotorMassKg = baseDefinition.MotorMassKg,
            // Optional traction program reference (TP1/TP2): carried through unchanged so a catalog-built
            // hybrid definition never silently drops it. A hybrid has no im_vvvf drive model in this
            // round, so the compiled program is normally null and the legacy carrier path runs; the
            // fields are preserved anyway (null-safe pass-through contract).
            TractionProgram = baseDefinition.TractionProgram,
            TractionProgramStatus = baseDefinition.TractionProgramStatus,
            TractionProgramStatusMessage = baseDefinition.TractionProgramStatusMessage ?? "",
            EngineIdleRpm = EngineIdleRpm,
            EngineStartRpm = EngineStartRpm,
            EngineStartSeconds = EngineStartSeconds,
            EngineStopSeconds = EngineStopSeconds,
            EngineCrankTorqueNm = EngineCrankTorqueNm,
            EngineInertiaKgM2 = EngineInertiaKgM2,
            C0CapacityNm = C0CapacityNm,
            SocStartEngineBelow = SocStartEngineBelow,
            SocStopEngineAbove = SocStopEngineAbove,
            SocForceStartBelow = SocForceStartBelow,
            MinEngineRunSeconds = MinEngineRunSeconds,
            MinEngineOffSeconds = MinEngineOffSeconds,
            EngineStartMinSpeedMs = EngineStartMinSpeedMs,
            AssistSocFloor = AssistSocFloor,
            ChargeSocCeiling = ChargeSocCeiling,
            AmtShiftSeconds = AmtShiftSeconds,
            AmtTorqueRampSeconds = AmtTorqueRampSeconds,
        };
    }

    /// <summary>
    /// Builds a runtime hybrid preset from an engine-independent <see cref="HybridDefinition"/>
    /// (e.g. a data-driven profile loaded from <c>config/powertrain/profiles.json</c>). The base
    /// electrified fields are copied by <see cref="ElectrifiedPowertrainPreset.ApplyDefinition"/>;
    /// this method copies the engine / C0 / SOC-threshold / AMT fields on top.
    /// </summary>
    public static HybridPowertrainPreset FromHybridDefinition(
        HybridDefinition definition,
        string profileId) {
        var preset = new HybridPowertrainPreset();
        preset.ApplyDefinition(definition, profileId);
        if (definition != null) {
            preset.EngineIdleRpm = definition.EngineIdleRpm;
            preset.EngineStartRpm = definition.EngineStartRpm;
            preset.EngineStartSeconds = definition.EngineStartSeconds;
            preset.EngineStopSeconds = definition.EngineStopSeconds;
            preset.EngineCrankTorqueNm = definition.EngineCrankTorqueNm;
            preset.EngineInertiaKgM2 = definition.EngineInertiaKgM2;
            preset.C0CapacityNm = definition.C0CapacityNm;
            preset.SocStartEngineBelow = definition.SocStartEngineBelow;
            preset.SocStopEngineAbove = definition.SocStopEngineAbove;
            preset.SocForceStartBelow = definition.SocForceStartBelow;
            preset.MinEngineRunSeconds = definition.MinEngineRunSeconds;
            preset.MinEngineOffSeconds = definition.MinEngineOffSeconds;
            preset.EngineStartMinSpeedMs = definition.EngineStartMinSpeedMs;
            preset.AssistSocFloor = definition.AssistSocFloor;
            preset.ChargeSocCeiling = definition.ChargeSocCeiling;
            preset.AmtShiftSeconds = definition.AmtShiftSeconds;
            preset.AmtTorqueRampSeconds = definition.AmtTorqueRampSeconds;
        }
        return preset;
    }

    /// <summary>
    /// Validates a parallel-hybrid profile. The base-class checks are repeated here (the base
    /// validator deliberately rejects <see cref="PowertrainKind.ParallelHybrid"/>) and extended with
    /// the engine / C0 / SOC-threshold / AMT constraints. Missing values are configuration errors —
    /// never a silent diesel fallback.
    /// </summary>
    public override bool Validate(out string error) {
        if (Kind != PowertrainKind.ParallelHybrid) {
            error = $"HybridPowertrainPreset.Kind must be ParallelHybrid (got {Kind})";
            return false;
        }

        if (!(PeakTorqueNm > 0f) || !(PeakPowerKw > 0f) || !(MaxSpeedRpm > 0f)) {
            error = "motor torque/power/max speed must be positive";
            return false;
        }

        if (!(UsableCapacityKwh > 0f) || !(MaxDischargePowerKw > 0f) || !(MaxChargePowerKw > 0f)) {
            error = "battery capacity / charge / discharge power must be positive";
            return false;
        }

        if (!(DriveEfficiency > 0f && DriveEfficiency <= 1f)
            || !(RegenEfficiency > 0f && RegenEfficiency <= 1f)
            || !(DischargeEfficiency > 0f && DischargeEfficiency <= 1f)
            || !(ChargeEfficiency > 0f && ChargeEfficiency <= 1f)
            || !(DrivelineDriveEfficiency > 0f && DrivelineDriveEfficiency <= 1f)
            || !(DrivelineRegenEfficiency > 0f && DrivelineRegenEfficiency <= 1f)) {
            error = "efficiencies must be in (0,1]";
            return false;
        }

        if (InitialSoc < MinOperatingSoc || InitialSoc > MaxOperatingSoc) {
            error = $"initial SOC {InitialSoc:0.###} outside operating window " +
                    $"[{MinOperatingSoc:0.###},{MaxOperatingSoc:0.###}]";
            return false;
        }

        if (MinOperatingSoc < 0f || MaxOperatingSoc > 1f || MinOperatingSoc >= MaxOperatingSoc) {
            error = "operating SOC window is invalid";
            return false;
        }

        if (BatteryMassKg < 0f || MotorMassKg < 0f) {
            error = "mass accounting values must be non-negative";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(DriveProgramId) && !TractionProgramIdentifier.IsValid(DriveProgramId)) {
            error = $"drive program id '{DriveProgramId}' is not a restricted identifier " +
                    "(letters/digits/_/-/. only, no path separators, URL scheme, drive letter or '..')";
            return false;
        }

        if (!(EngineIdleRpm > 0f) || !(EngineStartRpm >= 0f)) {
            error = "engine idle/start rpm are invalid";
            return false;
        }

        if (!(EngineStartSeconds >= 0f) || !(EngineStopSeconds > 0f)) {
            error = "engine start/stop durations are invalid";
            return false;
        }

        if (!(EngineCrankTorqueNm > 0f) || !(EngineInertiaKgM2 > 0f) || !(C0CapacityNm > 0f)) {
            error = "engine crank torque / inertia / C0 capacity must be positive";
            return false;
        }

        if (!(SocForceStartBelow >= 0f)
            || !(SocForceStartBelow < SocStartEngineBelow)
            || !(SocStartEngineBelow < SocStopEngineAbove)
            || !(SocStopEngineAbove <= 1f)
            || !(AssistSocFloor >= 0f && AssistSocFloor <= 1f)
            || !(ChargeSocCeiling > 0f && ChargeSocCeiling <= 1f)) {
            error = "SOC thresholds must satisfy 0 <= force-start < start < stop <= 1";
            return false;
        }

        if (!(MinEngineRunSeconds >= 0f) || !(MinEngineOffSeconds >= 0f)
            || !(EngineStartMinSpeedMs >= 0f)) {
            error = "engine run/off timers and start speed must be non-negative";
            return false;
        }

        if (!(AmtShiftSeconds >= 0f) || !(AmtTorqueRampSeconds > 0f)) {
            error = "AMT shift/ramp durations are invalid";
            return false;
        }

        error = "";
        return true;
    }
}
