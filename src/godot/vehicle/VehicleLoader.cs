using System;
using BusDriver;
using BusDriver.Core.fs;
using BusDriver.Core.fs.units;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Dynamically loads a vehicle from SII <c>driveable_vehicle_data</c>: PMG body, PMC collider,
/// wheel visuals, and physics preset merged into a <see cref="VehicleController"/>.
/// </summary>
public static class VehicleLoader {
    public static VehicleController LoadFromSii(
        string siiPath,
        Node parent,
        float groundY = 0f,
        bool readPlayerInput = true) {
        VehicleLoadLog.Section($"LoadFromSii {siiPath}");

        DriveableVehicleData data = ParseDriveableVehicle(siiPath);
        if (data == null) {
            throw new InvalidOperationException($"No driveable_vehicle_data in SII: {siiPath}");
        }

        VehicleLoadLog.Section("SII paths");
        VehicleLoadLog.Path("model", data.model);
        VehicleLoadLog.Path("animated_model", data.animatedModel);
        VehicleLoadLog.Path("collision", data.collision);
        VehicleLoadLog.Path("fwheel_model", data.fwheelModel);
        VehicleLoadLog.Path("rwheel_model", data.rwheelModel);
        VehicleLoadLog.Info(
            $"physics: wheel_mass={data.wheelMass} engine={data.engineData?.torque} " +
            $"brakes={data.brakesData?.torque}");

        VehicleModelGeometry.LoadResult geometry = LoadBodyGeometry(data);

        VehicleLoadLog.Section("VehiclePreset");
        VehiclePreset preset = VehiclePresetBuilder.BuildFromSii(data, geometry.Axles);
        VehicleLoadLog.Info(
            $"preset '{preset.DisplayName}': mass={preset.Mass} axles={preset.Axles.Count} " +
            $"bodyCollider={preset.BodyColliderExtents}");

        ApplyWheelRadii(preset, data);

        var vehicle = new VehicleController {
            Name = preset.DisplayName,
            Preset = preset,
            ReadPlayerInput = readPlayerInput,
        };
        parent.AddChild(vehicle);
        VehicleLoadLog.Info($"VehicleController '{vehicle.Name}' added to '{parent.Name}'.");

        AttachBodyVisual(vehicle, geometry);
        ApplyPmcCollider(vehicle, data.collision);
        AlignWheels(vehicle, geometry.Axles);
        AttachWheelVisuals(vehicle, data.fwheelModel, data.rwheelModel);

        VehicleSpawnHelper.PlaceAtRest(vehicle, groundY);
        VehicleLoadLog.Info(
            $"Spawned at Y={vehicle.Position.Y:F3} (groundY={groundY}), wheels={vehicle.GetWheels().Count}");
        VehicleLoadLog.Section("Done");
        return vehicle;
    }

    public static DriveableVehicleData ParseDriveableVehicle(string siiPath) {
        var doc = new SiiNunit(siiPath);
        foreach (Unit unit in doc.unitMap.Values) {
            if (unit is DriveableVehicleData dvd) {
                return dvd;
            }
        }
        return null;
    }

    static VehicleModelGeometry.LoadResult LoadBodyGeometry(DriveableVehicleData data) {
        if (string.IsNullOrWhiteSpace(data.model)) {
            VehicleLoadLog.Warn("SII has no model path; using preset geometry only.");
            return new VehicleModelGeometry.LoadResult();
        }

        try {
            return VehicleModelGeometry.LoadBody(data.model, data.animatedModel);
        } catch (Exception e) {
            VehicleLoadLog.Warn($"model PMG failed ({data.model}): {e.Message}");
            VehicleLoadLog.Warn(e.StackTrace);
            return new VehicleModelGeometry.LoadResult();
        }
    }

    static void ApplyWheelRadii(VehiclePreset preset, DriveableVehicleData data) {
        float frontRadius = EstimateRadius(data.fwheelModel, 0.48f, "front");
        float rearRadius = EstimateRadius(data.rwheelModel, 0.48f, "rear");

        for (int i = 0; i < preset.Axles.Count; i++) {
            if (preset.Axles[i].Wheel == null) {
                continue;
            }
            preset.Axles[i].Wheel.Radius = i == 0 ? frontRadius : rearRadius;
        }
    }

    static float EstimateRadius(string pmdPath, float fallback, string label) {
        if (string.IsNullOrWhiteSpace(pmdPath)) {
            VehicleLoadLog.Warn($"Wheel radius ({label}): path empty, using {fallback}");
            return fallback;
        }
        try {
            float r = VehicleModelGeometry.EstimateWheelRadius(pmdPath);
            VehicleLoadLog.Info($"Wheel radius ({label}) from '{pmdPath}': {r:F3} m");
            return r;
        } catch (Exception e) {
            VehicleLoadLog.Warn($"Wheel radius ({label}) failed ({pmdPath}): {e.Message}, using {fallback}");
            return fallback;
        }
    }

