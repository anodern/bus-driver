using System;
using System.Collections.Generic;
using System.Globalization;
using BusDriver.Vehicle;
using Godot;

namespace BusDriver;

/// <summary>
/// Spins and steers the ETS2 coach wheel meshes that <see cref="Ets2BusVehicleLoader"/> places on the
/// chassis locators, using the project's physics wheels as the source of truth.
/// <para>
/// <see cref="Ets2CoachDriveRig"/> normally leaves the ETS2 wheels rigid children of the body (they are
/// the visual representation of the physical wheels, and the default cylinder visuals are hidden). That
/// makes the coach sit and roll correctly, but a rigid child never turns: the tyres stay frozen while the
/// bus drives and steers. This node fixes that by pairing every chassis wheel locator group
/// (<c>wheel_a_0</c>, <c>wheel_b_2</c>, …) with the nearest <see cref="WheelController"/> and rotating the
/// group's instance nodes each physics frame.
/// </para>
/// <para>
/// Frame math: the ETS2 wheel nodes live in the coach model frame (+X right, +Z rear, forward = −Z) under
/// a root that the rig rotates 180° about Y. Steering is a rotation about +Y of <c>−SteerAngle</c> and the
/// roll is a rotation about +X of <c>−spin</c> (the model drives toward −Z, so its wheels turn the opposite
/// way from the project frame where +Z is forward). The wheel nodes are rotated about their own locator
/// origin, so they line up exactly with the physics wheel centres placed from the same transforms.
/// </para>
/// <para>
/// <b>Suspension travel:</b> the group origin is also shifted along the coach up axis by the physical
/// spring's travel relative to its nominal rest length (<c>RestCompression</c>). Without that the tyres
/// would be welded to the body: under brake dive the body pitches, the physical wheel hubs rise/fall in
/// body space while the meshes stay put, and the rear tyres visibly lift off the road. The offset uses
/// the same <c>-spring.Length</c> displacement that <see cref="WheelController"/> applies to its own
/// <c>Visual</c> child, so the ETS2 tyres track the physical contact patches.
/// </para>
/// </summary>
public partial class Ets2CoachWheelVisuals : Node3D {
    /// <summary>One chassis wheel locator (a left/right pair index) with all its accessory meshes.</summary>
    sealed class WheelGroup {
        public string Locator = "";
        public WheelController Wheel = null!;
        public readonly List<WheelInstance> Instances = new();
        public Vector3 Anchor;
        public float SpinAngle;
        public float SpinTotal;
        /// <summary>Spring length the locator placement was authored for (nominal rest compression).</summary>
        public float RestSpringLength;
    }

    readonly struct WheelInstance {
        public readonly Node3D Node;
        public readonly Transform3D Base;

        public WheelInstance(Node3D node, Transform3D baseTransform) {
            Node = node;
            Base = baseTransform;
        }
    }

    readonly List<WheelGroup> _groups = new();
    readonly List<string> _warnings = new();
    Transform3D _visualTransform = Transform3D.Identity;

    /// <summary>Wheel locator groups that drive a physical wheel.</summary>
    public int GroupCount => _groups.Count;

    /// <summary>ETS2 mesh nodes (tyre/rim/disc/hub/nuts) that are being rotated.</summary>
    public int NodeCount {
        get {
            int count = 0;
            foreach (WheelGroup group in _groups) {
                count += group.Instances.Count;
            }
            return count;
        }
    }

    /// <summary>Physics wheels no chassis locator matched (normally 0).</summary>
    public int UnmatchedWheelCount { get; private set; }

    /// <summary>Chassis locator groups that found no physical wheel (normally 0).</summary>
    public int UnknownGroupCount { get; private set; }

    /// <summary>Non-fatal problems (a group or a wheel that could not be paired).</summary>
    public IReadOnlyList<string> Warnings => _warnings;

