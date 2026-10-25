using System.Collections.Generic;
using BusDriver.ConsoleHosts;
using BusDriver.Core.Vehicle.Powertrain;
using Godot;
using BusDriver.World;

namespace BusDriver.Vehicle;

/// <summary>
/// Root of a single vehicle unit (tractor, truck or trailer). Owns the chassis <see cref="RigidBody3D"/>
/// and drives the wheel controllers, steering, brakes and powertrain each physics step.
///
/// Forces are applied to this one rigid body; the wheels are logical (cast-based) and never simulate
/// as separate bodies, which keeps a multi-axle articulated rig stable.
///
/// Local frame convention: +Z forward, -X right (right-handed: forward × up), +Y up.
/// </summary>
[GlobalClass]
public partial class VehicleController : RigidBody3D {
    [Export] public VehiclePreset Preset;

    /// <summary>Physics layers treated as drivable ground.</summary>
    [Export(PropertyHint.Layers3DPhysics)] public uint GroundMask = WorldPhysicsLayers.VehicleGroundMask;

    /// <summary>When true this unit reads player input; trailers leave this false.</summary>
    [Export] public bool ReadPlayerInput = true;

    /// <summary>Auto-spawn wheel controllers and a box collider from the preset on ready.</summary>
    [Export] public bool AutoBuild = true;

    /// <summary>Optional packed scene used as the visual mesh for each wheel.</summary>
    [Export] public PackedScene WheelVisualScene;

    /// <summary>
    /// Debug mode: disables the service-door interlock — doors may be opened while moving and
    /// without the parking brake, and open doors no longer cut the throttle (the bus can drive away
    /// with the doors open). Can also be switched on with <c>BUSDRIVER_DEBUG_NO_DOOR_INTERLOCK=1</c>.
    /// </summary>
    [Export] public bool DebugNoDoorInterlock;

    public readonly VehicleInputState Input = new();

    /// <summary>Discrete driver commands (doors, lights, wipers, indicators, retarder, parking brake).</summary>
    public readonly VehicleCommandState Commands = new();

    /// <summary>Live state of the electronic driving aids and auxiliary brakes.</summary>
    public readonly DriverAidState Aids = new();

    /// <summary>
    /// Optional input device abstraction. When <see cref="ReadPlayerInput"/> is true and this is
    /// null, a default <see cref="GodotVehicleInputSource"/> (keyboard + gamepad) is created on
    /// ready. Tests/replays set a <see cref="ScriptedInputSource"/> instead.
    /// </summary>
    public IVehicleInputSource InputSource { get; set; }

    /// <summary>Service-door state machine.</summary>
    public VehicleDoorSystem Doors { get; private set; }

    /// <summary>Wiper state machine.</summary>
    public WiperSystem Wipers { get; private set; }

    /// <summary>Exterior lighting controller.</summary>
    public VehicleLightSystem Lights { get; private set; }

    /// <summary>Electronic driving aids (ABS/ASR/ESC) and auxiliary brakes (engine brake/retarder).</summary>
    public VehicleDrivingSystems DrivingSystems { get; private set; }

    /// <summary>
    /// Gameplay/service hook: force the spring parking brake request as a state (used while the bus is
    /// being serviced at a route stop, where the handbrake must stay applied during the stop camera).
    /// The player can still toggle the brake normally after the service ends.
    /// </summary>
    public void SetParkingBrakeRequested(bool engaged) => DrivingSystems?.SetParkingBrakeRequested(engaged);

    public SteeringController Steering => _steering;
    public BrakeController Brakes => _brakes;
    public IReadOnlyList<VehicleAxle> Axles => _axles;
    public Powertrain Powertrain => _powertrain;
    public float ForwardSpeed { get; private set; }

