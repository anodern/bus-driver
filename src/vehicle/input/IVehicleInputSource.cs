namespace BusDriver.Vehicle;

/// <summary>
/// Abstraction over a driving input device. <see cref="VehicleController"/> polls the source once
/// per physics step instead of reading Godot's <c>Input</c> singleton directly, so keyboard+gamepad,
/// replay/telemetry playback, automation and (later) force-feedback wheels can all drive the same
/// physics without special cases.
/// </summary>
public interface IVehicleInputSource {
    /// <summary>Human-readable source name, used in logs and the debug HUD.</summary>
    string Name { get; }

    /// <summary>
    /// True when <see cref="VehicleInputState.Steer"/> is an absolute analog axis position
    /// (-1 left .. +1 right) that must be followed directly. False when the value comes from
    /// keyboard holds and the steering controller should run its keyboard-simulation filter.
    /// </summary>
    bool ProvidesAnalogSteering { get; }

    /// <summary>
    /// Fills the analog <paramref name="input"/> state and the discrete command state for one
    /// physics step. Edge-triggered command flags are OR-ed, so a source must only raise them for
    /// the step in which the key/button was pressed.
    /// </summary>
    void Poll(VehicleInputState input, VehicleCommandState commands, float delta);
}
