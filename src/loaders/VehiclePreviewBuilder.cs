using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.fs.units;
using BusDriver.Core.Vehicle.Catalog;
using BusDriver.Vehicle;
using Godot;

namespace BusDriver;

/// <summary>Visual-only preview model plus measured bounds; no physics, audio, colliders or world registration.</summary>
public sealed class VehiclePreviewBuildResult {
    /// <summary>Root of the composed visual; null when the build failed.</summary>
    public Node3D? Root;

    public int MeshInstances;

    public int Triangles;

    public Aabb Bounds;

    public bool HasBounds;

    /// <summary>Fatal error (no model could be composed).</summary>
    public string Error = "";

    /// <summary>Non-fatal warnings (missing wheel locator, skipped accessory, …).</summary>
    public List<string> Warnings { get; } = new();

    public bool Ok => Root != null;
}

/// <summary>
/// Builds the visual model used by the vehicle-selection preview.
///
/// <para>It deliberately reuses only the visual stages of the driving loaders:
/// <see cref="VehicleModelGeometry"/> + <see cref="VehicleWheelVisualBuilder"/> for Bus Driver SII
/// vehicles, and <see cref="Ets2BusVehicleLoader"/> with collisions, interior, wiper animation and
/// PMA playback disabled for ETS2 coaches. It never creates a <c>VehicleController</c>, never attaches
/// audio, never registers the model with the world/chunk manager and never touches the gameplay
/// camera, so browsing cannot spawn, move or interrupt the driven vehicle.</para>
///
/// <para>Orientation follows the existing adaptation: Bus Driver models already carry the visual
/// root's Y-π correction (project +Z = front), while ETS2 models are +Z = rear and get a 180° yaw on
/// the preview pivot. Materials/textures resolve through the VFS exactly like the driving loaders.</para>
/// </summary>
public static class VehiclePreviewBuilder {
    /// <summary>Builds the preview for a catalog id (<c>vehicle/driveable/x.sii</c> or <c>ets2:…</c>).</summary>
    public static VehiclePreviewBuildResult Build(string entryId) {
        var result = new VehiclePreviewBuildResult();
        string id = (entryId ?? "").Trim();
        if (id.Length == 0) {
            result.Error = "no vehicle selected";
            return result;
        }

        try {
            if (Ets2CoachCatalog.IsEntry(id)) {
                BuildEts2(id, result);
            } else {
                BuildBusDriver(id, result);
            }
        } catch (Exception e) {
            result.Error = $"{e.GetType().Name}: {e.Message}";
            if (result.Root != null) {
                result.Root.QueueFree();
                result.Root = null;
            }
        }

        if (result.Root != null) {
            Measure(result.Root, result);
        }
        return result;
    }

    static void BuildBusDriver(string id, VehiclePreviewBuildResult result) {
        string path = GamePaths.NormalizeRelativePath(id);
        DriveableVehicleData? data = VehicleLoader.ParseDriveableVehicle("/" + path);
        if (data == null) {
            result.Error = $"no driveable_vehicle_data in '/{path}'";
            return;
        }
        if (string.IsNullOrWhiteSpace(data.model)) {
            result.Error = "the vehicle declares no body model";
            return;
        }

        // Animated doors are intentionally skipped: the preview is a static exterior frame and the
        // animated PMD costs triangles/bones that M4's live model can enable later.
        VehicleModelGeometry.LoadResult geometry = VehicleModelGeometry.LoadBody(data.model, null);
        if (geometry.BodyVisual == null || geometry.MeshInstanceCount == 0) {
            result.Error = $"body model '/{data.model}' produced no visible mesh";
            return;
        }

        Node3D root = geometry.BodyVisual;
        root.Name = "PreviewBody";
        result.Root = root;

        AttachWheels(root, geometry.Axles, data, result);

        if (geometry.ModelReport != null && geometry.ModelReport.MaterialsMissing > 0) {
            result.Warnings.Add($"{geometry.ModelReport.MaterialsMissing} material(s) missing");
        }
    }

