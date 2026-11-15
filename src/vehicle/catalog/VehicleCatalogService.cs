using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using BusDriver.ConsoleHosts;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.fs.units;
using BusDriver.Core.Vehicle.Catalog;
using BusDriver.Core.Vehicle.Powertrain;
using BusDriver.Core.Vehicle.Transmission;
using BusDriver.Core.Vfs;
using Godot;

namespace BusDriver.Vehicle.Catalog;

/// <summary>
/// Builds the vehicle-selection catalog and the selected-vehicle detail snapshot.
///
/// <para><b>One configuration source.</b> List metadata and details both go through the real VFS
/// catalogs (<c>powertrain/profiles.json</c>, <c>transmission/catalog.json</c>) and details use
/// <see cref="VehicleConfigResolver"/>, the same stage <see cref="VehicleLoader"/> now runs before it
/// attaches a body. The window therefore cannot show a simplified parameter set that would differ
/// from the vehicle actually spawned by "use vehicle".</para>
///
/// <para><b>Engine-independent data.</b> Everything returned here lives in
/// <c>src/core/vehicle/catalog/</c>; this class only measures/parses Godot resources and formats
/// provenance. Expensive PMD/PMG geometry is loaded for the selected entry only, never while the
/// list is enumerated.</para>
/// </summary>
public sealed class VehicleCatalogService {
    /// <summary>Process-wide service used by the console/overlay (tests can build their own).</summary>
    public static VehicleCatalogService Shared { get; } = new();

    const string PowertrainCatalogPath = "powertrain/profiles.json";
    const string TransmissionCatalogPath = "transmission/catalog.json";

    IVirtualFileSystem? _cachedVfs;
    List<VehicleCatalogEntry>? _cachedEntries;
    string _cacheStamp = "";

    /// <summary>
    /// Enumerates every drivable configuration from the mounted data: Bus Driver
    /// <c>vehicle/driveable/*.sii</c> (including <c>config/</c> overlays and mods) plus ETS2 coach
    /// bodies when that data is mounted. One row per canonical definition path; the <c>ets2:</c>
    /// namespace keeps equal file stems apart.
    /// </summary>
    public IReadOnlyList<VehicleCatalogEntry> BuildEntries(IVirtualFileSystem? vfs = null,
        bool force = false) {
        vfs ??= GamePaths.Vfs;
        string stamp = Stamp(vfs);
        if (!force && _cachedEntries != null && ReferenceEquals(vfs, _cachedVfs) &&
            string.Equals(stamp, _cacheStamp, StringComparison.Ordinal)) {
            return _cachedEntries;
        }

        var entries = new List<VehicleCatalogEntry>();
        foreach (string path in VehicleSiiLibrary.ListDriveableSii()) {
            // ETS2 mounts its own legacy "vehicle/driveable" folder. Those files are ETS2 truck
            // definitions (placeholders in this port), not Bus Driver units: listing them produced
            // dozens of "!desc"/unavailable rows and mixed two games' namespaces. The ETS2 coaches
            // this port can actually drive come from Ets2CoachCatalog below.
            VehicleSourceRef origin = ResolveSource(vfs, path);
            if (origin.Category == VehicleSourceCategory.Ets2) {
                continue;
            }
            entries.Add(BuildBusDriverEntry(vfs, path));
        }
        foreach (string path in Ets2CoachCatalog.List(vfs)) {
            entries.Add(BuildEts2Entry(vfs, path));
        }

        entries.Sort((a, b) => {
            int byName = string.Compare(a.SortName, b.SortName, StringComparison.OrdinalIgnoreCase);
            return byName != 0 ? byName : string.Compare(a.Id, b.Id, StringComparison.OrdinalIgnoreCase);
        });

        _cachedVfs = vfs;
        _cachedEntries = entries;
        _cacheStamp = stamp;
        return entries;
    }

    /// <summary>Drops the cached list (console <c>vehicle list</c> after a mod/config reload).</summary>
    public void Invalidate() {
        _cachedEntries = null;
        _cachedVfs = null;
        _cacheStamp = "";
    }

    /// <summary>
    /// Resolves the expensive detail snapshot for <paramref name="entryId"/>.
    /// <paramref name="explicitProfile"/> is the host's scene/environment override (the same preset
    /// passed to <see cref="VehicleLoader"/>); when null the service applies the
    /// <c>BUSDRIVER_POWERTRAIN</c> dev override exactly like the dev scenes do.
    /// </summary>
    public VehicleDetailsSnapshot BuildDetails(string entryId, ElectrifiedPowertrainPreset? explicitProfile = null) {
        string id = (entryId ?? "").Trim();
        if (id.Length == 0) {
            return VehicleDetailsSnapshot.Failed("", "no vehicle selected");
        }

        if (Ets2CoachCatalog.IsEntry(id)) {
            return BuildEts2Details(id);
        }
        return BuildBusDriverDetails(id, ResolveExplicitProfile(explicitProfile, out bool envOverride,
            out string overrideNote), envOverride, overrideNote);
    }

    /// <summary>Readable entry for the current vehicle id, or null when it is not in the catalog.</summary>
    public VehicleCatalogEntry? FindEntry(string? id) {
        string wanted = (id ?? "").Trim();
        if (wanted.Length == 0) {
            return null;
        }
        foreach (VehicleCatalogEntry entry in BuildEntries()) {
            if (string.Equals(entry.Id, wanted, StringComparison.OrdinalIgnoreCase)) {
                return entry;
            }
        }
        return null;
    }

    // ---------------------------------------------------------------------------------------------
    // list metadata
    // ---------------------------------------------------------------------------------------------