    /// <summary>
    /// Electric powertrain adapter (BEV, P1). Non-null only when <see cref="VehiclePreset.Electrified"/>
    /// declares a battery-electric profile; mutually exclusive with the diesel <see cref="Powertrain"/>.
    /// Consumers (HUD/telemetry/lights/audio) read the end-of-step <c>Snapshot</c> from here.
    /// </summary>
    public ElectricPowertrain? Electric { get; private set; }

    /// <summary>True when this vehicle runs the electric powertrain instead of diesel.</summary>
    public bool IsElectrified => Electric != null;

    /// <summary>
    /// Driver direction selection (D/N/R). Separate from the diesel mechanical gear; tests and
    /// gameplay may set it directly; the adapter also moves it on ShiftUp/ShiftDown input edges.
    /// </summary>
    public DriveSelector Selector { get; set; } = DriveSelector.Neutral;

    /// <summary>HVAC request forwarded into the electric powertrain step request.</summary>
    public bool HvacOn { get; set; }

    /// <summary>Charging plug state (drive interlock for electric powertrains).</summary>
    public bool ChargingPlugInserted { get; private set; }

    /// <summary>HV power-on request (key on). Electric vehicles default to powered once spawned.</summary>
    public bool PowertrainPowerRequested { get; private set; } = true;

    /// <summary>Inserts/removes the charging plug; forwarded to the electric adapter.</summary>
    public void SetChargePlugInserted(bool inserted) {
        ChargingPlugInserted = inserted;
        Electric?.SetChargePlugInserted(inserted);
    }

    /// <summary>Alias kept for call sites that use the longer name.</summary>
    public void SetChargingPlugInserted(bool inserted) => SetChargePlugInserted(inserted);

    /// <summary>HV power on/off request (key); forwarded to the electric adapter.</summary>
    public void SetPowertrainPowerRequested(bool on) {
        PowertrainPowerRequested = on;
        Electric?.SetPowerRequested(on);
    }

    // ---- Live telemetry (written every physics step; consumed by tests, HUD and gameplay) ----
    /// <summary>Absolute road speed in km/h.</summary>
    public float SpeedKmh { get; private set; }
    /// <summary>Yaw rate around the vehicle's up axis, rad/s (positive = turning left in Godot +Y).</summary>
    public float YawRate { get; private set; }
    /// <summary>Lateral acceleration, m/s² (positive = right).</summary>
    public float LateralAcceleration { get; private set; }
    /// <summary>Longitudinal acceleration, m/s² (positive = forward).</summary>
    public float LongitudinalAcceleration { get; private set; }
    /// <summary>Body roll angle in degrees.</summary>
    public float RollAngleDegrees { get; private set; }
    /// <summary>Body pitch angle in degrees (positive = nose up).</summary>
    public float PitchAngleDegrees { get; private set; }
    /// <summary>Number of wheels currently touching the ground.</summary>
    public int GroundedWheelCount => _groundedWheelCount;

    public VehicleCameraProfile CameraProfile { get; set; }

    /// <summary>
    /// Read-only end-of-step notification: raised after <see cref="UpdateTelemetry"/> has published
    /// this step's authoritative state and before the edge-triggered inputs are cleared. Audio (and
    /// future telemetry sinks) capture the same physics step from here. Subscribers must not modify
    /// the vehicle or its inputs.
    /// </summary>
    public event System.Action<VehicleController>? PhysicsStepCompleted;

    /// <summary>
    /// Monotonic physics-step counter, published together with <see cref="PhysicsStepCompleted"/>.
    /// Used by observers to detect skipped/coalesced steps (discontinuity handling).
    /// </summary>
    public ulong PhysicsStepSequence { get; private set; }

    /// <summary>
    /// The vehicle's bound <c>.pma</c> animations (<c>door_open</c> / <c>door_close</c> /
    /// <c>wipers</c>), or null when the SII unit declares none. Gameplay triggers playback through
    /// <see cref="BusDriver.VehicleAnimationSet.Play"/> (or the <c>OpenDoors</c>/<c>CloseDoors</c>/
    /// <c>StartWipers</c> helpers); nothing is wired to input yet.
    /// </summary>
    public VehicleAnimationSet.Result Animations { get; set; }

