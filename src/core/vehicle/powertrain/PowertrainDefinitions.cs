namespace BusDriver.Core.Vehicle.Powertrain;

// Engine-independent configuration for the electrified powertrain core.
//
// Units (see docs/electrified-powertrain-impl.md §2):
//   time s · speed m/s · angular speed rad/s · torque N·m · power kW · energy kWh · temperature °C ·
//   SOC normalized remaining energy inside the usable battery window [0,1].
//
// These definitions are plain data. The Godot-side Resource preset copies its exported values into
// instances of these classes (`ToDefinition()`); it must never share live SOC/temperature state.
// All members are mutable public fields to match the implementation contract §3.2 exactly.

/// <summary>One electric motor + inverter on the motor shaft (measurement axis: motor shaft).</summary>
public sealed class ElectricMotorDefinition {
    /// <summary>Parameter provenance label, copied into telemetry snapshots.</summary>
    public string Id = "dev-central";

    /// <summary>Peak torque at the motor shaft, N·m.</summary>
    public float PeakTorqueNm = 2400f;

    /// <summary>Continuous torque rating at the motor shaft, N·m. Used once thermal derating begins.</summary>
    public float ContinuousTorqueNm = 1600f;

    /// <summary>Peak electrical power draw at the DC bus, kW.</summary>
    public float PeakPowerKw = 250f;

    /// <summary>Hard maximum motor speed, rpm. At or above it available torque is zero.</summary>
    public float MaxSpeedRpm = 6000f;

    /// <summary>Motor + rotor inertia, kg·m². Consumed by the P2 hybrid engine-start model.</summary>
    public float InertiaKgM2 = 1.2f;

    /// <summary>Motor + inverter efficiency for the drive direction (DC → mechanical, multiply by it).</summary>
    public float DriveEfficiency = 0.94f;

    /// <summary>Motor + inverter efficiency for the regen direction (mechanical → DC, multiply by it).</summary>
    public float RegenEfficiency = 0.92f;

    /// <summary>First-order torque response time constant, s.</summary>
    public float TorqueResponseTauSeconds = 0.08f;

    /// <summary>Controller electronics draw while the HV bus is closed, kW (drawn even at zero torque).</summary>
    public float IdleElectronicsKw = 0.25f;

    /// <summary>Copper/inverter loss at standstill and peak torque, kW; scales with (T/PeakTorque)².</summary>
    public float StandstillLossKwAtPeak = 1.2f;

    /// <summary>Motor + inverter lumped thermal capacity, kJ/K.</summary>
    public float ThermalCapacityKjPerKelvin = 40f;

    /// <summary>Motor + inverter cooling conductance to ambient, kW/K.</summary>
    public float CoolingKwPerKelvin = 0.35f;

    /// <summary>Default ambient temperature for standalone use, °C.</summary>
    public float AmbientTempC = 25f;

    /// <summary>Torque derate starts at this winding temperature, °C.</summary>
    public float DerateStartC = 100f;

    /// <summary>Available torque reaches zero at this winding temperature, °C.</summary>
    public float DerateEndC = 130f;

    /// <summary>Maximum regen torque magnitude at the motor shaft, N·m.</summary>
    public float MaxRegenTorqueNm = 2400f;

    /// <summary>Motor drive model selection (generic efficiency model or average IM/VVVF model).</summary>
    public MotorDriveModel DriveModel = MotorDriveModel.Generic;

    /// <summary>Parameters of the induction-motor average V/f model; used when <see cref="DriveModel"/>
    /// is <see cref="MotorDriveModel.ImVvvf"/>.</summary>
    public InductionMotorDefinition Induction = new();
}

/// <summary>
/// Average-model three-phase induction motor with a simplified V/f inverter (P4). All quantities are
/// quasi-static estimates: no electromagnetic field solve, no per-switch physics, no PWM waveform.
/// The torque request still flows through <see cref="ElectricMotorModel"/> (torque response,
/// efficiency and thermal state), so the energy ledger stays single-source.
/// </summary>
public sealed class InductionMotorDefinition {
    /// <summary>Parameter provenance label.</summary>
    public string Id = "dev-im-vvvf";

    /// <summary>Pole pairs of the stator winding (e.g. 4 for an 8-pole machine).</summary>
    public int PolePairs = 4;

    /// <summary>Slip at continuous torque and base frequency (per-unit), e.g. 0.025.</summary>
    public float RatedSlip = 0.025f;

