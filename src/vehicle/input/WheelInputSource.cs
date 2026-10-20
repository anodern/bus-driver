namespace BusDriver.Vehicle;

/// <summary>
/// Reserved input source for a physical steering wheel / pedal set (force feedback). A real device
/// backend (e.g. a HID/DirectInput plugin) only needs to write <see cref="SteeringWheelAngleDegrees"/>,
/// the pedal positions and <see cref="Connected"/>, then read back <see cref="ForceFeedbackTorque"/>
/// and apply it to the motor.
///
/// <para>Until a device backend exists this class doubles as the documented contract for the wheel
/// mapping: steering wheel angle maps linearly to the normalized steer input over
/// <see cref="SteerRangeDegrees"/> degrees of total lock, and the force-feedback torque is the
/// self-aligning torque returned by the tyre model (positive = pulls the wheel back to centre).</para>
/// </summary>
public sealed class WheelInputSource : IVehicleInputSource {
    public string Name => "Steering Wheel (reserved)";

    /// <summary>Set true once a device backend is attached.</summary>
    public bool Connected;

    /// <summary>Signed steering wheel angle in degrees (negative = left).</summary>
    public float SteeringWheelAngleDegrees;

    /// <summary>Total steering wheel travel in degrees for full lock-to-lock, e.g. 900 for a bus.</summary>
    public float SteerRangeDegrees = 900f;

    public float ThrottlePedal;
    public float BrakePedal;
    public float ClutchPedal;

    /// <summary>Force feedback torque (Nm) exposed to the device backend; filled by the vehicle.</summary>
    public float ForceFeedbackTorque { get; set; }

    public bool ProvidesAnalogSteering => true;

    public void Poll(VehicleInputState input, VehicleCommandState commands, float delta) {
        if (!Connected) {
            input.Throttle = 0f;
            input.Brake = 0f;
            input.Clutch = 0f;
            input.Steer = 0f;
            return;
        }

        float halfRange = SteerRangeDegrees * 0.5f;
        input.Steer = halfRange > 1f
            ? System.Math.Clamp(SteeringWheelAngleDegrees / halfRange, -1f, 1f)
            : 0f;
        input.SteerLeft = false;
        input.SteerRight = false;
        input.Throttle = ThrottlePedal;
        input.Brake = BrakePedal;
        input.Clutch = ClutchPedal;
    }
}