    /// <summary>
    /// Pairs every ETS2 chassis wheel locator group with the closest physics wheel and returns a node that
    /// keeps them rotating. Returns null when the loader produced no wheel instances.
    /// </summary>
    /// <param name="wheelInstances">Wheel instances recorded by <see cref="Ets2BusVehicleLoader"/>.</param>
    /// <param name="visualTransform">
    /// Transform of the ETS2 model root inside the physics body (the rig applies Y-180 + offset there).
    /// </param>
    /// <param name="vehicle">Physics body that owns the wheels.</param>
    /// <param name="warnings">Optional list that receives pairing problems.</param>
    public static Ets2CoachWheelVisuals? Attach(IReadOnlyList<Ets2WheelInstance> wheelInstances,
        Transform3D visualTransform, VehicleController vehicle, ICollection<string>? warnings = null) {
        if (wheelInstances.Count == 0 || vehicle == null) {
            return null;
        }

        var node = new Ets2CoachWheelVisuals {
            Name = "Ets2WheelVisuals",
            _visualTransform = visualTransform,
        };
        node.Build(wheelInstances, vehicle);
        if (warnings != null) {
            foreach (string warning in node._warnings) {
                warnings.Add(warning);
            }
        }
        return node;
    }

    void Build(IReadOnlyList<Ets2WheelInstance> wheelInstances, VehicleController vehicle) {
        // Group the accessory meshes by chassis locator: one locator = one physical wheel (tyre + rim parts
        // share the locator transform and must rotate together).
        var groups = new Dictionary<string, WheelGroup>(StringComparer.Ordinal);
        var order = new List<WheelGroup>();
        foreach (Ets2WheelInstance instance in wheelInstances) {
            if (instance.Node == null || string.IsNullOrEmpty(instance.Locator)) {
                continue;
            }
            if (!groups.TryGetValue(instance.Locator, out WheelGroup? group)) {
                group = new WheelGroup {
                    Locator = instance.Locator,
                    Anchor = _visualTransform * instance.Transform.Origin,
                };
                groups[instance.Locator] = group;
                order.Add(group);
            }
            group.Instances.Add(new WheelInstance(instance.Node, instance.Transform));
        }

        if (order.Count == 0) {
            return;
        }

        IReadOnlyList<WheelController> wheels = vehicle.GetWheels();
        var used = new bool[wheels.Count];
        foreach (WheelGroup group in order) {
            int best = -1;
            float bestDistance = float.MaxValue;
            for (int i = 0; i < wheels.Count; i++) {
                if (used[i]) {
                    continue;
                }
                Vector3 wheelPosition = wheels[i].Position;
                // Compare in the vehicle body frame (XZ): the locator anchor is already body-relative and the
                // physical wheel sits at the same track/axle position, so only the suspension height differs.
                float dx = wheelPosition.X - group.Anchor.X;
                float dz = wheelPosition.Z - group.Anchor.Z;
                float distance = dx * dx + dz * dz;
                if (distance < bestDistance) {
                    bestDistance = distance;
                    best = i;
                }
            }

            const float MaxDistance = 1.0f;
            if (best < 0 || bestDistance > MaxDistance * MaxDistance) {
                UnknownGroupCount++;
                _warnings.Add($"wheel locator '{group.Locator}' has no physics wheel within {MaxDistance:0.##} m " +
                              $"(closest {Mathf.Sqrt(bestDistance):0.##} m); its meshes stay rigid");
                continue;
            }

            used[best] = true;
            group.Wheel = wheels[best];
            // Locator placement was authored for the vehicle at nominal rest compression; the per-frame
            // offset is measured against that length so the existing static alignment is preserved and only
            // the suspension travel (compression/extension) moves the mesh.
            float travel = Mathf.Max(group.Wheel.Preset?.SuspensionTravel ?? 0.3f, 1e-3f);
            group.RestSpringLength = travel * (1f - VehicleSpawnHelper.RestCompression);
            _groups.Add(group);
        }

        for (int i = 0; i < wheels.Count; i++) {
            if (!used[i]) {
                UnmatchedWheelCount++;
                _warnings.Add($"physics wheel '{wheels[i].Name}' has no chassis locator; it has no ETS2 mesh");
            }
        }

        ApplyAll();
    }

