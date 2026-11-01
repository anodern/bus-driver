using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Complete tuning description for one vehicle unit (tractor, truck or trailer). Acts as the
/// default data source; an SII import can override individual fields via the bridge.
/// </summary>
[GlobalClass]
public partial class VehiclePreset : Resource {
    [Export] public string DisplayName = "Heavy Vehicle";

    /// <summary>
    /// SII source path this preset was built from (e.g. <c>vehicle/driveable/bydbus2.sii</c>), set by
    /// the loader. Used by the transmission catalog for per-vehicle bindings; empty for synthetic presets.
    /// </summary>
    public string SourceSiiPath = "";

    /// <summary>SII unit name of the source vehicle (e.g. <c>vehicle.bydbus2</c>); empty when unknown.</summary>
    public string SourceUnitName = "";

    [ExportGroup("Chassis")]
    /// <summary>Sprung mass (chassis + body), kg. Tractor ~8000, loaded trailer ~15000+.</summary>
    [Export] public float Mass = 8000f;

    /// <summary>Centre of mass offset from body origin, metres (+Z forward, +Y up).</summary>
    [Export] public Vector3 CenterOfMass = new(0f, -0.2f, 0f);

    /// <summary>
    /// When auto-estimating CoM from the visual mesh, height = bbox bottom + size.Y × this ratio.
    /// ~0.42 matches legacy EVP bus tuning (passenger floor / lower body).
    /// </summary>
    [Export(PropertyHint.Range, "0.15,0.85,0.01")] public float CenterOfMassHeightRatio = 0.42f;

    /// <summary>
    /// Longitudinal CoM between rear and front axle (0 = rear, 1 = front). Used by auto estimate.
    /// </summary>
    [Export(PropertyHint.Range, "0,1,0.01")] public float CenterOfMassLongitudinalRatio = 0.42f;

    /// <summary>When true, <see cref="VehicleLoader"/> overwrites CoM from visual / wheels.</summary>
    [Export] public bool AutoCenterOfMass = true;

    /// <summary>
    /// Extra pitch torque from longitudinal weight transfer, as a multiple of the physical
    /// <c>m·a·h</c> moment. <b>0 (default) = physical only</b>: the contact-patch forces already
    /// transfer the wheelbase load and the springs visibly compress, which is the correct amount.
    /// Positive values exaggerate the *visible* squat/dive and also add extra axle load transfer
    /// (0.5 ≈ 1.5× physical, 1.0 ≈ 2×) — that extra transfer changes braking grip and used to make
    /// the nose dive "like an emergency stop" right before standstill, so opt in deliberately.
    /// </summary>
    [Export(PropertyHint.Range, "0,2,0.05")] public float PitchTransferGain = 0.0f;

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

    /// <summary>
    /// Optional electrified powertrain profile (BEV now, parallel hybrid in P2). When set the vehicle
    /// runs the electric adapter instead of the diesel chain: <see cref="Engine"/> and
    /// <see cref="Transmission"/> must be null for a battery-electric profile. A profile that is
    /// present but invalid is a configuration error — never a silent fallback to diesel.
    /// </summary>
    [Export] public ElectrifiedPowertrainPreset Electrified;

    [ExportGroup("Steering")]
    /// <summary>Keyboard = ETS2 sim (hold, no centering at standstill). Direct = follow analog axis.</summary>
    [Export] public SteeringInputMode SteeringMode = SteeringInputMode.KeyboardSimulation;

    /// <summary>Maximum steer angle at the road wheels, degrees.</summary>
    [Export] public float MaxSteerAngle = 35f;

    /// <summary>Steer angle is scaled down toward this fraction at <see cref="SteerSpeedReference"/>.</summary>
    [Export(PropertyHint.Range, "0,1,0.01")] public float HighSpeedSteerFactor = 0.25f;

    /// <summary>Speed (m/s) at which the high-speed steer factor is fully applied.</summary>
    [Export] public float SteerSpeedReference = 25f;

    /// <summary>Steering wheel slew rate, degrees per second (Direct mode).</summary>
    [Export] public float SteerRate = 90f;

    /// <summary>Enable Ackermann geometry on steering axles.</summary>
    [Export] public bool UseAckermann = true;

    /// <summary>Keyboard mode: wheel position slew rate when holding A/D, 1/s.</summary>
    [Export] public float SteerKeyboardRate = 2.2f;

    /// <summary>Keyboard mode: faster rate when reversing steer direction.</summary>
    [Export] public float SteerCountersteerRate = 4.5f;

    /// <summary>Keyboard mode: max normalized wheel position at low speed (ETS2 allows &gt;1 feel).</summary>
    [Export] public float SteerKeyboardMaxPosition = 1.0f;

    /// <summary>Keyboard mode: held steer cap above <see cref="SteerKeyboardLowSpeedReference"/>.</summary>
    [Export(PropertyHint.Range, "0.05,1,0.01")] public float SteerKeyboardHighSpeedCap = 0.45f;

    /// <summary>Speed (m/s) below which full <see cref="SteerKeyboardMaxPosition"/> is used when holding.</summary>
    [Export] public float SteerKeyboardLowSpeedReference = 20f;

    /// <summary>Keyboard mode: no auto-center below this speed (m/s).</summary>
    [Export] public float SteerAutoCenterMinSpeed = 0.4f;

    /// <summary>Keyboard mode: auto-center lerp divisor (legacy ETS2-style uses ~350).</summary>
    [Export] public float SteerAutoCenterDivisor = 350f;

    /// <summary>
    /// Shape of the speed-sensitive steering reduction. 1 = linear (legacy), &gt;1 reduces the tyre
    /// angle faster at low/medium speed and then holds the high-speed cap (more realistic).
    /// </summary>
    [Export(PropertyHint.Range, "0.5,4,0.1")] public float SteerSpeedCurveExponent = 1.6f;

    /// <summary>Steering slew rate at high speed, degrees per second (Direct mode).</summary>
    [Export] public float SteerHighSpeedRate = 16f;

    /// <summary>Analog steering deadzone (normalized) applied before the steering controller.</summary>
    [Export(PropertyHint.Range, "0,0.2,0.005")] public float SteerDeadzone = 0.02f;

    /// <summary>Steering wheel lock-to-lock travel in degrees, used to map a physical wheel input.</summary>
    [Export] public float SteerWheelRangeDegrees = 900f;

    [ExportGroup("Driving Simulation")]
    /// <summary>Advanced tyre model (load sensitivity, relaxation, rolling resistance). Null = defaults.</summary>
    [Export] public TireModelPreset TireModel;

    /// <summary>Pneumatic brake system description. Null = defaults.</summary>
    [Export] public BrakeSystemPreset BrakeSystem;

    /// <summary>Electronic driving aids and auxiliary brakes. Null = defaults.</summary>
    [Export] public DrivingAidsPreset DrivingAids;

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
