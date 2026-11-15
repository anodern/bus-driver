using System;
using BusDriver.Core;
using BusDriver.Core.fs.units;
using BusDriver.Core.Vehicle.Powertrain;
using BusDriver.Core.Vehicle.Transmission;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// The effective configuration a vehicle would be assembled from: parsed SII data, body geometry
/// (axles), the merged <see cref="VehiclePreset"/>, the data-driven electrified profile and the
/// physical transmission definition. Both the real <see cref="VehicleLoader"/> and the catalog detail
/// adapter call this, so the selection window can never show a second, simplified parameter set.
/// </summary>
public sealed class ResolvedVehicleConfig {
    /// <summary>Normalised game-relative SII path.</summary>
    public string DefinitionPath = "";

    public string UnitName = "";

    public DriveableVehicleData? Data;

    /// <summary>Body geometry; when <see cref="GeometryLoaded"/> is false only <c>Axles</c> is empty.</summary>
    public VehicleModelGeometry.LoadResult Geometry = new();

    public bool GeometryLoaded;

    public VehiclePreset Preset = null!;

    /// <summary>Effective electrified profile (null for the original diesel chain).</summary>
    public ElectrifiedPowertrainPreset? Electrified;

    public string ElectrifiedSource = "";

    /// <summary>Display-name override from the profile catalog binding, when any.</summary>
    public string? DisplayNameOverride;

    /// <summary>Physical transmission definition resolved for this vehicle's powertrain kind.</summary>
    public TransmissionDefinition? Transmission;

    public string TransmissionSource = "";

    /// <summary>Diagnostic when no physical transmission definition could be resolved.</summary>
    public string TransmissionError = "";
}

/// <summary>
/// Shared configuration-resolution stage for vehicle loading and the vehicle-selection details.
///
/// <para>It preserves the loader's existing precedence exactly: SII physical merge → powertrain
/// profile binding (explicit caller override, then <c>config/powertrain/profiles.json</c>, then the
/// legacy diesel chain) → profile validation/mass accounting → transmission catalog binding. The
/// method never mutates the SII or returns a "best effort" preset: a profile that cannot be applied
/// is reported as an error so the caller can refuse the load/selection instead of showing diesel
/// parameters for a vehicle that would fail to spawn.</para>
/// </summary>
public static class VehicleConfigResolver {
    /// <summary>
    /// Resolves the effective configuration for <paramref name="siiPath"/>.
    /// <paramref name="loadGeometry"/> = false skips PMD mesh parsing (fast list metadata); details and
    /// real loads pass true so axle geometry and dimensions match the assembly.
    /// </summary>
    public static bool TryResolve(string siiPath, ElectrifiedPowertrainPreset? explicitProfile,
        bool loadGeometry, out ResolvedVehicleConfig config, out string error) {
        config = new ResolvedVehicleConfig {
            DefinitionPath = GamePaths.NormalizeRelativePath(siiPath ?? ""),
        };
        error = "";

        if (config.DefinitionPath.Length == 0) {
            error = "vehicle definition path is empty";
            return false;
        }

        DriveableVehicleData? data;
        try {
            data = VehicleLoader.ParseDriveableVehicle("/" + config.DefinitionPath);
        } catch (Exception e) {
            error = $"cannot parse '{config.DefinitionPath}': {e.Message}";
            return false;
        }
        if (data == null) {
            error = $"no driveable_vehicle_data in '{config.DefinitionPath}'";
            return false;
        }

        config.Data = data;
        config.UnitName = data.UnitName ?? "";

        if (loadGeometry) {
            try {
                config.Geometry = VehicleModelGeometry.LoadBody(data.model, data.animatedModel);
                config.GeometryLoaded = true;
            } catch (Exception e) {
                // Match the loader's policy: geometry failure is reported by the loader and the
                // preset still resolves from SII + base values.
                VehicleLoadLog.Warn($"model geometry failed ({data.model}): {e.Message}");
                config.Geometry = new VehicleModelGeometry.LoadResult();
            }
        }

        VehiclePreset preset = VehiclePresetBuilder.BuildFromSii(data, config.Geometry.Axles);
        preset.SourceSiiPath = config.DefinitionPath;
        preset.SourceUnitName = config.UnitName;
        config.Preset = preset;

        if (!VehicleLoader.TryResolveElectrifiedProfile(config.DefinitionPath, config.UnitName,
                explicitProfile, out ElectrifiedPowertrainPreset? profile, out string? displayName,
                out string profileSource, out string profileError)) {
            error = $"Cannot resolve electrified powertrain for '{config.DefinitionPath}': {profileError}";
            return false;
        }

        config.Electrified = profile;
        config.ElectrifiedSource = profileSource;
        config.DisplayNameOverride = displayName;

        if (profile != null) {
            try {
                VehicleLoader.ApplyElectrifiedProfile(preset, profile, displayName, profileSource);
            } catch (InvalidOperationException e) {
                error = e.Message;
                return false;
            }
        }

        VehicleLoader.ApplyWheelRadii(preset, data);

        PowertrainKind kind = profile?.Kind ?? PowertrainKind.Diesel;
        try {
            config.Transmission = TransmissionCatalogLoader.ResolveForVehicle(kind,
                config.DefinitionPath, config.UnitName, out string transmissionSource);
            config.TransmissionSource = transmissionSource;
            if (config.Transmission == null) {
                config.TransmissionError = TransmissionCatalogLoader.LastError;
            }
        } catch (Exception e) {
            config.TransmissionError = e.Message;
        }

        return true;
    }
}