    public override void _PhysicsProcess(double delta) {
        UpdateVisuals((float)delta);
    }

    /// <summary>Frames advanced (diagnostics).</summary>
    public int Frames { get; private set; }

    /// <summary>Largest absolute wheel angular velocity seen, rad/s (diagnostics).</summary>
    public float MaxAngularVelocity { get; private set; }

    /// <summary>Sum of the deltas the node was stepped with, seconds (diagnostics).</summary>
    public float SteppedSeconds { get; private set; }

    /// <summary>Advances the wheel rotations by <paramref name="delta"/> seconds and applies them.</summary>
    public void UpdateVisuals(float delta) {
        if (_groups.Count == 0) {
            return;
        }
        float dt = Mathf.Clamp(delta, 0f, 0.1f);
        Frames++;
        SteppedSeconds += dt;
        foreach (WheelGroup group in _groups) {
            float omega = group.Wheel.AngularVelocity;
            MaxAngularVelocity = Mathf.Max(MaxAngularVelocity, Mathf.Abs(omega));
            group.SpinTotal += omega * dt;
            group.SpinAngle = Mathf.Wrap(group.SpinTotal, -Mathf.Tau, Mathf.Tau);
        }
        ApplyAll();
    }

    void ApplyAll() {
        foreach (WheelGroup group in _groups) {
            Basis animate = AnimateBasis(group.SpinAngle, group.Wheel.SteerAngle);
            // Follow the physical spring: compressed (shorter than rest) lifts the hub along the coach up
            // axis, extended lowers it — the same −spring.Length displacement WheelController uses for its
            // own Visual child. The offset is added in the coach root frame, whose Y is the body up axis.
            Vector3 lift = new(0f, group.RestSpringLength - group.Wheel.SpringLength, 0f);
            for (int i = 0; i < group.Instances.Count; i++) {
                WheelInstance instance = group.Instances[i];
                instance.Node.Transform = new Transform3D(animate * instance.Base.Basis, instance.Base.Origin + lift);
            }
        }
    }

    /// <summary>
    /// Steering + roll basis in the ETS2 model frame. Steering is a −Y rotation (<c>SteerAngle &gt; 0</c> is
    /// a right turn; the model's forward is −Z, so a right turn rotates its nose toward +X) and the roll is a
    /// −X rotation because the model drives toward −Z.
    /// </summary>
    static Basis AnimateBasis(float spinRadians, float steerDegrees) {
        var steer = new Basis(Vector3.Up, -Mathf.DegToRad(steerDegrees));
        var roll = new Basis(Vector3.Right, -spinRadians);
        return steer * roll;
    }

    /// <summary>Locator name of a group (for logging/tests).</summary>
    public string LocatorOf(int index) => _groups[index].Locator;

    /// <summary>Accumulated roll angle of a group in radians (positive = rolling forward).</summary>
    public float SpinAngleOf(int index) => _groups[index].SpinAngle;

    /// <summary>Unwrapped accumulated roll angle in radians (positive = rolling forward; not mod 2π).</summary>
    public float SpinTotalOf(int index) => _groups[index].SpinTotal;

    /// <summary>Placement / current node basis of a group, for diagnostics.</summary>
    public string DebugOf(int index) {
        WheelGroup group = _groups[index];
        WheelInstance instance = group.Instances[0];
        Basis rest = instance.Base.Basis;
        Basis node = instance.Node.Transform.Basis;
        return $"{group.Locator}: baseX={rest.X} baseY={rest.Y} baseZ={rest.Z} " +
               $"scale=({rest.X.Length():0.###},{rest.Y.Length():0.###},{rest.Z.Length():0.###}) " +
               $"nodeX={node.X} nodeY={node.Y} nodeZ={node.Z} " +
               $"spring={group.Wheel.SpringLength:0.###} rest={group.RestSpringLength:0.###} " +
               $"lift={LiftOf(index):0.###} hubError={HubErrorOf(index):0.####}";
    }

