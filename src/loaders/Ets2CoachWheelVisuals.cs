using System;
using System.Collections.Generic;
using System.Globalization;
using BusDriver.Vehicle;
using Godot;

namespace BusDriver;

/// <summary>
/// Binds the ETS2 coach wheel meshes to the project's physics wheels by reparenting every chassis wheel
/// locator group (<c>wheel_a_0</c>, <c>wheel_b_2</c>, …) under the matching
/// <see cref="WheelController"/>'s <c>Visual</c> child. The wheel hierarchy — not a per-frame transform
/// writer — then provides steering, rolling and suspension travel.
/// <para>
/// <see cref="WheelController.UpdateVisual"/> already drives its <c>Visual</c> child with
/// <c>steer × roll</c> about the body axes plus a <c>(0, −SpringLength, 0)</c> offset. The ETS2 wheel model
/// lives in the coach model frame (+X right, +Z rear, forward = −Z) under a root that the rig rotates 180°
/// about Y, so the binder bakes each locator placement into a container transform relative to the
/// <c>Visual</c>'s nominal rest pose and clears the mesh-node transforms. From then on a wheel inherits the
/// exact transform chain the project's own bus wheels use — brake-dive compression included.
/// </para>
/// <para>
/// The binder keeps the locator→wheel pairing and the diagnostics the self-tests need (spin total, visible
/// steer angle, hub/contact error). It performs no per-frame work.
/// </para>
/// </summary>
public partial class Ets2CoachWheelVisuals : Node3D {
    /// <summary>One chassis wheel locator group with all its accessory meshes.</summary>
    sealed class WheelGroup {
        public string Locator = "";
        public WheelController Wheel = null!;
        public Node3D Container = null!;
        public readonly List<WheelInstance> Instances = new();
        /// <summary>Locator origin in the vehicle body frame (used for pairing only).</summary>
        public Vector3 Anchor;
        /// <summary>Original locator placement in the ETS2 model-root frame.</summary>
        public Transform3D Base;
        /// <summary>Axle direction in the body frame at rest (for the visible-steer measurement).</summary>
        public Vector3 RestAxleBody;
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

    /// <summary>ETS2 mesh nodes (tyre/rim/disc/hub/nuts) now parented under the physics wheels.</summary>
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
    /// Pairs every ETS2 chassis wheel locator group with the closest physics wheel and reparents the group
    /// under that wheel's <c>Visual</c>. Returns null when the loader produced no wheel instances.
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
        // share the locator transform and must move together).
        var groups = new Dictionary<string, WheelGroup>(StringComparer.Ordinal);
        var order = new List<WheelGroup>();
        foreach (Ets2WheelInstance instance in wheelInstances) {
            if (instance.Node == null || string.IsNullOrEmpty(instance.Locator)) {
                continue;
            }
            if (!groups.TryGetValue(instance.Locator, out WheelGroup? group)) {
                group = new WheelGroup {
                    Locator = instance.Locator,
                    Base = instance.Transform,
                    Anchor = _visualTransform * instance.Transform.Origin,
                };
                groups[instance.Locator] = group;
                order.Add(group);
            }
            group.Instances.Add(new WheelInstance(instance.Node, instance.Transform));
        }

        IReadOnlyList<WheelController> wheels = vehicle.GetWheels();
        var used = new bool[wheels.Count];
        if (order.Count == 0) {
            _warnings.Add("wheels: the loader produced no chassis wheel locator groups");
        }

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
            BindGroup(group);
            _groups.Add(group);
        }

