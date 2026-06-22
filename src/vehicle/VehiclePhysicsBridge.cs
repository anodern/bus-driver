using BusDriver.Core.fs;
using BusDriver.Core.fs.units;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Bridges the original game's SII vehicle definition to the custom physics <see cref="VehiclePreset"/>.
/// When <see cref="SpawnVehicle"/> is enabled, delegates full load to <see cref="VehicleLoader"/>.
/// </summary>
public partial class VehiclePhysicsBridge : Node {
    [Export] public string VehicleSiiPath = "";

    /// <summary>Base preset to start from. When null a code-built default is used.</summary>
    [Export] public VehiclePreset BasePreset;

    /// <summary>Pick the trailer default when no base preset is assigned.</summary>
    [Export] public bool IsTrailer;

    /// <summary>Spawn a fully loaded <see cref="VehicleController"/> (model + physics) on ready.</summary>
    [Export] public bool SpawnVehicle;

    [Export] public float GroundY;

    public DriveableVehicleData VehicleData { get; private set; }
    public VehiclePreset MergedPreset { get; private set; }

    public override void _Ready() {
        LoadSiiData();

        if (SpawnVehicle && !string.IsNullOrWhiteSpace(VehicleSiiPath)) {
            VehicleLoader.LoadFromSii(VehicleSiiPath, this, GroundY, readPlayerInput: !IsTrailer);
            return;
        }

        MergedPreset = BuildPreset();
        if (SpawnVehicle && MergedPreset != null) {
            var vehicle = new VehicleController {
                Name = MergedPreset.DisplayName,
                Preset = MergedPreset,
                ReadPlayerInput = !MergedPreset.IsTrailer,
            };
            AddChild(vehicle);
            VehicleSpawnHelper.PlaceAtRest(vehicle, GroundY);
        }
    }

    private void LoadSiiData() {
        if (string.IsNullOrWhiteSpace(VehicleSiiPath)) {
            return;
        }
        try {
            VehicleData = VehicleLoader.ParseDriveableVehicle(VehicleSiiPath);
            if (VehicleData != null) {
                GD.Print($"Vehicle loaded: model={VehicleData.model} wheel_mass={VehicleData.wheelMass}");
            }
        } catch (System.Exception e) {
            GD.PushError($"Failed to load vehicle SII '{VehicleSiiPath}': {e.Message}");
        }
    }

    /// <summary>Builds the merged preset: base defaults with SII overrides applied where present.</summary>
    public VehiclePreset BuildPreset() {
        return VehiclePresetBuilder.BuildFromSii(
            VehicleData,
            System.Array.Empty<AxleGeometry>(),
            IsTrailer,
            BasePreset);
    }
}
