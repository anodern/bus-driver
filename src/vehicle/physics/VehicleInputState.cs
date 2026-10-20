namespace BusDriver.Vehicle;

/// <summary>
/// Normalized driver inputs for one physics step. Shared by reference so a towing vehicle can
/// forward its state to an attached trailer.
/// </summary>
public sealed class VehicleInputState {
    /// <summary>Throttle [0..1].</summary>
    public float Throttle;

    /// <summary>Service brake [0..1].</summary>
    public float Brake;

    /// <summary>Clutch pedal [0..1] (1 == fully disengaged).</summary>
    public float Clutch;

    /// <summary>Steering [-1..1] (left negative, right positive).</summary>
    public float Steer;

    /// <summary>Hand/park brake [0..1].</summary>
    public float Handbrake;

    /// <summary>
    /// Raw keyboard steering holds. Only meaningful when the input source does not provide an
    /// absolute analog axis; the keyboard-simulation steering filter uses them directly.
    /// </summary>
    public bool SteerLeft;
    public bool SteerRight;

    /// <summary>Edge-triggered shift requests for manual mode.</summary>
    public bool ShiftUp;
    public bool ShiftDown;

    /// <summary>Edge-triggered trailer attach/detach request.</summary>
    public bool TrailerAttachDetach;
}
