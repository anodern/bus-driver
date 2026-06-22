namespace BusDriver.Vehicle;

/// <summary>
/// Mutable per-axis friction state for one wheel (one for longitudinal, one for lateral).
/// Mirrors NWH WheelController3D Friction.
/// </summary>
public sealed class WheelFrictionState {
    /// <summary>Surface speed along this axis at the contact patch, m/s.</summary>
    public float Speed;

    /// <summary>Normalized slip used to sample the Pacejka curve.</summary>
    public float Slip;

    /// <summary>Resulting friction force along this axis, Newtons.</summary>
    public float Force;

    /// <summary>Grip multiplier (surface dependent, 1 == nominal).</summary>
    public float Grip = 1f;

    /// <summary>Slip stiffness multiplier (driver/setup tuning).</summary>
    public float Stiffness = 1f;

    public void Reset() {
        Speed = 0f;
        Slip = 0f;
        Force = 0f;
    }
}
