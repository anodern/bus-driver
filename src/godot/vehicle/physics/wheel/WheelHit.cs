using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Result of a wheel-ground contact query. Mirrors NWH WheelHit but uses Godot types.
/// Not valid unless <see cref="Valid"/> is true.
/// </summary>
public struct WheelHit {
    /// <summary>World-space contact point on the ground surface.</summary>
    public Vector3 Point;

    /// <summary>World-space surface normal, pointing away from the ground.</summary>
    public Vector3 Normal;

    /// <summary>RID of the collider that was hit (used to exclude / read other body velocity).</summary>
    public Rid Collider;

    /// <summary>Instance id of the hit collider object, if any.</summary>
    public ulong ColliderId;

    /// <summary>True when this hit holds a valid contact.</summary>
    public bool Valid;
}
