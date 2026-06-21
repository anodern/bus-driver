namespace BusDriver.Vehicle;

/// <summary>
/// <see cref="SteeringInputMode.KeyboardSimulation"/> — ETS2-style: hold to steer, no auto-center
/// when stationary, speed-proportional return while moving.
/// <see cref="SteeringInputMode.Direct"/> — follow analog input and return when released.
/// </summary>
public enum SteeringInputMode {
    KeyboardSimulation,
    Direct,
}
