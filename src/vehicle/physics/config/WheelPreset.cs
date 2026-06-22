using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Tunable parameters for a single (logical) wheel. For dual-tire heavy axles set
/// <see cref="Width"/> to the combined contact width and <see cref="LoadRating"/> accordingly.
/// Saved/edited as a .tres Resource.
/// </summary>
[GlobalClass]
public partial class WheelPreset : Resource {
    [ExportGroup("Geometry")]
    /// <summary>Rolling radius in metres (truck steer tires are ~0.52 m).</summary>
    [Export] public float Radius = 0.52f;

    /// <summary>Contact width in metres. For dual tires use the combined width.</summary>
    [Export] public float Width = 0.32f;

    /// <summary>Wheel + tire mass in kg, used to derive rotational inertia.</summary>
    [Export] public float Mass = 80f;

    [ExportGroup("Suspension")]
    /// <summary>Maximum suspension travel in metres.</summary>
    [Export] public float SuspensionTravel = 0.3f;

    /// <summary>Maximum spring force at full compression, Newtons.</summary>
    [Export] public float SpringMaxForce = 90000f;

    /// <summary>Target compression at rest [0..1]; used only as an editor hint.</summary>
    [Export(PropertyHint.Range, "0,1,0.01")] public float RestCompression = 0.4f;

    [Export] public float DamperBumpSlow = 9000f;
    [Export] public float DamperBumpFast = 5000f;
    [Export] public float DamperReboundSlow = 11000f;
    [Export] public float DamperReboundFast = 6000f;
    [Export] public float DamperDivisionVelocity = 0.3f;

    [ExportGroup("Friction")]
    /// <summary>
    /// Maximum load the tire is rated for, Newtons. Friction saturates around this load.
    /// Heavy truck tires use large values (e.g. 30000-60000 N for a dual).
    /// </summary>
    [Export] public float LoadRating = 40000f;

    [Export] public float ForwardGrip = 1f;
    [Export] public float ForwardStiffness = 1f;
    [Export] public float SidewaysGrip = 1f;
    [Export] public float SidewaysStiffness = 1f;

    /// <summary>Constant resistive torque imitating rolling resistance, Nm.</summary>
    [Export] public float RollingResistanceTorque = 60f;

    [ExportGroup("Friction Circle")]
    [Export(PropertyHint.Range, "0,1,0.01")] public float FrictionCircleStrength = 1f;
    [Export(PropertyHint.Range, "0.05,3,0.01")] public float FrictionCircleShape = 0.9f;

    /// <summary>Optional Pacejka surface; when null the vehicle default is used.</summary>
    [Export] public FrictionPreset Friction;

    /// <summary>Rotational inertia of the wheel about its axle, kg*m^2.</summary>
    public float Inertia => 0.5f * Mass * Radius * Radius;
}