    static void AttachBodyVisual(VehicleController vehicle, VehicleModelGeometry.LoadResult geometry) {
        VehicleLoadLog.Section("Attach VisualBody");
        if (geometry.BodyVisual == null) {
            VehicleLoadLog.Warn("BodyVisual is null — no body mesh will be shown.");
            if (geometry.ModelReport != null && !geometry.ModelReport.PmdFileExists) {
                VehicleLoadLog.Warn("Likely cause: PMD file missing under GamePaths.BasePath.");
            } else if (geometry.MeshInstanceCount == 0) {
                VehicleLoadLog.Warn(
                    "Likely cause: PMG parsed but zero visual MeshInstance3D " +
                    "(all groups collider-only, or mesh build errors — see group log above).");
            }
            return;
        }

        geometry.BodyVisual.Name = "VisualBody";
        vehicle.AttachVisualBody(geometry.BodyVisual);
        VehicleLoadLog.Info(
            $"VisualBody attached: MeshInstance3D={geometry.MeshInstanceCount}, " +
            $"children={geometry.BodyVisual.GetChildCount()}");
        VehicleLoadLog.NodeTree(geometry.BodyVisual, maxDepth: 3);
    }

    static void ApplyPmcCollider(VehicleController vehicle, string pmcPath) {
        VehicleLoadLog.Section("PMC collider");
        if (string.IsNullOrWhiteSpace(pmcPath)) {
            VehicleLoadLog.Warn("No collision path in SII; using preset box collider.");
            return;
        }
        VehicleLoadLog.Path("collision", pmcPath);
        try {
            var pmc = new PmcFile(pmcPath);
            VehicleLoadLog.Info($"PMC blocks parsed: {pmc.Collisions.Length}");
            if (pmc.Collisions.Length == 0) {
                VehicleLoadLog.Warn("PMC has no collision blocks; keeping preset collider.");
                return;
            }
            PmcFile.PmcBlock block = pmc.Collisions[0];
            VehicleCoordinateFix.MapBoxToVehicle(
                block.Center, block.Size, block.Rotation,
                out Vector3 center, out Vector3 size, out Vector3 rotationDegrees);

            VehicleLoadLog.Info(
                $"PMC box: center=({center.X:F2},{center.Y:F2},{center.Z:F2}) " +
                $"size=({size.X:F2},{size.Y:F2},{size.Z:F2})");
            var shape = new BoxShape3D { Size = size };
            vehicle.ApplyBodyCollider(shape, center, rotationDegrees);
            VehicleLoadLog.Info("PMC collider applied to BodyCollider.");
        } catch (Exception e) {
            VehicleLoadLog.Warn($"PMC collider failed ({pmcPath}): {e.Message}");
            VehicleLoadLog.Warn("Using preset BodyColliderExtents instead.");
        }
    }

    static void AlignWheels(VehicleController vehicle, AxleGeometry[] axles) {
        VehicleLoadLog.Section("Align wheels");
        if (axles == null || axles.Length == 0) {
            VehicleLoadLog.Warn("No axle geometry from locators; using preset wheel positions.");
            return;
        }

        var wheels = vehicle.GetWheels();
        int expected = axles.Length * 2;
        if (wheels.Count != expected) {
            VehicleLoadLog.Warn(
                $"Wheel count mismatch: built {wheels.Count}, locators imply {expected}; keeping preset positions.");
            return;
        }

        for (int i = 0; i < axles.Length; i++) {
            wheels[i * 2].Position = axles[i].LeftPosition;
            wheels[i * 2 + 1].Position = axles[i].RightPosition;
            VehicleLoadLog.Info(
                $"  axle {axles[i].Name}: L=({axles[i].LeftPosition.X:F2},{axles[i].LeftPosition.Y:F2},{axles[i].LeftPosition.Z:F2}) " +
                $"R=({axles[i].RightPosition.X:F2},{axles[i].RightPosition.Y:F2},{axles[i].RightPosition.Z:F2})");
        }
    }

    static void AttachWheelVisuals(VehicleController vehicle, string frontPmd, string rearPmd) {
        VehicleLoadLog.Section("Wheel visuals");
        var wheels = vehicle.GetWheels();
        VehicleLoadLog.Info($"Logical wheels: {wheels.Count}");
        if (wheels.Count == 0) {
            return;
        }

        for (int i = 0; i < wheels.Count; i += 2) {
            string pmd = i == 0 ? frontPmd : rearPmd;
            string label = i == 0 ? "front" : "rear";
            if (string.IsNullOrWhiteSpace(pmd)) {
                VehicleLoadLog.Warn($"Wheel visual ({label}): path empty, keeping default cylinder.");
                continue;
            }
            VehicleLoadLog.Path($"wheel {label}", pmd);
            try {
                Node3D leftVisual = VehicleWheelVisualBuilder.BuildWheelVisual(pmd, out PmgMeshBuilder.BuildReport report);
                Node3D rightVisual = VehicleWheelVisualBuilder.BuildWheelVisual(pmd, out _);
                VehicleLoadLog.Info($"  {label} wheel PMG visual meshes={report.VisualMeshInstances}");
                wheels[i].ReplaceVisualMesh(leftVisual);
                if (i + 1 < wheels.Count) {
                    wheels[i + 1].ReplaceVisualMesh(rightVisual);
                }
            } catch (Exception e) {
                VehicleLoadLog.Warn($"Wheel visual ({label}) failed ({pmd}): {e.Message}");
            }
        }
    }
}