        for (int i = 0; i < wheels.Count; i++) {
            if (!used[i]) {
                UnmatchedWheelCount++;
                _warnings.Add($"physics wheel '{wheels[i].Name}' has no chassis locator; it has no ETS2 mesh");
                // Keep the project's default cylinder out of the scene: the ETS2 body has no wheel there.
                wheels[i].ReplaceVisualMesh(new Node3D { Name = "RigidEts2Wheel" });
            }
        }
    }

    /// <summary>
    /// Reparents one locator group under <see cref="WheelGroup.Wheel"/>'s <c>Visual</c>. The container's
    /// local transform is the locator placement re-expressed relative to the <c>Visual</c> at nominal rest
    /// (<c>−RestSpringLength</c>), so the rest pose is unchanged and every later <c>Visual</c> update
    /// (steer, roll, spring travel) moves the tyres with the physics.
    /// </summary>
    void BindGroup(WheelGroup group) {
        float travel = Mathf.Max(group.Wheel.Preset?.SuspensionTravel ?? 0.3f, 1e-3f);
        group.RestSpringLength = travel * (1f - VehicleSpawnHelper.RestCompression);

        Transform3D bodyLocal = _visualTransform * group.Base;
        group.RestAxleBody = bodyLocal.Basis.X.Normalized();

        Transform3D visualRest = new(Transform3D.Identity.Basis,
            new Vector3(0f, -group.RestSpringLength, 0f));
        Transform3D containerLocal = (group.Wheel.Transform * visualRest).AffineInverse() * bodyLocal;

        var container = new Node3D { Name = group.Locator, Transform = containerLocal };
        group.Container = container;
        foreach (WheelInstance instance in group.Instances) {
            Node3D node = instance.Node;
            node.GetParent()?.RemoveChild(node);
            // The locator placement now lives in the container; the mesh node itself is authored at the
            // locator origin with an identity transform.
            node.Transform = Transform3D.Identity;
            container.AddChild(node);
        }

        // Hides the project's default cylinder and mounts the ETS2 group where WheelController.UpdateVisual
        // expects its wheel visual.
        group.Wheel.ReplaceVisualMesh(container);
    }

    /// <summary>Locator name of a group (for logging/tests).</summary>
    public string LocatorOf(int index) => _groups[index].Locator;

    /// <summary>
    /// True when the group container really sits under the physical wheel's <c>Visual</c> child, i.e. the
    /// engine hierarchy (not a per-frame writer) drives the tyres. Guards the reparenting contract.
    /// </summary>
    public bool IsBoundToWheelHierarchyOf(int index) {
        WheelGroup group = _groups[index];
        Node? visual = group.Container.GetParent();
        return visual != null && string.Equals(visual.Name.ToString(), "Visual", StringComparison.Ordinal)
                              && ReferenceEquals(visual.GetParent(), group.Wheel);
    }

    /// <summary>Accumulated roll angle of a group in radians (positive = rolling forward).</summary>
    public float SpinAngleOf(int index) =>
        Mathf.Wrap(_groups[index].Wheel.VisualSpinTotal, -Mathf.Tau, Mathf.Tau);

    /// <summary>Unwrapped accumulated roll angle in radians (positive = rolling forward; not mod 2π).</summary>
    public float SpinTotalOf(int index) => _groups[index].Wheel.VisualSpinTotal;

    /// <summary>Placement / current container basis of a group, for diagnostics.</summary>
    public string DebugOf(int index) {
        WheelGroup group = _groups[index];
        Basis rest = group.Base.Basis;
        Basis node = group.Container.Transform.Basis;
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
    public Vector3 RestAxleOf(int index) => _groups[index].Base.Basis.X.Normalized();

    /// <summary>Physics steering angle of the group's wheel in degrees.</summary>
    public float SteerAngleOf(int index) => _groups[index].Wheel.SteerAngle;

    /// <summary>Wheel radius in metres (from the physics preset).</summary>
    public float RadiusOf(int index) => _groups[index].Wheel.Radius;

    /// <summary>
    /// Suspension displacement currently applied to a group, metres: positive = spring compressed (hub lifted
    /// relative to the rest placement), negative = extended (hub lowered). Diagnostics/test hook; the actual
    /// offset is applied by <see cref="WheelController"/> to its <c>Visual</c> child.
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
        return group.Container.GlobalPosition.DistanceTo(hub);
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
    /// Only defined on a flat road-like contact (<see cref="IsFlatContactOf"/>; 0 otherwise). With the meshes
    /// under <c>WheelController.Visual</c> this is a structural check: it does not use the lift formula.
    /// </summary>
    public float GroundContactErrorOf(int index) {
        if (!IsFlatContactOf(index)) {
            return 0f;
        }
        WheelGroup group = _groups[index];
        Vector3 up = group.Wheel.GlobalTransform.Basis.Y.Normalized();
        Vector3 tyreBottom = group.Container.GlobalPosition - up * group.Wheel.Radius;
        return Mathf.Abs((tyreBottom - group.Wheel.Hit.Point).Dot(group.Wheel.Hit.Normal.Normalized()));
    }

    /// <summary>Diagnostics for <see cref="GroundContactErrorOf"/> (test logging only).</summary>
    public string ContactDetailOf(int index) {
        WheelGroup group = _groups[index];
        Vector3 up = group.Wheel.GlobalTransform.Basis.Y.Normalized();
        Vector3 hub = group.Wheel.GlobalPosition - up * group.Wheel.SpringLength;
        Vector3 bottom = group.Container.GlobalPosition - up * group.Wheel.Radius;
        return $"wheel={group.Wheel.Name} grounded={group.Wheel.IsGrounded} " +
               $"spring={group.Wheel.SpringLength:F3} radius={group.Wheel.Radius:F3} " +
               $"hub={hub} bottom={bottom} hit={group.Wheel.Hit.Point} " +
               $"normal={group.Wheel.Hit.Normal} up={up}";
    }

    /// <summary>Number of ETS2 mesh nodes in a group.</summary>
    public int NodeCountOf(int index) => _groups[index].Instances.Count;

    /// <summary>World position of a group's wheel centre (container origin), for camera framing / debug.</summary>
    public Vector3 NodeGlobalPositionOf(int index) => _groups[index].Container.GlobalPosition;

    /// <summary>
    /// Steering angle actually visible on the ETS2 mesh, in degrees, measured in the vehicle body frame
    /// relative to the wheel's rest placement. The wheel's lateral (axle) axis is used because the spin
    /// roll is about that axis and therefore leaves it untouched, so only steering moves it; the visual
    /// "steer by −SteerAngle" convention makes this value −SteerAngle.
    /// Positive = nose to the vehicle's left (+X).
    /// </summary>
    public float VisualSteerDegreesOf(int index) {
        WheelGroup group = _groups[index];
        Vector3 current = group.Wheel.GlobalTransform.Basis.Inverse() * group.Container.GlobalTransform.Basis.X;
        Vector3 rest = group.RestAxleBody;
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
    /// the container basis may flip the wheel model itself, which is why the offset is taken in the model frame,
    /// not in wheel-local coordinates). Rolling forward pushes that point backwards, so the test suite asserts
    /// a negative Z component in the body frame (model +Z = backwards).
    /// </summary>
    public Vector3 BottomMotionPerRadianOf(int index) {
        // WheelController rolls the Visual child by Basis(+X, spin) in the body frame; the coach model's X is
        // the body's −X, so a point at the model tyre bottom moves along −(X × down) = +Z in the model frame.
        Vector3 motion = -Vector3.Right.Cross(Vector3.Down);
        return (_visualTransform.Basis * motion).Normalized();
    }

    /// <summary>One-line diagnostic summary (latched into the scene log).</summary>
    public string Describe() {
        var text = new System.Text.StringBuilder();
        text.Append("groups=").Append(_groups.Count).Append(" nodes=").Append(NodeCount)
            .Append(" unmatchedWheels=").Append(UnmatchedWheelCount)
            .Append(" unknownGroups=").Append(UnknownGroupCount);
        foreach (WheelGroup group in _groups) {
            text.Append(" [").Append(group.Locator)
                .Append(" wheel=").Append(group.Wheel.Name)
                .Append(" meshes=").Append(group.Instances.Count)
                .Append(" r=").Append(group.Wheel.Radius.ToString("0.###", CultureInfo.InvariantCulture))
                .Append(" spin=").Append(SpinAngleOf(_groups.IndexOf(group)).ToString("0.0", CultureInfo.InvariantCulture))
                .Append(']');
        }
        return text.ToString();
    }
}