    /// <summary>Slip at pull-out torque (per-unit); used for the torque-slip curve.</summary>
    public float BreakdownSlip = 0.16f;

    /// <summary>Base electrical frequency, Hz. Constant V/f below it; field weakening above it.</summary>
    public float BaseFrequencyHz = 140f;

    /// <summary>Stator voltage at base frequency, V RMS line-to-line (linear V/f below base).</summary>
    public float BaseVoltageV = 400f;

    /// <summary>Nominal DC-bus voltage used to scale the available stator voltage, V.</summary>
    public float DcBusNominalV = 600f;

    /// <summary>Stator phase resistance, ohm (copper-loss estimate).</summary>
    public float StatorResistanceOhm = 0.012f;

    /// <summary>Iron (core) loss at base frequency and base flux, kW.</summary>
    public float IronLossKwAtBase = 0.45f;

    /// <summary>Switching loss at the nominal carrier frequency and rated current, kW.</summary>
    public float SwitchingLossKwAtNominalCarrier = 0.30f;

    /// <summary>Nominal carrier used for the switching-loss reference, Hz.</summary>
    public float CarrierNominalHz = 4000f;

    /// <summary>Lowest commanded carrier frequency, Hz.</summary>
    public float CarrierMinHz = 2000f;

    /// <summary>Highest commanded carrier frequency, Hz.</summary>
    public float CarrierMaxHz = 6000f;

    /// <summary>Modulation strategy used to derive the carrier frequency command.</summary>
    public MotorModulationMode CarrierMode = MotorModulationMode.FixedCarrier;

    /// <summary>Synchronous pulse ratio (carrier = ratio × fundamental) for <see cref="MotorModulationMode.SynchronousPwm"/>.</summary>
    public float SynchronousPulseRatio = 15f;

    /// <summary>Segmented-carrier band edges (fundamental Hz) and carrier values (Hz).</summary>
    public float SegmentEdgeLowHz = 45f;
    public float SegmentEdgeHighHz = 110f;
    public float SegmentCarrierLowHz = 2000f;
    public float SegmentCarrierMidHz = 3200f;
    public float SegmentCarrierHighHz = 5000f;

    /// <summary>Hysteresis on the segmented-carrier band edges, Hz (prevents chatter).</summary>
    public float SegmentHysteresisHz = 4f;

    /// <summary>Carrier slew limit, Hz/s, so a mode/frequency change never steps the carrier.</summary>
    public float CarrierSlewHzPerSecond = 6000f;

    /// <summary>
    /// True when a stator-current estimate is considered reliable enough to publish as Estimated;
    /// false publishes Unavailable.
    /// </summary>
    public bool EstimateStatorCurrent = true;

    /// <summary>Stator-current estimate scale, A per unit of the normalized torque/flux reference.</summary>
    public float StatorCurrentReferenceArms = 420f;

    /// <summary>
    /// Optional data-driven traction program id (VFS <c>powertrain/drive_programs/&lt;id&gt;.json</c>).
    /// Empty = no program: the verified legacy <see cref="CarrierMode"/> path runs unchanged. The
    /// program is loaded/compiled by <c>TractionProgramLoader</c>; a broken explicit reference reports
    /// <see cref="DriveProgramStatus.InvalidFallback"/> and keeps the legacy path rather than silently
    /// claiming the program loaded.
    /// </summary>
    public string DriveProgram = "";
}

/// <summary>Traction battery: usable energy window, power limits, efficiencies and lumped thermal model.</summary>
public sealed class BatteryDefinition {
    /// <summary>Parameter provenance label.</summary>
    public string Id = "dev-pack";

    /// <summary>Usable energy window, kWh. SOC is the normalized remaining energy inside this window.</summary>
    public float UsableCapacityKwh = 350f;

    /// <summary>Initial SOC inside the usable window, [0,1].</summary>
    public float InitialSoc = 0.90f;

    /// <summary>Energy strategy lower boundary, normalized SOC. Discharge stops here.</summary>
    public float MinOperatingSoc = 0.05f;

    /// <summary>Energy strategy upper boundary, normalized SOC. Charge stops here.</summary>
    public float MaxOperatingSoc = 0.98f;

    /// <summary>Maximum battery-terminal discharge power, kW (battery side / DC bus).</summary>
    public float MaxDischargePowerKw = 300f;

    /// <summary>Maximum battery-terminal charge power, kW.</summary>
    public float MaxChargePowerKw = 200f;

