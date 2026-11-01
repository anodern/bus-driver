using BusDriver.Core.Vehicle.Powertrain;

namespace BusDriver.Vehicle;

/// <summary>
/// Snapshot of every value the dashboard gauges display, filled from a <see cref="VehicleController"/>
/// each frame by <see cref="VehicleDashboardHud"/>. Kept as a plain data object so gameplay/UI code
/// and tests can consume it without touching Godot nodes.
///
/// <para>The first block of fields is the original shared contract; the grouped additions at the end
/// carry the extra detail the modern gauges need (animation states, warning lamps, air-brake
/// scale, ...). No existing field was renamed or retyped.</para>
/// </summary>
public sealed class VehicleDashboardData {
    public string VehicleName = "";

    // ---- Drivetrain ----
    public float SpeedKmh;
    public float EngineRpm;
    public float EngineMaxRpm = 2200f;
    public int Gear;
    public string GearLabel = "N";
    public float Clutch;
    public float Throttle;
    public float Brake;
    public float Steer;
    public bool Handbrake;

    // ---- Brake system ----
    public float BrakePressureBar;
    public float ReservoirPressureBar;
    public bool LowPressureWarning;
    public bool ParkingBrake;

    // ---- Auxiliary brakes ----
    public int RetarderLevel;
    public int RetarderLevelCount = 3;
    public bool RetarderActive;
    public bool EngineBrakeActive;

    // ---- Driving aids ----
    public bool AbsActive;
    public bool TractionControlActive;
    public bool StabilityControlActive;

    // ---- Body systems ----
    public DoorState Doors = DoorState.Closed;
    public string DoorStatus = "Closed";
    public WiperMode Wipers = WiperMode.Off;
    public string WiperStatus = "Off";
    public HeadlightMode Headlights = HeadlightMode.Off;
    public string HeadlightStatus = "Off";
    public bool IndicatorLeft;
    public bool IndicatorRight;
    public bool Hazard;
    public bool BrakeLightOn;

    // ==========================================================================================
    // Additions used by the modern dashboard (safe to ignore for consumers of the original fields).
    // ==========================================================================================

    // ---- Engine scale ----
    /// <summary>Idle RPM of the fitted engine (tachometer lower scale).</summary>
    public float EngineIdleRpm = 600f;

    /// <summary>RPM where the red zone starts (fraction of the scale).</summary>
    public float EngineRedlineRpm = 1900f;

    // ---- Road speed ----
    /// <summary>True while the vehicle is moving backwards.</summary>
    public bool Reversing;

    /// <summary>Full-scale value of the speedometer, km/h.</summary>
    public float SpeedGaugeMaxKmh = 120f;

    // ---- Air brake scale ----
    /// <summary>Nominal (full) reservoir pressure, bar.</summary>
    public float AirNominalBar = 8f;

    /// <summary>Maximum service-brake application pressure at full pedal, bar.</summary>
    public float AirMaxServiceBar = 7.5f;

    /// <summary>Reservoir pressure below which the low-pressure warning is shown, bar.</summary>
    public float AirWarningBar = 4.5f;

    // ---- Door detail ----
    /// <summary>0..1 door opening progress (0 = closed, 1 = open).</summary>
    public float DoorOpenFraction;

    /// <summary>True when the door interlock currently allows opening.</summary>
    public bool DoorCanOpen;

    /// <summary>True only when driving away is allowed (doors fully closed).</summary>
    public bool DoorCanDriveAway = true;

    /// <summary>Reason the last open request was rejected (empty when allowed).</summary>
    public string DoorInterlockHint = "";

    // ---- Wiper detail ----
    /// <summary>True while the wiper blades are actually moving (not the intermittent pause).</summary>
    public bool WipersActive;

    /// <summary>Normalized wiper sweep speed [0..1].</summary>
    public float WiperSpeedFactor;

    // ---- Light detail ----
    /// <summary>0..1 turn-indicator blink phase (1 = lit half of the square wave).</summary>
    public float IndicatorPhase;

    /// <summary>True during the lit half of the indicator blink.</summary>
    public bool IndicatorBlinkOn;

    /// <summary>True while the reverse lamps are on.</summary>
    public bool ReverseLightsOn;

    // ---- Driving-aid detail ----
    /// <summary>How hard ABS is working [0..1].</summary>
    public float AbsActivity;

    /// <summary>Number of wheels the ABS is currently modulating.</summary>
    public int AbsWheelCount;

    /// <summary>How much drive torque the traction control is cutting [0..1].</summary>
    public float TractionCutFraction;

