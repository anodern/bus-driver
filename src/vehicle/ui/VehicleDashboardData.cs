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

    // ---- Convenience computed states (not serialized separately) ----
    /// <summary>True when the headlight selector is not off.</summary>
    public bool HeadlightsOn => Headlights != HeadlightMode.Off;

    /// <summary>True when the doors are fully closed.</summary>
    public bool DoorsClosed => Doors == DoorState.Closed;

    /// <summary>True when any turn indicator or the hazards is selected.</summary>
    public bool AnyIndicator => Hazard || IndicatorLeft || IndicatorRight;

    /// <summary>True when at least one dashboard warning lamp is active.</summary>
    public bool AnyWarning => LowPressureWarning || ParkingBrake || AbsActive || TractionControlActive
        || StabilityControlActive || !DoorsClosed || EngineBrakeActive || RetarderActive;
}
