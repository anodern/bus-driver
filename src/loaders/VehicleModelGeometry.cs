using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using BusDriver.Core.fs;
using BusDriver.Vehicle;
using Godot;

namespace BusDriver;

/// <summary>
/// Loads the SII <c>model</c> PMD (body meshes + wheel locators). Optional
/// <c>animated_model</c> PMD (doors etc.) is attached as a child when present.
/// </summary>
public static class VehicleModelGeometry {
    static readonly Regex WheelLocatorPattern = new(
        @"^wheel_[a-z0-9]*_\d+$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public sealed class LoadResult {
        public Node3D BodyVisual;
        public AxleGeometry[] Axles = Array.Empty<AxleGeometry>();
        public int MeshInstanceCount;
        public PmgMeshBuilder.BuildReport ModelReport;
        public PmgMeshBuilder.BuildReport AnimatedReport;
    }

    public static LoadResult LoadBody(string modelPmdPath, string animatedPmdPath = null) {
        if (string.IsNullOrWhiteSpace(modelPmdPath)) {
            VehicleLoadLog.Warn("LoadBody: model path is empty.");
            return new LoadResult();
        }

        VehicleLoadLog.Section("PMG body model");
        Node3D body = LoadVisual(modelPmdPath, out PmgMeshBuilder.BuildReport modelReport);
        int hiddenAiGroups = HideAiOnlyGroups(body);
        LogBuildReport("model", modelReport);

        LogPmgWheelLocators(modelPmdPath);

        List<WheelMount> mounts = CollectWheelMounts(body);
        VehicleLoadLog.Section("Wheel locators (model → vehicle, Y π via ModelPointToVehicle)");
        VehicleLoadLog.Info($"Matched: {mounts.Count}");
        foreach (WheelMount m in mounts) {
            VehicleLoadLog.Info(
                $"  {m.Name}: modelRoot=({m.ModelRootPosition.X:F3},{m.ModelRootPosition.Y:F3},{m.ModelRootPosition.Z:F3}) " +
                $"vehicle=({m.Position.X:F3},{m.Position.Y:F3},{m.Position.Z:F3}) path={m.NodePath}");
            LogWheelMountRotation(m);
        }

        AxleGeometry[] axles = ClusterMountsToAxles(mounts);
        VehicleLoadLog.Info($"Axles clustered (pre-attach estimate): {axles.Length}");

        PmgMeshBuilder.BuildReport animatedReport = null;
        if (!string.IsNullOrWhiteSpace(animatedPmdPath)
            && !string.Equals(animatedPmdPath, modelPmdPath, StringComparison.OrdinalIgnoreCase)) {
            VehicleLoadLog.Section("PMG animated_model (doors etc.)");
            try {
                // Same PMG space as model; parent VisualBody already has Y π correction.
                // The animated model MUST be built bone-aware: a .pma animation drives PmaRig bone
                // nodes, so the door meshes have to hang from those bones (PmgMeshBuilder splits the
                // mesh per bone) or the animation moves an empty rig and nothing visibly opens.
                PmgBoneTable bones = TryLoadBones(animatedPmdPath);
                VehicleLoadLog.Info(
                    $"animated_model bones: {(bones != null ? bones.Count : 0)} (PmaRig rig required for .pma)");
                Node3D animated = LoadVisual(animatedPmdPath, out animatedReport, applyYawCorrection: false, bones);
                LogBuildReport("animated_model", animatedReport);
                animated.Name = "AnimatedParts";
                body.AddChild(animated);
                VehicleLoadLog.Info("AnimatedParts attached under VisualBody (inherits body Y π).");
            } catch (Exception e) {
                VehicleLoadLog.Warn($"animated_model failed ({animatedPmdPath}): {e.Message}");
            }
        }

        int meshCount = CountMeshInstances(body);
        VehicleLoadLog.Info(
            $"BodyVisual summary: MeshInstance3D={meshCount}, " +
            $"modelVisual={modelReport?.VisualMeshInstances ?? 0}, " +
            $"locatorNodes={modelReport?.LocatorNodes ?? 0}, " +
            $"aiOnlyGroupsHidden={hiddenAiGroups}");

        return new LoadResult {
            BodyVisual = body,
            Axles = axles,
            MeshInstanceCount = meshCount,
            ModelReport = modelReport,
            AnimatedReport = animatedReport,
        };
    }