    // ==========================================================================================
    // Electrified powertrain (battery-electric / parallel hybrid).
    //
    // Filled every frame from the end-of-step authoritative state published by the powertrain
    // adapters (VehicleController.Electric / VehicleController.Hybrid); never from a proposal and
    // never written back to the physics. On a diesel vehicle every field keeps its neutral value,
    // so existing consumers behave exactly as before. No field below was renamed or retyped.
    // ==========================================================================================

    /// <summary>Drive topology of the active adapter (Diesel for a legacy vehicle).</summary>
    public PowertrainKind PowertrainKind;

    /// <summary>High-voltage contactor/precharge state (Off on a diesel vehicle).</summary>
    public HighVoltageState HighVoltageState;

    /// <summary>True when an electrified adapter (Electric or Hybrid) drives this vehicle.</summary>
    public bool Electrified;

    /// <summary>High-voltage system ready: drive torque may be requested.</summary>
    public bool Ready;

    /// <summary>Charger is transferring energy into the battery right now.</summary>
    public bool Charging;

    /// <summary>Charge plug physically inserted / engaged.</summary>
    public bool ChargePlugInserted;

    /// <summary>Battery state of charge over the usable energy window, [0,1].</summary>
    public float Soc;

    /// <summary>Energy remaining in the usable battery window, kWh.</summary>
    public float BatteryEnergyKwh;

    /// <summary>Battery pack temperature, °C.</summary>
    public float BatteryTempC;

    /// <summary>Motor/inverter temperature, °C.</summary>
    public float MotorTempC;

    /// <summary>Motor shaft speed, rpm.</summary>
    public float MotorRpm;

    /// <summary>Motor speed at the drive limit, rpm — full scale of the motor-speed gauge (0 = no motor).</summary>
    public float MotorMaxRpm;

    /// <summary>Motor shaft torque, N·m (positive = driving, negative = regenerative drag).</summary>
    public float MotorTorqueNm;

    /// <summary>Motor mechanical power in the driving direction, kW (positive = driving).</summary>
    public float DrivePowerKw;

    /// <summary>Motor mechanical power absorbed by regeneration, kW (magnitude; 0 while coasting freely).</summary>
    public float RegenPowerKw;

    /// <summary>Auxiliary electrical load (low voltage / HVAC / steering / compressor), kW.</summary>
    public float AuxPowerKw;

    /// <summary>Charger power currently going into the pack, kW (0 when not charging).</summary>
    public float ChargerPowerKw;

    /// <summary>Drive power currently available after SOC/temperature/electrical limits, kW.</summary>
    public float AvailableDrivePowerKw;

    /// <summary>Reason(s) the drive torque/power is currently limited (None = not limited).</summary>
    public TorqueLimitReason DriveLimitReason;

    /// <summary>Reason(s) regeneration is currently limited (None = not limited).</summary>
    public RegenLimitReason RegenLimitReason;

    /// <summary>Drive torque requested but not deliverable this step, N·m (motor shaft).</summary>
    public float UnfulfilledDriveTorqueNm;

    /// <summary>Remaining range estimated from recent average consumption, km (0 = unknown).</summary>
    public float RangeKmEstimate;

    /// <summary>Distance travelled by the electric powertrain, m.</summary>
    public float DistanceTravelledM;

    /// <summary>Hybrid operating mode (Ready / ElectricLaunch / EngineDrive / ...).</summary>
    public HybridMode HybridMode;

    /// <summary>
    /// Combustion-engine run state (Off for a BEV; Running/Off/Stalled for a diesel or hybrid). A manual
    /// gearbox can stall the engine when the driver stops in gear without pressing the clutch.
    /// </summary>
    public EngineRunState EngineRunState;

    /// <summary>Mechanical (AMT) gear of the hybrid powertrain; 0 on a BEV / diesel vehicle.</summary>
    public int MechanicalGear;

    /// <summary>True while regeneration is actually braking the driven wheels (may light the brake lamps).</summary>
    public bool RegenBrakeActive;

    /// <summary>Regen braking torque actually applied at the driven axle(s), N·m at the wheels.</summary>
    public float RegenBrakeTorqueNm;

    // ---- Parallel-hybrid engine / C0 / generator detail (neutral on a BEV or diesel vehicle) ----

    /// <summary>Combustion-engine output torque, N·m (positive = driving the shaft, negative = dragged).</summary>
    public float EngineTorqueNm;

    /// <summary>Combustion-engine mechanical power, kW (positive = driving).</summary>
    public float EnginePowerKw;

    /// <summary>True while the C0 clutch between the engine and the common shaft is engaged.</summary>
    public bool C0Engaged;

    /// <summary>C0 clutch slip speed, rpm (0 while fully engaged or separated).</summary>
    public float C0Slip;