    /// <summary>
    /// Rest axle direction of a group in the coach model frame. The SCS wheel models are authored with the
    /// tyre's outer sidewall toward +X and come in per-side PMD variants (<c>left</c>/<c>right</c>), so a
    /// correct placement keeps this at +X; anything else means the locator rotation turned the wheel
    /// inside-out (<see cref="Ets2BusLoadOptions.UseWheelLocatorRotation"/> must stay off).
    /// </summary>
    public Vector3 RestAxleOf(int index) => _groups[index].Instances[0].Base.Basis.X.Normalized();

    /// <summary>Physics steering angle of the group's wheel in degrees.</summary>
    public float SteerAngleOf(int index) => _groups[index].Wheel.SteerAngle;

    /// <summary>Wheel radius in metres (from the physics preset).</summary>
    public float RadiusOf(int index) => _groups[index].Wheel.Radius;

    /// <summary>
    /// Suspension displacement currently applied to a group, metres: positive = spring compressed (hub lifted
    /// relative to the rest placement), negative = extended (hub lowered). Diagnostics/test hook.
    /// </summary>
    public float LiftOf(int index) => _groups[index].RestSpringLength - _groups[index].Wheel.SpringLength;

    /// <summary>
    /// Distance between the ETS2 wheel mesh origin and the physical wheel hub, metres. Zero means the tyre
    /// tracks the suspension contact patch; a wheel welded to the body grows this error under brake dive.
    /// </summary>
    public float HubErrorOf(int index) {
        WheelGroup group = _groups[index];
        Vector3 hub = group.Wheel.GlobalPosition -
                     group.Wheel.GlobalTransform.Basis.Y.Normalized() * group.Wheel.SpringLength;
        float worst = 0f;
        foreach (WheelInstance instance in group.Instances) {
            worst = Mathf.Max(worst, instance.Node.GlobalPosition.DistanceTo(hub));
        }
        return worst;
    }

    /// <summary>
    /// True when a group is grounded on a road-like surface directly under the hub, i.e. a frame where
    /// <see cref="GroundContactErrorOf"/> is a meaningful measurement (flat road, not a curb/step edge).
    /// </summary>
    public bool IsFlatContactOf(int index) {
        WheelGroup group = _groups[index];
        if (!group.Wheel.IsGrounded || !group.Wheel.Hit.Valid) {
            return false;
        }
        if (group.Wheel.Hit.Normal.Normalized().Dot(Vector3.Up) < 0.98f) {
            return false;
        }
        Vector3 offset = group.Wheel.Hit.Point - group.Wheel.GlobalPosition;
        offset.Y = 0f;
        return offset.Length() < 0.15f;
    }

    /// <summary>
    /// How far the visible tyre bottom is from its ground contact point, along the surface normal, metres.
    /// Only defined on a flat road-like contact (<see cref="IsFlatContactOf"/>; 0 otherwise): a body-welded
    /// tyre hovers above the road under brake dive, so this is the user-visible property of the suspension
    /// fix. Curbs/steps invalidate the tyre-bottom proxy and are filtered out.
    /// </summary>
    public float GroundContactErrorOf(int index) {
        if (!IsFlatContactOf(index)) {
            return 0f;
        }
        WheelGroup group = _groups[index];
        Vector3 up = group.Wheel.GlobalTransform.Basis.Y.Normalized();
        Vector3 tyreBottom = group.Instances[0].Node.GlobalPosition - up * group.Wheel.Radius;
        return Mathf.Abs((tyreBottom - group.Wheel.Hit.Point).Dot(group.Wheel.Hit.Normal.Normalized()));
    }

    /// <summary>Diagnostics for <see cref="GroundContactErrorOf"/> (test logging only).</summary>
    public string ContactDetailOf(int index) {
        WheelGroup group = _groups[index];
        Vector3 up = group.Wheel.GlobalTransform.Basis.Y.Normalized();
        Vector3 hub = group.Wheel.GlobalPosition - up * group.Wheel.SpringLength;
        Vector3 bottom = group.Instances[0].Node.GlobalPosition - up * group.Wheel.Radius;
        return $"wheel={group.Wheel.Name} grounded={group.Wheel.IsGrounded} " +
               $"spring={group.Wheel.SpringLength:F3} radius={group.Wheel.Radius:F3} " +
               $"hub={hub} bottom={bottom} hit={group.Wheel.Hit.Point} " +
               $"normal={group.Wheel.Hit.Normal} up={up}";
    }