    VehicleCatalogEntry BuildBusDriverEntry(IVirtualFileSystem vfs, string path) {
        string stem = VehicleSiiLibrary.Stem(path);
        VehicleSourceRef source = ResolveSource(vfs, path);
        DriveableVehicleData? data = null;
        string diagnostic = "";
        try {
            data = VehicleLoader.ParseDriveableVehicle("/" + path);
        } catch (Exception e) {
            diagnostic = $"parse failed: {e.Message}";
        }
        if (data == null && diagnostic.Length == 0) {
            diagnostic = "no driveable_vehicle_data unit";
        }

        PowertrainKind kind = PowertrainKind.Diesel;
        string kindError = "";
        string? profileDisplayName = null;
        if (diagnostic.Length == 0) {
            kind = ResolveCatalogKind(path, data?.UnitName, out kindError, out profileDisplayName);
            if (kindError.Length > 0) {
                diagnostic = kindError;
            }
        }

        TransmissionDefinition? transmission = null;
        if (diagnostic.Length == 0) {
            try {
                transmission = TransmissionCatalogLoader.ResolveForVehicle(kind, path, data!.UnitName,
                    out _);
            } catch (Exception e) {
                diagnostic = $"transmission catalog: {e.Message}";
            }
        }

        string display = string.IsNullOrWhiteSpace(profileDisplayName)
            ? BodyName(data, stem)
            : profileDisplayName!.Trim();
        string config = transmission != null
            ? TransmissionKindIds.ToId(transmission.Kind)
            : PowertrainKindId(kind);
        if (kind == PowertrainKind.BatteryElectric && config.Length == 0) {
            config = "single_speed";
        }

        return new VehicleCatalogEntry {
            Id = path,
            DefinitionPath = path,
            Loader = VehicleLoaderKind.BusDriver,
            DisplayName = display,
            ConfigName = config,
            SourceLabel = SourceLabel(source.Category),
            SourceCategory = source.Category,
            Powertrain = MapKind(kind),
            Availability = diagnostic.Length == 0 ? VehicleAvailability.Available : VehicleAvailability.Error,
            Diagnostic = diagnostic,
            DefinitionSource = source,
            SearchText = VehicleCatalogEntry.BuildSearchText(display, config, path, path),
        };
    }

    VehicleCatalogEntry BuildEts2Entry(IVirtualFileSystem vfs, string entryPath) {
        string path = Ets2CoachCatalog.DefinitionPath(entryPath);
        string stem = Ets2CoachCatalog.EntryStem(entryPath);
        VehicleSourceRef source = ResolveSource(vfs, path);
        string display = PrettyStem(stem);
        string config = "";
        string diagnostic = "";
        try {
            var library = new Ets2DefLibrary(vfs);
            Ets2VehicleChain chain = Ets2VehicleChainResolver.Resolve(library, "/" + path);
            string? brand = chain.VehicleUnit?.Str("brand");
            string? name = chain.VehicleUnit?.Str("name");
            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(brand)) {
                display = $"{BrandDisplay(brand)} {PrettyStem(name)}";
            } else if (!string.IsNullOrWhiteSpace(name)) {
                display = PrettyStem(name);
            }
            string? transmissionName = chain.ValueOf("transm", "name");
            if (!string.IsNullOrWhiteSpace(transmissionName)) {
                config = CleanDisplayToken(transmissionName);
            }
            if (chain.Errors.Count > 0) {
                diagnostic = chain.Errors[0];
            }
        } catch (Exception e) {
            diagnostic = $"ETS2 definition failed: {e.Message}";
        }

