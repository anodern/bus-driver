using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Runtime pairing of an <see cref="AxlePreset"/> with its two instantiated wheel controllers.
/// Acts as the NWH "WheelGroup": the unit of steering, braking and differential distribution.
/// </summary>
public sealed class VehicleAxle {
    public AxlePreset Preset;
    public WheelController Left;
    public WheelController Right;

    public VehicleAxle(AxlePreset preset, WheelController left, WheelController right) {
        Preset = preset;
        Left = left;
        Right = right;
    }

    /// <summary>Combined suspension load of both wheels, Newtons.</summary>
    public float Load => Left.Load + Right.Load;

    /// <summary>Average driven angular velocity of the axle, rad/s.</summary>
    public float AverageAngularVelocity => 0.5f * (Left.AngularVelocity + Right.AngularVelocity);

    /// <summary>
    /// Applies an anti-roll bar force: transfers load between left and right based on the
    /// difference in suspension compression to resist body roll.
    ///
    /// <para>In a right turn the body rolls to the outside (left), so the left spring compresses
    /// (shorter length) and the bar must push the compressed side UP and the extended side DOWN.
    /// The sign here was inverted historically, which amplified roll instead of resisting it.</para>
    /// </summary>
    public void ApplyAntiRollBar(RigidBody3D body) {
        if (Preset.AntiRollBarForce <= 0f || !Left.IsGrounded || !Right.IsGrounded) {
            return;
        }
        float travel = Mathf.Max(Left.Radius, 1e-3f);
        // Use spring length difference as a proxy for compression difference.
        // diff > 0 means the right spring is longer (right side extended, left compressed).
        float diff = (Right.SpringLength - Left.SpringLength) / travel;
        float force = Mathf.Clamp(diff, -1f, 1f) * Preset.AntiRollBarForce;

        Vector3 up = Left.GlobalTransform.Basis.Y.Normalized();
        // Compressed side (shorter spring) gets an upward force, extended side a downward one.
        body.ApplyForce(up * force, Left.GlobalPosition - body.GlobalPosition);
        body.ApplyForce(up * -force, Right.GlobalPosition - body.GlobalPosition);
    }
}
