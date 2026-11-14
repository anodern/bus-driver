using Godot;
using BusDriver.World;

namespace BusDriver.Vehicle;

/// <summary>
/// Single logical wheel: adaptive ground detection, suspension and a decoupled Pacejka friction
/// solver. The wheel does NOT participate in the rigid-body simulation as its own body; instead it
/// applies suspension and friction forces to the chassis <see cref="RigidBody3D"/>.
///
/// Local frame convention: +Z forward, +Y up, +X = the wheel's left axle direction (the vehicle's
/// physical LEFT; physical right is -X). "Right"/left node names are historical and inverted for
/// code-built presets — use mount X positions, not names, when a physical side is needed.
///
/// Ported in spirit from NWH WheelController3D (Step / UpdateSpringAndDamper / UpdateFriction). The
/// longitudinal solver keeps friction force and angular velocity independent so it converges in a
/// single step and stays stable at common physics rates.
/// </summary>
[GlobalClass]
public partial class WheelController : Node3D {
    [Export] public WheelPreset Preset;

    /// <summary>Optional child to receive the spinning/steering visual transform.</summary>
    [Export] public NodePath VisualPath;

    /// <summary>How far up (as a fraction of max travel) friction is applied; reduces body roll.</summary>
    [Export(PropertyHint.Range, "0,1,0.05")] public float ForceApplicationPointDistance = 0.5f;

    /// <summary>Speed (m/s) at which the suspension extends when airborne, fraction of travel/sec.</summary>
    [Export] public float SuspensionExtensionSpeedCoeff = 6f;

    // ---- Inputs set by the controller each step ----
    public float SteerAngle;      // degrees
    public float MotorTorque;     // Nm, signed: positive = forward drive, negative = engine/retarder drag

    /// <summary>
    /// Service/retarder friction brake torque at this wheel, N·m, >= 0. Written by
    /// <see cref="BrakeController"/> (service brake only, before ABS), then adjusted in place by
    /// <see cref="VehicleDrivingSystems"/> (retarder / ASR / ESC add, ABS scales). This is the
    /// **friction** channel: the mechanical energy it removes is dissipated as heat and can never be
    /// recovered. Use <see cref="ParkingBrakeTorque"/> for the spring parking brake.
    /// </summary>
    public float BrakeTorque;

    /// <summary>
    /// Regenerative (electric motor) retarding torque at this wheel, N·m, >= 0. Independent of
    /// <see cref="BrakeTorque"/> and written by the electrified-powertrain adapter when it blends
    /// regenerative braking against the service demand. The angular/friction solver executes
    /// <c>BrakeTorque + RegenTorque + ParkingBrakeTorque</c> (plus rolling resistance) as retarding
    /// torque; negative values are clamped to zero so a regen request can never turn into drive
    /// torque. Diesel vehicles leave this at 0, which reproduces the pre-electrification behaviour
    /// exactly.
    /// </summary>
    public float RegenTorque;

    /// <summary>
    /// Spring parking-brake torque at this wheel, N·m, >= 0, a channel separate from the service
    /// brake so ABS/ESC can never release it. Written by <see cref="BrakeController"/> from the
    /// spring-brake fraction (handbrake request or loss of air pressure). Default 0.
    /// </summary>
    public float ParkingBrakeTorque;

    // ---- Outputs / state ----
    public bool IsGrounded { get; private set; }
    public float Load { get; private set; }
    public float AngularVelocity { get; private set; }
    /// <summary>
    /// Unwrapped accumulated roll angle applied to the <c>Visual</c> child, radians (diagnostics only).
    /// <see cref="WheelController"/> itself wraps its internal axle angle; this keeps the total so tests and
    /// debug tooling can compare it with travelled distance / radius.
    /// </summary>
    public float VisualSpinTotal { get; private set; }
    public float Rpm => AngularVelocity * 60f / Mathf.Tau;
    public float CounterTorque { get; private set; }
    public WheelHit Hit => _hit;
    public float Radius => _radius;
    public float Inertia => _inertia;
    public float SpringLength => _spring.Length;
    public float SpringCompression => _spring.Compression;
    public Spring.ExtensionState SpringState => _spring.State;
    /// <summary>True when travel is fully used (bottomed out or over-extended).</summary>
    public bool IsSuspensionAtLimit =>
        _spring.State == Spring.ExtensionState.BottomedOut
        || _spring.State == Spring.ExtensionState.OverExtended;
    public float ForwardSlip => _forward.Slip;
    public float SidewaysSlip => _side.Slip;

    /// <summary>Longitudinal tyre force at the contact patch, N (positive = forward).</summary>
    public float LongitudinalForce => _forward.Force;

    /// <summary>
    /// Lateral tyre force at the contact patch, N. Positive points along the steered wheel's +X
    /// direction, which in this right-handed frame (+Z forward, +Y up) is the vehicle's physical
    /// LEFT (physical right is -X).
    /// </summary>
    public float LateralForce => _side.Force;

    /// <summary>Raw longitudinal slip ratio (ωR − vx)/max(|vx|, ε) before Pacejka scaling.</summary>
    public float SlipRatio { get; private set; }

    /// <summary>Relaxed tyre slip angle in degrees (positive = sliding toward the wheel's +X / left).</summary>
    public float SlipAngleDegrees { get; private set; }

    /// <summary>Rolling resistance torque currently applied at this wheel, Nm.</summary>
    public float RollingResistanceTorque { get; private set; }

    // ---- Per-step execution ledger (electrified powertrain energy accounting) ----
    //
    // Contract (docs/electrified-powertrain-impl.md §5.2): the ledger is computed from the **real**
    // angular impulse applied by this step's solvers and the angular displacement over which it
    // acted, never from a requested torque times the end-of-step wheel speed. It is written once per
    // <see cref="Step"/> call (see <see cref="UpdateExecutionLedger"/>) and is reset to zero at the
    // start of every step, so the values always describe exactly the last executed step.
    //
    // Energy bookkeeping identity (rotational), used for auditing:
    //   DriveWorkJ + RegenWorkJ + FrictionBrakeWorkJ + ParkingBrakeWorkJ + RollingResistanceWorkJ
    //   + ResidualWorkJ  ==  ½·I·(ω_end² − ω_start²)
    // because the correction/slip impulse stage (which never belongs to a torque source) is booked
    // into <see cref="ResidualWorkJ"/>. Rolling resistance is lumped into the same combined retarding
    // torque by the legacy solver, so its executed share is attributed with the same proportional rule.