    private readonly List<VehicleAxle> _axles = new();
    private readonly List<WheelController> _wheels = new();
    private SteeringController _steering;
    private BrakeController _brakes;
    private Powertrain _powertrain;
    private FrictionPreset _defaultFriction;
    private Godot.Collections.Array<Rid> _exclude;
    private float _combinedLoad = 1f;
    private int _groundedWheelCount;
    private float _prevForwardSpeed;
    private float _smoothedLongAccel;
    private Vector3 _prevLinVel;

    public override void _Ready() {
        if (Preset == null) {
            GD.PushWarning($"{Name}: no VehiclePreset assigned; vehicle physics disabled.");
            SetPhysicsProcess(false);
            return;
        }

        ConfigureBody();
        _defaultFriction = Preset.DefaultFriction ?? FrictionPreset.Tarmac();
        _exclude = new Godot.Collections.Array<Rid> { GetRid() };

        if (AutoBuild) {
            BuildColliderIfNeeded();
            BuildWheels();
        } else {
            CollectExistingWheels();
        }

        _steering = new SteeringController(Preset);
        _brakes = new BrakeController(Preset);
        InitializePowertrain();

        Doors = new VehicleDoorSystem(this);
        Wipers = new WiperSystem(this);
        Lights = new VehicleLightSystem(this);
        DrivingSystems = new VehicleDrivingSystems(this, Preset, Aids);

        // Debug/interlock-off mode (handy while testing doors or garage manoeuvres): open doors must
        // not block the throttle and the doors may be opened regardless of speed/parking brake.
        if (!DebugNoDoorInterlock
            && (System.Environment.GetEnvironmentVariable("BUSDRIVER_DEBUG_NO_DOOR_INTERLOCK") is { } env
                && (env == "1" || string.Equals(env, "true", System.StringComparison.OrdinalIgnoreCase)))) {
            DebugNoDoorInterlock = true;
        }
        Doors.InterlockDisabled = DebugNoDoorInterlock;
        if (DebugNoDoorInterlock) {
            GD.Print($"{Name}: DEBUG door interlock disabled (open doors do not block driving).");
        }

        if (ReadPlayerInput && InputSource == null) {
            InputSource = new GodotVehicleInputSource();
        }

        foreach (WheelController wheel in _wheels) {
            wheel.Configure(GroundMask, _exclude);
            wheel.SetFrictionPreset(wheel.Preset?.Friction ?? _defaultFriction);
            wheel.SetTireModel(Preset.TireModel);
        }
    }

    /// <summary>
    /// Creates the powertrain for the preset: the electric adapter when an electrified profile is
    /// declared (BEV), otherwise the legacy diesel chain. The two are mutually exclusive. An invalid
    /// or unsupported electrified profile is reported and leaves the vehicle without a powertrain —
    /// it is never silently replaced by a diesel one.
    /// </summary>
    private void InitializePowertrain() {
        if (Preset.IsTrailer) {
            return;
        }

        ElectrifiedPowertrainPreset? electrified = Preset.Electrified;
        if (electrified != null) {
            if (!electrified.Validate(out string error)) {
                GD.PushError($"{Name}: invalid electrified profile '{electrified.ProfileId}': {error}. " +
                             "No powertrain is created (refusing a silent diesel fallback).");
                return;
            }

            if (electrified.Kind != PowertrainKind.BatteryElectric) {
                GD.PushError($"{Name}: electrified profile '{electrified.ProfileId}' declares " +
                             $"{electrified.Kind}; only the battery-electric adapter is implemented " +
                             "in P1. No powertrain is created.");
                return;
            }

            if (Preset.Engine != null) {
                GD.PushError($"{Name}: battery-electric profile must not keep Preset.Engine; clearing it.");
                Preset.Engine = null;
            }
            if (Preset.Transmission != null) {
                GD.PushError($"{Name}: battery-electric profile must not keep Preset.Transmission; clearing it.");
                Preset.Transmission = null;
            }

            Electric = new ElectricPowertrain(Preset, _axles);
            Electric.SetPowerRequested(PowertrainPowerRequested);
            Electric.SetChargePlugInserted(ChargingPlugInserted);
            GD.Print($"{Name}: battery-electric powertrain '{electrified.ProfileId}' " +
                     $"(motor {Electric.Definition.Motor.PeakPowerKw:0} kW, " +
                     $"battery {Electric.Definition.Battery.UsableCapacityKwh:0} kWh, " +
                     $"reduction {Electric.Definition.Drivetrain.ReductionRatio:0.###}).");
            return;
        }

        if (Preset.Engine != null) {
            _powertrain = new Powertrain(Preset, _axles);
        }
    }

