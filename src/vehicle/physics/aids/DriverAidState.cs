namespace BusDriver.Vehicle;

/// <summary>
/// Live state of the vehicle's electronic systems and auxiliary brakes. Written once per physics
/// step by <see cref="VehicleDrivingSystems"/> and read by the physics, HUD and gameplay layers.
///
/// <para>This is the shared contract between the driving-aids simulation, the dashboard/HUD and the
/// headless dynamics tests: field names below are stable even if the internals change.</para>
/// </summary>
public sealed class DriverAidState {
    // ---- ABS ----
    /// <summary>True while at least one wheel's ABS valve is actively modulating.</summary>
    public bool AbsActive;

    /// <summary>0..1 how hard the ABS is working (for HUD/telemetry).</summary>
    public float AbsActivity;

    /// <summary>Number of wheels with locked/overslipping brakes this step.</summary>
    public int AbsWheelCount;

    // ---- Traction / stability ----
    /// <summary>True while the traction control is reducing drive torque or braking a wheel.</summary>
    public bool TractionControlActive;

    /// <summary>0..1 how much drive torque is currently being cut (for the HUD/telemetry).</summary>
    public float TractionCutFraction;

    /// <summary>True while the yaw-stability assist is applying a correction.</summary>
    public bool StabilityControlActive;

    // ---- Auxiliary brakes ----
    /// <summary>True when the engine/exhaust brake is producing retarding torque.</summary>
    public bool EngineBrakeActive;

    /// <summary>Current retarder stage (0 = off, 1..RetarderLevelCount).</summary>
    public int RetarderLevel;

    /// <summary>Retarder stage count configured on the vehicle.</summary>
    public int RetarderLevelCount = 3;

    /// <summary>True while the retarder is producing retarding torque.</summary>
    public bool RetarderActive;

    // ---- Air system / parking brake ----
    /// <summary>Service-brake application pressure (bar).</summary>
    public float BrakePressureBar;

    /// <summary>Reservoir pressure (bar).</summary>
    public float ReservoirPressureBar;

    /// <summary>True when the reservoir pressure is below the warning threshold.</summary>
    public bool LowPressureWarning;

    /// <summary>True while the spring parking brake is applied (holding the vehicle).</summary>
    public bool ParkingBrakeEngaged;

    /// <summary>Resets the transient flags at the start of a physics step.</summary>
    public void BeginStep() {
        AbsActive = false;
        AbsActivity = 0f;
        AbsWheelCount = 0;
        TractionControlActive = false;
        TractionCutFraction = 0f;
        StabilityControlActive = false;
        EngineBrakeActive = false;
        RetarderActive = false;
    }
}