        return new VehicleCatalogEntry {
            Id = entryPath,
            DefinitionPath = path,
            Loader = VehicleLoaderKind.Ets2,
            DisplayName = display,
            ConfigName = config,
            SourceLabel = SourceLabel(source.Category == VehicleSourceCategory.Unknown
                ? VehicleSourceCategory.Ets2
                : source.Category),
            SourceCategory = VehicleSourceCategory.Ets2,
            Powertrain = VehiclePowertrainKind.Diesel,
            Availability = diagnostic.Length == 0 ? VehicleAvailability.Available : VehicleAvailability.Error,
            Diagnostic = diagnostic,
            DefinitionSource = source,
            SearchText = VehicleCatalogEntry.BuildSearchText(display, config, entryPath, path),
        };
    }

    // ---------------------------------------------------------------------------------------------
    // details: Bus Driver units
    // ---------------------------------------------------------------------------------------------

    VehicleDetailsSnapshot BuildBusDriverDetails(string id, ElectrifiedPowertrainPreset? explicitProfile,
        bool envOverride, string overrideNote) {
        string path = GamePaths.NormalizeRelativePath(id);
        if (!VehicleConfigResolver.TryResolve(path, explicitProfile, loadGeometry: true,
                out ResolvedVehicleConfig config, out string error)) {
            return VehicleDetailsSnapshot.Failed(id, error);
        }

        VehiclePreset preset = config.Preset;
        DriveableVehicleData data = config.Data!;
        PowertrainKind kind = config.Electrified?.Kind ?? PowertrainKind.Diesel;
        TransmissionDefinition? transmission = config.Transmission;
        VehicleSourceRef definitionSource = ResolveSource(GamePaths.Vfs, path);
        VehicleSourceRef modelSource = ResolveSource(GamePaths.Vfs, data.model);
        VehicleSourceRef profileSource = config.Electrified != null
            ? SourceForConfig(PowertrainCatalogPath, config.Electrified.ProfileId)
            : definitionSource;
        VehicleSourceRef transmissionSource = transmission != null
            ? SourceForConfig(TransmissionCatalogPath, transmission.Id)
            : definitionSource;

        var overview = new List<VehicleParameterGroup>();
        var powertrainGroups = new List<VehicleParameterGroup>();
        var sources = new List<VehicleSourceRef>();
        var limitations = new List<VehicleLimitation>();
        var notes = new List<string>();
        var topology = new List<VehicleTopologyNode>();

        string display = preset.DisplayName;
        string configName = transmission != null ? TransmissionKindIds.ToId(transmission.Kind) : "";
        string sourceSummary = SourceLabel(definitionSource.Category);

        // ---- overview --------------------------------------------------------
        var overviewRows = new List<VehicleParameter> {
            Param("variant", "Configuration", configName, status: VehicleParameterStatus.Provided),
            Param("powertrain", "Powertrain", PowertrainKindId(kind)),
            Param("source", "Definition source", SourceSummaryText(definitionSource)),
            Param("mass", "Configured mass", preset.Mass, "kg", VehicleParameterStatus.Computed,
                "Chassis mass after SII merge, profile mass additions and suspension scaling."),
            Param("axles", "Axles", preset.Axles.Count, "", VehicleParameterStatus.Computed,
                "Derived from the body wheel locators / preset."),
            Param("driven_axles", "Driven axles", preset.Axles.Count(a => a.IsPowered), "",
                VehicleParameterStatus.Computed),
        };

        if (data.capacitySitting > 0 || data.capacityStanding > 0) {
            overviewRows.Add(Param("capacity", "Passenger capacity",
                $"{data.capacitySitting} seated + {data.capacityStanding} standing",
                status: VehicleParameterStatus.GameDefined));
        } else {
            overviewRows.Add(Missing("capacity", "Passenger capacity", "game data"));
        }

        AddDimensions(overviewRows, config);
        overview.Add(new VehicleParameterGroup {
            TitleKey = "ui_vehicle_group_overview",
            TitleFallback = "Vehicle",
            Parameters = overviewRows,
        });

        // ---- powertrain ------------------------------------------------------
        if (kind == PowertrainKind.BatteryElectric && config.Electrified != null) {
            BuildBevParameters(powertrainGroups, config.Electrified, transmission, transmissionSource);
            topology.AddRange(BevTopology());
            limitations.Add(new VehicleLimitation {
                Text = "Battery-electric profile is a project development calibration; the displayed "
                       + "torque/power/energy values are not manufacturer specifications.",
                Origin = string.IsNullOrWhiteSpace(config.Electrified.SourceNote)
                    ? "profile calibration"
                    : config.Electrified.SourceNote,
            });
        } else if (kind == PowertrainKind.ParallelHybrid && config.Electrified is HybridPowertrainPreset hybrid) {
            BuildHybridParameters(powertrainGroups, preset, hybrid, transmission, transmissionSource);
            topology.AddRange(HybridTopology());
            limitations.Add(new VehicleLimitation {
                Text = "Parallel-hybrid profile is a project development calibration; combined system "
                       + "power is not the arithmetic sum of the engine and motor peaks.",
                Origin = string.IsNullOrWhiteSpace(hybrid.SourceNote) ? "profile calibration" : hybrid.SourceNote,
            });
        } else {
            BuildDieselParameters(powertrainGroups, preset, transmission, transmissionSource);
            topology.AddRange(DieselTopology(transmission));
            if (preset.Engine == null) {
                limitations.Add(new VehicleLimitation {
                    Text = "No diesel engine preset remains for this vehicle; the powertrain cannot be "
                           + "assembled as a combustion vehicle.",
                    Origin = "effective configuration",
                });
            }
        }

        if (transmission != null) {
            AddTransmissionParameters(powertrainGroups, preset, transmission, transmissionSource);
        } else if (config.TransmissionError.Length > 0) {
            powertrainGroups.Add(new VehicleParameterGroup {
                TitleKey = "ui_vehicle_group_transmission",
                TitleFallback = "Transmission",
                Parameters = new List<VehicleParameter> {
                    Param("transmission_error", "Transmission", config.TransmissionError,
                        status: VehicleParameterStatus.Error),
                },
            });
        }

        // ---- sources ---------------------------------------------------------
        sources.Add(definitionSource);
        sources.Add(modelSource);
        if (config.Electrified != null) {
            sources.Add(profileSource);
            notes.Add($"Powertrain profile: {config.Electrified.ProfileId} ({config.ElectrifiedSource}).");
        } else {
            notes.Add("Powertrain: no electrified profile is bound; the original diesel chain is used.");
        }
        if (transmission != null) {
            sources.Add(transmissionSource);
            notes.Add($"Physical transmission: {transmission.Id} ({config.TransmissionSource}).");
        } else if (config.TransmissionError.Length > 0) {
            notes.Add($"Transmission catalog unresolved: {config.TransmissionError}");
        }
        AddModelLimitations(limitations, config, data);
        if (envOverride) {
            notes.Add("Debug powertrain override is active; the default catalog binding is shown below "
                      + "and the current result follows the override.");
        }

        return new VehicleDetailsSnapshot {
            EntryId = id,
            Status = VehicleDetailStatus.Ready,
            DisplayName = display,
            ConfigName = configName,
            Loader = VehicleLoaderKind.BusDriver,
            DefinitionPath = path,
            SourceSummary = sourceSummary,
            Powertrain = MapKind(kind),
            Availability = VehicleAvailability.Available,
            DebugOverrideApplied = envOverride,
            DebugOverrideNote = envOverride ? overrideNote : "",
            Overview = overview,
            PowertrainGroups = powertrainGroups,
            Topology = topology,
            Sources = sources,
            Limitations = limitations,
            Notes = notes,
        };
    }

    void BuildDieselParameters(List<VehicleParameterGroup> groups, VehiclePreset preset,
        TransmissionDefinition? transmission, VehicleSourceRef transmissionSource) {
        EngineDefinition? engine = transmission?.Engine;
        VehicleSourceRef source = engine != null ? transmissionSource : ResolveSource(GamePaths.Vfs, preset.SourceSiiPath);
        var rows = new List<VehicleParameter>();
        if (engine != null) {
            rows.Add(Param("engine_id", "Engine", engine.Id,
                status: VehicleParameterStatus.ProjectCalibration, note: "Transmission catalog engine calibration."));
            rows.Add(Param("peak_torque", "Peak torque", engine.MaxTorqueNm, "N·m",
                VehicleParameterStatus.ProjectCalibration));
            rows.Add(Param("peak_torque_rpm", "Peak torque speed", engine.PeakTorqueRpm, "rpm",
                VehicleParameterStatus.ProjectCalibration));
            rows.Add(Param("idle_rpm", "Idle speed", engine.IdleRpm, "rpm",
                VehicleParameterStatus.ProjectCalibration));
            rows.Add(Param("max_rpm", "Maximum speed", engine.MaxRpm, "rpm",
                VehicleParameterStatus.ProjectCalibration));
            rows.Add(Param("exhaust_brake", "Exhaust brake", engine.ExhaustBrakeTorqueNm, "N·m",
                VehicleParameterStatus.ProjectCalibration));
        } else if (preset.Engine != null) {
            rows.Add(Param("peak_torque", "Peak torque", preset.Engine.MaxTorque, "N·m",
                VehicleParameterStatus.ProjectCalibration,
                "SII legacy units calibrated by VehiclePresetBuilder (not a raw game number)."));
            rows.Add(Param("peak_torque_rpm", "Peak torque speed", preset.Engine.PeakTorqueRpm, "rpm",
                VehicleParameterStatus.ProjectCalibration));
            rows.Add(Param("idle_rpm", "Idle speed", preset.Engine.IdleRpm, "rpm",
                VehicleParameterStatus.ProjectCalibration));
            rows.Add(Param("max_rpm", "Maximum speed", preset.Engine.MaxRpm, "rpm",
                VehicleParameterStatus.ProjectCalibration));
            rows.Add(Param("exhaust_brake", "Exhaust brake", preset.Engine.ExhaustBrakeTorque, "N·m",
                VehicleParameterStatus.ProjectCalibration));
        } else {
            rows.Add(Missing("engine", "Engine", "effective configuration"));
        }
        groups.Add(new VehicleParameterGroup {
            TitleKey = "ui_vehicle_group_engine",
            TitleFallback = "Engine",
            Parameters = rows,
        });
        AddBrakeRetarder(groups, preset);
    }

    void BuildBevParameters(List<VehicleParameterGroup> groups, ElectrifiedPowertrainPreset profile,
        TransmissionDefinition? transmission, VehicleSourceRef source) {
        groups.Add(new VehicleParameterGroup {
            TitleKey = "ui_vehicle_group_motor",
            TitleFallback = "Electric motor",
            Parameters = new List<VehicleParameter> {
                Param("motor_peak_torque", "Peak torque", profile.PeakTorqueNm, "N·m",
                    VehicleParameterStatus.ProjectCalibration),
                Param("motor_continuous_torque", "Continuous torque", profile.ContinuousTorqueNm, "N·m",
                    VehicleParameterStatus.ProjectCalibration),
                Param("motor_peak_power", "Peak power", profile.PeakPowerKw, "kW",
                    VehicleParameterStatus.Provided, "Explicit profile value; not derived from torque × rpm."),
                Param("motor_max_rpm", "Maximum speed", profile.MaxSpeedRpm, "rpm",
                    VehicleParameterStatus.ProjectCalibration),
                Param("motor_regen_torque", "Maximum regen torque", profile.MaxRegenTorqueNm, "N·m",
                    VehicleParameterStatus.ProjectCalibration),
            },
        });
        groups.Add(new VehicleParameterGroup {
            TitleKey = "ui_vehicle_group_battery",
            TitleFallback = "Battery",
            Parameters = new List<VehicleParameter> {
                Param("battery_usable", "Usable capacity", profile.UsableCapacityKwh, "kWh",
                    VehicleParameterStatus.ProjectCalibration),
                Param("battery_discharge", "Discharge power limit", profile.MaxDischargePowerKw, "kW",
                    VehicleParameterStatus.ProjectCalibration),
                Param("battery_charge", "Charge power limit", profile.MaxChargePowerKw, "kW",
                    VehicleParameterStatus.ProjectCalibration),
                Param("battery_mass", "Battery mass", profile.BatteryMassKg, "kg",
                    VehicleParameterStatus.ProjectCalibration,
                    "Added to the chassis mass exactly once by the assembly."),
            },
        });
        groups.Add(new VehicleParameterGroup {
            TitleKey = "ui_vehicle_group_drive",
            TitleFallback = "Drive",
            Parameters = new List<VehicleParameter> {
                Param("reduction", "Fixed reduction", profile.ReductionRatio, "",
                    VehicleParameterStatus.ProjectCalibration),
                Param("drive_efficiency", "Drive efficiency", profile.DriveEfficiency * 100f, "%",
                    VehicleParameterStatus.ProjectCalibration),
                Param("regen_efficiency", "Regen efficiency", profile.RegenEfficiency * 100f, "%",
                    VehicleParameterStatus.ProjectCalibration),
                transmission != null
                    ? Param("transmission_definition", "Transmission definition", transmission.Id,
                        status: VehicleParameterStatus.ProjectCalibration)
                    : Missing("transmission_definition", "Transmission definition", "transmission catalog"),
            },
        });
    }

    void BuildHybridParameters(List<VehicleParameterGroup> groups, VehiclePreset preset,
        HybridPowertrainPreset hybrid, TransmissionDefinition? transmission, VehicleSourceRef source) {
        if (preset.Engine != null) {
            groups.Add(new VehicleParameterGroup {
                TitleKey = "ui_vehicle_group_engine",
                TitleFallback = "Engine",
                Parameters = new List<VehicleParameter> {
                    Param("peak_torque", "Peak torque", preset.Engine.MaxTorque, "N·m",
                        VehicleParameterStatus.ProjectCalibration,
                        "Engine kept from the SII/base preset for the parallel hybrid."),
                    Param("idle_rpm", "Idle speed", preset.Engine.IdleRpm, "rpm",
                        VehicleParameterStatus.ProjectCalibration),
                    Param("max_rpm", "Maximum speed", preset.Engine.MaxRpm, "rpm",
                        VehicleParameterStatus.ProjectCalibration),
                },
            });
        }
        groups.Add(new VehicleParameterGroup {
            TitleKey = "ui_vehicle_group_motor",
            TitleFallback = "Electric motor",
            Parameters = new List<VehicleParameter> {
                Param("motor_peak_torque", "Peak torque", hybrid.PeakTorqueNm, "N·m",
                    VehicleParameterStatus.ProjectCalibration),
                Param("motor_peak_power", "Peak power", hybrid.PeakPowerKw, "kW",
                    VehicleParameterStatus.Provided),
                Param("motor_continuous_torque", "Continuous torque", hybrid.ContinuousTorqueNm, "N·m",
                    VehicleParameterStatus.ProjectCalibration),
                Param("c0_capacity", "C0 clutch capacity", hybrid.C0CapacityNm, "N·m",
                    VehicleParameterStatus.ProjectCalibration,
                    "Engine/motor coupling clutch between the engine and the common shaft."),
            },
        });
        groups.Add(new VehicleParameterGroup {
            TitleKey = "ui_vehicle_group_battery",
            TitleFallback = "Battery",
            Parameters = new List<VehicleParameter> {
                Param("battery_usable", "Usable capacity", hybrid.UsableCapacityKwh, "kWh",
                    VehicleParameterStatus.ProjectCalibration),
                Param("soc_start", "Engine start SOC", hybrid.SocStartEngineBelow * 100f, "%",
                    VehicleParameterStatus.ProjectCalibration),
                Param("soc_stop", "Engine stop SOC", hybrid.SocStopEngineAbove * 100f, "%",
                    VehicleParameterStatus.ProjectCalibration),
                Param("assist_floor", "Motor assist SOC floor", hybrid.AssistSocFloor * 100f, "%",
                    VehicleParameterStatus.ProjectCalibration),
            },
        });
    }

    void AddTransmissionParameters(List<VehicleParameterGroup> groups, VehiclePreset preset,
        TransmissionDefinition transmission, VehicleSourceRef source) {
        var rows = new List<VehicleParameter> {
            Param("transmission_definition", "Definition", transmission.Id,
                status: VehicleParameterStatus.ProjectCalibration),
            Param("transmission_mechanism", "Mechanism", TransmissionKindIds.ToId(transmission.Kind),
                status: VehicleParameterStatus.Provided),
            Param("forward_gears", "Forward gears", transmission.ForwardGearCount, "",
                VehicleParameterStatus.Provided),
            Param("reverse_gears", "Reverse gears", transmission.Kind == TransmissionKind.SingleSpeed ? 1 : 1,
                "", VehicleParameterStatus.Computed),
        };
        float finalDrive = transmission.FinalDriveSource == FinalDriveSource.FromSii
            ? (preset.Transmission?.FinalDriveRatio ?? transmission.FinalDriveRatio)
            : transmission.FinalDriveRatio;
        rows.Add(Param("final_drive", "Final drive", finalDrive, "",
            transmission.FinalDriveSource == FinalDriveSource.FromSii
                ? VehicleParameterStatus.GameDefined
                : VehicleParameterStatus.ProjectCalibration,
            transmission.FinalDriveSource == FinalDriveSource.FromSii
                ? "Ratio comes from the vehicle SII."
                : "Ratio comes from the transmission catalog."));
        if (transmission.Schedule != null) {
            rows.Add(Param("shift_mode", "Shift control",
                transmission.Schedule.Mode == ShiftControlMode.Manual ? "manual" : "automatic",
                status: VehicleParameterStatus.Provided));
        }
        groups.Add(new VehicleParameterGroup {
            TitleKey = "ui_vehicle_group_transmission",
            TitleFallback = "Transmission",
            Parameters = rows,
        });
    }

    static void AddBrakeRetarder(List<VehicleParameterGroup> groups, VehiclePreset preset) {
        if (preset.DrivingAids == null) {
            return;
        }
        groups.Add(new VehicleParameterGroup {
            TitleKey = "ui_vehicle_group_brakes",
            TitleFallback = "Brakes and retarder",
            Parameters = new List<VehicleParameter> {
                Param("service_brake", "Service brake torque per wheel", preset.MaxBrakeTorque, "N·m",
                    VehicleParameterStatus.ProjectCalibration),
                Param("abs", "ABS", preset.DrivingAids.AbsEnabled ? "enabled" : "disabled",
                    status: VehicleParameterStatus.Provided),
                Param("retarder", "Retarder", preset.DrivingAids.RetarderEnabled
                        ? $"{preset.DrivingAids.RetarderLevels} levels, {preset.DrivingAids.RetarderMaxTorque:0} N·m"
                        : "not provided",
                        status: preset.DrivingAids.RetarderEnabled
                        ? VehicleParameterStatus.ProjectCalibration
                        : VehicleParameterStatus.Missing),
            },
        });
    }

    static void AddDimensions(List<VehicleParameter> rows, ResolvedVehicleConfig config) {
        if (config.GeometryLoaded && config.Geometry.BodyVisual != null &&
            VehicleWheelVisualBuilder.TryComputeMeshAabbInRootSpace(config.Geometry.BodyVisual, out Aabb box)) {
            rows.Add(Param("length", "Model length", box.Size.Z, "m", VehicleParameterStatus.Computed,
                "Body model AABB; not a manufacturer body dimension."));
            rows.Add(Param("width", "Model width", box.Size.X, "m", VehicleParameterStatus.Computed,
                "Body model AABB; not a manufacturer body dimension."));
            rows.Add(Param("height", "Model height", box.Size.Y, "m", VehicleParameterStatus.Computed,
                "Body model AABB; not a manufacturer body dimension."));
        } else {
            rows.Add(Missing("dimensions", "Dimensions", "body model"));
        }
    }

    static void AddModelLimitations(List<VehicleLimitation> limitations, ResolvedVehicleConfig config,
        DriveableVehicleData data) {
        if (!config.GeometryLoaded) {
            limitations.Add(new VehicleLimitation {
                Text = "Body geometry could not be loaded; dimensions and axle measurements are unavailable.",
                Origin = string.IsNullOrWhiteSpace(data.model) ? "SII has no model path" : data.model,
            });
        }
        if (string.IsNullOrWhiteSpace(data.animatedModel)) {
            limitations.Add(new VehicleLimitation {
                Text = "No animated body model is declared; doors/wipers may stay static in the preview.",
                Origin = "SII animated_model",
            });
        }
        limitations.Add(new VehicleLimitation {
            Text = "The selection window builds only a visual preview; it never spawns a drivable vehicle, "
                   + "plays vehicle audio or changes the gameplay camera.",
            Origin = "preview isolation",
        });
    }

    // ---------------------------------------------------------------------------------------------
    // details: ETS2 coaches
    // ---------------------------------------------------------------------------------------------

    VehicleDetailsSnapshot BuildEts2Details(string id) {
        string path = Ets2CoachCatalog.DefinitionPath(id);
        Ets2CoachDriveDef def = Ets2CoachDriveDef.Load(GamePaths.Vfs);
        def.Ets2VehiclePath = "/" + path;
        Ets2VehicleChain? chain = null;
        string error = "";
        try {
            chain = Ets2VehicleChainResolver.Resolve(new Ets2DefLibrary(GamePaths.Vfs), "/" + path);
            if (chain.Errors.Count > 0) {
                error = chain.Errors[0];
            }
        } catch (Exception e) {
            error = $"ETS2 definition failed: {e.Message}";
        }

        string stem = Ets2CoachCatalog.EntryStem(id);
        string display = PrettyStem(stem);
        if (chain?.VehicleUnit != null) {
            string? name = chain.VehicleUnit.Str("name");
            string? brand = chain.VehicleUnit.Str("brand");
            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(brand)) {
                display = $"{BrandDisplay(brand)} {PrettyStem(name)}";
            } else if (!string.IsNullOrWhiteSpace(name)) {
                display = PrettyStem(name);
            }
        }

        if (chain == null || error.Length > 0) {
            return VehicleDetailsSnapshot.Failed(id, error.Length > 0 ? error : "ETS2 chain unresolved",
                VehicleLoaderKind.Ets2);
        }

        SiiUnit? engine = chain.UnitOf("engine");
        SiiUnit? transmission = chain.UnitOf("transm");
        SiiUnit? chassis = chain.UnitOf("chassis");
        VehicleSourceRef definitionSource = ResolveSource(GamePaths.Vfs, path);
        var sources = new List<VehicleSourceRef> { definitionSource };
        AddChainSource(sources, chain, "chassis", GamePaths.Vfs);
        AddChainSource(sources, chain, "engine", GamePaths.Vfs);
        AddChainSource(sources, chain, "transm", GamePaths.Vfs);
        AddChainSource(sources, chain, "cabin", GamePaths.Vfs);

        string transmissionName = CleanDisplayToken(transmission?.Str("name") ?? "");
        string configName = transmissionName.Length > 0 ? transmissionName : "12AMT";
        var overviewRows = new List<VehicleParameter> {
            Param("variant", "Configuration", configName),
            Param("powertrain", "Powertrain", "diesel"),
            Param("source", "Definition source", SourceSummaryText(definitionSource)),
            Param("mass", "Configured mass", def.Mass, "kg", VehicleParameterStatus.ProjectCalibration,
                "ETS2 coach physics overlay (project calibration / service mass)."),
            Param("axles", "Axles", 3, "", VehicleParameterStatus.Computed,
                "Three-axle coach preset used by the driving overlay."),
            Param("driven_axles", "Driven axles", 1, "", VehicleParameterStatus.Computed),
            Missing("dimensions", "Dimensions", "ETS2 body model"),
        };

        var powertrainRows = new List<VehicleParameter>();
        if (engine != null) {
            double? torque = engine.Double("torque");
            double? idle = engine.Double("rpm_idle");
            double? limit = engine.Double("rpm_limit");
            double? peak = engine.Double("rpm_peak");
            powertrainRows.Add(torque.HasValue
                ? Param("peak_torque", "Peak torque", torque.Value, "N·m", VehicleParameterStatus.GameDefined,
                    "ETS2 accessory engine definition.")
                : Missing("peak_torque", "Peak torque", "ETS2 engine definition"));
            powertrainRows.Add(idle.HasValue
                ? Param("idle_rpm", "Idle speed", idle.Value, "rpm", VehicleParameterStatus.GameDefined)
                : Missing("idle_rpm", "Idle speed", "ETS2 engine definition"));
            powertrainRows.Add(limit.HasValue
                ? Param("max_rpm", "Maximum speed", limit.Value, "rpm", VehicleParameterStatus.GameDefined)
                : Missing("max_rpm", "Maximum speed", "ETS2 engine definition"));
            powertrainRows.Add(peak.HasValue
                ? Param("peak_torque_rpm", "Peak torque speed", peak.Value, "rpm",
                    VehicleParameterStatus.GameDefined)
                : Missing("peak_torque_rpm", "Peak torque speed", "ETS2 engine definition"));
        } else {
            powertrainRows.Add(Missing("engine", "Engine", "ETS2 engine accessory"));
        }

        var transmissionRows = new List<VehicleParameter>();
        if (transmission != null) {
            transmissionName = CleanDisplayToken(transmission.Str("name"));
            IReadOnlyList<string> forward = transmission.Strings("ratios_forward");
            IReadOnlyList<string> reverse = transmission.Strings("ratios_reverse");
            double? differential = transmission.Double("differential_ratio");
            transmissionRows.Add(Param("transmission_definition",
                "Transmission", transmissionName.Length > 0 ? transmissionName : transmission.Name,
                status: VehicleParameterStatus.GameDefined));
            if (forward.Count > 0) {
                transmissionRows.Add(Param("forward_gears", "Forward gears", forward.Count, "",
                    VehicleParameterStatus.GameDefined));
            }
            if (reverse.Count > 0) {
                transmissionRows.Add(Param("reverse_gears", "Reverse gears", reverse.Count, "",
                    VehicleParameterStatus.GameDefined));
            }
            if (differential.HasValue) {
                transmissionRows.Add(Param("final_drive", "Final drive", differential.Value, "",
                    VehicleParameterStatus.GameDefined));
            }
        } else {
            transmissionRows.Add(Missing("transmission_definition", "Transmission",
                "ETS2 transmission accessory"));
        }

        var limitations = new List<VehicleLimitation> {
            new() {
                Text = "ETS2 coach physics (mass, steering, brakes, axle layout) comes from the project "
                       + "overlay calibration, not from the ETS2 vehicle definition.",
                Origin = def.FromMod ? def.SourcePath : "built-in ETS2 coach defaults",
            },
            new() {
                Text = "ETS2 models use +Z = rear; the preview applies the same 180° yaw adaptation as "
                       + "the driving rig, while project vehicles keep +Z = front.",
                Origin = "coordinate adaptation",
            },
            new() {
                Text = "The preview does not spawn a drivable coach: collisions, PMA playback and the "
                       + "project physics body are disabled.",
                Origin = "preview isolation",
            },
        };

        var notes = new List<string> {
            $"ETS2 definition: /{path}",
            $"Vehicle chain: brand={chain.Brand}, slots={chain.Slots.Count}, missing={chain.MissingSlots.Count}.",
        };
        if (chassis != null) {
            notes.Add($"Chassis accessory: {chassis.Name} ({chain.Get("chassis")?.DataPath}).");
        }

        return new VehicleDetailsSnapshot {
            EntryId = id,
            Status = VehicleDetailStatus.Ready,
            DisplayName = display,
            ConfigName = configName,
            Loader = VehicleLoaderKind.Ets2,
            DefinitionPath = path,
            SourceSummary = "ETS2",
            Powertrain = VehiclePowertrainKind.Diesel,
            Availability = VehicleAvailability.Available,
            Overview = new List<VehicleParameterGroup> {
                new() {
                    TitleKey = "ui_vehicle_group_overview",
                    TitleFallback = "Vehicle",
                    Parameters = overviewRows,
                },
            },
            PowertrainGroups = new List<VehicleParameterGroup> {
                new() {
                    TitleKey = "ui_vehicle_group_engine",
                    TitleFallback = "Engine",
                    Parameters = powertrainRows,
                },
                new() {
                    TitleKey = "ui_vehicle_group_transmission",
                    TitleFallback = "Transmission",
                    Parameters = transmissionRows,
                },
            },
            Topology = DieselTopology(null),
            Sources = sources,
            Limitations = limitations,
            Notes = notes,
        };
    }

    static void AddChainSource(List<VehicleSourceRef> sources, Ets2VehicleChain chain, string slot,
        IVirtualFileSystem vfs) {
        Ets2AccessorySlot? entry = chain.Get(slot);
        if (entry == null || string.IsNullOrWhiteSpace(entry.DataPath)) {
            return;
        }
        sources.Add(ResolveSource(vfs, entry.DataPath));
    }

    // ---------------------------------------------------------------------------------------------
    // helpers
    // ---------------------------------------------------------------------------------------------

    static VehicleParameter Param(string key, string label, double numeric, string unit,
        VehicleParameterStatus status = VehicleParameterStatus.Provided, string note = "") =>
        new() {
            Key = key,
            Label = label,
            Numeric = numeric,
            Unit = unit,
            Status = status,
            Note = note,
        };

    static VehicleParameter Param(string key, string label, string text, bool textIsValue = true,
        VehicleParameterStatus status = VehicleParameterStatus.Provided, string note = "") =>
        new() {
            Key = key,
            Label = label,
            Text = text ?? "",
            Status = status,
            Note = note,
        };

    static VehicleParameter Missing(string key, string label, string source) =>
        new() {
            Key = key,
            Label = label,
            Status = VehicleParameterStatus.Missing,
            Note = "Not provided by " + source + ".",
        };

    static VehicleSourceRef ResolveSource(IVirtualFileSystem vfs, string path) {
        string normalized = GamePaths.NormalizeRelativePath(path ?? "");
        if (normalized.Length == 0) {
            return VehicleSourceRef.Untracked("");
        }
        return VfsSourceResolver.TryResolve(vfs, normalized, out VfsSourceInfo info)
            ? VehicleSourceRef.From(info)
            : VehicleSourceRef.Untracked(normalized);
    }

    static VehicleSourceRef SourceForConfig(string path, string configId) {
        string normalized = GamePaths.NormalizeRelativePath(path);
        return VfsSourceResolver.TryResolve(GamePaths.Vfs, normalized, out VfsSourceInfo info)
            ? VehicleSourceRef.From(info, configId)
            : VehicleSourceRef.Untracked(normalized, configId);
    }

    static VehicleSourceRef ResolveSource(IVirtualFileSystem vfs, string path, string configId) {
        string normalized = GamePaths.NormalizeRelativePath(path ?? "");
        return VfsSourceResolver.TryResolve(vfs, normalized, out VfsSourceInfo info)
            ? VehicleSourceRef.From(info, configId)
            : VehicleSourceRef.Untracked(normalized, configId);
    }

    static string SourceLabel(VehicleSourceCategory category) => category switch {
        VehicleSourceCategory.BusDriver => "Bus Driver",
        VehicleSourceCategory.ProjectConfig => "Project extension",
        VehicleSourceCategory.Ets2 => "ETS2",
        VehicleSourceCategory.Mod => "Mod",
        _ => "Source not identified",
    };

    static string SourceSummaryText(VehicleSourceRef source) {
        if (!source.Tracked) {
            return "Source not identified";
        }
        string container = source.Container.Length == 0 ? "unknown" : source.Container;
        return $"{SourceLabel(source.Category)} / {source.DisplayPath} ({container})";
    }

    static string BodyName(DriveableVehicleData? data, string stem) {
        string model = data?.model ?? "";
        if (model.Length == 0) {
            return PrettyStem(stem);
        }
        string name = Path.GetFileName(model);
        if (name.EndsWith(".pmd", StringComparison.OrdinalIgnoreCase)) {
            name = name[..^4];
        }
        return name.Length == 0 ? PrettyStem(stem) : PrettyStem(name);
    }

    static string BrandDisplay(string brand) {
        string key = (brand ?? "").Trim().ToLowerInvariant();
        return key switch {
            "man" => "MAN",
            _ => PrettyStem(key),
        };
    }

    /// <summary>
    /// ETS2 unit names can be localization tokens such as
    /// <c>@@transmission_tipmatic_12_26_dd_r@@</c>. The UI must never show the raw token; strip the
    /// wrapper and make a readable fallback when the runtime catalog has no translation.
    /// </summary>
    static string CleanDisplayToken(string text) {
        string value = (text ?? "").Trim();
        if (value.Length > 4 && value.StartsWith("@@", StringComparison.Ordinal) &&
            value.EndsWith("@@", StringComparison.Ordinal)) {
            string inner = value[2..^2].Replace('_', ' ').Trim();
            if (inner.StartsWith("transmission ", StringComparison.OrdinalIgnoreCase)) {
                inner = inner["transmission ".Length..];
            }
            if (inner.Length > 0) {
                return char.ToUpperInvariant(inner[0]) + inner[1..];
            }
        }
        return value;
    }

    static string PrettyStem(string stem) {
        string text = (stem ?? "").Replace('_', ' ').Trim();
        if (text.Length == 0) {
            return "";
        }
        return char.ToUpperInvariant(text[0]) + text[1..];
    }

    static PowertrainKind ResolveCatalogKind(string path, string? unitName, out string error,
        out string? displayName) {
        error = "";
        displayName = null;
        if (!PowertrainProfileCatalogLoader.TryResolveBinding(path, unitName,
                out PowertrainProfileBinding? binding, out error)) {
            return PowertrainKind.Diesel;
        }
        displayName = binding?.DisplayName;
        return binding?.Kind ?? PowertrainKind.Diesel;
    }

    static ElectrifiedPowertrainPreset? ResolveExplicitProfile(ElectrifiedPowertrainPreset? explicitProfile,
        out bool applied, out string note) {
        if (explicitProfile != null) {
            applied = true;
            note = $"Scene override: profile '{explicitProfile.ProfileId}' ({explicitProfile.Kind}); " +
                   "the default catalog binding is not used.";
            return explicitProfile;
        }
        string raw = System.Environment.GetEnvironmentVariable("BUSDRIVER_POWERTRAIN") ?? "";
        if (string.IsNullOrWhiteSpace(raw) ||
            string.Equals(raw.Trim(), "diesel", StringComparison.OrdinalIgnoreCase)) {
            applied = false;
            note = "";
            return null;
        }
        ElectrifiedPowertrainPreset? profile = VehiclePresetFactory.ResolveDevElectrifiedProfile();
        applied = profile != null;
        note = profile != null
            ? $"Debug override BUSDRIVER_POWERTRAIN={raw.Trim().ToLowerInvariant()} -> profile " +
              $"'{profile.ProfileId}' ({profile.Kind}); the default catalog binding is not used."
            : "";
        return profile;
    }

    static VehiclePowertrainKind MapKind(PowertrainKind kind) => kind switch {
        PowertrainKind.BatteryElectric => VehiclePowertrainKind.BatteryElectric,
        PowertrainKind.ParallelHybrid => VehiclePowertrainKind.Hybrid,
        _ => VehiclePowertrainKind.Diesel,
    };

    static string PowertrainKindId(PowertrainKind kind) => kind switch {
        PowertrainKind.BatteryElectric => "battery_electric",
        PowertrainKind.ParallelHybrid => "parallel_hybrid",
        PowertrainKind.Diesel => "diesel",
        _ => "unknown",
    };

    static string PowertrainLabel(PowertrainKind kind) => kind switch {
        PowertrainKind.BatteryElectric => "Battery electric",
        PowertrainKind.ParallelHybrid => "Parallel hybrid",
        _ => "Diesel",
    };

    static List<VehicleTopologyNode> DieselTopology(TransmissionDefinition? transmission) {
        if (transmission == null) {
            return new List<VehicleTopologyNode> {
                new() { Key = "unknown", Label = "Structure information not provided" },
            };
        }
        TransmissionKind kind = transmission.Kind;
        var chain = new List<VehicleTopologyNode> {
            new() { Key = "engine", Label = "Engine" },
        };
        switch (kind) {
            case TransmissionKind.PlanetaryAt:
                chain.Add(new VehicleTopologyNode { Key = "converter", Label = "Torque converter" });
                chain.Add(new VehicleTopologyNode { Key = "at", Label = "Automatic transmission" });
                break;
            case TransmissionKind.Amt:
            case TransmissionKind.Manual:
                chain.Add(new VehicleTopologyNode { Key = "clutch", Label = "Clutch" });
                chain.Add(new VehicleTopologyNode {
                    Key = kind == TransmissionKind.Manual ? "mt" : "amt",
                    Label = kind == TransmissionKind.Manual ? "Manual gearbox" : "Automated manual transmission",
                });
                break;
            case TransmissionKind.Dct:
                chain.Add(new VehicleTopologyNode { Key = "dct", Label = "Dual-clutch transmission" });
                break;
            case TransmissionKind.Cvt:
                chain.Add(new VehicleTopologyNode { Key = "clutch", Label = "Launch clutch" });
                chain.Add(new VehicleTopologyNode { Key = "cvt", Label = "CVT" });
                break;
            default:
                chain.Add(new VehicleTopologyNode { Key = "transmission", Label = "Transmission" });
                break;
        }
        chain.Add(new VehicleTopologyNode { Key = "final_drive", Label = "Final drive" });
        chain.Add(new VehicleTopologyNode { Key = "wheels", Label = "Driven wheels" });
        return chain;
    }

    static List<VehicleTopologyNode> BevTopology() => new() {
        new() { Key = "battery", Label = "Battery" },
        new() { Key = "motor", Label = "Electric motor" },
        new() { Key = "reduction", Label = "Fixed reduction" },
        new() { Key = "wheels", Label = "Driven wheels" },
    };

    static List<VehicleTopologyNode> HybridTopology() => new() {
        new() { Key = "engine", Label = "Engine" },
        new() { Key = "c0", Label = "C0 clutch" },
        new() { Key = "motor", Label = "Electric motor" },
        new() { Key = "amt", Label = "AMT" },
        new() { Key = "final_drive", Label = "Final drive" },
        new() { Key = "wheels", Label = "Driven wheels" },
    };

    static string Stamp(IVirtualFileSystem vfs) {
        string layers = GamePaths.MountInfo?.LayerDescriptions == null
            ? ""
            : string.Join("|", GamePaths.MountInfo.LayerDescriptions);
        return $"{RuntimeHelpers.GetHashCode(vfs)}|{layers}";
    }
}
