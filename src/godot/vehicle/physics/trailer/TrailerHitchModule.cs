using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Fifth-wheel hitch for a towing vehicle. Attach as a child of the tractor's
/// <see cref="VehicleController"/>. Creates a <see cref="Generic6DofJoint3D"/> at the coupling point
/// that locks all translation, frees yaw (and optionally limits pitch / locks roll), and slaves the
/// trailer's brake input to the tractor.
///
/// Ported in spirit from NWH TrailerHitchModule.
/// </summary>
[GlobalClass]
public partial class TrailerHitchModule : Node {
    /// <summary>Fifth-wheel position in the tractor's local frame (+Z forward, +Y up).</summary>
    [Export] public Vector3 AttachmentOffset = new(0f, 1.05f, -2.5f);

    /// <summary>Optional pre-assigned trailer to couple with.</summary>
    [Export] public NodePath TrailerModulePath;

    /// <summary>Distance within which a trailer kingpin can be coupled, metres.</summary>
    [Export] public float AttachRange = 0.7f;

    /// <summary>Couple the assigned trailer automatically when the scene starts.</summary>
    [Export] public bool AttachOnReady = true;

    /// <summary>Lock yaw too (for articulated buses / rigid couplings).</summary>
    [Export] public bool UseHingeJoint;

    /// <summary>Maximum trailer pitch relative to the tractor, radians.</summary>
    [Export] public float PitchLimit = 0.18f;

    private VehicleController _tractor;
    private TrailerModule _trailer;
    private Generic6DofJoint3D _joint;

    public bool Attached => _joint != null && IsInstanceValid(_joint);

    public Vector3 AttachmentGlobal => _tractor != null ? _tractor.GlobalTransform * AttachmentOffset : Vector3.Zero;

    public override void _Ready() {
        _tractor = GetParent() as VehicleController;
        if (_tractor == null) {
            GD.PushError($"{Name}: TrailerHitchModule must be a child of a VehicleController.");
            return;
        }
        if (TrailerModulePath != null && !TrailerModulePath.IsEmpty) {
            _trailer = GetNodeOrNull<TrailerModule>(TrailerModulePath);
        }
        if (AttachOnReady && _trailer != null) {
            CallDeferred(nameof(TryAttach));
        }
    }

    public override void _PhysicsProcess(double delta) {
        if (_tractor == null) {
            return;
        }

        // Toggle on driver request.
        if (_tractor.Input.TrailerAttachDetach) {
            _tractor.Input.TrailerAttachDetach = false;
            if (Attached) {
                Detach();
            } else {
                TryAttach();
            }
        }

        if (Attached && _trailer != null) {
            SlaveTrailerInput();
        }
    }

    private void SlaveTrailerInput() {
        VehicleInputState trailerInput = _trailer.Trailer.Input;
        trailerInput.Throttle = 0f;
        trailerInput.Brake = _tractor.Input.Brake;
        trailerInput.Handbrake = _tractor.Input.Handbrake;
    }

    /// <summary>Assigns a specific trailer; couples on the next physics flush unless <see cref="AttachOnReady"/> handles it.</summary>
    public void CoupleTo(TrailerModule module) {
        _trailer = module;
        if (!AttachOnReady) {
            CallDeferred(nameof(TryAttach));
        }
    }

    /// <summary>Attempts to couple with the assigned (or nearest in-range) trailer.</summary>
    public void TryAttach() {
        if (Attached || _tractor == null) {
            return;
        }
        if (_trailer == null) {
            _trailer = FindTrailerInRange();
        }
        if (_trailer == null || _trailer.Trailer == null) {
            return;
        }

        float distance = _trailer.KingpinGlobal.DistanceTo(AttachmentGlobal);
        if (!AttachOnReady && distance > AttachRange) {
            return;
        }

        Attach();
    }

    private TrailerModule FindTrailerInRange() {
        Node scene = GetTree().CurrentScene ?? _tractor.GetParent();
        if (scene == null) {
            return null;
        }
        TrailerModule best = null;
        float bestDist = AttachRange;
        FindTrailerRecursive(scene, ref best, ref bestDist);
        return best;
    }

    private void FindTrailerRecursive(Node node, ref TrailerModule best, ref float bestDist) {
        if (node is TrailerModule tm && tm.Trailer != null && !tm.Attached) {
            float d = tm.KingpinGlobal.DistanceTo(AttachmentGlobal);
            if (d < bestDist) {
                bestDist = d;
                best = tm;
            }
        }
        foreach (Node child in node.GetChildren()) {
            FindTrailerRecursive(child, ref best, ref bestDist);
        }
    }

