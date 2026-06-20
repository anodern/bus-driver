using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Complete tuning description for one vehicle unit (tractor, truck or trailer). Acts as the
/// default data source; an SII import can override individual fields via the bridge.
/// </summary>
[GlobalClass]
public partial class VehiclePreset : Resource {
    [Export] public string DisplayName = "Heavy Vehicle";

    [ExportGroup("Chassis")]
    /// <summary>Sprung mass (chassis + body), kg. Tractor ~8000, loaded trailer ~15000+.</summary>
    [Export] public float Mass = 8000f;

    /// <summary>Centre of mass offset from body origin, metres (+Z forward, +Y up).</summary>
    [Export] public Vector3 CenterOfMass = new(0f, -0.2f, 0f);

    /// <summary>Half-extents of an auto-generated box collider (set to zero to skip).</summary>
    [Export] public Vector3 BodyColliderExtents = new(1.25f, 1.2f, 4.5f);

    /// <summary>Local offset of the auto-generated box collider.</summary>
    [Export] public Vector3 BodyColliderOffset = new(0f, 0.4f, 0f);

    /// <summary>Aerodynamic drag coefficient * frontal area (used for a simple drag force).</summary>
    [Export] public float DragArea = 6.0f;

    [ExportGroup("Axles")]
    [Export] public Godot.Collections.Array<AxlePreset> Axles = new();

    [ExportGroup("Powertrain")]
    [Export] public EnginePreset Engine;
    [Export] public TransmissionPreset Transmission;

    [ExportGroup("Steering")]
    /// <summary>Maximum steer angle at the road wheels, degrees.</summary>
    [Export] public float MaxSteerAngle = 35f;

    /// <summary>Steer angle is scaled down toward this fraction at <see cref="SteerSpeedReference"/>.</summary>
    [Export(PropertyHint.Range, "0,1,0.01")] public float HighSpeedSteerFactor = 0.25f;

    /// <summary>Speed (m/s) at which the high-speed steer factor is fully applied.</summary>
    [Export] public float SteerSpeedReference = 25f;

    /// <summary>Steering wheel slew rate, degrees per second.</summary>
    [Export] public float SteerRate = 90f;

    /// <summary>Enable Ackermann geometry on steering axles.</summary>
    [Export] public bool UseAckermann = true;

    [ExportGroup("Brakes")]
    /// <summary>Maximum service brake torque per wheel, Nm.</summary>
    [Export] public float MaxBrakeTorque = 18000f;

    /// <summary>Parking/hand brake torque per wheel, Nm.</summary>
    [Export] public float HandbrakeTorque = 22000f;

    /// <summary>Air-brake first-order response time constant, seconds (build-up lag).</summary>
    [Export] public float BrakeResponseTime = 0.15f;

    [ExportGroup("Friction")]
    [Export] public FrictionPreset DefaultFriction;

    /// <summary>True for trailers: no engine, brakes are slaved to the towing vehicle.</summary>
    [Export] public bool IsTrailer;
}