    /// <summary>
    /// Drive torque executed by the wheel solver this step, N·m. Signed like
    /// <see cref="MotorTorque"/>: positive = motor torque turning the wheel in its direction of
    /// rotation (forward drive), negative = motor torque opposing rotation (engine drag / exhaust
    /// brake, drawn from <see cref="MotorTorque"/> as before). Derived from the realized angular
    /// impulse (<c>I·Δω_drive/dt</c>), not from the requested torque.
    /// </summary>
    public float ExecutedDriveTorque { get; private set; }

    /// <summary>
    /// Regenerative retarding torque actually executed this step, N·m, >= 0 (magnitude). Zero when
    /// the executed retarding impulse was truncated at a zero crossing before the requested regen
    /// share could be realized, and always zero while airborne.
    /// </summary>
    public float ExecutedRegenTorque { get; private set; }

    /// <summary>Friction service-brake torque actually executed this step, N·m, >= 0 (magnitude).</summary>
    public float ExecutedBrakeTorque { get; private set; }

    /// <summary>Spring parking-brake torque actually executed this step, N·m, >= 0 (magnitude).</summary>
    public float ExecutedParkingBrakeTorque { get; private set; }

    /// <summary>Rolling-resistance torque actually executed this step, N·m, >= 0 (magnitude).</summary>
    public float ExecutedRollingResistanceTorque { get; private set; }

    /// <summary>
    /// Mechanical work delivered by the motor/engine into the wheel over this step, J, >= 0. Positive
    /// means the wheel's rotational energy increased through the drive torque (motor torque acts in
    /// the direction of rotation). Motor torque that acts against rotation (engine drag) is not drive
    /// work and lands in <see cref="ResidualWorkJ"/>.
    /// </summary>
    public float DriveWorkJ { get; private set; }

    /// <summary>
    /// Mechanical work absorbed by regenerative braking over this step, J, >= 0. This is the only
    /// wheel-side quantity that the adapter may convert into electrical energy; it is derived from
    /// the realized regen angular impulse and the sampled angular velocity, and can never be positive
    /// from a truncated/sign-crossing impulse.
    /// </summary>
    public float RegenWorkJ { get; private set; }

    /// <summary>Mechanical work dissipated by the friction service brake over this step, J, >= 0.</summary>
    public float FrictionBrakeWorkJ { get; private set; }

    /// <summary>Mechanical work dissipated by the spring parking brake over this step, J, >= 0.</summary>
    public float ParkingBrakeWorkJ { get; private set; }

    /// <summary>Mechanical work dissipated by rolling resistance over this step, J, >= 0.</summary>
    public float RollingResistanceWorkJ { get; private set; }

    /// <summary>
    /// Signed unattributed work this step, J, for auditing only: the wheel-speed correction / tyre
    /// slip impulse stage, plus drive or regen work that would have been an energy credit after a
    /// zero-crossing truncation. It is **not** a recoverable/regen source and must never be forwarded
    /// to the battery model as recharge energy.
    /// </summary>
    public float ResidualWorkJ { get; private set; }

    /// <summary>Clears every execution-ledger value to zero (called at the start of each step).</summary>
    public void ResetExecutionLedger() {
        ExecutedDriveTorque = 0f;
        ExecutedRegenTorque = 0f;
        ExecutedBrakeTorque = 0f;
        ExecutedParkingBrakeTorque = 0f;
        ExecutedRollingResistanceTorque = 0f;
        DriveWorkJ = 0f;
        RegenWorkJ = 0f;
        FrictionBrakeWorkJ = 0f;
        ParkingBrakeWorkJ = 0f;
        RollingResistanceWorkJ = 0f;
        ResidualWorkJ = 0f;
    }

    /// <summary>Last friction force applied to the chassis, world space (telemetry/diagnostics).</summary>
    public Vector3 LastAppliedFriction { get; private set; }

    /// <summary>
    /// True while this wheel's contact patch is anchored by the static-friction hold (near standstill).
    /// Diagnostics / HUD only.
    /// </summary>
    public bool IsStaticFrictionHolding => _lowSpeedRefSet;

    /// <summary>Static-friction hold force applied this step, N (0 when not anchored). Diagnostics only.</summary>
    public float StaticFrictionForce { get; private set; }

    /// <summary>Last vertical (spring + damper) force applied to the chassis, world space (diagnostics).</summary>
    public Vector3 LastAppliedNormal { get; private set; }

    /// <summary>Normal returned by the ground cast (diagnostics).</summary>
    public Vector3 LastGroundNormal => _hit.Normal;

    /// <summary>Number of friction force applications since spawn (telemetry/diagnostics).</summary>
    public int AppliedForceCount { get; private set; }

    public readonly IGroundDetection GroundDetection = new AdaptiveGroundDetection();

    private readonly Spring _spring = new();
    private readonly Damper _damper = new();
    private readonly WheelFrictionState _forward = new();
    private readonly WheelFrictionState _side = new();

    private FrictionPreset _friction;
    private TireModelPreset _tireModel;
    private WheelHit _hit;

    // Tyre relaxation state: the lateral (and longitudinal) force lags the geometric slip by the
    // relaxation length, which is what gives a car its self-stabilising, non-instant steering feel.
    private float _sideSlipAngle;
    private float _forwardSlipFiltered;
    private static readonly TireModelPreset DefaultTireModel = new();

    private float _radius = 0.52f;
    private float _width = 0.32f;
    private float _inertia = 10f;
    private float _rollingResistanceTorque = 60f;
    private float _loadRating = 40000f;
    private float _frictionCircleStrength = 1f;
    private float _frictionCircleShape = 0.9f;

    private float _wheelLocalPosY;
    private float _prevAngularVelocity;
    private float _axleAngle;

    private bool _lowSpeedRefSet;
    private Vector3 _lowSpeedRefPos;
    private int _lowSpeedSettleFrames;
    private Vector3 _lowSpeedSettleStartPosition;

    /// <summary>Body speed (m/s) below which the contact patches are anchored (static-friction capture).</summary>
    private const float StaticFrictionCaptureSpeed = 0.03f;
    /// <summary>Body speed (m/s) above which the anchored contact patches release (static friction ends).</summary>
    private const float StaticFrictionReleaseSpeed = 0.10f;
    /// <summary>Frames of near-rest required before the contact-patch anchor is captured.</summary>
    private const int StaticFrictionSettleFrames = 4;
    /// <summary>Largest contact-patch movement (m) allowed during the capture window.</summary>
    private const float StaticFrictionSettleMovement = 0.01f;