    private void Attach() {
        VehicleController trailerVc = _trailer.Trailer;

        // Snap the trailer so its kingpin meets the fifth wheel, preserving orientation.
        Vector3 delta = _trailer.KingpinGlobal - AttachmentGlobal;
        if (delta.LengthSquared() > 1e-6f) {
            trailerVc.GlobalPosition -= delta;
        }

        // At rest (typical scene spawn) zero both bodies; otherwise match to avoid a coupling impulse.
        float speed = _tractor.LinearVelocity.Length();
        if (speed < 1f) {
            _tractor.LinearVelocity = Vector3.Zero;
            _tractor.AngularVelocity = Vector3.Zero;
            trailerVc.LinearVelocity = Vector3.Zero;
            trailerVc.AngularVelocity = Vector3.Zero;
        } else {
            PhysicsDirectBodyState3D tractorState = PhysicsServer3D.BodyGetDirectState(_tractor.GetRid());
            trailerVc.LinearVelocity = tractorState.LinearVelocity;
            trailerVc.AngularVelocity = tractorState.AngularVelocity;
        }

        _joint = new Generic6DofJoint3D { Name = $"Hitch_{_tractor.Name}_{trailerVc.Name}" };
        Node parent = _tractor.GetParent() ?? (Node)_tractor;
        parent.AddChild(_joint);

        _joint.GlobalTransform = new Transform3D(_tractor.GlobalTransform.Basis, AttachmentGlobal);
        ConfigureJoint(_joint);

        _joint.NodeA = _joint.GetPathTo(_tractor);
        _joint.NodeB = _joint.GetPathTo(trailerVc);

        _tractor.AddExclusion(trailerVc.GetRid());
        trailerVc.AddExclusion(_tractor.GetRid());

        _trailer.OnAttach();
    }

    private void ConfigureJoint(Generic6DofJoint3D joint) {
        // Lock all translation.
        joint.SetFlagX(Generic6DofJoint3D.Flag.EnableLinearLimit, true);
        joint.SetFlagY(Generic6DofJoint3D.Flag.EnableLinearLimit, true);
        joint.SetFlagZ(Generic6DofJoint3D.Flag.EnableLinearLimit, true);
        joint.SetParamX(Generic6DofJoint3D.Param.LinearLowerLimit, 0f);
        joint.SetParamX(Generic6DofJoint3D.Param.LinearUpperLimit, 0f);
        joint.SetParamY(Generic6DofJoint3D.Param.LinearLowerLimit, 0f);
        joint.SetParamY(Generic6DofJoint3D.Param.LinearUpperLimit, 0f);
        joint.SetParamZ(Generic6DofJoint3D.Param.LinearLowerLimit, 0f);
        joint.SetParamZ(Generic6DofJoint3D.Param.LinearUpperLimit, 0f);

        // Pitch (about lateral X): limited nodding.
        joint.SetFlagX(Generic6DofJoint3D.Flag.EnableAngularLimit, true);
        joint.SetParamX(Generic6DofJoint3D.Param.AngularLowerLimit, -PitchLimit);
        joint.SetParamX(Generic6DofJoint3D.Param.AngularUpperLimit, PitchLimit);

        // Yaw (about vertical Y): free for a semi-trailer, locked for a rigid/articulated coupling.
        joint.SetFlagY(Generic6DofJoint3D.Flag.EnableAngularLimit, UseHingeJoint);
        if (UseHingeJoint) {
            joint.SetParamY(Generic6DofJoint3D.Param.AngularLowerLimit, 0f);
            joint.SetParamY(Generic6DofJoint3D.Param.AngularUpperLimit, 0f);
        }

        // Roll (about longitudinal Z): locked.
        joint.SetFlagZ(Generic6DofJoint3D.Flag.EnableAngularLimit, true);
        joint.SetParamZ(Generic6DofJoint3D.Param.AngularLowerLimit, 0f);
        joint.SetParamZ(Generic6DofJoint3D.Param.AngularUpperLimit, 0f);
    }

    public void Detach() {
        if (_joint != null && IsInstanceValid(_joint)) {
            if (_trailer != null) {
                _tractor.RemoveExclusion(_trailer.Trailer.GetRid());
                _trailer.Trailer.RemoveExclusion(_tractor.GetRid());
                _trailer.OnDetach();
            }
            _joint.QueueFree();
            _joint = null;
        }
    }
}