    /// <summary>Generator (motor driven as a generator) power into the DC bus, kW.</summary>
    public float GeneratorPowerKw;

    /// <summary>Starter-cranking electrical power consumed by the motor, kW (0 when not cranking).</summary>
    public float CrankPowerKw;

    // ==========================================================================================
    // Physical transmission (AT / AMT / DCT / CVT / single-speed), published only when a model is
    // actually wired to this vehicle (TransmissionDisplay.Set). Neutral (unavailable) on the legacy
    // diesel path, so the original dashboard keeps its exact behaviour.
    // ==========================================================================================

    /// <summary>True when a step-end physical-transmission snapshot is available for this vehicle.</summary>
    public bool TransmissionAvailable;

    /// <summary>Mechanism id: planetary_at / amt / dct / cvt / single_speed.</summary>
    public string TransmissionKindId = "";

    /// <summary>Catalog definition id (e.g. generic_bus_at, dev_dct_bus).</summary>
    public string TransmissionDefinitionId = "";

    /// <summary>Engaged gear: -1 reverse, 0 neutral, 1..N forward (CVT: direction only).</summary>
    public int TransmissionEngagedGear;

    /// <summary>Shift target gear (0 = no shift scheduled).</summary>
    public int TransmissionTargetGear;

    /// <summary>DCT/CVT preselected gear/ratio index (0 when not applicable).</summary>
    public int TransmissionPreselectedGear;

    /// <summary>Execution phase name (Steady / InertiaPhase / Synchronize / ...).</summary>
    public string TransmissionPhase = "";

    /// <summary>Transmission input-shaft speed, rpm.</summary>
    public float TransmissionInputRpm;

    /// <summary>Largest friction-element slip, rpm.</summary>
    public float TransmissionSlipRpm;

    /// <summary>Hottest friction-element/oil temperature, °C.</summary>
    public float TransmissionTemperatureC;

    /// <summary>True while the mechanical path cannot carry drive torque (shift interrupt).</summary>
    public bool TransmissionInterruption;

    /// <summary>Model energy-ledger residual over the current window, J (audit/diagnostic).</summary>
    public float TransmissionEnergyResidualJ;

    /// <summary>True for a continuously variable transmission (ratio gauge instead of a gear number).</summary>
    public bool TransmissionIsCvt;

    /// <summary>CVT variator ratio (primary/secondary); 0 on other mechanisms.</summary>
    public float TransmissionCvtRatio;

    // ==========================================================================================
    // Pedal input (dashboard "PEDALS" module).
    //
    // Raw pedal travel reported by the input layer, [0,1] — the driver's foot, not an actuator.
    // <see cref="Throttle"/> / <see cref="Brake"/> above already are that raw travel; this block only
    // adds the clutch pedal, because <see cref="Clutch"/> is the powertrain's *engagement* (1 = locked,
    // kept backwards compatible) and must not be mistaken for the pedal position.
    // ==========================================================================================

    /// <summary>
    /// Clutch pedal travel, [0,1]; 1 = fully pressed (disengaged), the same convention as
    /// <see cref="VehicleInputState.Clutch"/>. Stays 0 on a vehicle without a clutch pedal.
    /// </summary>
    public float ClutchPedal;

    // ---- Convenience computed states (not serialized separately) ----
    /// <summary>True when the active powertrain is a pure battery-electric drive (no diesel engine).</summary>
    public bool IsBatteryElectric => PowertrainKind == PowertrainKind.BatteryElectric;

    /// <summary>True when the active powertrain is a parallel hybrid (combustion engine + motor).</summary>
    public bool IsHybrid => PowertrainKind == PowertrainKind.ParallelHybrid;

    /// <summary>Battery charge for display, percent.</summary>
    public float SocPercent => System.Math.Clamp(Soc, 0f, 1f) * 100f;

    /// <summary>True when the headlight selector is not off.</summary>
    public bool HeadlightsOn => Headlights != HeadlightMode.Off;

    /// <summary>True when the doors are fully closed.</summary>
    public bool DoorsClosed => Doors == DoorState.Closed;

    /// <summary>True when any turn indicator or the hazards is selected.</summary>
    public bool AnyIndicator => Hazard || IndicatorLeft || IndicatorRight;

    /// <summary>True when at least one dashboard warning lamp is active.</summary>
    public bool AnyWarning => LowPressureWarning || ParkingBrake || AbsActive || TractionControlActive
        || StabilityControlActive || !DoorsClosed || EngineBrakeActive || RetarderActive
        || (Electrified && DriveLimitReason != TorqueLimitReason.None);
}
