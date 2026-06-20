using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Pluggable ground detection strategy. Implementations sweep the wheel volume against the
/// physics space and report the deepest valid contact in <paramref name="hit"/>.
/// </summary>
public interface IGroundDetection {
    /// <summary>
    /// Cast the wheel from <paramref name="origin"/> along <paramref name="direction"/> for
    /// <paramref name="distance"/> metres.
    /// </summary>
    /// <param name="space">Direct space state used for queries (obtained in _PhysicsProcess).</param>
    /// <param name="wheelTransform">World transform of the wheel mount (up = -direction).</param>
    /// <param name="origin">World-space cast origin above the wheel.</param>
    /// <param name="direction">Normalized cast direction (down the suspension).</param>
    /// <param name="distance">Cast length in metres.</param>
    /// <param name="radius">Wheel radius in metres.</param>
    /// <param name="width">Wheel contact width in metres.</param>
    /// <param name="steerAngleDeg">Current steer angle in degrees (rotates the sample fan).</param>
    /// <param name="collisionMask">Physics layers considered ground.</param>
    /// <param name="exclude">Body RIDs to ignore (the vehicle's own chassis).</param>
    /// <param name="hit">Receives the contact data when the method returns true.</param>
    /// <returns>True when a valid contact was found.</returns>
    bool WheelCast(
        PhysicsDirectSpaceState3D space,
        Transform3D wheelTransform,
        Vector3 origin,
        Vector3 direction,
        float distance,
        float radius,
        float width,
        float steerAngleDeg,
        uint collisionMask,
        Godot.Collections.Array<Rid> exclude,
        ref WheelHit hit);
}