    private void ConfigureBody() {
        Mass = Preset.Mass;
        CollisionLayer = WorldPhysicsLayers.Vehicle;
        // Traffic is a separate layer (16) so AI collision shells never collide with each other through
        // the Vehicle layer (or with the player's own trailer); the player must still see them.
        CollisionMask = WorldPhysicsLayers.Road | WorldPhysicsLayers.Terrain | WorldPhysicsLayers.Trigger
                        | WorldPhysicsLayers.Traffic;
        CenterOfMassMode = CenterOfMassModeEnum.Custom;
        CenterOfMass = Preset.CenterOfMass;
        CanSleep = false;
        ContinuousCd = true;
        // Damping is a *numerical* stabiliser, not the aero drag model (ApplyAeroDrag handles that).
        // Godot combines the body damp with the project default (0.1), which silently capped heavy
        // vehicles at ~30 km/h and damped yaw. Replace mode keeps only the small values below.
        LinearDampMode = DampMode.Replace;
        AngularDampMode = DampMode.Replace;
        LinearDamp = 0.01f;
        AngularDamp = 0.05f;
    }

    private void BuildColliderIfNeeded() {
        foreach (Node child in GetChildren()) {
            if (child is CollisionShape3D) {
                return;
            }
        }
        if (Preset.BodyColliderExtents.LengthSquared() < 1e-4f) {
            return;
        }
        var shape = new BoxShape3D { Size = Preset.BodyColliderExtents * 2f };
        var cs = new CollisionShape3D {
            Name = "BodyCollider",
            Shape = shape,
            Position = Preset.BodyColliderOffset,
        };
        AddChild(cs);
    }

    private void CollectExistingWheels() {
        // Group WheelControllers found in the tree by matching them to axle presets in order.
        var found = new List<WheelController>();
        CollectWheelsRecursive(this, found);
        for (int i = 0; i + 1 < found.Count; i += 2) {
            AxlePreset ap = i / 2 < Preset.Axles.Count ? Preset.Axles[i / 2] : new AxlePreset();
            RegisterAxle(ap, found[i], found[i + 1]);
        }
    }

    private void CollectWheelsRecursive(Node node, List<WheelController> output) {
        foreach (Node child in node.GetChildren()) {
            if (child is WheelController wc) {
                output.Add(wc);
            }
            CollectWheelsRecursive(child, output);
        }
    }

    private void BuildWheels() {
        foreach (AxlePreset axle in Preset.Axles) {
            WheelPreset wheelPreset = axle.Wheel ?? new WheelPreset();
            float halfTrack = axle.TrackWidth * 0.5f;
            WheelController left = CreateWheel($"{axle.Name}_L", new Vector3(-halfTrack, axle.MountHeight, axle.PositionZ), wheelPreset);
            WheelController right = CreateWheel($"{axle.Name}_R", new Vector3(halfTrack, axle.MountHeight, axle.PositionZ), wheelPreset);
            RegisterAxle(axle, left, right);
        }
    }