    private Node3D _visual;
    private uint _collisionMask = WorldPhysicsLayers.VehicleGroundMask;
    private Godot.Collections.Array<Rid> _exclude;

    public override void _Ready() {
        ApplyPreset();
        if (VisualPath != null && !VisualPath.IsEmpty) {
            _visual = GetNodeOrNull<Node3D>(VisualPath);
        }
        _wheelLocalPosY = -_spring.MaxLength;
    }

    /// <summary>(Re)reads geometry, suspension and friction values from <see cref="Preset"/>.</summary>
    public void ApplyPreset() {
        if (Preset == null) {
            Preset = new WheelPreset();
        }
        _radius = Mathf.Max(Preset.Radius, 1e-3f);
        _width = Mathf.Max(Preset.Width, 0f);
        _inertia = Mathf.Max(Preset.Inertia, 1e-3f);
        _rollingResistanceTorque = Preset.RollingResistanceTorque;
        _loadRating = Mathf.Max(Preset.LoadRating, 1f);
        _frictionCircleStrength = Preset.FrictionCircleStrength;
        _frictionCircleShape = Mathf.Max(Preset.FrictionCircleShape, 1e-3f);

        _spring.MaxLength = Mathf.Max(Preset.SuspensionTravel, 1e-3f);
        _spring.MaxForce = Preset.SpringMaxForce;
        _damper.BumpSlow = Preset.DamperBumpSlow;
        _damper.BumpFast = Preset.DamperBumpFast;
        _damper.ReboundSlow = Preset.DamperReboundSlow;
        _damper.ReboundFast = Preset.DamperReboundFast;
        _damper.DivisionVelocity = Preset.DamperDivisionVelocity;

        _forward.Grip = Preset.ForwardGrip;
        _forward.Stiffness = Preset.ForwardStiffness;
        _side.Grip = Preset.SidewaysGrip;
        _side.Stiffness = Preset.SidewaysStiffness;
    }

    public void SetFrictionPreset(FrictionPreset preset) {
        _friction = preset;
    }

    /// <summary>Sets the shared tyre model (load sensitivity / relaxation / rolling resistance).</summary>
    public void SetTireModel(TireModelPreset preset) {
        _tireModel = preset;
    }

    /// <summary>Effective tyre model: the vehicle preset's one, or built-in defaults.</summary>
    private TireModelPreset TireModel => _tireModel ?? DefaultTireModel;

    /// <summary>
    /// Load-sensitive friction multiplier: real tyres lose grip as the vertical load rises
    /// (the tyre's contact patch does not grow proportionally with load). μ(Fz) is modelled as a
    /// linear fall-off around the nominal load, clamped so extreme load transfer stays sane.
    /// </summary>
    private float ResolveLoadSensitivity(float load) {
        TireModelPreset tire = _tireModel;
        if (tire == null || tire.LoadSensitivity <= 0f) {
            return 1f;
        }
        float nominal = Mathf.Max(tire.NominalLoad, 1f);
        float factor = 1f - tire.LoadSensitivity * (load / nominal - 1f);
        return Mathf.Clamp(factor, tire.MinLoadFactor, tire.MaxLoadFactor);
    }

    /// <summary>
    /// Rolling resistance as a load- and speed-dependent force (Crr × Fz) instead of a constant
    /// torque. A heavy tyre at low speed costs more than a light one; above ~30 m/s the hysteretic
    /// loss grows roughly linearly.
    /// </summary>
    private float ResolveRollingResistanceTorque() {
        TireModelPreset tire = _tireModel;
        if (tire == null || tire.RollingResistanceCoefficient <= 0f || !IsGrounded) {
            RollingResistanceTorque = _rollingResistanceTorque;
            return _rollingResistanceTorque;
        }

        float speedRef = Mathf.Max(tire.RollingResistanceSpeedReference, 1f);
        float speedFactor = 1f + 0.5f * Mathf.Clamp(Mathf.Abs(_forward.Speed) / speedRef, 0f, 2f);
        RollingResistanceTorque = tire.RollingResistanceCoefficient * speedFactor * Load * _radius;
        return RollingResistanceTorque;
    }

    /// <summary>
    /// First-order relaxation of the tyre slip states over the relaxation distance. Tiny steps and
    /// very low speeds are wrapped in a bounded rate so the solver cannot oscillate.
    /// </summary>
    private void UpdateSlipRelaxation(float absoluteForwardSpeed, float rawForwardSlip, float rawSideSlipAngle, float dt) {
        TireModelPreset tire = _tireModel;
        // A tyre that is not rolling cannot build a slip force: at a near-standstill the relaxed slip
        // state is drained quickly instead of lingering for seconds (a residual slip state after a
        // stop used to keep pushing the parked bus sideways).
        bool essentiallyStanding = absoluteForwardSpeed < 0.1f && Mathf.Abs(_side.Speed) < 0.1f;
        float standstillBoost = essentiallyStanding ? 10f : 1f;

        float lateralLength = tire?.LateralRelaxationLength ?? 0f;
        if (lateralLength > 0.01f) {
            float rate = Mathf.Max(absoluteForwardSpeed, 0.5f) / lateralLength * standstillBoost;
            float alpha = 1f - Mathf.Exp(-rate * dt);
            _sideSlipAngle += (rawSideSlipAngle - _sideSlipAngle) * alpha;
        } else {
            _sideSlipAngle = rawSideSlipAngle;
        }

        float longitudinalLength = tire?.LongitudinalRelaxationLength ?? 0f;
        if (longitudinalLength > 0.01f) {
            float rate = Mathf.Max(absoluteForwardSpeed, 0.5f) / longitudinalLength * standstillBoost;
            float alpha = 1f - Mathf.Exp(-rate * dt);
            _forwardSlipFiltered += (rawForwardSlip - _forwardSlipFiltered) * alpha;
        } else {
            _forwardSlipFiltered = rawForwardSlip;
        }
    }

    /// <summary>Binds the visual node directly (used when wheels are built in code).</summary>
    public void SetVisual(Node3D visual) {
        _visual = visual;
    }

    /// <summary>Replaces default wheel mesh with a loaded PMG visual.</summary>
    public void ReplaceVisualMesh(Node3D visualRoot) {
        if (_visual == null) {
            _visual = GetNodeOrNull<Node3D>("Visual");
        }
        if (_visual == null) {
            _visual = new Node3D { Name = "Visual" };
            AddChild(_visual);
        }
        foreach (Node child in _visual.GetChildren()) {
            child.QueueFree();
        }
        _visual.AddChild(visualRoot);
    }