    /// <summary>Number of ETS2 mesh nodes rotated in a group.</summary>
    public int NodeCountOf(int index) => _groups[index].Instances.Count;

    /// <summary>World position of a group's wheel centre (first mesh node), for camera framing / debug.</summary>
    public Vector3 NodeGlobalPositionOf(int index) =>
        _groups[index].Instances[0].Node.GlobalPosition;

    /// <summary>
    /// Steering angle actually visible on the ETS2 mesh, in degrees, measured in the vehicle body frame
    /// relative to the wheel's rest placement. The wheel's lateral (axle) axis is used because the spin
    /// roll is about that axis and therefore leaves it untouched, so only steering moves it; the virtual
    /// "steer by −SteerAngle" convention makes this value −SteerAngle.
    /// Positive = nose to the vehicle's left (+X).
    /// </summary>
    public float VisualSteerDegreesOf(int index) {
        WheelGroup group = _groups[index];
        WheelInstance instance = group.Instances[0];
        Vector3 current = _visualTransform.Basis * instance.Node.Transform.Basis.X;
        Vector3 rest = _visualTransform.Basis * instance.Base.Basis.X;
        current.Y = 0f;
        rest.Y = 0f;
        if (current.LengthSquared() < 1e-8f || rest.LengthSquared() < 1e-8f) {
            return 0f;
        }
        current = current.Normalized();
        rest = rest.Normalized();
        return Mathf.RadToDeg(Mathf.Atan2(rest.Cross(current).Y, rest.Dot(current)));
    }

    /// <summary>
    /// Direction the contact patch moves per radian of positive roll, in the vehicle body frame, normalised.
    /// The bottom-most material point of the tyre is straight down in the coach model frame (−Y of the model;
    /// the locator basis may flip the wheel model itself, which is why the offset is taken in the model frame,
    /// not in wheel-local coordinates). Rolling forward pushes that point backwards, so the test suite asserts
    /// a negative Z component in the body frame (model +Z = backwards).
    /// </summary>
    public Vector3 BottomMotionPerRadianOf(int index) {
        // The animated basis is steer * Basis(+X, −spin), so a point at the tyre bottom (model −Y) moves along
        // −d/dspin of that rotation: −(X × bottom) = −(x̂ × −ŷ) = +ẑ in the model frame (= backwards).
        Vector3 motion = -Vector3.Right.Cross(Vector3.Down);
        return (_visualTransform.Basis * motion).Normalized();
    }

    /// <summary>One-line diagnostic summary (latched into the scene log).</summary>
    public string Describe() {
        var text = new System.Text.StringBuilder();
        text.Append("groups=").Append(_groups.Count).Append(" nodes=").Append(NodeCount)
            .Append(" unmatchedWheels=").Append(UnmatchedWheelCount)
            .Append(" unknownGroups=").Append(UnknownGroupCount)
            .Append(" frames=").Append(Frames)
            .Append(" stepped=").Append(SteppedSeconds.ToString("0.00", CultureInfo.InvariantCulture))
            .Append("s maxOmega=").Append(MaxAngularVelocity.ToString("0.0", CultureInfo.InvariantCulture));
        foreach (WheelGroup group in _groups) {
            text.Append(" [").Append(group.Locator)
                .Append(" wheel=").Append(group.Wheel.Name)
                .Append(" meshes=").Append(group.Instances.Count)
                .Append(" r=").Append(group.Wheel.Radius.ToString("0.###", CultureInfo.InvariantCulture))
                .Append(" spin=").Append(group.SpinAngle.ToString("0.0", CultureInfo.InvariantCulture))
                .Append(']');
        }
        return text.ToString();
    }
}