    private WheelController CreateWheel(string name, Vector3 localPos, WheelPreset preset) {
        var wheel = new WheelController {
            Name = name,
            Preset = preset,
            Position = localPos,
        };
        AddChild(wheel);

        var visual = new Node3D { Name = "Visual" };
        wheel.AddChild(visual);

        if (WheelVisualScene != null) {
            Node inst = WheelVisualScene.Instantiate();
            visual.AddChild(inst);
        } else {
            visual.AddChild(BuildDefaultWheelMesh(preset));
        }
        wheel.SetVisual(visual);
        wheel.ApplyPreset();
        return wheel;
    }

    private static MeshInstance3D BuildDefaultWheelMesh(WheelPreset preset) {
        var mesh = new CylinderMesh {
            TopRadius = preset.Radius,
            BottomRadius = preset.Radius,
            Height = Mathf.Max(preset.Width, 0.15f),
            RadialSegments = 20,
        };
        var mi = new MeshInstance3D {
            Name = "Mesh",
            Mesh = mesh,
            // Align the cylinder axis (Y) with the wheel axle (X).
            Basis = new Basis(Vector3.Back, Mathf.Pi * 0.5f),
        };
        return mi;
    }

    private void RegisterAxle(AxlePreset preset, WheelController left, WheelController right) {
        var axle = new VehicleAxle(preset, left, right);
        _axles.Add(axle);
        _wheels.Add(left);
        _wheels.Add(right);
    }