    public void Configure(uint collisionMask, Godot.Collections.Array<Rid> exclude) {
        _collisionMask = collisionMask;
        _exclude = exclude;
    }

    /// <summary>
    /// Advances the wheel one physics step: detection, suspension and friction.
    /// </summary>
    public void Step(
        PhysicsDirectSpaceState3D space,
        RigidBody3D body,
        Vector3 bodyLinearVel,
        Vector3 bodyAngularVel,
        Vector3 bodyComGlobal,
        float bodyMass,
        float combinedLoad,
        float dt) {
        if (dt < 1e-6f) {
            dt = 1e-6f;
        }
        if (_friction == null) {
            _friction = FrictionPreset.Tarmac();
        }

        Transform3D xf = GlobalTransform;
        Vector3 up = xf.Basis.Y.Normalized();
        Vector3 pos = xf.Origin;

        _prevAngularVelocity = AngularVelocity;
        _spring.PrevLength = _spring.Length;

        IsGrounded = FindHitPoint(space, xf, up, pos);
        UpdateSpringAndDamper(body, xf, up, pos, dt);
        UpdateHitVariables(bodyLinearVel, bodyAngularVel, bodyComGlobal, xf);
        UpdateFriction(body, bodyLinearVel, up, pos, bodyMass, combinedLoad, dt);
        ApplyChassisTorque(body, xf, dt);
        UpdateVisual(dt);
    }

    /// <summary>Wheel basis after steer (about local Y), excluding spin.</summary>
    private Basis GetSteeredBasis(Transform3D xf) {
        // Local frame is +Z forward / +Y up (right-handed); the vehicle's right side is -X
        // (forward × up = +Z × +Y = -X). A positive rotation about +Y turns +Z toward +X, i.e. toward
        // the vehicle's LEFT, so the steer angle must be negated here. SteerAngle > 0 = right turn,
        // matching the presets, the Ackermann inner/outer assignment and the input mapping (D = right).
        return xf.Basis.Rotated(xf.Basis.Y.Normalized(), -Mathf.DegToRad(SteerAngle));
    }

    private Transform3D GetSteeredTransform(Transform3D xf, Vector3 pos) {
        return new Transform3D(GetSteeredBasis(xf), pos);
    }

    private bool FindHitPoint(PhysicsDirectSpaceState3D space, Transform3D xf, Vector3 up, Vector3 pos) {
        float offset = _radius * 1.1f;
        float length = _radius * 2.2f + _spring.MaxLength;
        Vector3 origin = pos + up * offset;
        Vector3 direction = -up;

        Transform3D steeredXf = GetSteeredTransform(xf, pos);
        return GroundDetection.WheelCast(space, steeredXf, origin, direction, length, _radius, _width,
            0f, _collisionMask, _exclude, ref _hit);
    }

    private void UpdateSpringAndDamper(RigidBody3D body, Transform3D xf, Vector3 up, Vector3 pos, float dt) {
        float localAirY = _wheelLocalPosY - dt * _spring.MaxLength * SuspensionExtensionSpeedCoeff;

        if (IsGrounded) {
            Transform3D steeredXf = GetSteeredTransform(xf, pos);
            Vector3 local = steeredXf.AffineInverse() * _hit.Point;
            float sine = Mathf.Clamp(local.Z / _radius, -1f, 1f);
            float hitAngle = Mathf.Asin(sine);
            float localGroundedY = local.Y + _radius * Mathf.Cos(hitAngle);
            _wheelLocalPosY = localGroundedY > localAirY ? localGroundedY : localAirY;
        } else {
            _wheelLocalPosY = localAirY;
        }

        _spring.Length = -_wheelLocalPosY;

        if (_spring.Length <= 0f) {
            _spring.State = Spring.ExtensionState.BottomedOut;
            _spring.Length = 0f;
        } else if (_spring.Length >= _spring.MaxLength) {
            _spring.State = Spring.ExtensionState.OverExtended;
            _spring.Length = _spring.MaxLength;
            IsGrounded = false;
        } else {
            _spring.State = Spring.ExtensionState.Normal;
        }

        _spring.CompressionVelocity = (_spring.PrevLength - _spring.Length) / dt;
        _spring.Compression = (_spring.MaxLength - _spring.Length) / _spring.MaxLength;
        _spring.Force = IsGrounded ? _spring.MaxForce * _spring.EvaluateForceFactor(_spring.Compression) : 0f;
        _damper.Force = IsGrounded ? _damper.CalculateDamperForce(_spring.CompressionVelocity) : 0f;

        if (IsGrounded) {
            float springForce = _spring.Force;
            float damperForce = _damper.Force;
            Load = springForce + damperForce;
            if (Load < 0f) {
                Load = 0f;
            }
            // Apply at the contact point to avoid a large pitch moment from mount-offset forces.
            Vector3 contactOffset = _hit.Point - body.GlobalPosition;
            if (springForce > 0f) {
                body.ApplyForce(_hit.Normal * springForce, contactOffset);
            }
            if (damperForce != 0f) {
                body.ApplyForce(_hit.Normal * damperForce, contactOffset);
            }
            LastAppliedNormal = _hit.Normal * (springForce + damperForce);
        } else {
            Load = 0f;
        }
    }

    private void UpdateHitVariables(Vector3 bodyLinearVel, Vector3 bodyAngularVel, Vector3 bodyComGlobal, Transform3D xf) {
        if (!IsGrounded) {
            _forward.Speed = 0f;
            _side.Speed = 0f;
            // Airborne: the tyres are unloaded, so the relaxed force state decays immediately.
            _sideSlipAngle = 0f;
            _forwardSlipFiltered = 0f;
            return;
        }

        // Steered axle (no spin), matching NWH wheel.right used for friction directions.
        Vector3 right = GetSteeredBasis(xf).X.Normalized();
        Vector3 contactVel = bodyLinearVel + bodyAngularVel.Cross(_hit.Point - bodyComGlobal);

        _hitForwardDir = _hit.Normal.Cross(-right).Normalized();
        _hitSideDir = _hitForwardDir.Rotated(_hit.Normal, Mathf.Pi * 0.5f);

        _forward.Speed = contactVel.Dot(_hitForwardDir);
        _side.Speed = contactVel.Dot(_hitSideDir);
    }

    private Vector3 _hitForwardDir;
    private Vector3 _hitSideDir;

