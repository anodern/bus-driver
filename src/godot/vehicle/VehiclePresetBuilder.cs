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

        ScaleSuspensionForMass(preset);
        return preset;
    }

    /// <summary>
    /// Raises per-wheel spring capacity from vehicle mass and axle layout. The tractor defaults
    /// assume many wheels sharing load; a two-axle bus puts ~60% of weight on the rear pair.
    /// </summary>
    static void ScaleSuspensionForMass(VehiclePreset preset) {
        if (preset?.Axles == null || preset.Axles.Count == 0 || preset.Mass <= 0f) {
            return;
        }

        const float gravity = 9.81f;
        const float springHeadroom = 2.6f;
        const float loadRatingHeadroom = 2.0f;
        float totalWeight = preset.Mass * gravity;

        for (int i = 0; i < preset.Axles.Count; i++) {
            AxlePreset axle = preset.Axles[i];
            if (axle.Wheel == null) {
                continue;
            }

            float axleWeight = EstimateAxleWeight(preset, i, totalWeight);
            float perWheel = axleWeight * 0.5f;
            axle.Wheel.SpringMaxForce = Mathf.Max(axle.Wheel.SpringMaxForce, perWheel * springHeadroom);
            axle.Wheel.LoadRating = Mathf.Max(axle.Wheel.LoadRating, perWheel * loadRatingHeadroom);
        }
    }

    static float EstimateAxleWeight(VehiclePreset preset, int axleIndex, float totalWeight) {
        int count = preset.Axles.Count;
        if (count <= 1) {
            return totalWeight;
        }

        if (count == 2) {
            float zCom = preset.CenterOfMass.Z;
            float z0 = preset.Axles[0].PositionZ;
            float z1 = preset.Axles[1].PositionZ;
            float zFront = z0 > z1 ? z0 : z1;
            float zRear = z0 > z1 ? z1 : z0;
            float span = zFront - zRear;
            if (span < 0.1f) {
                return totalWeight * 0.5f;
            }

            float rearWeight = totalWeight * (zFront - zCom) / span;
            float frontWeight = totalWeight - rearWeight;
            bool isFrontAxle = preset.Axles[axleIndex].PositionZ >= (zFront + zRear) * 0.5f;
            return isFrontAxle ? frontWeight : rearWeight;
        }

        return totalWeight / count;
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