    static void AttachWheels(Node3D body, AxleGeometry[] axles, DriveableVehicleData data,
        VehiclePreviewBuildResult result) {
        if (axles == null || axles.Length == 0) {
            result.Warnings.Add("no wheel locators; wheels are not previewed");
            return;
        }
        int attached = 0;
        for (int i = 0; i < axles.Length; i++) {
            string pmd = i == 0 ? data.fwheelModel : data.rwheelModel;
            if (string.IsNullOrWhiteSpace(pmd) && i == 0) {
                pmd = data.rwheelModel;
            }
            if (string.IsNullOrWhiteSpace(pmd)) {
                continue;
            }
            string[] locators = { axles[i].LeftLocatorName, axles[i].RightLocatorName };
            foreach (string locatorName in locators) {
                if (string.IsNullOrWhiteSpace(locatorName)) {
                    continue;
                }
                Node3D? locator = VehicleModelGeometry.FindWheelLocator(body, locatorName);
                if (locator == null) {
                    result.Warnings.Add($"wheel locator '{locatorName}' not found");
                    continue;
                }
                try {
                    bool left = VehicleModelGeometry.IsScsLeftWheelLocator(locatorName);
                    Node3D wheel = VehicleWheelVisualBuilder.BuildWheelVisual(pmd, left);
                    wheel.Name = "PreviewWheel_" + locatorName;
                    locator.AddChild(wheel);
                    attached++;
                } catch (Exception e) {
                    result.Warnings.Add($"wheel '{locatorName}' failed: {e.Message}");
                }
            }
        }
        if (attached == 0) {
            result.Warnings.Add("no wheel visuals attached");
        }
    }

    static void BuildEts2(string id, VehiclePreviewBuildResult result) {
        string path = Ets2CoachCatalog.DefinitionPath(id);
        if (path.Length == 0) {
            result.Error = "invalid ETS2 catalog entry";
            return;
        }
        var options = new Ets2BusLoadOptions {
            IncludeChassis = true,
            IncludeCabin = true,
            IncludeInterior = false,
            IncludeDoors = true,
            IncludeWiper = false,
            IncludeWheels = true,
            IncludeCollisions = false,
            IncludeAddons = true,
            IncludeWindows = true,
            Animation = "",
            AnimationPhase = -1f,
            UseWheelLocatorRotation = false,
        };
        Ets2BusVehicle vehicle = Ets2BusVehicleLoader.Load(GamePaths.Vfs, "/" + path, options);
        if (vehicle.Root == null) {
            result.Error = vehicle.Errors.Count > 0 ? vehicle.Errors[0] : "ETS2 visual loader produced no root";
            return;
        }
        var pivot = new Node3D { Name = "PreviewEts2Pivot" };
        // ETS2 models are +Z rear; rotate the preview so its front matches the project's +Z front.
        pivot.Rotation = new Vector3(0f, Mathf.Pi, 0f);
        pivot.AddChild(vehicle.Root);
        vehicle.Root.Name = "PreviewBody";
        result.Root = pivot;

        foreach (string warning in vehicle.Warnings) {
            result.Warnings.Add(warning);
        }
        if (vehicle.MeshInstances == 0) {
            result.Error = "ETS2 model produced no visible mesh";
        }
    }

    static void Measure(Node3D root, VehiclePreviewBuildResult result) {
        Aabb bounds = default;
        bool found = false;
        int meshes = 0;
        int triangles = 0;
        Accumulate(root, Transform3D.Identity, ref bounds, ref found, ref meshes, ref triangles);
        result.Bounds = bounds;
        result.HasBounds = found;
        result.MeshInstances = meshes;
        result.Triangles = triangles;
        if (!found) {
            result.Error = "preview model has no mesh instances";
        }
    }

    static void Accumulate(Node3D node, Transform3D parent, ref Aabb bounds, ref bool found,
        ref int meshes, ref int triangles) {
        Transform3D transform = parent * node.Transform;
        if (node is MeshInstance3D meshInstance && meshInstance.Mesh != null) {
            meshes++;
            try {
                triangles += meshInstance.Mesh.GetFaces().Length / 3;
            } catch (Exception) {
                // Non-ArrayMesh/primitive surfaces without face arrays do not affect framing.
            }
            Aabb local = meshInstance.GetAabb();
            Aabb world = TransformAabb(local, transform);
            bounds = found ? bounds.Merge(world) : world;
            found = true;
        }
        foreach (Node child in node.GetChildren()) {
            if (child is Node3D child3D) {
                Accumulate(child3D, transform, ref bounds, ref found, ref meshes, ref triangles);
            }
        }
    }

    static Aabb TransformAabb(Aabb local, Transform3D transform) {
        Vector3 min = local.Position;
        Vector3 max = local.Position + local.Size;
        Aabb merged = new(transform * min, Vector3.Zero);
        merged = merged.Expand(transform * max);
        merged = merged.Expand(transform * new Vector3(min.X, min.Y, max.Z));
        merged = merged.Expand(transform * new Vector3(min.X, max.Y, min.Z));
        merged = merged.Expand(transform * new Vector3(min.X, max.Y, max.Z));
        merged = merged.Expand(transform * new Vector3(max.X, min.Y, min.Z));
        merged = merged.Expand(transform * new Vector3(max.X, min.Y, max.Z));
        merged = merged.Expand(transform * new Vector3(max.X, max.Y, min.Z));
        return merged;
    }
}