    private void UpdateFriction(RigidBody3D body, Vector3 bodyLinearVel, Vector3 up, Vector3 pos, float bodyMass, float combinedLoad, float dt) {
        CounterTorque = 0f;
        _forward.Force = 0f;
        _side.Force = 0f;
        StaticFrictionForce = 0f;
        ResetExecutionLedger();

        float invDt = 1f / dt;
        float invRadius = 1f / _radius;
        float inertia = _inertia;
        float invInertia = 1f / inertia;

        float loadContribution = combinedLoad <= 0f ? 1f : Load / combinedLoad;

        float loadClamped = Mathf.Clamp(Load, 0f, _loadRating);
        // Realistic tyre: peak force scales with the load times a load-sensitive μ, not with an
        // arbitrary multiplier. Load transfer therefore changes the available grip per wheel.
        float muLoad = ResolveLoadSensitivity(loadClamped);
        float forwardLoadFactor = loadClamped * muLoad;
        float sideLoadFactor = loadClamped * muLoad;
        float rollingTorque = ResolveRollingResistanceTorque();

        float loadPercent = Mathf.Clamp(Load / _loadRating, 0f, 1f);
        float slipLoadModifier = 1f - loadPercent * 0.4f;

        float absForwardSpeed = Mathf.Abs(_forward.Speed);
        float absSideSpeed = Mathf.Abs(_side.Speed);
        float forwardForceClamp = bodyMass * loadContribution * absForwardSpeed * invDt;
        float sideForceClamp = bodyMass * loadContribution * absSideSpeed * invDt;

        // The longitudinal slip-ratio denominator keeps a speed floor for numerical stability: at a
        // standstill the ratio is undefined and a plain 0/0 produces noise that ABS/ASR would latch
        // onto. It is only used for the slip-ratio telemetry and the ABS/ASR channels.
        float forwardSpeedClamp = Mathf.Clamp(1.5f * (dt / 0.005f), 1.5f, 10f);
        float clampedAbsForwardSpeed = absForwardSpeed < forwardSpeedClamp ? forwardSpeedClamp : absForwardSpeed;

        // ---- Retarding channels: service/friction brake, regen and spring parking brake ----
        // All three are non-negative retarding magnitudes. Negative inputs are clamped to zero: a
        // retarding channel must never be able to become a drive torque. The longitudinal/angular
        // solver executes their SUM (plus rolling resistance) exactly as it used to execute the single
        // BrakeTorque channel, so diesel behaviour (RegenTorque = ParkingBrakeTorque = 0) is unchanged.
        float frictionBrakeTorque = Mathf.Max(BrakeTorque, 0f);
        float regenTorque = Mathf.Max(RegenTorque, 0f);
        float parkingBrakeTorque = Mathf.Max(ParkingBrakeTorque, 0f);
        float serviceRetardTorque = frictionBrakeTorque + regenTorque + parkingBrakeTorque;

        // ---- Longitudinal force (independent of angular velocity for stability) ----
        float peakForwardForce = _friction.D * forwardLoadFactor * _forward.Grip;
        float absCombinedBrakeTorque = serviceRetardTorque + rollingTorque;
        if (absCombinedBrakeTorque < 0f) {
            absCombinedBrakeTorque = 0f;
        }
        float signedCombinedBrakeTorque = absCombinedBrakeTorque * (_forward.Speed < 0f ? 1f : -1f);
        float signedCombinedBrakeForce = signedCombinedBrakeTorque * invRadius;
        float motorForce = MotorTorque * invRadius;
        float forwardInputForce = motorForce + signedCombinedBrakeForce;
        float absMotorTorque = Mathf.Abs(MotorTorque);
        // Drive/brake logic historically compared against |BrakeTorque|. That channel is now split
        // into service + regen + parking, so compare against the combined service retarding torque;
        // with RegenTorque = ParkingBrakeTorque = 0 this is exactly the old |BrakeTorque|.
        float absBrakeTorque = serviceRetardTorque;
        float maxForwardForce = peakForwardForce < forwardForceClamp ? peakForwardForce : forwardForceClamp;
        maxForwardForce = absMotorTorque < absBrakeTorque ? maxForwardForce : peakForwardForce;
        _forward.Force = Mathf.Clamp(forwardInputForce, -maxForwardForce, maxForwardForce);

        // ---- Angular velocity integration ----
        // The angular impulse applied by the torque stage is captured so that the execution ledger can
        // attribute work per source from the realized impulse, instead of guessing from the end-of-step
        // wheel speed.
        float omegaBeforeTorque = AngularVelocity;
        float omegaAfterTorque = omegaBeforeTorque;
        bool wheelIsBlocked = false;
        if (IsGrounded) {
            float absCombinedBrakeForce = absCombinedBrakeTorque * invRadius;
            float brakeForceSign = omegaBeforeTorque < 0f ? 1f : -1f;
            float signedWheelBrakeForce = absCombinedBrakeForce * brakeForceSign;
            float combinedWheelForce = motorForce + signedWheelBrakeForce;
            float wheelForceClampOverflow = 0f;
            if ((combinedWheelForce >= 0f && omegaBeforeTorque < 0f)
                || (combinedWheelForce < 0f && omegaBeforeTorque > 0f)) {
                float absAngVel = Mathf.Abs(omegaBeforeTorque);
                float absWheelForceClamp = absAngVel * inertia * invRadius * invDt;
                float absCombinedWheelForce = Mathf.Abs(combinedWheelForce);
                float combinedWheelForceSign = combinedWheelForce < 0f ? -1f : 1f;
                float diff = absCombinedWheelForce - absWheelForceClamp;
                wheelForceClampOverflow = (diff < 0f ? 0f : diff) * combinedWheelForceSign;
                combinedWheelForce = Mathf.Clamp(combinedWheelForce, -absWheelForceClamp, absWheelForceClamp);
            }
            AngularVelocity += combinedWheelForce * _radius * invInertia * dt;
            omegaAfterTorque = AngularVelocity;

            float noSlipAngularVelocity = _forward.Speed * invRadius;
            float angularVelocityError = AngularVelocity - noSlipAngularVelocity;
            float angularVelocityCorrectionForce = Mathf.Clamp(
                -angularVelocityError * inertia * invRadius * invDt, -maxForwardForce, maxForwardForce);

            float absOverflow = Mathf.Abs(wheelForceClampOverflow);
            float absCorrection = Mathf.Abs(angularVelocityCorrectionForce);
            if (absMotorTorque < absBrakeTorque && absOverflow > absCorrection) {
                wheelIsBlocked = true;
                AngularVelocity = (AngularVelocity + _forward.Speed) > 0f ? 1e-10f : -1e-10f;
            } else {
                AngularVelocity += angularVelocityCorrectionForce * _radius * invInertia * dt;
            }
        } else {
            float maxBrakeTorque = Mathf.Abs(AngularVelocity * inertia * invDt + MotorTorque);
            float brakeTorqueSign = AngularVelocity < 0f ? -1f : 1f;
            float clampedBrakeTorque = Mathf.Clamp(absCombinedBrakeTorque, -maxBrakeTorque, maxBrakeTorque);
            AngularVelocity += (MotorTorque - brakeTorqueSign * clampedBrakeTorque) * invInertia * dt;
            omegaAfterTorque = AngularVelocity;
        }

        // Per-source execution feedback for the electrified adapter (realized impulse + displacement).
        UpdateExecutionLedger(dt, motorForce, frictionBrakeTorque, regenTorque, parkingBrakeTorque,
            rollingTorque, omegaBeforeTorque, omegaAfterTorque, AngularVelocity);

        float absAngularVelocity = Mathf.Abs(AngularVelocity);

        CounterTorque = Mathf.Clamp(
            (signedCombinedBrakeForce - _forward.Force) * _radius,
            -inertia * absAngularVelocity, inertia * absAngularVelocity);

        // ---- Tyre slip states (relaxed: force follows the geometric slip with a lag) ----
        float rawForwardSlip = (_forward.Speed - AngularVelocity * _radius) / clampedAbsForwardSpeed;
        // The lateral slip angle is the true velocity angle in the wheel frame and must NOT inherit
        // the longitudinal 1.5 m/s floor: a steered tyre creeping at 0.2 m/s can still carry a large
        // slip angle and (through the force clamp below) a near-peak lateral force. Sharing the floor
        // made the front axle generate almost no side force below ~5 km/h, so the bus pushed the
        // steered front wheels straight ahead instead of turning when pulling away. A small reference
        // speed (not a tiny epsilon) keeps the angle away from body-motion noise at a standstill: the
        // force clamp below is what turns the low-speed tyre model into a grip/stick constraint, so
        // angles below ~0.25 m/s are intentionally compressed toward zero.
        const float lowSpeedSlipReference = 0.25f;
        float rawSideSlipAngle = Mathf.Atan2(_side.Speed,
            Mathf.Max(absForwardSpeed, lowSpeedSlipReference));
        UpdateSlipRelaxation(absForwardSpeed, rawForwardSlip, rawSideSlipAngle, dt);
        SlipRatio = rawForwardSlip;
        SlipAngleDegrees = Mathf.RadToDeg(_sideSlipAngle);

        _forward.Slip = _forwardSlipFiltered * _forward.Stiffness * slipLoadModifier;

        // ---- Lateral force ----
        _side.Slip = Mathf.RadToDeg(_sideSlipAngle) * 0.01111f * _side.Stiffness * slipLoadModifier;
        float sideSlipSign = _side.Slip < 0f ? -1f : 1f;
        float absSideSlip = Mathf.Abs(_side.Slip);
        float peakSideForce = _friction.D * sideLoadFactor * _side.Grip;
        float sideForce = -sideSlipSign * _friction.Evaluate(absSideSlip) * sideLoadFactor * _side.Grip;
        _side.Force = Mathf.Clamp(sideForce, -sideForceClamp, sideForceClamp);

        // ---- Static friction (contact-patch hold) ----
        // A wheel that is (nearly) at rest can transmit tangential force up to the friction limit
        // without sliding: the contact patch is anchored to the road (stiction). While anchored, an
        // external lateral push or a residual tyre force is resisted by a stiff elastic force capped at
        // the per-wheel friction limit; if the cap is exceeded the anchor slides with the patch
        // (kinetic friction, so the bus cannot spring back elastically once a push ends). When the
        // vehicle starts moving the anchor releases and hands over to the normal Pacejka /
        // friction-circle model. Every wheel takes part, including the steered front axle: a hold that
        // covered only the unsteered rear axle used to yaw the parked bus around the rear, which is
        // exactly the "parked bus slides sideways after stopping" symptom. The forward component only
        // applies to a blocked (braked/locked) wheel - a free-rolling wheel must be able to roll.
        float verticalSpeed = Mathf.Abs(bodyLinearVel.Dot(up));
        float bodySpeed = bodyLinearVel.Length();
        bool holdable = IsGrounded && verticalSpeed < 0.25f && bodySpeed < StaticFrictionReleaseSpeed;
        if (holdable) {
            float verticalOffset = _spring.Length + _radius;
            Vector3 currentPosition = pos - up * verticalOffset;
            if (!_lowSpeedRefSet) {
                if (bodySpeed < StaticFrictionCaptureSpeed) {
                    _lowSpeedSettleFrames++;
                    if (_lowSpeedSettleFrames == 1) {
                        _lowSpeedSettleStartPosition = currentPosition;
                    } else if ((currentPosition - _lowSpeedSettleStartPosition).Length()
                               > StaticFrictionSettleMovement) {
                        // Not actually settled (rocking / creeping): restart the capture window.
                        _lowSpeedSettleFrames = 1;
                        _lowSpeedSettleStartPosition = currentPosition;
                    }
                    if (_lowSpeedSettleFrames >= StaticFrictionSettleFrames) {
                        _lowSpeedRefSet = true;
                        _lowSpeedRefPos = currentPosition;
                    }
                } else {
                    _lowSpeedSettleFrames = 0;
                }
            } else {
                Vector3 referenceError = _lowSpeedRefPos - currentPosition;
                float holdGain = invDt * loadContribution * bodyMass;
                Vector3 holdForce = referenceError * holdGain;
                // Cap at the friction limit: beyond it the patch slides (kinetic regime).
                float maxHoldForce = Mathf.Max(peakForwardForce, peakSideForce);
                float holdForceMagnitude = holdForce.Length();
                if (holdForceMagnitude > maxHoldForce) {
                    Vector3 direction = holdForce / holdForceMagnitude;
                    holdForce = direction * maxHoldForce;
                    // Drag the anchor along so the saturated hold does not spring the bus back.
                    _lowSpeedRefPos = currentPosition + direction * (maxHoldForce / holdGain);
                }
                if (wheelIsBlocked && absAngularVelocity < 0.5f) {
                    _forward.Force += holdForce.Dot(_hitForwardDir);
                }
                _side.Force += holdForce.Dot(_hitSideDir);
                StaticFrictionForce = holdForce.Length();
            }
        } else {
            _lowSpeedRefSet = false;
            _lowSpeedSettleFrames = 0;
        }

        _forward.Force = Mathf.Clamp(_forward.Force, -peakForwardForce, peakForwardForce);
        _side.Force = Mathf.Clamp(_side.Force, -peakSideForce, peakSideForce);

        // ---- Friction circle (combined slip coupling) ----
        // A tyre sliding past its peak generates friction opposite its *slip velocity*, not along the
        // wheel plane: a locked wheel steered 45° must drag the bus roughly straight backwards, not
        // 45° sideways. Deriving the direction from the normalised slip magnitudes (as this did before)
        // is only valid when both slips are far below peak; at a hard lock the mismatch between the
        // longitudinal slip-ratio units and the lateral slip-angle units pointed the combined force
        // the wrong way and pushed the bus outward. The direction therefore comes from the real
        // contact-patch slip velocity, and the coupling stays active at low speed: dropping it below
        // ~2 m/s was what turned "brake to a stop while turning" into a sideways kick toward the
        // outside of the turn.
        float slipVelocityForward = _forward.Speed - AngularVelocity * _radius;
        float slipVelocitySide = _side.Speed;
        float slipVelocityMagnitude = Mathf.Sqrt(slipVelocityForward * slipVelocityForward
                                                 + slipVelocitySide * slipVelocitySide);
        if (_frictionCircleStrength > 0f
            && slipVelocityMagnitude > 0.01f
            && (absForwardSpeed > 0.02f || Mathf.Abs(AngularVelocity) > 0.1f)) {
            float peakSlip = _friction.GetPeakSlip();
            if (peakSlip < 1e-4f) {
                peakSlip = 0.12f;
            }
            float forwardSlipPercent = _forward.Slip / peakSlip;
            float sideSlipPercent = _side.Slip / peakSlip;
            float slipCircleLimit = Mathf.Sqrt(forwardSlipPercent * forwardSlipPercent + sideSlipPercent * sideSlipPercent);
            if (slipCircleLimit > 1f) {
                float forwardBeforeCircle = _forward.Force;
                float beta = Mathf.Atan2(slipVelocitySide, slipVelocityForward * _frictionCircleShape);
                float sinBeta = Mathf.Sin(beta);
                float cosBeta = Mathf.Cos(beta);
                float absForwardForce = Mathf.Abs(_forward.Force);
                float absSideForce = Mathf.Abs(_side.Force);
                // Sliding friction has (nearly) the full combined friction magnitude regardless of how
                // the demand was split between the two channels, capped by the friction limit.
                float frictionLimit = Mathf.Max(peakForwardForce, peakSideForce);
                float f = Mathf.Min(
                    Mathf.Sqrt(absForwardForce * absForwardForce + absSideForce * absSideForce),
                    frictionLimit);
                float invCoeff = 1f - _frictionCircleStrength;
                _forward.Force = invCoeff * _forward.Force - _frictionCircleStrength * f * cosBeta;
                _side.Force = invCoeff * _side.Force - _frictionCircleStrength * f * sinBeta;
                // Under power, do not slash the motor-driven longitudinal force due to lateral slip.
                if (absMotorTorque > absBrakeTorque) {
                    _forward.Force = forwardBeforeCircle;
                }
                // The per-axis peaks are the contract of the two channels (both are μFz today, but a
                // preset may set different forward/sideways grip): keep the circle from leaving either
                // channel above its own limit.
                _forward.Force = Mathf.Clamp(_forward.Force, -peakForwardForce, peakForwardForce);
                _side.Force = Mathf.Clamp(_side.Force, -peakSideForce, peakSideForce);
            }
        }

        if (IsGrounded) {
            Vector3 frictionForce = _hitSideDir * _side.Force + _hitForwardDir * _forward.Force;
            Vector3 forcePos = _hit.Point + up * (ForceApplicationPointDistance * _spring.MaxLength);
            body.ApplyForce(frictionForce, forcePos - body.GlobalPosition);
            LastAppliedFriction = frictionForce;
            AppliedForceCount++;
        }
    }

