using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Definition of one axle: geometry plus its role in steering, drive and braking. The
/// <see cref="VehicleController"/> can spawn the left/right wheels from this description.
/// </summary>
[GlobalClass]
public partial class AxlePreset : Resource {
    [Export] public string Name = "Axle";

    [ExportGroup("Geometry (relative to body origin, +Z forward, +Y up)")]
    /// <summary>Longitudinal position of the axle, metres (+Z forward).</summary>
    [Export] public float PositionZ;

    /// <summary>Height of the suspension mount point, metres (+Y up).</summary>
    [Export] public float MountHeight = 0.4f;

    /// <summary>Distance between the left and right wheel centres, metres.</summary>
    [Export] public float TrackWidth = 2.0f;

    /// <summary>Per-wheel tuning for this axle.</summary>
    [Export] public WheelPreset Wheel;

    [ExportGroup("Steering")]
    [Export] public bool IsSteering;

    /// <summary>Steer multiplier (1 = full, negative = rear counter-steer).</summary>
    [Export] public float SteerCoefficient = 1f;

    [ExportGroup("Drive")]
    [Export] public bool IsPowered;

    /// <summary>Fraction of drive torque routed to this axle (relative to other powered axles).</summary>
    [Export] public float PowerBias = 1f;

    /// <summary>Differential type for the left/right split on this axle.</summary>
    [Export] public DifferentialType Differential = DifferentialType.Open;

    [ExportGroup("Brakes")]
    [Export] public float BrakeCoefficient = 1f;
    [Export] public float HandbrakeCoefficient;

    [ExportGroup("Anti-roll")]
    /// <summary>Anti-roll bar stiffness, N per metre of left/right compression difference.</summary>
    [Export] public float AntiRollBarForce = 20000f;
}