    /// <summary>Discharge efficiency, terminal power / stored power. In (0,1].</summary>
    public float DischargeEfficiency = 0.97f;

    /// <summary>Charge efficiency, stored power / terminal power. In (0,1].</summary>
    public float ChargeEfficiency = 0.97f;

    /// <summary>Lumped pack thermal capacity, kJ/K.</summary>
    public float ThermalCapacityKjPerKelvin = 2000f;

    /// <summary>Pack cooling conductance to ambient, kW/K.</summary>
    public float CoolingKwPerKelvin = 0.6f;

    /// <summary>Default ambient temperature, °C.</summary>
    public float AmbientTempC = 25f;

    /// <summary>Discharge power derate starts at this pack temperature, °C.</summary>
    public float DischargeDerateStartC = 45f;

    /// <summary>Discharge power reaches zero at this pack temperature, °C.</summary>
    public float DischargeDerateEndC = 60f;

    /// <summary>High-temperature charge derate starts at this pack temperature, °C.</summary>
    public float ChargeDerateStartC = 40f;

    /// <summary>High-temperature charge power reaches zero at this pack temperature, °C.</summary>
    public float ChargeDerateEndC = 55f;

    /// <summary>Low-temperature charge derate start (zero charge power below it), °C.</summary>
    public float ChargeDerateStartLowC = 0f;

    /// <summary>Low-temperature charge derate end (full charge power above it), °C.</summary>
    public float ChargeDerateEndLowC = 10f;
}

/// <summary>High-voltage precharge / readiness / plug timing, all seconds of simulated time.</summary>
public sealed class HighVoltageDefinition {
    /// <summary>Precharge ramp duration before the contactors may close, s.</summary>
    public float PrechargeSeconds = 0.7f;

    /// <summary>Contactor close + self-test hold after precharge before READY, s.</summary>
    public float ReadySeconds = 1.0f;

    /// <summary>Controlled power-down duration, s.</summary>
    public float ShutdownSeconds = 0.3f;

    /// <summary>Fault latch time before the controller returns to Off, s.</summary>
    public float FaultResetSeconds = 3f;

    /// <summary>Charging plug engage time before charger power may flow, s.</summary>
    public float PlugEngageSeconds = 1.5f;

    /// <summary>Charging plug release time before the state machine leaves Charging, s.</summary>
    public float PlugReleaseSeconds = 0.8f;
}

/// <summary>Electric accessory loads and the electric air compressor hysteresis.</summary>
public sealed class AccessoryDefinition {
    /// <summary>Steady low-voltage load including the DC-DC converter equivalent, kW.</summary>
    public float SteadyLowVoltageKw = 0.6f;

    /// <summary>Electric power steering load while READY, kW.</summary>
    public float PowerSteeringKw = 2.2f;

    /// <summary>HVAC (heat pump / heater) load, kW.</summary>
    public float HvacKw = 5.0f;

    /// <summary>Whether HVAC runs even without an explicit request.</summary>
    public bool HvacAlwaysOn;

    /// <summary>Cooling fan base power while the HV bus is closed, kW.</summary>
    public float CoolingFanBaseKw = 0.8f;

    /// <summary>Additional fan power per kelvin above ambient, kW/K.</summary>
    public float CoolingFanPerKelvinKw = 0.06f;

    /// <summary>Cabin electric heater load while HVAC is on and the ambient is cold, kW.</summary>
    public float HvacHeatingKw = 4.0f;

    /// <summary>Cabin heater is used below this ambient temperature, °C (otherwise HvacKw cooling).</summary>
    public float HvacHeatingBelowC = 10f;

    /// <summary>Traction battery heater load while the ambient is cold, kW.</summary>
    public float BatteryHeaterKw = 1.5f;

    /// <summary>Battery heater is switched on below this ambient temperature, °C.</summary>
    public float BatteryHeaterBelowC = 5f;

    /// <summary>Electric air compressor motor-side power at the DC bus, kW.</summary>
    public float AirCompressorKw = 3.5f;

    /// <summary>Compressor starts below this reservoir pressure, bar.</summary>
    public float CompressorOnPressureBar = 7.4f;

    /// <summary>Compressor stops at or above this reservoir pressure, bar (hysteresis).</summary>
    public float CompressorOffPressureBar = 8.1f;

    /// <summary>Whether the compressor requires an HV-closed (READY) bus.</summary>
    public bool CompressorRequiresHv = true;
}