    /// <summary>
    /// Books this step's realized per-source work and executed torques into the execution ledger.
    ///
    /// <para><b>Why not <c>torque × speed</c>.</b> The wheel solver does not apply one constant
    /// torque for the whole step: it first applies the combined longitudinal torque, then applies a
    /// separate wheel-speed correction / tyre-slip impulse, and it truncates the combined impulse when
    /// it would push the wheel through zero speed. A ledger based on the requested torque and the
    /// end-of-step speed would therefore invent or lose energy. Instead every source is booked from
    /// the **realized angular impulse** of this step, integrated with a trapezoidal angular
    /// displacement: for an impulse stage that changes ω from ω_a to ω_b over dt,
    /// <c>W = I·(ω_b − ω_a)·(ω_a + ω_b)/2 = ∫T·dθ</c>. Per-source works plus the residual then
    /// reconstruct the step's exact rotational kinetic-energy change
    /// <c>½I(ω_end² − ω_start²)</c>.</para>
    ///
    /// <para><b>Deterministic split rule (zero-crossing truncation).</b> The angular solver applies
    /// the drive force and the combined retarding force as one net wheel force. As long as that net
    /// impulse is realized in full, every active source is booked at its full requested torque over
    /// the realized angular displacement. If the net impulse is truncated at a zero crossing
    /// (the clamp that keeps the wheel from reversing direction within a step), drive and retarding
    /// components are scaled by the same realized/requested ratio, and the realized retarding impulse
    /// is then distributed among friction / regen / parking / rolling in proportion to their
    /// requested torque magnitudes (sources that were not active, i.e. requested zero, get zero).
    /// This makes the split deterministic and independent of the order in which the channels were
    /// written. The wheel-speed correction / tyre-slip stage is never attributed to a torque source;
    /// it lands in <see cref="ResidualWorkJ"/>.</para>
    ///
    /// <para><b>Sign safety.</b> Drive work is only accepted when it is positive (motor torque in the
    /// direction of rotation); torque acting against rotation (engine drag, exhaust brake) is booked
    /// into the residual instead of being reported as drive work. Retarding work is only accepted as
    /// absorbed (>= 0); if the trapezoidal integration would produce an energy credit (for example
    /// the wheel speed sign flipped inside the step), that amount is added to the residual and the
    /// recoverable ledger stays zero — a regen request can therefore never create energy. Airborne
    /// wheels execute no ground-relative work: every ledger value stays 0, including
    /// <see cref="ExecutedRegenTorque"/>.</para>
    /// </summary>
    private void UpdateExecutionLedger(
        float dt,
        float motorForce,
        float frictionBrakeTorque,
        float regenTorque,
        float parkingBrakeTorque,
        float rollingTorque,
        float omegaBefore,
        float omegaAfterTorque,
        float omegaAfter) {
        if (!IsGrounded) {
            // Airborne: no recoverable/executed ground work. Values were cleared by ResetExecutionLedger.
            return;
        }

        float inertia = _inertia;
        float invInertia = 1f / inertia;
        float invDt = 1f / dt;
        float radius = Mathf.Max(_radius, 1e-6f);

        float deltaOmegaTorque = omegaAfterTorque - omegaBefore;
        float deltaOmegaCorrection = omegaAfter - omegaAfterTorque;
        float omegaAverageTorque = 0.5f * (omegaBefore + omegaAfterTorque);
        float omegaAverageCorrection = 0.5f * (omegaAfterTorque + omegaAfter);

        // The correction/slip impulse stage belongs to no torque source: residual, audit only.
        float residual = inertia * deltaOmegaCorrection * omegaAverageCorrection;

        float requestedFrictionTorque = Mathf.Max(frictionBrakeTorque, 0f);
        float requestedRegenTorque = Mathf.Max(regenTorque, 0f);
        float requestedParkingTorque = Mathf.Max(parkingBrakeTorque, 0f);
        float requestedRollingTorque = Mathf.Max(rollingTorque, 0f);
        float requestedRetardTorque = requestedFrictionTorque + requestedRegenTorque
                                      + requestedParkingTorque + requestedRollingTorque;

        // Requested torque-stage impulse. The solver applies the drive force and the signed retarding
        // force as one net wheel force; if that impulse would push the wheel through zero speed it is
        // truncated (impulseScale < 1), which is the only case where per-source requests are not
        // realized in full. radius/inertia terms cancel between request and realization.
        float retardForceSign = omegaBefore < 0f ? 1f : -1f;
        float requestedRetardForce = requestedRetardTorque / radius;
        float requestedNetForce = motorForce + requestedRetardForce * retardForceSign;
        float requestedDeltaOmega = requestedNetForce * radius * invInertia * dt;

        float impulseScale;
        if (Mathf.Abs(requestedDeltaOmega) > 1e-12f) {
            impulseScale = Mathf.Clamp(deltaOmegaTorque / requestedDeltaOmega, 0f, 1f);
        } else {
            impulseScale = 0f;
        }

        float deltaOmegaDrive = impulseScale * motorForce * radius * invInertia * dt;
        float deltaOmegaRetard = deltaOmegaTorque - deltaOmegaDrive;
        if (Mathf.Abs(requestedNetForce) <= 1e-9f && Mathf.Abs(deltaOmegaTorque) > 0f) {
            // No requested net torque yet the solver moved the wheel (numerical residue): do not
            // attribute it to any source.
            deltaOmegaDrive = 0f;
            deltaOmegaRetard = 0f;
            residual += inertia * deltaOmegaTorque * omegaAverageTorque;
        }

        ExecutedDriveTorque = inertia * deltaOmegaDrive * invDt;

        float driveWork = inertia * deltaOmegaDrive * omegaAverageTorque;
        if (driveWork > 0f) {
            DriveWorkJ = driveWork;
        } else if (driveWork < 0f) {
            // Motor torque acting against rotation (engine drag): not drive work, not recoverable.
            residual += driveWork;
        }

        float retardWorkAbsorbed = -inertia * deltaOmegaRetard * omegaAverageTorque;
        if (retardWorkAbsorbed < 0f) {
            // Would be an energy credit from a sign crossing: keep it out of the recoverable ledger.
            residual += retardWorkAbsorbed;
            retardWorkAbsorbed = 0f;
        }

        float executedRetardTorque = Mathf.Abs(inertia * deltaOmegaRetard) * invDt;
        if (requestedRetardTorque > 1e-6f) {
            float workPerRequestedTorque = retardWorkAbsorbed / requestedRetardTorque;
            FrictionBrakeWorkJ = workPerRequestedTorque * requestedFrictionTorque;
            RegenWorkJ = workPerRequestedTorque * requestedRegenTorque;
            ParkingBrakeWorkJ = workPerRequestedTorque * requestedParkingTorque;
            RollingResistanceWorkJ = workPerRequestedTorque * requestedRollingTorque;

            float torquePerRequestedTorque = executedRetardTorque / requestedRetardTorque;
            ExecutedBrakeTorque = torquePerRequestedTorque * requestedFrictionTorque;
            ExecutedRegenTorque = torquePerRequestedTorque * requestedRegenTorque;
            ExecutedParkingBrakeTorque = torquePerRequestedTorque * requestedParkingTorque;
            ExecutedRollingResistanceTorque = torquePerRequestedTorque * requestedRollingTorque;
        }

        ResidualWorkJ = residual;
    }