    /// <summary>
    /// PMD group that holds the simplified AI-traffic variant of the body (painted side panels
    /// with closed doors). A driveable (player) vehicle must not render it: the
    /// <c>animated_model</c> doors fill those openings, and drawing both leaves a second, static
    /// closed door standing next to the animated one (reported in-game 2026-10-23).
    /// </summary>
    const string AiTrafficGroupName = "traffic";

    /// <summary>Hides the AI-only top-level visual groups; returns how many were hidden.</summary>
    static int HideAiOnlyGroups(Node3D root) {
        int hidden = 0;
        foreach (Node child in root.GetChildren()) {
            if (child is not Node3D node) {
                continue;
            }
            if (string.Equals(child.Name, AiTrafficGroupName, StringComparison.OrdinalIgnoreCase)) {
                node.Visible = false;
                hidden++;
            }
        }
        if (hidden > 0) {
            VehicleLoadLog.Info($"AI-only visual groups hidden: {hidden} ('{AiTrafficGroupName}')");
        }
        return hidden;
    }

    public static Node3D LoadVisual(string pmdPath) => LoadVisual(pmdPath, out _);

    public static Node3D LoadVisual(string pmdPath, out PmgMeshBuilder.BuildReport report, bool applyYawCorrection = true, PmgBoneTable bones = null) {
        // Match legacy VehicleLoader.gd: raw PMG coords + Y π on the visual root (no vertex flipZ).
        // With a bone table the mesh is split per bone under a PmaRig so a .pma animation drives it.
        var root = bones != null && bones.Count > 0
            ? PmgMeshBuilder.BuildWithReport(pmdPath, flipZ: false, bones, out report)
            : PmgMeshBuilder.BuildWithReport(pmdPath, flipZ: false, out report);
        if (applyYawCorrection) {
            VehicleCoordinateFix.ApplyModelYawCorrection(root);
            VehicleLoadLog.Info($"Applied Y π correction on '{root.Name}'.");
        } else {
            VehicleLoadLog.Info($"Skipped Y π on '{root.Name}' (parent already corrected).");
        }
        return root;
    }

    /// <summary>PMG bone table for a PMD path, or null when the sibling .pmg is absent/unreadable.</summary>
    static PmgBoneTable TryLoadBones(string pmdPath) {
        string pmgPath = pmdPath.EndsWith(".pmd", StringComparison.OrdinalIgnoreCase)
            ? pmdPath[..^4] + ".pmg"
            : pmdPath + ".pmg";
        try {
            PmgBoneTable bones = PmgBoneTable.Load(pmgPath);
            if (bones.Count <= 0) {
                VehicleLoadLog.Warn($"animated_model bone table '{pmgPath}' has no bones.");
                return null;
            }
            return bones;
        } catch (Exception e) {
            VehicleLoadLog.Warn($"animated_model bone table '{pmgPath}' failed: {e.Message}");
            return null;
        }
    }

    static void LogBuildReport(string label, PmgMeshBuilder.BuildReport r) {
        if (r == null) {
            return;
        }
        VehicleLoadLog.Info(
            $"{label}: pmg groups={r.PmgGroupCount} pmgMeshes={r.PmgMeshCount} " +
            $"visual={r.VisualMeshInstances} coll={r.ColliderMeshes} locators={r.LocatorNodes} " +
            $"bones={r.PmgBoneCount} skinned={r.SkinnedMeshes} rigInstances={r.SkinnedRigidEquivalentInstances}");
        VehicleLoadLog.Info(
            $"{label}: mat applied={r.MaterialsApplied} missing={r.MaterialsMissing} " +
            $"errors={r.MaterialErrors} meshErrors={r.MeshBuildErrors}");
        foreach (string line in r.Groups) {
            VehicleLoadLog.Info($"  group {line}");
        }
    }

    static int CountMeshInstances(Node node) {
        int count = node is MeshInstance3D ? 1 : 0;
        foreach (Node child in node.GetChildren()) {
            count += CountMeshInstances(child);
        }
        return count;
    }

    sealed class WheelMount {
        public string Name = "";
        public string NodePath = "";
        public Vector3 ModelRootPosition;
        public Vector3 GlobalPosition;
        public Vector3 Position;
        public Quaternion Rotation = Quaternion.Identity;
        public Vector3 EulerDegrees;
        public bool HasRotation;
        public bool IsFront;
    }

    public static void LogWheelLocatorRotation(string label, Node3D node) {
        if (node == null) {
            VehicleLoadLog.Info($"  {label}: (null)");
            return;
        }
        FillRotationFields(node, out Quaternion q, out Vector3 euler, out bool hasRot);
        VehicleLoadLog.Info(
            $"  {label}: quat=({q.X:F4},{q.Y:F4},{q.Z:F4},{q.W:F4}) " +
            $"euler=({euler.X:F1},{euler.Y:F1},{euler.Z:F1})° hasRotation={hasRot}");
    }

