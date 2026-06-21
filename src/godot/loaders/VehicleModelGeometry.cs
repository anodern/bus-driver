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
        LogBuildReport("model", modelReport);

        List<WheelMount> mounts = CollectWheelMounts(body);
        VehicleLoadLog.Info($"Wheel locators matched: {mounts.Count}");
        foreach (WheelMount m in mounts) {
            VehicleLoadLog.Info($"  {m.Name} pos=({m.Position.X:F2}, {m.Position.Y:F2}, {m.Position.Z:F2})");
        }

        AxleGeometry[] axles = ClusterMountsToAxles(mounts);
        VehicleLoadLog.Info($"Axles clustered: {axles.Length}");

        PmgMeshBuilder.BuildReport animatedReport = null;
        if (!string.IsNullOrWhiteSpace(animatedPmdPath)
            && !string.Equals(animatedPmdPath, modelPmdPath, StringComparison.OrdinalIgnoreCase)) {
            VehicleLoadLog.Section("PMG animated_model (doors etc.)");
            try {
                // Same PMG space as model; parent VisualBody already has Y π correction.
                Node3D animated = LoadVisual(animatedPmdPath, out animatedReport, applyYawCorrection: false);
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
            $"locatorNodes={modelReport?.LocatorNodes ?? 0}");

        return new LoadResult {
            BodyVisual = body,
            Axles = axles,
            MeshInstanceCount = meshCount,
            ModelReport = modelReport,
            AnimatedReport = animatedReport,
        };
    }

    public static Node3D LoadVisual(string pmdPath) => LoadVisual(pmdPath, out _);

    public static Node3D LoadVisual(string pmdPath, out PmgMeshBuilder.BuildReport report, bool applyYawCorrection = true) {
        // Match legacy VehicleLoader.gd: raw PMG coords + Y π on the visual root (no vertex flipZ).
        var root = PmgMeshBuilder.BuildWithReport(pmdPath, flipZ: false, out report);
        if (applyYawCorrection) {
            VehicleCoordinateFix.ApplyModelYawCorrection(root);
            VehicleLoadLog.Info($"Applied Y π correction on '{root.Name}'.");
        } else {
            VehicleLoadLog.Info($"Skipped Y π on '{root.Name}' (parent already corrected).");
        }
        return root;
    }

    static void LogBuildReport(string label, PmgMeshBuilder.BuildReport r) {
        if (r == null) {
            return;
        }
        VehicleLoadLog.Info(
            $"{label}: pmg groups={r.PmgGroupCount} pmgMeshes={r.PmgMeshCount} " +
            $"visual={r.VisualMeshInstances} coll={r.ColliderMeshes} locators={r.LocatorNodes}");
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
        public Vector3 Position;
        public bool IsFront;
    }

    static List<WheelMount> CollectWheelMounts(Node3D root) {
        var mounts = new List<WheelMount>();
        CollectWheelMountsRecursive(root, root, mounts);
        return mounts;
    }

    static void CollectWheelMountsRecursive(Node3D spaceRoot, Node node, List<WheelMount> output) {
        string nodeName = node.Name;
        if (node is Node3D n3 && WheelLocatorPattern.IsMatch(nodeName)) {
            output.Add(new WheelMount {
                Name = nodeName,
                Position = spaceRoot.ToLocal(n3.GlobalTransform.Origin),
                IsFront = nodeName.Contains("wheel_f", StringComparison.OrdinalIgnoreCase),
            });
        }
        foreach (Node child in node.GetChildren()) {
            CollectWheelMountsRecursive(spaceRoot, child, output);
        }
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
        WheelMount left = cluster[0];
        WheelMount right = cluster[0];
        foreach (WheelMount m in cluster) {
            if (m.Position.X < left.Position.X) {
                left = m;
            }
            if (m.Position.X > right.Position.X) {
                right = m;
            }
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
        };
    }

    public static float EstimateWheelRadius(string pmdPath) {
        try {
            PmdFile pmd = Cache.LoadPmd(pmdPath);
            if (pmd.pmgFile.meshCount == 0) {
                return 0.48f;
            }
            float maxExtent = 0f;
            foreach (PmgFile.Mesh mesh in pmd.pmgFile.meshes) {
                maxExtent = Mathf.Max(maxExtent, mesh.boundInfo.diagonalSize);
            }
            return Mathf.Clamp(maxExtent * 0.5f, 0.35f, 0.65f);
        } catch {
            return 0.48f;
        }
    }
}