    public override void _PhysicsProcess(double delta) {
        float dt = (float)delta;
        if (dt < 1e-6f) {
            return;
        }

        if (ReadPlayerInput) {
            if (ConsoleInputLock.Active) {
                // The debug console owns the keyboard/mouse: do not latch gameplay keys (the
                // console types into a LineEdit, but `Input` would still report its keys).
                ClearDriverInput();
            } else if (InputSource != null) {
                InputSource.Poll(Input, Commands, dt);
            } else {
                ReadInput();
            }
        }

        // Door interlock: the vehicle must not be driven away with the service doors open (or
        // moving). Gameplay/route logic can read Doors.CanDriveAway for the violation event. The
        // debug mode (Doors.InterlockDisabled) deliberately skips this cut.
        if (Doors is { IsOpenOrMoving: true, InterlockDisabled: false }) {
            Input.Throttle = 0f;
        }

        PhysicsDirectSpaceState3D space = GetWorld3D().DirectSpaceState;
        PhysicsDirectBodyState3D bodyState = PhysicsServer3D.BodyGetDirectState(GetRid());
        if (bodyState == null) {
            return;
        }
        Vector3 linVel = bodyState.LinearVelocity;
        Vector3 angVel = bodyState.AngularVelocity;
        // center_of_mass is an offset from the body origin in global axes — not a world position.
        Vector3 com = bodyState.Transform.Origin + bodyState.Transform.Basis * bodyState.CenterOfMassLocal;

        Vector3 forward = GlobalTransform.Basis.Z.Normalized();
        ForwardSpeed = linVel.Dot(forward);

        _steering.Update(
            Input,
            InputSource?.ProvidesAnalogSteering ?? false,
            ForwardSpeed,
            linVel.Length(),
            _axles,
            dt);

        foreach (WheelController wheel in _wheels) {
            wheel.MotorTorque = 0f;
        }

        // Documented electrified step order (impl doc §5.1): BeginStep (HV/accessories/temperature +
        // drive/regen proposal) before the brake update, so the compressor availability and the regen
        // proposal are known before the friction brake demand is blended.
        Electric?.BeginStep(this, dt);

        _powertrain?.Update(Input.Throttle, Input.Clutch, Input.ShiftUp, Input.ShiftDown, ForwardSpeed, dt);

        // Electric air compressor: the core decides when it runs; the brake system may only refill the
        // reservoir while it is actually powered (diesel vehicles keep the legacy always-on compressor).
        _brakes.SetCompressorPowerAvailable(Electric?.CompressorRunning ?? true);
        _brakes.Update(Input.Brake, Input.Handbrake, _axles, dt);

        // Replace part of the friction service demand with regen before the driving aids see the wheel
        // torques: ABS then still controls the remaining friction channel and can forbid regen.
        Electric?.BlendServiceBrakes(this, dt);

        // Electronic aids override brake/drive torques for this step before the wheels integrate.
        DrivingSystems?.Update(Input, Commands, ForwardSpeed, dt);

        // No drive/regen torque while fully airborne (prevents in-air wheel spin feeding landing
        // impulses and forbids free regen from a proposal).
        if (_groundedWheelCount == 0) {
            foreach (WheelController wheel in _wheels) {
                wheel.MotorTorque = 0f;
                wheel.RegenTorque = 0f;
            }
        }

        foreach (WheelController wheel in _wheels) {
            wheel.Step(space, this, linVel, angVel, com, Mass, _combinedLoad, dt);
        }

        // Settle the electric energy ledger from the work the wheels actually executed this step.
        Electric?.CommitStep(this, dt);

        foreach (VehicleAxle axle in _axles) {
            axle.ApplyAntiRollBar(this);
        }

        ApplyWeightTransferPitch(dt, bodyState);

        ApplyAeroDrag(linVel);

        float load = 0f;
        int grounded = 0;
        foreach (WheelController wheel in _wheels) {
            load += wheel.Load;
            if (wheel.IsGrounded) {
                grounded++;
            }
        }
        _combinedLoad = load > 1f ? load : 1f;
        _groundedWheelCount = grounded;

        Doors?.Update(Input, Commands, dt);
        Wipers?.Update(Commands, dt);
        Lights?.Update(Input, Commands, Aids, dt);
        UpdateTelemetry(bodyState, linVel, angVel, forward, dt);

        // End-of-step read-only publish (audio capture). Raised before the input edges are cleared so
        // observers see the final state of the step; subscribers must treat the vehicle as read-only.
        PhysicsStepSequence++;
        PhysicsStepCompleted?.Invoke(this);

        // Consume edge-triggered inputs.
        Input.ShiftUp = false;
        Input.ShiftDown = false;
        Commands.ClearEdges();

        _prevForwardSpeed = ForwardSpeed;
    }

    /// <summary>
    /// Publishes the per-step telemetry used by the dashboard, camera effects and the headless
    /// dynamics tests. Accelerations are derived from the velocity delta, so they include tyre,
    /// brake and aerodynamic effects rather than only the commanded inputs.
    /// </summary>
    private void UpdateTelemetry(
        PhysicsDirectBodyState3D bodyState,
        Vector3 linVel,
        Vector3 angVel,
        Vector3 forward,
        float dt) {
        Vector3 up = GlobalTransform.Basis.Y.Normalized();
        Vector3 right = GlobalTransform.Basis.X.Normalized();

        SpeedKmh = linVel.Length() * 3.6f;
        YawRate = angVel.Dot(up);

        Vector3 accel = dt > 1e-6f ? (linVel - _prevLinVel) / dt : Vector3.Zero;
        LongitudinalAcceleration = accel.Dot(forward);
        LateralAcceleration = accel.Dot(right);
        _prevLinVel = linVel;

        RollAngleDegrees = Mathf.RadToDeg(Mathf.Atan2(right.Y, up.Y));
        PitchAngleDegrees = Mathf.RadToDeg(Mathf.Asin(Mathf.Clamp(-forward.Y, -1f, 1f)));

        // Force feedback for a physical steering wheel (if one is attached).
        if (InputSource is WheelInputSource wheelSource) {
            wheelSource.ForceFeedbackTorque = _steering?.SelfAligningTorque ?? 0f;
        }
    }