/// <summary>Fixed-ratio central drive: motor shaft → driven axle(s) → wheels.</summary>
public sealed class ElectricDrivetrainDefinition {
    /// <summary>Fixed motor → axle reduction ratio (motor rad/s per axle rad/s), &gt; 0.</summary>
    public float ReductionRatio = 6.2f;

    /// <summary>Gearbox/differential efficiency in the drive direction, (0,1].</summary>
    public float DriveEfficiency = 0.96f;

    /// <summary>Gearbox/differential efficiency in the regen direction, (0,1].</summary>
    public float RegenEfficiency = 0.95f;

    /// <summary>Number of driven axles fed by the central motor.</summary>
    public int DrivenAxleCount = 1;

    /// <summary>Rolling radius used for distance and torque conversions, m.</summary>
    public float WheelRadiusM = 0.52f;
}

/// <summary>Driver-pedal shaping, creep, torque slope and regen blending for the BEV traction layer.</summary>
public sealed class TractionControlDefinition {
    /// <summary>Maximum drive torque slew rate at the motor shaft, N·m/s.</summary>
    public float MaxTorqueSlopeNmPerSecond = 8000f;

    /// <summary>Creep torque in D at standstill, N·m (motor shaft).</summary>
    public float CreepTorqueNm = 400f;

    /// <summary>Creep torque is at full value below this speed, m/s.</summary>
    public float CreepFullTorqueSpeedMs = 1.0f;

    /// <summary>Creep torque fades to zero at this speed, m/s.</summary>
    public float CreepMaxSpeedMs = 3.5f;

    /// <summary>Maximum |vehicle speed| at which a D/R direction change may output torque, m/s.</summary>
    public float DirectionChangeMaxSpeedMs = 0.5f;

    /// <summary>Coast (throttle released) regen torque, N·m (motor shaft magnitude).</summary>
    public float RegenCoastTorqueNm = 700f;

    /// <summary>Full brake-pedal regen torque, N·m (motor shaft magnitude).</summary>
    public float RegenPedalTorqueNm = 2400f;

    /// <summary>Brake pedal fraction where regen blending starts.</summary>
    public float RegenBlendStartFraction = 0.0f;

    /// <summary>Brake pedal fraction where regen reaches its full pedal torque.</summary>
    public float RegenBlendFullFraction = 0.7f;

    /// <summary>Regen is zero below this speed, m/s.</summary>
    public float RegenMinSpeedMs = 1.5f;

    /// <summary>Regen reaches full magnitude at this speed, m/s (linear fade between Min and Fade).</summary>
    public float RegenFadeSpeedMs = 4.0f;

    /// <summary>Maximum regen power accepted by the traction layer, kW (mechanical at the motor shaft).</summary>
    public float MaxRegenPowerKw = 200f;
}

/// <summary>Charging curve: CC plateau then taper to the cutoff SOC (P3 refines this model).</summary>
public sealed class ChargingDefinition {
    /// <summary>Maximum charger DC power, kW.</summary>
    public float MaxChargePowerKw = 150f;

    /// <summary>Charging session delay after the plug is engaged before power flows, s.</summary>
    public float PlugInSeconds = 2.0f;

    /// <summary>Constant-current plateau ends at this SOC; power then tapers.</summary>
    public float PlateauSoc = 0.8f;

    /// <summary>Charging current cuts off at this SOC.</summary>
    public float CutoffSoc = 0.98f;

    /// <summary>Taper exponent applied between plateau and cutoff SOC.</summary>
    public float TaperExponent = 1.6f;
}

/// <summary>Complete BEV profile consumed by <see cref="ElectrifiedPowertrainController"/>.</summary>
public class ElectricPowertrainDefinition {
    /// <summary>Declared topology. The BEV facade validates this against BatteryElectric.</summary>
    public PowertrainKind Kind = PowertrainKind.BatteryElectric;

    /// <summary>Central traction motor.</summary>
    public ElectricMotorDefinition Motor = new();

    /// <summary>Motor sound backend selected by configuration (audio never affects physics).</summary>
    public MotorAudioModel AudioModel = MotorAudioModel.Generic;

    /// <summary>Traction battery.</summary>
    public BatteryDefinition Battery = new();

    /// <summary>High-voltage state-machine timings.</summary>
    public HighVoltageDefinition HighVoltage = new();

    /// <summary>Accessory loads.</summary>
    public AccessoryDefinition Accessories = new();

