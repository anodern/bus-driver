using BusDriver.Core.Vehicle.Powertrain;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Godot-side configuration for one electrified powertrain (pure battery-electric, and later the
/// parallel hybrid which extends this resource). It contains **configuration only**: the runtime
/// state (SOC, temperatures, timers, energy) lives in the adapter / core model instance owned by a
/// single vehicle, never in this shared <see cref="Resource"/>.
///
/// <para><b>Layering.</b> Values are copied into the engine-independent
/// <see cref="ElectricPowertrainDefinition"/> via <see cref="ToDefinition"/>; the physics model lives
/// in <c>src/core/vehicle/powertrain/</c> and has no Godot dependency (headless-tested by
/// <c>tools/BusDriver.Smoke --powertrain-tests</c>). Percentages/SOC are fractions in [0,1].
/// Torque fields are at the **motor shaft** unless the field name says otherwise.</para>
///
/// <para><b>Units.</b> s, m/s, rad/s, N·m, kW, kWh, °C. These are project calibration values for a
/// development substitute vehicle, explicitly <b>not</b> a manufacturer specification; they are
/// applied only when a profile is bound to a vehicle through the loader / bridge (never guessed from
/// file names, sounds or gear-count).</para>
/// </summary>
[GlobalClass]
public partial class ElectrifiedPowertrainPreset : Resource {
    [ExportGroup("Profile")]
    /// <summary>Drive topology. Only <see cref="PowertrainKind.BatteryElectric"/> for this base class.</summary>
    [Export] public PowertrainKind Kind = PowertrainKind.BatteryElectric;

    /// <summary>Stable profile identifier written to logs/telemetry; bind it explicitly in the loader.</summary>
    [Export] public string ProfileId = "dev-bev-citybus";

    /// <summary>Where the numbers come from. Dev profiles must say so; never present them as vehicle specs.</summary>
    [Export] public string SourceNote = "project dev calibration (development substitute vehicle, not a manufacturer spec)";

    [ExportGroup("Motor (motor shaft)")]
    [Export] public float PeakTorqueNm = 2400f;
    [Export] public float ContinuousTorqueNm = 1600f;
    [Export] public float PeakPowerKw = 250f;
    [Export] public float MaxSpeedRpm = 6000f;
    [Export] public float MotorInertiaKgM2 = 1.2f;
    [Export(PropertyHint.Range, "0.1,1,0.005")] public float DriveEfficiency = 0.94f;
    [Export(PropertyHint.Range, "0.1,1,0.005")] public float RegenEfficiency = 0.92f;
    [Export] public float TorqueResponseTauSeconds = 0.08f;
    [Export] public float IdleElectronicsKw = 0.25f;
    [Export] public float StandstillLossKwAtPeak = 1.2f;
    [Export] public float MotorThermalCapacityKjPerKelvin = 40f;
    [Export] public float MotorCoolingKwPerKelvin = 0.35f;
    [Export] public float DerateStartC = 100f;
    [Export] public float DerateEndC = 130f;
    [Export] public float MaxRegenTorqueNm = 2400f;

    [ExportGroup("Motor drive model / sound")]
    /// <summary>Traction drive model: generic efficiency model or average induction V/f (VVVF).</summary>
    [Export] public MotorDriveModel DriveModel = MotorDriveModel.Generic;
    /// <summary>Motor sound backend selection (audio never affects physics).</summary>
    [Export] public MotorAudioModel AudioModel = MotorAudioModel.Generic;

    [ExportGroup("Traction program (VVVF)")]
    /// <summary>
    /// Optional data-driven traction program id (docs/vvvf-traction-program-design.md §7.1). The
    /// program JSON itself lives in the VFS at <c>powertrain/drive_programs/&lt;id&gt;.json</c> and is
    /// resolved/loaded by <c>PowertrainProfileCatalogLoader</c>; an empty id keeps the verified legacy
    /// carrier path. A non-empty invalid id is a configuration error, while a program that merely fails
    /// to load at runtime downgrades to <see cref="DriveProgramStatus.InvalidFallback"/> plus the
    /// legacy path (never aborts the vehicle load).
    /// </summary>
    [Export] public string DriveProgramId = "";

    /// <summary>
    /// Compiled, shared and immutable traction program attached by the loader (TP1/TP2). Runtime state
    /// lives per vehicle in <c>TractionProgramController</c>, never here. Not exported: the compiled
    /// object cannot be serialised in a .tres and must never be hand-authored in the inspector.
    /// </summary>
    public CompiledTractionProgram? TractionProgram;

    /// <summary>Observable program status (Legacy / Loaded / InvalidFallback / Limited).</summary>
    public DriveProgramStatus TractionProgramStatus = DriveProgramStatus.Legacy;

    /// <summary>One-shot program load/validation message for HUD/logs ("" when clean).</summary>
    public string TractionProgramStatusMessage = "";

    [ExportGroup("Induction motor (VVVF)")]
    [Export] public int InductionPolePairs = 4;
    [Export] public float InductionRatedSlip = 0.025f;
    [Export] public float InductionBreakdownSlip = 0.16f;
    [Export] public float InductionBaseFrequencyHz = 140f;
    [Export] public float InductionBaseVoltageV = 400f;
    [Export] public float InductionDcBusNominalV = 600f;
    [Export] public float InductionStatorResistanceOhm = 0.012f;
    [Export] public float InductionIronLossKwAtBase = 0.45f;
    [Export] public float InductionSwitchingLossKwAtNominalCarrier = 0.30f;
    [Export] public float InductionCarrierNominalHz = 4000f;
    [Export] public float InductionCarrierMinHz = 2000f;
    [Export] public float InductionCarrierMaxHz = 6000f;
    [Export] public MotorModulationMode InductionCarrierMode = MotorModulationMode.FixedCarrier;
    [Export] public float InductionSynchronousPulseRatio = 15f;
    [Export] public float InductionSegmentEdgeLowHz = 45f;
    [Export] public float InductionSegmentEdgeHighHz = 110f;
    [Export] public float InductionSegmentCarrierLowHz = 2000f;
    [Export] public float InductionSegmentCarrierMidHz = 3200f;
    [Export] public float InductionSegmentCarrierHighHz = 5000f;
    [Export] public float InductionSegmentHysteresisHz = 4f;
    [Export] public float InductionCarrierSlewHzPerSecond = 6000f;
    [Export] public bool InductionEstimateStatorCurrent = true;
    [Export] public float InductionStatorCurrentReferenceArms = 420f;

    [ExportGroup("Battery (usable energy window)")]
    [Export] public float UsableCapacityKwh = 350f;
    [Export(PropertyHint.Range, "0,1,0.01")] public float InitialSoc = 0.90f;
    [Export(PropertyHint.Range, "0,1,0.01")] public float MinOperatingSoc = 0.05f;
    [Export(PropertyHint.Range, "0,1,0.01")] public float MaxOperatingSoc = 0.98f;
    [Export] public float MaxDischargePowerKw = 300f;
    [Export] public float MaxChargePowerKw = 200f;
    [Export(PropertyHint.Range, "0.5,1,0.005")] public float DischargeEfficiency = 0.97f;
    [Export(PropertyHint.Range, "0.5,1,0.005")] public float ChargeEfficiency = 0.97f;
    [Export] public float BatteryThermalCapacityKjPerKelvin = 2000f;
    [Export] public float BatteryCoolingKwPerKelvin = 0.6f;
    [Export] public float DischargeDerateStartC = 45f;
    [Export] public float DischargeDerateEndC = 60f;
    [Export] public float ChargeDerateStartC = 40f;
    [Export] public float ChargeDerateEndC = 55f;
    [Export] public float ChargeDerateStartLowC = 0f;
    [Export] public float ChargeDerateEndLowC = 10f;

    [ExportGroup("High voltage")]
    [Export] public float PrechargeSeconds = 0.7f;
    [Export] public float ReadySeconds = 1.0f;
    [Export] public float ShutdownSeconds = 0.3f;
    [Export] public float FaultResetSeconds = 3f;
    [Export] public float PlugEngageSeconds = 1.5f;
    [Export] public float PlugReleaseSeconds = 0.8f;

    [ExportGroup("Accessories (DC bus)")]
    [Export] public float SteadyLowVoltageKw = 0.6f;
    [Export] public float PowerSteeringKw = 2.2f;
    [Export] public float HvacKw = 5.0f;
    [Export] public bool HvacAlwaysOn;
    [Export] public float CoolingFanBaseKw = 0.8f;
    [Export] public float CoolingFanPerKelvinKw = 0.06f;
    [Export] public float AirCompressorKw = 3.5f;
    [Export] public float CompressorOnPressureBar = 7.4f;
    [Export] public float CompressorOffPressureBar = 8.1f;
    [Export] public bool CompressorRequiresHv = true;
    /// <summary>Cabin heating electrical load while ambient is below <see cref="HvacHeatingBelowC"/>, kW.</summary>
    [Export] public float HvacHeatingKw = 4.0f;
    [Export] public float HvacHeatingBelowC = 10.0f;
    /// <summary>Battery heater load while the pack is below <see cref="BatteryHeaterBelowC"/>, kW.</summary>
    [Export] public float BatteryHeaterKw = 1.5f;
    [Export] public float BatteryHeaterBelowC = 5.0f;

    [ExportGroup("Fixed reduction / driven axle")]
    [Export] public float ReductionRatio = 6.2f;
    [Export] public float WheelRadiusM = 0.52f;
    [Export] public int DrivenAxleCount = 1;
    [Export(PropertyHint.Range, "0.5,1,0.005")] public float DrivelineDriveEfficiency = 0.96f;
    [Export(PropertyHint.Range, "0.5,1,0.005")] public float DrivelineRegenEfficiency = 0.95f;

    [ExportGroup("Traction control (BEV)")]
    [Export] public float MaxTorqueSlopeNmPerSecond = 8000f;
    [Export] public float CreepTorqueNm = 400f;
    [Export] public float CreepFullTorqueSpeedMs = 1.0f;
    [Export] public float CreepMaxSpeedMs = 3.5f;
    [Export] public float DirectionChangeMaxSpeedMs = 0.5f;
    [Export] public float RegenCoastTorqueNm = 700f;
    [Export] public float RegenPedalTorqueNm = 2400f;
    [Export] public float RegenBlendStartFraction = 0f;
    [Export] public float RegenBlendFullFraction = 0.7f;
    [Export] public float RegenMinSpeedMs = 1.5f;
    [Export] public float RegenFadeSpeedMs = 4.0f;
    [Export] public float MaxRegenPowerKw = 200f;

    [ExportGroup("Charging")]
    [Export] public float ChargerMaxPowerKw = 150f;
    [Export] public float ChargerPlugInSeconds = 2.0f;
    [Export(PropertyHint.Range, "0,1,0.01")] public float ChargerPlateauSoc = 0.8f;
    [Export(PropertyHint.Range, "0,1,0.01")] public float ChargerCutoffSoc = 0.98f;
    [Export] public float ChargerTaperExponent = 1.6f;

    [ExportGroup("Mass accounting")]
    /// <summary>Battery mass added to the chassis mass by the assembly layer exactly once (kg).</summary>
    [Export] public float BatteryMassKg = 2000f;
    [Export] public float MotorMassKg = 350f;

    /// <summary>Copies every field into the engine-independent definition consumed by the core model.</summary>
    public ElectricPowertrainDefinition ToDefinition() {
        return new ElectricPowertrainDefinition {
            Kind = Kind,
            AudioModel = AudioModel,
            SourceNote = SourceNote,
            Motor = new ElectricMotorDefinition {
                Id = ProfileId + ":motor",
                PeakTorqueNm = PeakTorqueNm,
                ContinuousTorqueNm = ContinuousTorqueNm,
                PeakPowerKw = PeakPowerKw,
                MaxSpeedRpm = MaxSpeedRpm,
                InertiaKgM2 = MotorInertiaKgM2,
                DriveEfficiency = DriveEfficiency,
                RegenEfficiency = RegenEfficiency,
                TorqueResponseTauSeconds = TorqueResponseTauSeconds,
                IdleElectronicsKw = IdleElectronicsKw,
                StandstillLossKwAtPeak = StandstillLossKwAtPeak,
                ThermalCapacityKjPerKelvin = MotorThermalCapacityKjPerKelvin,
                CoolingKwPerKelvin = MotorCoolingKwPerKelvin,
                AmbientTempC = 25f,
                DerateStartC = DerateStartC,
                DerateEndC = DerateEndC,
                MaxRegenTorqueNm = MaxRegenTorqueNm,
                DriveModel = DriveModel,
                Induction = new InductionMotorDefinition {
                    Id = ProfileId + ":induction",
                    PolePairs = InductionPolePairs,
                    RatedSlip = InductionRatedSlip,
                    BreakdownSlip = InductionBreakdownSlip,
                    BaseFrequencyHz = InductionBaseFrequencyHz,
                    BaseVoltageV = InductionBaseVoltageV,
                    DcBusNominalV = InductionDcBusNominalV,
                    StatorResistanceOhm = InductionStatorResistanceOhm,
                    IronLossKwAtBase = InductionIronLossKwAtBase,
                    SwitchingLossKwAtNominalCarrier = InductionSwitchingLossKwAtNominalCarrier,
                    CarrierNominalHz = InductionCarrierNominalHz,
                    CarrierMinHz = InductionCarrierMinHz,
                    CarrierMaxHz = InductionCarrierMaxHz,
                    CarrierMode = InductionCarrierMode,
                    SynchronousPulseRatio = InductionSynchronousPulseRatio,
                    SegmentEdgeLowHz = InductionSegmentEdgeLowHz,
                    SegmentEdgeHighHz = InductionSegmentEdgeHighHz,
                    SegmentCarrierLowHz = InductionSegmentCarrierLowHz,
                    SegmentCarrierMidHz = InductionSegmentCarrierMidHz,
                    SegmentCarrierHighHz = InductionSegmentCarrierHighHz,
                    SegmentHysteresisHz = InductionSegmentHysteresisHz,
                    CarrierSlewHzPerSecond = InductionCarrierSlewHzPerSecond,
                    EstimateStatorCurrent = InductionEstimateStatorCurrent,
                    StatorCurrentReferenceArms = InductionStatorCurrentReferenceArms,
                    DriveProgram = DriveProgramId ?? "",
                },
            },
            Battery = new BatteryDefinition {
                Id = ProfileId + ":battery",
                UsableCapacityKwh = UsableCapacityKwh,
                InitialSoc = InitialSoc,
                MinOperatingSoc = MinOperatingSoc,
                MaxOperatingSoc = MaxOperatingSoc,
                MaxDischargePowerKw = MaxDischargePowerKw,
                MaxChargePowerKw = MaxChargePowerKw,
                DischargeEfficiency = DischargeEfficiency,
                ChargeEfficiency = ChargeEfficiency,
                ThermalCapacityKjPerKelvin = BatteryThermalCapacityKjPerKelvin,
                CoolingKwPerKelvin = BatteryCoolingKwPerKelvin,
                AmbientTempC = 25f,
                DischargeDerateStartC = DischargeDerateStartC,
                DischargeDerateEndC = DischargeDerateEndC,
                ChargeDerateStartC = ChargeDerateStartC,
                ChargeDerateEndC = ChargeDerateEndC,
                ChargeDerateStartLowC = ChargeDerateStartLowC,
                ChargeDerateEndLowC = ChargeDerateEndLowC,
            },
            HighVoltage = new HighVoltageDefinition {
                PrechargeSeconds = PrechargeSeconds,
                ReadySeconds = ReadySeconds,
                ShutdownSeconds = ShutdownSeconds,
                FaultResetSeconds = FaultResetSeconds,
                PlugEngageSeconds = PlugEngageSeconds,
                PlugReleaseSeconds = PlugReleaseSeconds,
            },
            Accessories = new AccessoryDefinition {
                SteadyLowVoltageKw = SteadyLowVoltageKw,
                PowerSteeringKw = PowerSteeringKw,
                HvacKw = HvacKw,
                HvacAlwaysOn = HvacAlwaysOn,
                CoolingFanBaseKw = CoolingFanBaseKw,
                CoolingFanPerKelvinKw = CoolingFanPerKelvinKw,
                AirCompressorKw = AirCompressorKw,
                CompressorOnPressureBar = CompressorOnPressureBar,
                CompressorOffPressureBar = CompressorOffPressureBar,
                CompressorRequiresHv = CompressorRequiresHv,
                HvacHeatingKw = HvacHeatingKw,
                HvacHeatingBelowC = HvacHeatingBelowC,
                BatteryHeaterKw = BatteryHeaterKw,
                BatteryHeaterBelowC = BatteryHeaterBelowC,
            },
            Drivetrain = new ElectricDrivetrainDefinition {
                ReductionRatio = ReductionRatio,
                DriveEfficiency = DrivelineDriveEfficiency,
                RegenEfficiency = DrivelineRegenEfficiency,
                DrivenAxleCount = DrivenAxleCount,
                WheelRadiusM = WheelRadiusM,
            },
            Traction = new TractionControlDefinition {
                MaxTorqueSlopeNmPerSecond = MaxTorqueSlopeNmPerSecond,
                CreepTorqueNm = CreepTorqueNm,
                CreepFullTorqueSpeedMs = CreepFullTorqueSpeedMs,
                CreepMaxSpeedMs = CreepMaxSpeedMs,
                DirectionChangeMaxSpeedMs = DirectionChangeMaxSpeedMs,
                RegenCoastTorqueNm = RegenCoastTorqueNm,
                RegenPedalTorqueNm = RegenPedalTorqueNm,
                RegenBlendStartFraction = RegenBlendStartFraction,
                RegenBlendFullFraction = RegenBlendFullFraction,
                RegenMinSpeedMs = RegenMinSpeedMs,
                RegenFadeSpeedMs = RegenFadeSpeedMs,
                MaxRegenPowerKw = MaxRegenPowerKw,
            },
            Charging = new ChargingDefinition {
                MaxChargePowerKw = ChargerMaxPowerKw,
                PlugInSeconds = ChargerPlugInSeconds,
                PlateauSoc = ChargerPlateauSoc,
                CutoffSoc = ChargerCutoffSoc,
                TaperExponent = ChargerTaperExponent,
            },
            BatteryMassKg = BatteryMassKg,
            MotorMassKg = MotorMassKg,
            TractionProgram = TractionProgram,
            TractionProgramStatus = TractionProgramStatus,
            TractionProgramStatusMessage = TractionProgramStatusMessage ?? "",
        };
    }

    /// <summary>
    /// Validates the profile before it is bound to a vehicle. A profile that claims electrification
    /// but misses required values must be reported as a configuration error; it must never silently
    /// fall back to the diesel model. Subclasses (parallel hybrid) extend the checks.
    /// </summary>
    public virtual bool Validate(out string error) {
        if (Kind == PowertrainKind.Diesel) {
            error = "ElectrifiedPowertrainPreset.Kind is Diesel";
            return false;
        }

        if (Kind == PowertrainKind.ParallelHybrid) {
            error = "parallel-hybrid profiles must use HybridPowertrainPreset";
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

        if (!(ReductionRatio > 0f)) {
            error = "drivetrain reduction ratio must be positive";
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
            error = $"initial SOC {InitialSoc:0.###} outside operating window [{MinOperatingSoc:0.###},{MaxOperatingSoc:0.###}]";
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

        // A configured drive program id must be a restricted identifier (§7.1: no path separators,
        // URL schemes, drive letters or ".."). This is a *configuration* error. A well-formed id whose
        // program file is missing/invalid at load time is NOT: the loader reports InvalidFallback and
        // the vehicle keeps the legacy carrier path, so it must still be loadable (checked at runtime).
        if (!string.IsNullOrWhiteSpace(DriveProgramId) && !TractionProgramIdentifier.IsValid(DriveProgramId)) {
            error = $"drive program id '{DriveProgramId}' is not a restricted identifier " +
                    "(letters/digits/_/-/. only, no path separators, URL scheme, drive letter or '..')";
            return false;
        }

        error = "";
        return true;
    }

    /// <summary>
    /// Builds a runtime preset from an engine-independent definition, e.g. a data-driven profile
    /// loaded from <c>config/powertrain/profiles.json</c>. The definition is copied field by field, so
    /// the runtime state still lives in the adapter and the config file stays the single source of
    /// truth. <paramref name="profileId"/> is the catalog binding id (logged/used for motor ids).
    /// </summary>
    public static ElectrifiedPowertrainPreset FromDefinition(
        ElectricPowertrainDefinition definition,
        string profileId) {
        var preset = new ElectrifiedPowertrainPreset();
        preset.ApplyDefinition(definition, profileId);
        return preset;
    }

    /// <summary>Copies an engine-independent definition into this preset (shared by both factories).</summary>
    public void ApplyDefinition(ElectricPowertrainDefinition definition, string profileId) {
        if (definition == null) {
            throw new System.ArgumentNullException(nameof(definition));
        }

        if (!string.IsNullOrWhiteSpace(profileId)) {
            ProfileId = profileId;
        }

        Kind = definition.Kind;
        AudioModel = definition.AudioModel;
        SourceNote = string.IsNullOrWhiteSpace(definition.SourceNote)
            ? $"config profile '{ProfileId}'"
            : definition.SourceNote;

        ElectricMotorDefinition motor = definition.Motor ?? new ElectricMotorDefinition();
        PeakTorqueNm = motor.PeakTorqueNm;
        ContinuousTorqueNm = motor.ContinuousTorqueNm;
        PeakPowerKw = motor.PeakPowerKw;
        MaxSpeedRpm = motor.MaxSpeedRpm;
        MotorInertiaKgM2 = motor.InertiaKgM2;
        DriveEfficiency = motor.DriveEfficiency;
        RegenEfficiency = motor.RegenEfficiency;
        TorqueResponseTauSeconds = motor.TorqueResponseTauSeconds;
        IdleElectronicsKw = motor.IdleElectronicsKw;
        StandstillLossKwAtPeak = motor.StandstillLossKwAtPeak;
        MotorThermalCapacityKjPerKelvin = motor.ThermalCapacityKjPerKelvin;
        MotorCoolingKwPerKelvin = motor.CoolingKwPerKelvin;
        DerateStartC = motor.DerateStartC;
        DerateEndC = motor.DerateEndC;
        MaxRegenTorqueNm = motor.MaxRegenTorqueNm;
        DriveModel = motor.DriveModel;
        InductionMotorDefinition induction = motor.Induction ?? new InductionMotorDefinition();
        InductionPolePairs = induction.PolePairs;
        InductionRatedSlip = induction.RatedSlip;
        InductionBreakdownSlip = induction.BreakdownSlip;
        InductionBaseFrequencyHz = induction.BaseFrequencyHz;
        InductionBaseVoltageV = induction.BaseVoltageV;
        InductionDcBusNominalV = induction.DcBusNominalV;
        InductionStatorResistanceOhm = induction.StatorResistanceOhm;
        InductionIronLossKwAtBase = induction.IronLossKwAtBase;
        InductionSwitchingLossKwAtNominalCarrier = induction.SwitchingLossKwAtNominalCarrier;
        InductionCarrierNominalHz = induction.CarrierNominalHz;
        InductionCarrierMinHz = induction.CarrierMinHz;
        InductionCarrierMaxHz = induction.CarrierMaxHz;
        InductionCarrierMode = induction.CarrierMode;
        InductionSynchronousPulseRatio = induction.SynchronousPulseRatio;
        InductionSegmentEdgeLowHz = induction.SegmentEdgeLowHz;
        InductionSegmentEdgeHighHz = induction.SegmentEdgeHighHz;
        InductionSegmentCarrierLowHz = induction.SegmentCarrierLowHz;
        InductionSegmentCarrierMidHz = induction.SegmentCarrierMidHz;
        InductionSegmentCarrierHighHz = induction.SegmentCarrierHighHz;
        InductionSegmentHysteresisHz = induction.SegmentHysteresisHz;
        InductionCarrierSlewHzPerSecond = induction.CarrierSlewHzPerSecond;
        InductionEstimateStatorCurrent = induction.EstimateStatorCurrent;
        InductionStatorCurrentReferenceArms = induction.StatorCurrentReferenceArms;

        // Optional traction program reference: the *configured* id and the loader-attached compiled
        // program/status are copied so a catalog-built definition round-trips through
        // FromDefinition -> ToDefinition (a program attached after FromDefinition is copied here by
        // PowertrainProfileCatalogLoader.TryAttachTractionProgram).
        DriveProgramId = induction.DriveProgram ?? "";
        TractionProgram = definition.TractionProgram;
        TractionProgramStatus = definition.TractionProgramStatus;
        TractionProgramStatusMessage = definition.TractionProgramStatusMessage ?? "";

        BatteryDefinition battery = definition.Battery ?? new BatteryDefinition();
        UsableCapacityKwh = battery.UsableCapacityKwh;
        InitialSoc = battery.InitialSoc;
        MinOperatingSoc = battery.MinOperatingSoc;
        MaxOperatingSoc = battery.MaxOperatingSoc;
        MaxDischargePowerKw = battery.MaxDischargePowerKw;
        MaxChargePowerKw = battery.MaxChargePowerKw;
        DischargeEfficiency = battery.DischargeEfficiency;
        ChargeEfficiency = battery.ChargeEfficiency;
        BatteryThermalCapacityKjPerKelvin = battery.ThermalCapacityKjPerKelvin;
        BatteryCoolingKwPerKelvin = battery.CoolingKwPerKelvin;
        DischargeDerateStartC = battery.DischargeDerateStartC;
        DischargeDerateEndC = battery.DischargeDerateEndC;
        ChargeDerateStartC = battery.ChargeDerateStartC;
        ChargeDerateEndC = battery.ChargeDerateEndC;
        ChargeDerateStartLowC = battery.ChargeDerateStartLowC;
        ChargeDerateEndLowC = battery.ChargeDerateEndLowC;

        HighVoltageDefinition hv = definition.HighVoltage ?? new HighVoltageDefinition();
        PrechargeSeconds = hv.PrechargeSeconds;
        ReadySeconds = hv.ReadySeconds;
        ShutdownSeconds = hv.ShutdownSeconds;
        FaultResetSeconds = hv.FaultResetSeconds;
        PlugEngageSeconds = hv.PlugEngageSeconds;
        PlugReleaseSeconds = hv.PlugReleaseSeconds;

        AccessoryDefinition accessories = definition.Accessories ?? new AccessoryDefinition();
        SteadyLowVoltageKw = accessories.SteadyLowVoltageKw;
        PowerSteeringKw = accessories.PowerSteeringKw;
        HvacKw = accessories.HvacKw;
        HvacAlwaysOn = accessories.HvacAlwaysOn;
        CoolingFanBaseKw = accessories.CoolingFanBaseKw;
        CoolingFanPerKelvinKw = accessories.CoolingFanPerKelvinKw;
        AirCompressorKw = accessories.AirCompressorKw;
        CompressorOnPressureBar = accessories.CompressorOnPressureBar;
        CompressorOffPressureBar = accessories.CompressorOffPressureBar;
        CompressorRequiresHv = accessories.CompressorRequiresHv;
        HvacHeatingKw = accessories.HvacHeatingKw;
        HvacHeatingBelowC = accessories.HvacHeatingBelowC;
        BatteryHeaterKw = accessories.BatteryHeaterKw;
        BatteryHeaterBelowC = accessories.BatteryHeaterBelowC;

        ElectricDrivetrainDefinition drivetrain = definition.Drivetrain ?? new ElectricDrivetrainDefinition();
        ReductionRatio = drivetrain.ReductionRatio;
        WheelRadiusM = drivetrain.WheelRadiusM;
        DrivenAxleCount = drivetrain.DrivenAxleCount;
        DrivelineDriveEfficiency = drivetrain.DriveEfficiency;
        DrivelineRegenEfficiency = drivetrain.RegenEfficiency;

        TractionControlDefinition traction = definition.Traction ?? new TractionControlDefinition();
        MaxTorqueSlopeNmPerSecond = traction.MaxTorqueSlopeNmPerSecond;
        CreepTorqueNm = traction.CreepTorqueNm;
        CreepFullTorqueSpeedMs = traction.CreepFullTorqueSpeedMs;
        CreepMaxSpeedMs = traction.CreepMaxSpeedMs;
        DirectionChangeMaxSpeedMs = traction.DirectionChangeMaxSpeedMs;
        RegenCoastTorqueNm = traction.RegenCoastTorqueNm;
        RegenPedalTorqueNm = traction.RegenPedalTorqueNm;
        RegenBlendStartFraction = traction.RegenBlendStartFraction;
        RegenBlendFullFraction = traction.RegenBlendFullFraction;
        RegenMinSpeedMs = traction.RegenMinSpeedMs;
        RegenFadeSpeedMs = traction.RegenFadeSpeedMs;
        MaxRegenPowerKw = traction.MaxRegenPowerKw;

        ChargingDefinition charging = definition.Charging ?? new ChargingDefinition();
        ChargerMaxPowerKw = charging.MaxChargePowerKw;
        ChargerPlugInSeconds = charging.PlugInSeconds;
        ChargerPlateauSoc = charging.PlateauSoc;
        ChargerCutoffSoc = charging.CutoffSoc;
        ChargerTaperExponent = charging.TaperExponent;

        BatteryMassKg = definition.BatteryMassKg;
        MotorMassKg = definition.MotorMassKg;
    }
}
