using System.Collections.Generic;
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
/// Local frame convention: +Z forward, +X right, +Y up.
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

    public readonly VehicleInputState Input = new();
    public IReadOnlyList<VehicleAxle> Axles => _axles;
    public Powertrain Powertrain => _powertrain;
    public float ForwardSpeed { get; private set; }

    public VehicleCameraProfile CameraProfile { get; set; }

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
        if (!Preset.IsTrailer && Preset.Engine != null) {
            _powertrain = new Powertrain(Preset, _axles);
        }

        foreach (WheelController wheel in _wheels) {
            wheel.Configure(GroundMask, _exclude);
            wheel.SetFrictionPreset(wheel.Preset?.Friction ?? _defaultFriction);
        }
    }

    private void ConfigureBody() {
        Mass = Preset.Mass;
        CollisionLayer = WorldPhysicsLayers.Vehicle;
        CollisionMask = WorldPhysicsLayers.Road | WorldPhysicsLayers.Terrain | WorldPhysicsLayers.Trigger;
        CenterOfMassMode = CenterOfMassModeEnum.Custom;
        CenterOfMass = Preset.CenterOfMass;
        CanSleep = false;
        ContinuousCd = true;
        LinearDamp = 0.05f;
        AngularDamp = 0.2f;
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
            ReadInput();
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
            Input.Steer,
            ReadPlayerInput ? Godot.Input.GetActionStrength("steer_left") : 0f,
            ReadPlayerInput ? Godot.Input.GetActionStrength("steer_right") : 0f,
            ForwardSpeed,
            linVel.Length(),
            _axles,
            dt,
            ReadPlayerInput);
        Input.Steer = _steering.CurrentSteer;

        foreach (WheelController wheel in _wheels) {
            wheel.MotorTorque = 0f;
        }

        _powertrain?.Update(Input.Throttle, Input.Clutch, Input.ShiftUp, Input.ShiftDown, ForwardSpeed, dt);
        _brakes.Update(Input.Brake, Input.Handbrake, _axles, dt);

        // No drive torque while fully airborne (prevents in-air wheel spin feeding landing impulses).
        if (_groundedWheelCount == 0) {
            foreach (WheelController wheel in _wheels) {
                wheel.MotorTorque = 0f;
            }
        }

        foreach (WheelController wheel in _wheels) {
            wheel.Step(space, this, linVel, angVel, com, Mass, _combinedLoad, dt);
        }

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

        // Consume edge-triggered inputs.
        Input.ShiftUp = false;
        Input.ShiftDown = false;

        _prevForwardSpeed = ForwardSpeed;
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
        Input.Throttle = Godot.Input.GetActionStrength("throttle");
        Input.Brake = Godot.Input.GetActionStrength("brake");
        Input.Clutch = Godot.Input.GetActionStrength("clutch");
        Input.Handbrake = Godot.Input.GetActionStrength("handbrake");
        Input.Steer = Godot.Input.GetActionStrength("steer_right") - Godot.Input.GetActionStrength("steer_left");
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
