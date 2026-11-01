namespace BusDriver.Vehicle;

/// <summary>
/// Discrete (non-analog) driver commands: doors, lights, wipers, indicators, retarder and the
/// parking brake. These are kept separate from <see cref="VehicleInputState"/> so gameplay code and
/// input devices can be swapped without touching the physics.
///
/// <para>Edge fields are consumed once per physics step and cleared by
/// <see cref="ClearEdges"/> at the end of the step; held fields (<see cref="Horn"/>) keep their
/// state until the next poll.</para>
/// </summary>
public sealed class VehicleCommandState {
    /// <summary>Toggle the service doors (edge).</summary>
    public bool DoorToggle;

    /// <summary>Cycle the headlights: off → low beam → high beam → off (edge).</summary>
    public bool LightsCycle;

    /// <summary>Toggle the left indicator; cancels the right one (edge).</summary>
    public bool IndicatorLeft;

    /// <summary>Toggle the right indicator; cancels the left one (edge).</summary>
    public bool IndicatorRight;

    /// <summary>Toggle the hazard lights (edge).</summary>
    public bool HazardToggle;

    /// <summary>Cycle the wipers: off → intermittent → slow → fast → off (edge).</summary>
    public bool WiperCycle;

    /// <summary>Raise the retarder level by one (edge).</summary>
    public bool RetarderUp;

    /// <summary>Lower the retarder level by one (edge).</summary>
    public bool RetarderDown;

    /// <summary>Toggle the exhaust/engine brake (edge).</summary>
    public bool EngineBrakeToggle;

    /// <summary>Toggle the parking brake (edge).</summary>
    public bool ParkingBrakeToggle;

    /// <summary>
    /// Crank the engine (edge). A diesel starts when the command arrives and the driveline cannot drag
    /// it (neutral, or clutch pedal depressed); a stalled manual bus is restarted this way.
    /// </summary>
    public bool EngineStart;

    /// <summary>Horn held down (level, not an edge).</summary>
    public bool Horn;

    /// <summary>Clears every edge-triggered command after the physics step consumed them.</summary>
    public void ClearEdges() {
        DoorToggle = false;
        LightsCycle = false;
        IndicatorLeft = false;
        IndicatorRight = false;
        HazardToggle = false;
        WiperCycle = false;
        RetarderUp = false;
        RetarderDown = false;
        EngineBrakeToggle = false;
        ParkingBrakeToggle = false;
        EngineStart = false;
    }
}
