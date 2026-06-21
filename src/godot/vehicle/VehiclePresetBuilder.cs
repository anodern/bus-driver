using BusDriver.Core.fs.units;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Merges code-built presets, SII physics overrides, and PMG-derived axle geometry.
/// </summary>
public static class VehiclePresetBuilder {
    public static VehiclePreset BuildFromSii(
        DriveableVehicleData data,
        AxleGeometry[] axles,
        bool isTrailer = false,
        VehiclePreset? basePreset = null) {
        VehiclePreset preset = basePreset != null
            ? (VehiclePreset)basePreset.Duplicate(true)
            : isTrailer
                ? VehiclePresetFactory.SemiTrailer()
                : VehiclePresetFactory.CityBus2Axle();

        if (data != null) {
            if (!string.IsNullOrWhiteSpace(data.model)) {
                int slash = data.model.LastIndexOf('/');
                preset.DisplayName = slash >= 0
                    ? data.model[(slash + 1)..].Replace(".pmd", "")
                    : data.model;
            }

            ApplyWheelMass(preset, data.wheelMass);
            ApplyEngine(preset, data.engineData);
            ApplyTransmission(preset, data.transmissionData);
            ApplyBrakes(preset, data.brakesData);
            ApplyChassis(preset, data.chasisData);
            ApplyTireFriction(preset, data.wheelData);
        }

        if (axles != null && axles.Length > 0) {
            ApplyAxleGeometry(preset, axles);
        }

        return preset;
    }

    static void ApplyAxleGeometry(VehiclePreset preset, AxleGeometry[] axles) {
        while (preset.Axles.Count < axles.Length) {
            AxlePreset template = preset.Axles.Count > 0
                ? preset.Axles[preset.Axles.Count - 1]
                : new AxlePreset();
            preset.Axles.Add((AxlePreset)template.Duplicate(true));
        }

        for (int i = 0; i < axles.Length; i++) {
            AxleGeometry geo = axles[i];
            AxlePreset axle = preset.Axles[i];
            axle.Name = geo.Name;
            axle.PositionZ = geo.PositionZ;
            axle.MountHeight = geo.MountHeight;
            axle.TrackWidth = geo.TrackWidth;
            axle.IsSteering = geo.IsSteering;
            axle.IsPowered = geo.IsPowered;
        }

        while (preset.Axles.Count > axles.Length) {
            preset.Axles.RemoveAt(preset.Axles.Count - 1);
        }
    }

    static void ApplyWheelMass(VehiclePreset preset, float wheelMass) {
        if (wheelMass <= 0f) {
            return;
        }
        foreach (AxlePreset axle in preset.Axles) {
            if (axle.Wheel != null) {
                axle.Wheel.Mass = wheelMass;
            }
        }
    }

    static void ApplyEngine(VehiclePreset preset, EngineData engine) {
        if (engine == null || preset.Engine == null) {
            return;
        }
        if (engine.torque > 0f) {
            preset.Engine.MaxTorque = engine.torque;
        }
    }

    static void ApplyTransmission(VehiclePreset preset, TransmissionData tx) {
        if (tx == null || preset.Transmission == null) {
            return;
        }
        if (tx.DifferentialRatio > 0f) {
            preset.Transmission.FinalDriveRatio = tx.DifferentialRatio;
        }
        if (tx.Ratios != null && tx.Ratios.Length > 0) {
            preset.Transmission.ForwardGearRatios = tx.Ratios;
        }
        if (tx.RpmLimit > 0f && preset.Engine != null) {
            preset.Engine.MaxRpm = tx.RpmLimit;
        }
    }

    static void ApplyBrakes(VehiclePreset preset, BrakesData brakes) {
        if (brakes == null || brakes.torque <= 0f) {
            return;
        }
        preset.MaxBrakeTorque = brakes.torque;
    }

    static void ApplyChassis(VehiclePreset preset, ChasisData chassis) {
        if (chassis == null) {
            return;
        }
        float dragArea = chassis.cdrag * chassis.frontalArea;
        if (dragArea > 0f) {
            preset.DragArea = dragArea;
        }
    }

    static void ApplyTireFriction(VehiclePreset preset, WheelData wheel) {
        if (wheel?.PacejkaLongitudinal?.a == null || wheel.PacejkaLongitudinal.a.Length == 0) {
            return;
        }
        preset.DefaultFriction = FrictionPreset.FromPacejkaCoefficients(wheel.PacejkaLongitudinal.a);
    }
}