    /// <summary>
    /// Supplements suspension load transfer with a pitch torque from longitudinal acceleration.
    /// Traction/brake forces at the tyre contact patch are horizontal and do not produce a
    /// wheelbase pitch moment; stiff springs also hide the vertical load shift.
    /// </summary>
    private void ApplyWeightTransferPitch(float dt, PhysicsDirectBodyState3D bodyState) {
        if (Preset.PitchTransferGain <= 0f || _groundedWheelCount == 0) {
            return;
        }

        float longAccel = (ForwardSpeed - _prevForwardSpeed) / dt;
        float smooth = 1f - Mathf.Exp(-dt / 0.1f);
        _smoothedLongAccel = Mathf.Lerp(_smoothedLongAccel, longAccel, smooth);

        float cgHeight = EstimateCgHeightAboveGround(bodyState);
        float pitchTorque = Mass * _smoothedLongAccel * cgHeight * Preset.PitchTransferGain;

        // Cap to avoid instability on spikes (wheel spin, hitch snaps, etc.).
        float wheelbase = EstimateWheelbase();
        float maxTorque = Mass * wheelbase * 4.5f;
        pitchTorque = Mathf.Clamp(pitchTorque, -maxTorque, maxTorque);

        Vector3 pitchAxis = GlobalTransform.Basis.X.Normalized();
        ApplyTorque(pitchAxis * pitchTorque);
    }

    private float EstimateCgHeightAboveGround(PhysicsDirectBodyState3D bodyState) {
        Vector3 comLocal = Preset.CenterOfMass;
        float sum = 0f;
        int count = 0;
        foreach (WheelController wheel in _wheels) {
            if (!wheel.IsGrounded) {
                continue;
            }
            Vector3 contactLocal = GlobalTransform.AffineInverse() * wheel.Hit.Point;
            sum += comLocal.Y - contactLocal.Y;
            count++;
        }
        if (count > 0) {
            return Mathf.Max(sum / count, 0.4f);
        }

        float contactY = 0f;
        foreach (VehicleAxle axle in _axles) {
            WheelPreset wp = axle.Preset.Wheel ?? new WheelPreset();
            float travel = Mathf.Max(wp.SuspensionTravel, 1e-3f);
            float springLen = travel * (1f - VehicleSpawnHelper.RestCompression);
            contactY += axle.Preset.MountHeight - wp.Radius - springLen;
        }
        contactY /= Mathf.Max(_axles.Count, 1);
        return Mathf.Max(comLocal.Y - contactY, 0.6f);
    }

    private float EstimateWheelbase() {
        if (_axles.Count < 2) {
            return 3.5f;
        }
        float minZ = float.PositiveInfinity;
        float maxZ = float.NegativeInfinity;
        foreach (VehicleAxle axle in _axles) {
            minZ = Mathf.Min(minZ, axle.Preset.PositionZ);
            maxZ = Mathf.Max(maxZ, axle.Preset.PositionZ);
        }
        return Mathf.Max(maxZ - minZ, 1f);
    }

    private void ApplyAeroDrag(Vector3 linVel) {
        float speed = linVel.Length();
        if (speed < 0.1f || Preset.DragArea <= 0f) {
            return;
        }
        // F = 0.5 * rho * Cd*A * v^2, rho(air) ~ 1.2 kg/m^3.
        Vector3 drag = -linVel.Normalized() * (0.5f * 1.2f * Preset.DragArea * speed * speed);
        ApplyCentralForce(drag);
    }