    /// <summary>Fixed-ratio drivetrain.</summary>
    public ElectricDrivetrainDefinition Drivetrain = new();

    /// <summary>Driver pedal / creep / regen shaping.</summary>
    public TractionControlDefinition Traction = new();

    /// <summary>Charging curve.</summary>
    public ChargingDefinition Charging = new();

    /// <summary>Battery mass, kg. The assembly layer decides whether it adds this to the vehicle mass.</summary>
    public float BatteryMassKg = 2000f;

    /// <summary>Motor + inverter mass, kg. Assembly-layer concern.</summary>
    public float MotorMassKg = 350f;

    /// <summary>Parameter provenance / calibration note, copied into telemetry.</summary>
    public string SourceNote = "project-dev-profile";

    /// <summary>
    /// Optional compiled traction program (TP1/TP2), loaded from the VFS by the Godot integration
    /// layer through <c>TractionProgramLoader</c> and shared read-only by every vehicle using it.
    /// Runtime state lives in <c>TractionProgramController</c>, never here.
    /// </summary>
    public CompiledTractionProgram? TractionProgram;

    /// <summary>Observable program status (Legacy / Loaded / InvalidFallback / Limited).</summary>
    public DriveProgramStatus TractionProgramStatus = DriveProgramStatus.Legacy;

    /// <summary>One-shot program load/validation message for HUD/logs ("" when clean).</summary>
    public string TractionProgramStatusMessage = "";
}

/// <summary>
/// Parallel-hybrid profile (P2): reuses the battery/motor/HV/accessory definitions and adds the
/// engine, C0 clutch, AMT and energy-management thresholds consumed by <see cref="HybridSupervisor"/>.
/// Topology: engine → C0 → motor common shaft → AMT gear path (Kgear) → final drive → wheels.
/// </summary>
public sealed class HybridDefinition : ElectricPowertrainDefinition {
    public HybridDefinition() {
        Kind = PowertrainKind.ParallelHybrid;
        SourceNote = "project-dev-hybrid-profile";
    }

    /// <summary>Engine idle speed, rpm.</summary>
    public float EngineIdleRpm = 600f;

    /// <summary>Engine speed considered "fired" during cranking, rpm.</summary>
    public float EngineStartRpm = 500f;

    /// <summary>Motor-driven crank (C0 slipping) duration before the engine is considered running, s.</summary>
    public float EngineStartSeconds = 0.7f;

    /// <summary>Engine torque ramp-down / C0 disengage duration for a commanded stop, s.</summary>
    public float EngineStopSeconds = 0.5f;

    /// <summary>Motor shaft reaction torque used to crank the engine through C0, N·m.</summary>
    public float EngineCrankTorqueNm = 700f;

    /// <summary>Engine + flywheel inertia, kg·m² (adapter energy model; also the crank energy scale).</summary>
    public float EngineInertiaKgM2 = 2.5f;

    /// <summary>C0 clutch torque capacity, N·m. Also caps the generator load at the motor shaft.</summary>
    public float C0CapacityNm = 1800f;

    /// <summary>Start the engine when SOC drops below this threshold.</summary>
    public float SocStartEngineBelow = 0.55f;

    /// <summary>Stop the engine when SOC rises above this threshold (hysteresis upper edge).</summary>
    public float SocStopEngineAbove = 0.70f;

    /// <summary>Unconditional (forced) engine start below this SOC; overrides the min-off timer.</summary>
    public float SocForceStartBelow = 0.22f;

    /// <summary>Minimum engine run time before a SOC-driven stop is allowed, s.</summary>
    public float MinEngineRunSeconds = 60f;

    /// <summary>Minimum engine-off time before a SOC-driven start is allowed, s.</summary>
    public float MinEngineOffSeconds = 10f;

    /// <summary>Vehicle speed below which the road-load start trigger may be ignored, m/s.</summary>
    public float EngineStartMinSpeedMs = 0f;

    /// <summary>Motor assist is only available above this SOC.</summary>
    public float AssistSocFloor = 0.25f;

    /// <summary>Generator charging is only requested below this SOC.</summary>
    public float ChargeSocCeiling = 0.85f;

    /// <summary>AMT torque-interrupt / ratio-change duration, s.</summary>
    public float AmtShiftSeconds = 0.45f;

    /// <summary>C0 engagement / torque ramp duration, s.</summary>
    public float AmtTorqueRampSeconds = 0.6f;
}