    static void FillRotationFields(Node3D node, out Quaternion q, out Vector3 eulerDeg, out bool hasRotation) {
        q = node.Quaternion;
        eulerDeg = node.RotationDegrees;
        hasRotation = HasNonIdentityRotation(q);
    }

    static bool HasNonIdentityRotation(Quaternion q) {
        const float eps = 0.02f;
        return Mathf.Abs(q.X) > eps || Mathf.Abs(q.Y) > eps || Mathf.Abs(q.Z) > eps || Mathf.Abs(q.W - 1f) > eps;
    }

    static bool HasNonIdentityRotation(float x, float y, float z, float w) {
        return HasNonIdentityRotation(new Quaternion(x, y, z, w));
    }

    static void LogWheelMountRotation(WheelMount m) {
        VehicleLoadLog.Info(
            $"    rot quat=({m.Rotation.X:F4},{m.Rotation.Y:F4},{m.Rotation.Z:F4},{m.Rotation.W:F4}) " +
            $"euler=({m.EulerDegrees.X:F1},{m.EulerDegrees.Y:F1},{m.EulerDegrees.Z:F1})° hasRotation={m.HasRotation}");
    }

    static void LogPmgWheelLocators(string pmdPath) {
        try {
            PmdFile pmd = Cache.LoadPmd(pmdPath);
            VehicleLoadLog.Section("Wheel locators (PMG file raw — position used for align, rot is mount frame)");
            foreach (PmgFile.Locator loc in pmd.pmgFile.locators) {
                if (!WheelLocatorPattern.IsMatch(loc.name.Text)) {
                    continue;
                }
                var r = loc.rotation;
                bool hasRot = HasNonIdentityRotation(r.x, r.y, r.z, r.w);
                VehicleLoadLog.Info(
                    $"  {loc.name.Text}: pos=({loc.position.x:F3},{loc.position.y:F3},{loc.position.z:F3}) " +
                    $"quat=({r.x:F4},{r.y:F4},{r.z:F4},{r.w:F4}) hasRotation={hasRot}");
            }
        } catch (Exception e) {
            VehicleLoadLog.Warn($"PMG wheel locator dump failed: {e.Message}");
        }
    }

    static List<WheelMount> CollectWheelMounts(Node3D root) {
        var mounts = new List<WheelMount>();
        CollectWheelMountsRecursive(root, root, mounts);
        return mounts;
    }

    static void CollectWheelMountsRecursive(Node3D modelRoot, Node node, List<WheelMount> output) {
        string nodeName = node.Name;
        if (node is Node3D n3 && WheelLocatorPattern.IsMatch(nodeName)) {
            Vector3 modelLocal = TransformUnderModelRoot(modelRoot, n3).Origin;
            FillRotationFields(n3, out Quaternion q, out Vector3 euler, out bool hasRot);
            output.Add(new WheelMount {
                Name = nodeName,
                NodePath = BuildNodePath(n3, modelRoot),
                ModelRootPosition = modelLocal,
                Position = VehicleCoordinateFix.ModelPointToVehicle(modelLocal),
                Rotation = q,
                EulerDegrees = euler,
                HasRotation = hasRot,
                IsFront = nodeName.Contains("wheel_f", StringComparison.OrdinalIgnoreCase),
            });
        }
        foreach (Node child in node.GetChildren()) {
            CollectWheelMountsRecursive(modelRoot, child, output);
        }
    }

    static void CollectWheelMountsFromScene(VehicleController vehicle, Node node, List<WheelMount> output) {
        Node3D visualRoot = vehicle.GetNode<Node3D>("VisualBody");
        string nodeName = node.Name;
        if (node is Node3D n3 && WheelLocatorPattern.IsMatch(nodeName)) {
            Vector3 global = n3.GlobalTransform.Origin;
            FillRotationFields(n3, out Quaternion q, out Vector3 euler, out bool hasRot);
            output.Add(new WheelMount {
                Name = nodeName,
                NodePath = BuildNodePath(n3, visualRoot),
                GlobalPosition = global,
                Position = vehicle.ToLocal(global),
                Rotation = q,
                EulerDegrees = euler,
                HasRotation = hasRot,
                IsFront = nodeName.Contains("wheel_f", StringComparison.OrdinalIgnoreCase),
            });
        }
        foreach (Node child in node.GetChildren()) {
            CollectWheelMountsFromScene(vehicle, child, output);
        }
    }

