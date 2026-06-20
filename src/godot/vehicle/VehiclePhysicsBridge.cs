using BusDriver.Core.fs;
using BusDriver.Core.fs.units;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Bridges the original game's SII vehicle definition to the custom physics <see cref="VehiclePreset"/>.
/// A base preset (an assigned .tres or a code-built default) provides the geometry and tuning; any
/// values that can be read from the SII <c>driveable_vehicle_data</c> (and its nested engine /
/// transmission / brakes / chassis / wheel units) override the corresponding preset fields.
/// </summary>
public partial class VehiclePhysicsBridge : Node {
    [Export] public string VehicleSiiPath = "";

    /// <summary>Base preset to start from. When null a code-built default is used.</summary>
    [Export] public VehiclePreset BasePreset;

    /// <summary>Pick the trailer default when no base preset is assigned.</summary>
    [Export] public bool IsTrailer;

    /// <summary>Spawn a configured <see cref="VehicleController"/> as a child on ready.</summary>
    [Export] public bool SpawnVehicle;

    public DriveableVehicleData VehicleData { get; private set; }
    public VehiclePreset MergedPreset { get; private set; }

    public override void _Ready() {
        LoadSiiData();
        MergedPreset = BuildPreset();

        if (SpawnVehicle && MergedPreset != null) {
            var vehicle = new VehicleController {
                Name = MergedPreset.DisplayName,
                Preset = MergedPreset,
                ReadPlayerInput = !MergedPreset.IsTrailer,
            };
            AddChild(vehicle);
        }
    }

    private void LoadSiiData() {
        if (string.IsNullOrWhiteSpace(VehicleSiiPath)) {
            return;
        }
        try {
            var doc = new SiiNunit(VehicleSiiPath);
            foreach (Unit unit in doc.unitMap.Values) {
                if (unit is DriveableVehicleData dvd) {
                    VehicleData = dvd;
                    GD.Print($"Vehicle loaded: model={dvd.model} wheel_mass={dvd.wheelMass}");
                    break;
                }
            }
        } catch (System.Exception e) {
            GD.PushError($"Failed to load vehicle SII '{VehicleSiiPath}': {e.Message}");
        }
    }

    /// <summary>Builds the merged preset: base defaults with SII overrides applied where present.</summary>
    public VehiclePreset BuildPreset() {
        VehiclePreset preset = BasePreset != null
            ? (VehiclePreset)BasePreset.Duplicate(true)
            : (IsTrailer ? VehiclePresetFactory.SemiTrailer() : VehiclePresetFactory.Tractor6x4());

        if (VehicleData == null) {
            return preset;
        }

        ApplyWheelMass(preset, VehicleData.wheelMass);
        ApplyEngine(preset, VehicleData.engineData);
        ApplyTransmission(preset, VehicleData.transmissionData);
        ApplyBrakes(preset, VehicleData.brakesData);
        ApplyChassis(preset, VehicleData.chasisData);
        ApplyTireFriction(preset, VehicleData.wheelData);

        return preset;
    }

    private static void ApplyWheelMass(VehiclePreset preset, float wheelMass) {
        if (wheelMass <= 0f) {
            return;
        }
        foreach (AxlePreset axle in preset.Axles) {
            if (axle.Wheel != null) {
                axle.Wheel.Mass = wheelMass;
            }
        }
    }

    private static void ApplyEngine(VehiclePreset preset, EngineData engine) {
        if (engine == null || preset.Engine == null) {
            return;
        }
        if (engine.torque > 0f) {
            preset.Engine.MaxTorque = engine.torque;
        }
    }

    private static void ApplyTransmission(VehiclePreset preset, TransmissionData tx) {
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

    private static void ApplyBrakes(VehiclePreset preset, BrakesData brakes) {
        if (brakes == null || brakes.torque <= 0f) {
            return;
        }
        preset.MaxBrakeTorque = brakes.torque;
    }

    private static void ApplyChassis(VehiclePreset preset, ChasisData chassis) {
        if (chassis == null) {
            return;
        }
        float dragArea = chassis.cdrag * chassis.frontalArea;
        if (dragArea > 0f) {
            preset.DragArea = dragArea;
        }
    }

    private static void ApplyTireFriction(VehiclePreset preset, WheelData wheel) {
        if (wheel?.PacejkaLongitudinal?.a == null || wheel.PacejkaLongitudinal.a.Length == 0) {
            return;
        }
        preset.DefaultFriction = FrictionPreset.FromPacejkaCoefficients(wheel.PacejkaLongitudinal.a);
    }
}
