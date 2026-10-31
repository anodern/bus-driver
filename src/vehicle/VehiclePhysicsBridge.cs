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

    /// <summary>
    /// Optional electrified powertrain profile (BEV; the parallel hybrid arrives in P2). Bound
    /// explicitly after the SII/legacy merge on both the LoadFromSii and BuildPreset paths; null
    /// keeps the legacy diesel chain. A self-contained BEV <see cref="BasePreset"/> also carries its
    /// profile, so this field is only needed when a *diesel* base preset is overridden.
    /// </summary>
    [Export] public ElectrifiedPowertrainPreset ElectrifiedProfile;

    /// <summary>Spawn a fully loaded <see cref="VehicleController"/> (model + physics) on ready.</summary>
    [Export] public bool SpawnVehicle;

    [Export] public float GroundY;

    public DriveableVehicleData VehicleData { get; private set; }
    public VehiclePreset MergedPreset { get; private set; }

    public override void _Ready() {
        LoadSiiData();

        if (SpawnVehicle && !string.IsNullOrWhiteSpace(VehicleSiiPath)) {
            VehicleLoader.LoadFromSii(
                VehicleSiiPath,
                this,
                GroundY,
                readPlayerInput: !IsTrailer,
                electrified: ResolveElectrifiedProfile());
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
        VehiclePreset preset = VehiclePresetBuilder.BuildFromSii(
            VehicleData,
            System.Array.Empty<AxleGeometry>(),
            IsTrailer,
            BasePreset);
        preset.SourceSiiPath = VehicleSiiPath ?? "";
        preset.SourceUnitName = VehicleData?.UnitName ?? "";

        // Same precedence as VehicleLoader: explicit inspector profile first, then the data-driven
        // catalog binding, then the legacy diesel chain (a no-binding vehicle keeps it untouched).
        if (!VehicleLoader.TryResolveElectrifiedProfile(
                VehicleSiiPath, VehicleData?.UnitName, ResolveElectrifiedProfile(),
                out ElectrifiedPowertrainPreset profile, out string displayName,
                out string source, out string resolveError)) {
            string message = $"Cannot resolve electrified powertrain: {resolveError}";
            GD.PushError($"VehiclePhysicsBridge: {message}");
            throw new System.InvalidOperationException(message);
        }

        if (profile != null) {
            if (!profile.Validate(out string error)) {
                string message = $"Invalid electrified profile '{profile.ProfileId}': {error}";
                GD.PushError($"VehiclePhysicsBridge: {message}");
                throw new System.InvalidOperationException(message);
            }
            VehiclePresetBuilder.ApplyElectrifiedProfile(preset, profile);
            if (profile.Kind == BusDriver.Core.Vehicle.Powertrain.PowertrainKind.BatteryElectric) {
                if (!preset.DisplayName.Contains("[BEV]", System.StringComparison.Ordinal)) {
                    preset.DisplayName = $"{preset.DisplayName} [BEV]";
                }
            } else if (profile.Kind == BusDriver.Core.Vehicle.Powertrain.PowertrainKind.ParallelHybrid) {
                if (!preset.DisplayName.Contains("[HYBRID]", System.StringComparison.Ordinal)) {
                    preset.DisplayName = $"{preset.DisplayName} [HYBRID]";
                }
                if (preset.Engine == null) {
                    string message = $"Parallel-hybrid profile '{profile.ProfileId}' requires " +
                                     "Preset.Engine to stay set.";
                    GD.PushError($"VehiclePhysicsBridge: {message}");
                    throw new System.InvalidOperationException(message);
                }
            }
            if (!string.IsNullOrWhiteSpace(displayName)) {
                preset.DisplayName = displayName.Trim();
            }
            GD.Print($"VehiclePhysicsBridge: electrified profile '{profile.ProfileId}' " +
                     $"({profile.Kind}) from {source} bound, " +
                     $"engine={(preset.Engine != null ? "kept" : "none")}, mass={preset.Mass:0} kg.");
        } else {
            GD.Print("VehiclePhysicsBridge: no electrified profile bound -> legacy diesel chain.");
        }

        return preset;
    }

    /// <summary>Explicit profile override, or the profile already carried by the base preset.</summary>
    private ElectrifiedPowertrainPreset ResolveElectrifiedProfile() =>
        ElectrifiedProfile ?? BasePreset?.Electrified;
}
