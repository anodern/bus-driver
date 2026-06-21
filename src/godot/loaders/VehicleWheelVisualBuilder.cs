using BusDriver.Vehicle;
using Godot;

namespace BusDriver;

/// <summary>Builds PMG wheel visuals for attachment to <see cref="WheelController"/>.</summary>
public static class VehicleWheelVisualBuilder {
    public static Node3D BuildWheelVisual(string pmdPath, bool isLeftSide) =>
        BuildWheelVisual(pmdPath, isLeftSide, out _);

    /// <summary>
    /// Raw PMG wheel mesh. Body wheel locators carry mount-frame rotation (often Y ±90°) which must
    /// not be applied here — see legacy <c>VehicleLoader.gd</c> (position only, mirror right with Y π).
    /// </summary>
    public static Node3D BuildWheelVisual(string pmdPath, bool isLeftSide, out PmgMeshBuilder.BuildReport report) {
        var root = PmgMeshBuilder.BuildWithReport(pmdPath, flipZ: false, out report);
        if (!isLeftSide) {
            VehicleCoordinateFix.ApplyModelYawCorrection(root);
        }
        return root;
    }

    /// <summary>
    /// Builds a temporary wheel visual and measures rolling radius from merged mesh AABBs.
    /// </summary>
    public static float EstimateRollingRadiusFromPmd(string pmdPath, float fallback) {
        if (string.IsNullOrWhiteSpace(pmdPath)) {
            return fallback;
        }

        Node3D visual = null;
        try {
            visual = BuildWheelVisual(pmdPath, isLeftSide: true, out PmgMeshBuilder.BuildReport report);
            if (report.VisualMeshInstances == 0) {
                return fallback;
            }
            float radius = EstimateRollingRadiusFromVisual(visual);
            return radius > 0f ? radius : fallback;
        } catch {
            return fallback;
        } finally {
            visual?.Free();
        }
    }

    /// <summary>
    /// Rolling radius from the visual root's merged <see cref="MeshInstance3D"/> bounds.
    /// Assumes the shortest AABB axis is tire width (axle); the other two span the tyre diameter.
    /// </summary>
    public static float EstimateRollingRadiusFromVisual(Node3D visualRoot) {
        if (visualRoot == null || !TryComputeMeshAabbInRootSpace(visualRoot, out Aabb aabb)) {
            return 0f;
        }
        return RadiusFromWheelAabb(aabb);
    }

    /// <summary>Also returns tyre width (shortest AABB axis) when meshes are present.</summary>
    public static bool TryMeasureVisualWheel(Node3D visualRoot, out float radius, out float width) {
        radius = 0f;
        width = 0f;
        if (!TryComputeMeshAabbInRootSpace(visualRoot, out Aabb aabb)) {
            return false;
        }
        radius = RadiusFromWheelAabb(aabb);
        width = WidthFromWheelAabb(aabb);
        return radius > 0f;
    }

    public static bool TryComputeMeshAabbInRootSpace(Node3D root, out Aabb aabb) {
        aabb = default;
        bool found = false;
        AccumulateMeshAabb(root, Transform3D.Identity, ref aabb, ref found);
        return found;
    }

    static void AccumulateMeshAabb(Node3D node, Transform3D parentToRoot, ref Aabb aabb, ref bool found) {
        Transform3D toRoot = parentToRoot * node.Transform;

        if (node is MeshInstance3D meshInstance && meshInstance.Mesh != null) {
            Aabb transformed = TransformAabb(meshInstance.GetAabb(), toRoot);
            aabb = found ? aabb.Merge(transformed) : transformed;
            found = true;
        }

        foreach (Node child in node.GetChildren()) {
            if (child is Node3D child3D) {
                AccumulateMeshAabb(child3D, toRoot, ref aabb, ref found);
            }
        }
    }

    static Aabb TransformAabb(Aabb local, Transform3D transform) {
        Vector3 min = local.Position;
        Vector3 max = local.Position + local.Size;
        Aabb merged = new Aabb(transform * min, Vector3.Zero);
        merged = merged.Expand(transform * max);
        merged = merged.Expand(transform * new Vector3(min.X, min.Y, max.Z));
        merged = merged.Expand(transform * new Vector3(min.X, max.Y, min.Z));
        merged = merged.Expand(transform * new Vector3(min.X, max.Y, max.Z));
        merged = merged.Expand(transform * new Vector3(max.X, min.Y, min.Z));
        merged = merged.Expand(transform * new Vector3(max.X, min.Y, max.Z));
        merged = merged.Expand(transform * new Vector3(max.X, max.Y, min.Z));
        return merged;
    }

    static float RadiusFromWheelAabb(Aabb aabb) {
        float ax = aabb.Size.X;
        float ay = aabb.Size.Y;
        float az = aabb.Size.Z;
        float min = Mathf.Min(ax, Mathf.Min(ay, az));
        float max = Mathf.Max(ax, Mathf.Max(ay, az));
        float mid = ax + ay + az - min - max;
        float diameter = Mathf.Max(mid, max);
        return Mathf.Clamp(diameter * 0.5f, 0.25f, 1.0f);
    }

    static float WidthFromWheelAabb(Aabb aabb) {
        float ax = aabb.Size.X;
        float ay = aabb.Size.Y;
        float az = aabb.Size.Z;
        return Mathf.Max(Mathf.Min(ax, Mathf.Min(ay, az)), 0.1f);
    }
}