    private void ApplyChassisTorque(RigidBody3D body, Transform3D xf, float dt) {
        // Reaction torque from changing wheel angular velocity, applied about the steered axle.
        // Skip when airborne: otherwise spinning wheels in the air impart unrealistic roll torque.
        if (!IsGrounded) {
            return;
        }
        Vector3 axle = GetSteeredBasis(xf).X.Normalized();
        float chassisTorqueMag = (_prevAngularVelocity - AngularVelocity) * _inertia / dt;
        // Cap per-wheel reaction torque — uncapped spikes from slip correction can flip the chassis.
        float maxReactionTorque = 2500f;
        chassisTorqueMag = Mathf.Clamp(chassisTorqueMag, -maxReactionTorque, maxReactionTorque);
        body.ApplyTorque(axle * chassisTorqueMag);
    }

    private void UpdateVisual(float dt) {
        if (_visual == null) {
            return;
        }
        _axleAngle = Mathf.Wrap(_axleAngle + AngularVelocity * dt, -Mathf.Tau, Mathf.Tau);
        VisualSpinTotal += AngularVelocity * dt;
        // NWH order: roll about the axle first, then steer the assembly (steer * roll).
        // See GetSteeredBasis: +Y rotation is a LEFT turn in this right-handed frame, so negate.
        var roll = new Basis(Vector3.Right, _axleAngle);
        var steer = new Basis(Vector3.Up, -Mathf.DegToRad(SteerAngle));
        Basis b = steer * roll;
        _visual.Transform = new Transform3D(b, new Vector3(0f, -_spring.Length, 0f));
    }
}