    /// <summary>Transform under model root, excluding the root's Y π rotation.</summary>
    static Transform3D TransformUnderModelRoot(Node3D modelRoot, Node3D node) {
        if (node == modelRoot) {
            return Transform3D.Identity;
        }
        if (node.GetParent() is Node3D parent) {
            return TransformUnderModelRoot(modelRoot, parent) * node.Transform;
        }
        return node.Transform;
    }

    static string BuildNodePath(Node3D node, Node3D stopAt) {
        var parts = new List<string>();
        for (Node? n = node; n != null && n != stopAt; n = n.GetParent()) {
            parts.Add(n.Name);
        }
        parts.Reverse();
        return string.Join("/", parts);
    }

    static AxleGeometry[] ClusterMountsToAxles(List<WheelMount> mounts) {
        if (mounts.Count == 0) {
            return Array.Empty<AxleGeometry>();
        }

        const float clusterTolerance = 0.35f;
        var sorted = new List<WheelMount>(mounts);
        sorted.Sort((a, b) => b.Position.Z.CompareTo(a.Position.Z));

        var axles = new List<AxleGeometry>();
        var currentCluster = new List<WheelMount> { sorted[0] };

        for (int i = 1; i < sorted.Count; i++) {
            if (Mathf.Abs(sorted[i].Position.Z - currentCluster[0].Position.Z) <= clusterTolerance) {
                currentCluster.Add(sorted[i]);
            } else {
                axles.Add(BuildAxleFromCluster(currentCluster, axles.Count));
                currentCluster = new List<WheelMount> { sorted[i] };
            }
        }
        axles.Add(BuildAxleFromCluster(currentCluster, axles.Count));

        for (int i = 0; i < axles.Count; i++) {
            axles[i].IsSteering = i == 0;
            axles[i].IsPowered = i > 0 || axles.Count == 1;
        }

        return axles.ToArray();
    }

    static AxleGeometry BuildAxleFromCluster(List<WheelMount> cluster, int index) {
        WheelMount left = null;
        WheelMount right = null;
        foreach (WheelMount m in cluster) {
            if (IsScsLeftWheelLocator(m.Name)) {
                left = m;
            } else if (IsScsRightWheelLocator(m.Name)) {
                right = m;
            }
        }

        if (left == null || right == null) {
            left = cluster[0];
            right = cluster[0];
            foreach (WheelMount m in cluster) {
                if (m.Position.X < left.Position.X) {
                    left = m;
                }
                if (m.Position.X > right.Position.X) {
                    right = m;
                }
            }
            if (left == right && cluster.Count >= 2) {
                left = cluster[0];
                right = cluster[1];
            }
            VehicleLoadLog.Warn(
                $"Axle cluster {index}: no _0/_1 locators; fell back to X sort " +
                $"(L={left.Name}, R={right.Name})");
        }

        float track = Mathf.Abs(right.Position.X - left.Position.X);
        if (track < 0.5f && cluster.Count == 1) {
            track = 2.0f;
        }

        return new AxleGeometry {
            Name = index == 0 ? "Front" : index == 1 ? "Rear" : $"Axle{index + 1}",
            PositionZ = (left.Position.Z + right.Position.Z) * 0.5f,
            MountHeight = (left.Position.Y + right.Position.Y) * 0.5f,
            TrackWidth = track,
            IsSteering = cluster.Exists(m => m.IsFront) || index == 0,
            IsPowered = !cluster.Exists(m => m.IsFront) && index > 0,
            LeftPosition = left.Position,
            RightPosition = right.Position,
            LeftLocatorName = left.Name,
            RightLocatorName = right.Name,
        };
    }

    /// <summary>SCS PMG naming: <c>wheel_*_0</c> = left, <c>wheel_*_1</c> = right (see legacy VehicleLoader.gd).</summary>
    public static bool IsScsLeftWheelLocator(string locatorName) =>
        locatorName.EndsWith("_0", StringComparison.Ordinal);

    public static bool IsScsRightWheelLocator(string locatorName) =>
        locatorName.EndsWith("_1", StringComparison.Ordinal);

    public static Node3D FindWheelLocator(Node root, string locatorName) {
        if (root.Name == locatorName && root is Node3D n3) {
            return n3;
        }
        foreach (Node child in root.GetChildren()) {
            Node3D found = FindWheelLocator(child, locatorName);
            if (found != null) {
                return found;
            }
        }
        return null;
    }