    private void ReadInput() {
        if (ConsoleInputLock.Active) {
            ClearDriverInput();
            return;
        }
        Input.Throttle = Godot.Input.GetActionStrength("throttle");
        Input.Brake = Godot.Input.GetActionStrength("brake");
        Input.Clutch = Godot.Input.GetActionStrength("clutch");
        Input.Handbrake = Godot.Input.GetActionStrength("handbrake");
        Input.Steer = Godot.Input.GetActionStrength("steer_right") - Godot.Input.GetActionStrength("steer_left");
        Input.SteerLeft = Godot.Input.GetActionStrength("steer_left") > 0.01f;
        Input.SteerRight = Godot.Input.GetActionStrength("steer_right") > 0.01f;
        if (Godot.Input.IsActionJustPressed("gear_up")) {
            Input.ShiftUp = true;
        }
        if (Godot.Input.IsActionJustPressed("gear_down")) {
            Input.ShiftDown = true;
        }
        if (Godot.Input.IsActionJustPressed("rapid_action")) {
            Input.TrailerAttachDetach = true;
        }
    }

    /// <summary>
    /// Console input-lock gate: drops every cached analog input and pending command edge so the
    /// next physics step does not act on keystrokes typed into the debug console.
    /// </summary>
    public void ClearDriverInput() {
        Input.Throttle = 0f;
        Input.Brake = 0f;
        Input.Clutch = 0f;
        Input.Handbrake = 0f;
        Input.Steer = 0f;
        Input.SteerLeft = false;
        Input.SteerRight = false;
        Input.ShiftUp = false;
        Input.ShiftDown = false;
        Input.TrailerAttachDetach = false;
        Commands.ClearEdges();
        Commands.Horn = false;
    }

    /// <summary>
    /// Console <c>unstuck</c> (port extension): lifts the vehicle, zeroes both velocities and levels
    /// roll/pitch while keeping the current heading. Used to recover when the bus spawns inside
    /// geometry or falls through a not-yet-streamed chunk.
    /// </summary>
    public void Unstuck(float lift = 2.5f) {
        GlobalPosition += Vector3.Up * Mathf.Max(lift, 0f);
        LinearVelocity = Vector3.Zero;
        AngularVelocity = Vector3.Zero;
        Rotation = new Vector3(0f, Rotation.Y, 0f);
        Sleeping = false;
        ClearDriverInput();
    }

    /// <summary>Adds a body RID to the wheel ground-cast exclusion list (e.g. an attached unit).</summary>
    public void AddExclusion(Rid rid) {
        if (_exclude != null && !_exclude.Contains(rid)) {
            _exclude.Add(rid);
        }
    }

    public void RemoveExclusion(Rid rid) {
        _exclude?.Remove(rid);
    }

    /// <summary>Attaches the PMG body model as a visual-only child.</summary>
    public void AttachVisualBody(Node3D bodyModel) {
        bodyModel.Name = "VisualBody";
        AddChild(bodyModel);
    }

    /// <summary>Replaces or creates the chassis box collider from PMC data.</summary>
    public void ApplyBodyCollider(BoxShape3D shape, Vector3 position, Vector3 rotationDegrees) {
        CollisionShape3D collider = GetNodeOrNull<CollisionShape3D>("BodyCollider");
        if (collider == null) {
            foreach (Node child in GetChildren()) {
                if (child is CollisionShape3D cs) {
                    collider = cs;
                    break;
                }
            }
        }
        if (collider == null) {
            collider = new CollisionShape3D { Name = "BodyCollider" };
            AddChild(collider);
        }
        collider.Shape = shape;
        collider.Position = position;
        collider.Rotation = rotationDegrees;
    }

    /// <summary>Returns wheels in axle order (left then right per axle).</summary>
    public IReadOnlyList<WheelController> GetWheels() => _wheels;

    /// <summary>Updates custom centre of mass on the preset and this rigid body (e.g. after load).</summary>
    public void ApplyCenterOfMass(Vector3 localOffset) {
        if (Preset != null) {
            Preset.CenterOfMass = localOffset;
        }
        CenterOfMassMode = CenterOfMassModeEnum.Custom;
        CenterOfMass = localOffset;
    }
}