    /// <summary>Locator basis expressed in <see cref="WheelController"/> local space (rotation only).</summary>
    public static Basis GetLocatorBasisInWheelSpace(WheelController wheel, Node3D locator) {
        Transform3D locInWheel = wheel.GlobalTransform.AffineInverse() * locator.GlobalTransform;
        return locInWheel.Basis;
    }

    /// <summary>
    /// Reads wheel locators after VisualBody is on the vehicle (legacy GDScript: global_transform → body local).
    /// </summary>
    public static AxleGeometry[] CollectAxlesInVehicleSpace(VehicleController vehicle) {
        Node3D visual = vehicle.GetNodeOrNull<Node3D>("VisualBody");
        if (visual == null) {
            VehicleLoadLog.Warn("CollectAxlesInVehicleSpace: VisualBody missing.");
            return Array.Empty<AxleGeometry>();
        }

        var mounts = new List<WheelMount>();
        CollectWheelMountsFromScene(vehicle, visual, mounts);

        VehicleLoadLog.Section("Wheel locators (scene GlobalTransform → vehicle)");
        VehicleLoadLog.Info($"Matched: {mounts.Count}");
        foreach (WheelMount m in mounts) {
            VehicleLoadLog.Info(
                $"  {m.Name}: vehicle=({m.Position.X:F3},{m.Position.Y:F3},{m.Position.Z:F3}) " +
                $"path={m.NodePath}");
            LogWheelMountRotation(m);
        }

        return ClusterMountsToAxles(mounts);
    }

    public static float EstimateWheelRadius(string pmdPath) {
        return EstimateWheelRadius(pmdPath, 0.48f);
    }

    /// <summary>Estimates rolling radius from a built Godot wheel visual; returns fallback on failure.</summary>
    public static float EstimateWheelRadius(string pmdPath, float fallback) {
        return VehicleWheelVisualBuilder.EstimateRollingRadiusFromPmd(pmdPath, fallback);
    }

    /// <summary>
    /// Resolves wheel radius: SII <c>wheel_radius</c> when &gt; 0, otherwise visual mesh AABB.
    /// </summary>
    public static float ResolveWheelRadius(float siiRadius, string pmdPath, float fallback, string label) {
        if (siiRadius > 0f) {
            float clamped = Mathf.Clamp(siiRadius, 0.2f, 1.2f);
            VehicleLoadLog.Info($"Wheel radius ({label}) from SII wheel_radius: {clamped:F3} m");
            return clamped;
        }
        return EstimateWheelRadiusWithLog(pmdPath, fallback, label);
    }

    static float EstimateWheelRadiusWithLog(string pmdPath, float fallback, string label) {
        if (string.IsNullOrWhiteSpace(pmdPath)) {
            VehicleLoadLog.Warn($"Wheel radius ({label}): no SII value and model path empty, using {fallback:F3} m");
            return fallback;
        }
        try {
            Node3D visual = VehicleWheelVisualBuilder.BuildWheelVisual(pmdPath, isLeftSide: true, out PmgMeshBuilder.BuildReport report);
            try {
                if (report.VisualMeshInstances == 0) {
                    VehicleLoadLog.Warn(
                        $"Wheel radius ({label}): no visual meshes in '{pmdPath}', using {fallback:F3} m");
                    return fallback;
                }
                if (!VehicleWheelVisualBuilder.TryComputeMeshAabbInRootSpace(visual, out Aabb aabb)) {
                    VehicleLoadLog.Warn(
                        $"Wheel radius ({label}): empty visual AABB for '{pmdPath}', using {fallback:F3} m");
                    return fallback;
                }
                float r = VehicleWheelVisualBuilder.EstimateRollingRadiusFromVisual(visual);
                if (r <= 0f) {
                    VehicleLoadLog.Warn($"Wheel radius ({label}): invalid visual measure, using {fallback:F3} m");
                    return fallback;
                }
                Vector3 size = aabb.Size;
                VehicleLoadLog.Info(
                    $"Wheel radius ({label}) from visual AABB '{pmdPath}': {r:F3} m " +
                    $"(bounds {size.X:F3}×{size.Y:F3}×{size.Z:F3})");
                return r;
            } finally {
                visual.Free();
            }
        } catch (Exception e) {
            VehicleLoadLog.Warn($"Wheel radius ({label}) visual estimate failed ({pmdPath}): {e.Message}, using {fallback:F3} m");
            return fallback;
        }
    }
}
