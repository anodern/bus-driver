using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using BusDriver.Core.Vehicle.Powertrain;

namespace BusDriver.Core.Vehicle.Transmission;

/// <summary>A vehicle-to-definition binding entry from the catalog.</summary>
public sealed class TransmissionBinding {
    public string DefinitionId = "";
    public string VehiclePath = "";
    public string VehicleUnit = "";
    public string VehicleStem = "";
    public int Line;
}

/// <summary>
/// Engine-independent transmission catalog (config/transmission/catalog.json). It parses, validates
/// and resolves the physical transmission definitions and vehicle bindings. No Godot types.
/// </summary>
public sealed class TransmissionCatalog {
    public int SchemaVersion;
    public readonly Dictionary<string, TransmissionDefinition> Definitions =
        new(StringComparer.OrdinalIgnoreCase);
    public readonly List<TransmissionBinding> Bindings = new();
    public readonly Dictionary<PowertrainKind, string> Defaults = new();
    public readonly List<string> Errors = new();

    public bool IsValid => Errors.Count == 0;

    public static TransmissionCatalog Parse(string json) {
        var catalog = new TransmissionCatalog();
        if (string.IsNullOrWhiteSpace(json)) {
            catalog.Errors.Add("catalog: empty document");
            return catalog;
        }
        JsonNode? rootNode;
        try {
            rootNode = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
        } catch (JsonException e) {
            catalog.Errors.Add($"catalog: invalid JSON: {e.Message}");
            return catalog;
        }
        if (rootNode is not JsonObject root) {
            catalog.Errors.Add("catalog: root must be an object");
            return catalog;
        }

        catalog.SchemaVersion = TransmissionJson.Int(root, "schema_version", 0);
        if (catalog.SchemaVersion != 1) {
            catalog.Errors.Add($"catalog.schema_version: expected 1, got {catalog.SchemaVersion}");
        }

        if (root["defaults"] is JsonObject defaults) {
            ReadDefault(defaults, "diesel", PowertrainKind.Diesel, catalog);
            ReadDefault(defaults, "parallel_hybrid", PowertrainKind.ParallelHybrid, catalog);
            ReadDefault(defaults, "battery_electric", PowertrainKind.BatteryElectric, catalog);
        } else {
            catalog.Errors.Add("catalog.defaults: required object (diesel / parallel_hybrid / battery_electric)");
        }

        if (root["definitions"] is not JsonArray definitions || definitions.Count == 0) {
            catalog.Errors.Add("catalog.definitions: non-empty array required");
            return catalog;
        }
        int index = 0;
        foreach (JsonNode? node in definitions) {
            if (node is not JsonObject definitionObject) {
                catalog.Errors.Add($"catalog.definitions[{index}]: must be an object");
                index++;
                continue;
            }
            TransmissionDefinition? definition = TransmissionJson.ParseDefinition(definitionObject, catalog,
                $"catalog.definitions[{index}]");
            if (definition == null) {
                index++;
                continue;
            }
            if (!catalog.Definitions.TryAdd(definition.Id, definition)) {
                catalog.Errors.Add($"catalog.definitions: duplicate definition id '{definition.Id}'");
            }
            index++;
        }

        if (root["bindings"] is JsonArray bindings) {
            int line = 0;
            foreach (JsonNode? node in bindings) {
                if (node is not JsonObject bindingObject) {
                    catalog.Errors.Add($"catalog.bindings[{line}]: must be an object");
                    line++;
                    continue;
                }
                var binding = new TransmissionBinding {
                    DefinitionId = TransmissionJson.String(bindingObject, "definition", ""),
                    VehiclePath = TransmissionJson.String(bindingObject, "vehicle_path", ""),
                    VehicleUnit = TransmissionJson.String(bindingObject, "vehicle_unit", ""),
                    VehicleStem = TransmissionJson.String(bindingObject, "vehicle_stem", ""),
                    Line = line,
                };
                if (string.IsNullOrWhiteSpace(binding.DefinitionId)) {
                    catalog.Errors.Add($"catalog.bindings[{line}].definition: required");
                }
                if (string.IsNullOrWhiteSpace(binding.VehiclePath)
                    && string.IsNullOrWhiteSpace(binding.VehicleUnit)
                    && string.IsNullOrWhiteSpace(binding.VehicleStem)) {
                    catalog.Errors.Add($"catalog.bindings[{line}]: needs vehicle_path, vehicle_unit or vehicle_stem");
                }
                catalog.Bindings.Add(binding);
                line++;
            }
        }

        catalog.Validate();
        return catalog;
    }

    private static void ReadDefault(JsonObject defaults, string key, PowertrainKind kind,
        TransmissionCatalog catalog) {
        string id = TransmissionJson.String(defaults, key, "");
        if (string.IsNullOrWhiteSpace(id)) {
            catalog.Errors.Add($"catalog.defaults.{key}: required definition id");
            return;
        }
        catalog.Defaults[kind] = id;
    }

    /// <summary>Cross-definition and binding validation (must run after parsing).</summary>
    public void Validate() {
        foreach ((string id, TransmissionDefinition definition) in Definitions) {
            var definitionErrors = new List<string>();
            definition.Validate(definitionErrors);
            Errors.AddRange(definitionErrors);
            if (definition.Planetary != null) {
                PlanetaryKinematics.ValidateRanges(definition, definitionErrors);
                Errors.AddRange(definitionErrors);
            }
        }

        foreach ((PowertrainKind kind, string id) in Defaults) {
            if (!Definitions.TryGetValue(id, out TransmissionDefinition? definition)) {
                Errors.Add($"catalog.defaults: definition '{id}' does not exist");
                continue;
            }
            if (!IsKindCompatible(kind, definition.Kind, out string reason)) {
                Errors.Add($"catalog.defaults[{kind}]: {reason}");
            }
        }

        // Duplicate binding keys are an error (never first-wins).
        var paths = new Dictionary<string, TransmissionBinding>(StringComparer.OrdinalIgnoreCase);
        var units = new Dictionary<string, TransmissionBinding>(StringComparer.OrdinalIgnoreCase);
        var stems = new Dictionary<string, TransmissionBinding>(StringComparer.OrdinalIgnoreCase);
        foreach (TransmissionBinding binding in Bindings) {
            if (!string.IsNullOrWhiteSpace(binding.VehiclePath)) {
                string key = NormalizePath(binding.VehiclePath);
                if (!paths.TryAdd(key, binding)) {
                    Errors.Add($"catalog.bindings[{binding.Line}].vehicle_path: duplicate binding for '{binding.VehiclePath}'");
                }
            }
            if (!string.IsNullOrWhiteSpace(binding.VehicleUnit)) {
                if (!units.TryAdd(binding.VehicleUnit, binding)) {
                    Errors.Add($"catalog.bindings[{binding.Line}].vehicle_unit: duplicate binding for '{binding.VehicleUnit}'");
                }
            }
            if (!string.IsNullOrWhiteSpace(binding.VehicleStem)) {
                if (!stems.TryAdd(binding.VehicleStem, binding)) {
                    Errors.Add($"catalog.bindings[{binding.Line}].vehicle_stem: duplicate binding for '{binding.VehicleStem}'");
                }
            }
            if (!Definitions.ContainsKey(binding.DefinitionId)) {
                Errors.Add($"catalog.bindings[{binding.Line}]: definition '{binding.DefinitionId}' does not exist");
            }
        }
    }

    private static string NormalizePath(string path) =>
        path.Replace('\\', '/').TrimStart('/').ToLowerInvariant();

    /// <summary>
    /// Resolves the definition for a power source and vehicle identity. Returns false when the
    /// catalog has no usable binding (the caller must then refuse to silently fall back).
    /// </summary>
    public bool TryResolve(PowertrainKind kind, string? vehiclePath, string? vehicleUnit,
        string? vehicleStem, out TransmissionDefinition definition, out string source) {
        definition = null!;
        source = "";
        TransmissionBinding? match = null;

        string path = NormalizePath(vehiclePath ?? "");
        if (path.Length > 0) {
            foreach (TransmissionBinding binding in Bindings) {
                if (!string.IsNullOrWhiteSpace(binding.VehiclePath)
                    && NormalizePath(binding.VehiclePath) == path) {
                    match = binding;
                    source = "vehicle_path";
                    break;
                }
            }
        }
        if (match == null && !string.IsNullOrWhiteSpace(vehicleUnit)) {
            foreach (TransmissionBinding binding in Bindings) {
                if (!string.IsNullOrWhiteSpace(binding.VehicleUnit)
                    && string.Equals(binding.VehicleUnit, vehicleUnit, StringComparison.OrdinalIgnoreCase)) {
                    match = binding;
                    source = "vehicle_unit";
                    break;
                }
            }
        }
        if (match == null && !string.IsNullOrWhiteSpace(vehicleStem)) {
            foreach (TransmissionBinding binding in Bindings) {
                if (!string.IsNullOrWhiteSpace(binding.VehicleStem)
                    && string.Equals(binding.VehicleStem, vehicleStem, StringComparison.OrdinalIgnoreCase)) {
                    match = binding;
                    source = "vehicle_stem";
                    break;
                }
            }
        }
        if (match == null) {
            if (!Defaults.TryGetValue(kind, out string defaultId)) {
                source = "missing";
                return false;
            }
            source = "default_" + kind;
            if (!Definitions.TryGetValue(defaultId, out TransmissionDefinition? defaultDefinition)) {
                source = "missing_default";
                return false;
            }
            definition = defaultDefinition.CloneForBinding(source);
            return true;
        }

        source = $"{source}:{match.DefinitionId}";
        if (!Definitions.TryGetValue(match.DefinitionId, out TransmissionDefinition? bound)) {
            return false;
        }
        if (!IsKindCompatible(kind, bound.Kind, out string reason)) {
            Errors.Add($"catalog.bindings: {reason} (definition '{bound.Id}', source {source})");
            return false;
        }
        definition = bound.CloneForBinding(source);
        return true;
    }

    /// <summary>Finds a definition by explicit kind (BUSDRIVER_TRANSMISSION override).</summary>
    public bool TryFindByKind(TransmissionKind kind, out TransmissionDefinition definition) {
        foreach (TransmissionDefinition candidate in Definitions.Values) {
            if (candidate.Kind == kind && candidate.DisplayName.Contains("test", StringComparison.OrdinalIgnoreCase)) {
                definition = candidate;
                return true;
            }
        }
        foreach (TransmissionDefinition candidate in Definitions.Values) {
            if (candidate.Kind == kind) {
                definition = candidate;
                return true;
            }
        }
        definition = null!;
        return false;
    }

    /// <summary>Compatibility matrix: only the combinations the project has actually validated.</summary>
    public static bool IsKindCompatible(PowertrainKind power, TransmissionKind transmission, out string reason) {
        reason = "";
        switch (power) {
            case PowertrainKind.Diesel:
                if (transmission == TransmissionKind.SingleSpeed) {
                    reason = "a diesel vehicle cannot use a single-speed electric drive";
                    return false;
                }
                if (transmission == TransmissionKind.LegacyDiscrete) {
                    reason = "legacy_discrete is a migration-only mode";
                    return false;
                }
                // Manual (MT) is the second validated diesel mechanism (see docs/transmission-impl.md).
                return true;
            case PowertrainKind.ParallelHybrid:
                if (transmission == TransmissionKind.Manual) {
                    reason = "P2 hybrid is not validated with a manual (MT) gearbox: C0/C1 are supervised " +
                             "by the hybrid controller, so the driver-clutched variant is an explicit " +
                             "extension, not silently accepted";
                    return false;
                }
                if (transmission != TransmissionKind.Amt) {
                    reason = $"P2 hybrid is only validated with an AMT (got {TransmissionKindIds.ToId(transmission)}); " +
                             "P2+AT/DCT/CVT is an explicit extension, not silently accepted";
                    return false;
                }
                return true;
            case PowertrainKind.BatteryElectric:
                if (transmission != TransmissionKind.SingleSpeed) {
                    reason = $"battery-electric drive requires single_speed (got {TransmissionKindIds.ToId(transmission)})";
                    return false;
                }
                return true;
            default:
                reason = $"unknown powertrain kind {power}";
                return false;
        }
    }
}

/// <summary>JSON parsing helpers (System.Text.Json Nodes). Engine-independent.</summary>
internal static class TransmissionJson {
    public static float Float(JsonObject obj, string key, float fallback) {
        if (obj[key] is not JsonValue value) {
            return fallback;
        }
        if (value.TryGetValue(out float f)) {
            return f;
        }
        if (value.TryGetValue(out double d)) {
            return (float)d;
        }
        if (value.TryGetValue(out string? s) && float.TryParse(s, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float parsed)) {
            return parsed;
        }
        return fallback;
    }

    public static float? FloatOrNull(JsonObject obj, string key) {
        if (obj[key] is not JsonValue value) {
            return null;
        }
        if (value.TryGetValue(out float f)) {
            return f;
        }
        if (value.TryGetValue(out double d)) {
            return (float)d;
        }
        return null;
    }

    public static int Int(JsonObject obj, string key, int fallback) {
        if (obj[key] is not JsonValue value) {
            return fallback;
        }
        if (value.TryGetValue(out int i)) {
            return i;
        }
        if (value.TryGetValue(out double d)) {
            return (int)d;
        }
        return fallback;
    }

    public static bool Bool(JsonObject obj, string key, bool fallback) {
        if (obj[key] is not JsonValue value) {
            return fallback;
        }
        if (value.TryGetValue(out bool b)) {
            return b;
        }
        return fallback;
    }

    public static string String(JsonObject obj, string key, string fallback) {
        if (obj[key] is not JsonValue value) {
            return fallback;
        }
        if (value.TryGetValue(out string? s)) {
            return s ?? fallback;
        }
        return fallback;
    }

    public static List<float> FloatArray(JsonObject obj, string key) {
        var list = new List<float>();
        if (obj[key] is not JsonArray array) {
            return list;
        }
        foreach (JsonNode? node in array) {
            if (node is JsonValue value) {
                if (value.TryGetValue(out float f)) {
                    list.Add(f);
                } else if (value.TryGetValue(out double d)) {
                    list.Add((float)d);
                }
            }
        }
        return list;
    }

    public static TransmissionDefinition? ParseDefinition(JsonObject obj, TransmissionCatalog catalog,
        string path) {
        string id = String(obj, "id", "");
        string kindText = String(obj, "kind", "");
        if (!TransmissionKindIds.TryParse(kindText, out TransmissionKind kind)) {
            catalog.Errors.Add($"{path}.kind: unknown transmission kind '{kindText}'");
            return null;
        }
        var definition = new TransmissionDefinition {
            Id = id,
            Kind = kind,
            DisplayName = String(obj, "display_name", id),
            SourceNote = String(obj, "source_note", ""),
            InputInertiaKgM2 = Float(obj, "input_inertia_kg_m2", 0.25f),
            OutputInertiaKgM2 = Float(obj, "output_inertia_kg_m2", 0.08f),
            Efficiency = Float(obj, "efficiency", 0.92f),
            ReverseEfficiency = Float(obj, "reverse_efficiency", 0.90f),
            ParasiticTorqueNm = Float(obj, "parasitic_torque_nm", 8f),
        };

        if (obj["final_drive"] is JsonObject finalDrive) {
            string source = String(finalDrive, "source", "catalog");
            if (string.Equals(source, "from_sii", StringComparison.OrdinalIgnoreCase)) {
                definition.FinalDriveSource = FinalDriveSource.FromSii;
                definition.FinalDriveRatio = Float(finalDrive, "ratio", 1f);
            } else {
                definition.FinalDriveSource = FinalDriveSource.Catalog;
                definition.FinalDriveRatio = Float(finalDrive, "ratio", definition.FinalDriveRatio);
            }
        } else {
            definition.FinalDriveRatio = Float(obj, "final_drive_ratio", definition.FinalDriveRatio);
        }

        if (obj["schedule"] is JsonObject schedule) {
            ParseSchedule(schedule, definition.Schedule);
        }

        if (obj["engine"] is JsonObject engine) {
            definition.Engine = ParseEngine(engine);
        }

        switch (kind) {
            case TransmissionKind.PlanetaryAt:
                if (obj["planetary"] is not JsonObject planetary) {
                    catalog.Errors.Add($"{path}.planetary: required for planetary_at");
                    return null;
                }
                definition.Planetary = ParsePlanetary(planetary, catalog, $"{path}.planetary");
                break;
            case TransmissionKind.Amt:
                if (obj["amt"] is not JsonObject amt) {
                    catalog.Errors.Add($"{path}.amt: required for amt");
                    return null;
                }
                definition.Amt = ParseAmt(amt);
                break;
            case TransmissionKind.Manual:
                // A manual gearbox is the AMT mechanism with a driver-operated clutch: accept either a
                // dedicated 'manual' block or the regular 'amt' block.
                JsonObject? manual = obj["manual"] as JsonObject ?? obj["amt"] as JsonObject;
                if (manual == null) {
                    catalog.Errors.Add($"{path}.manual: required for manual (an 'amt' block is accepted too)");
                    return null;
                }
                definition.Amt = ParseAmt(manual);
                definition.Amt.ManualClutch = true;
                break;
            case TransmissionKind.Dct:
                if (obj["dct"] is not JsonObject dct) {
                    catalog.Errors.Add($"{path}.dct: required for dct");
                    return null;
                }
                definition.Dct = ParseDct(dct);
                break;
            case TransmissionKind.Cvt:
                if (obj["cvt"] is not JsonObject cvt) {
                    catalog.Errors.Add($"{path}.cvt: required for cvt");
                    return null;
                }
                definition.Cvt = ParseCvt(cvt);
                break;
            case TransmissionKind.SingleSpeed:
                if (obj["single_speed"] is not JsonObject single) {
                    catalog.Errors.Add($"{path}.single_speed: required for single_speed");
                    return null;
                }
                definition.SingleSpeed = ParseSingleSpeed(single);
                break;
        }

        return definition;
    }

    private static void ParseSchedule(JsonObject obj, ShiftScheduleDefinition schedule) {
        string mode = String(obj, "mode", "automatic");
        schedule.Mode = string.Equals(mode, "manual", StringComparison.OrdinalIgnoreCase)
            ? ShiftControlMode.Manual
            : ShiftControlMode.Automatic;
        schedule.UpshiftRpm = Float(obj, "upshift_rpm", schedule.UpshiftRpm);
        schedule.DownshiftRpm = Float(obj, "downshift_rpm", schedule.DownshiftRpm);
        schedule.UpshiftThrottleBoostRpm = Float(obj, "upshift_throttle_boost_rpm", schedule.UpshiftThrottleBoostRpm);
        schedule.DownshiftThrottleBoostRpm = Float(obj, "downshift_throttle_boost_rpm", schedule.DownshiftThrottleBoostRpm);
        schedule.ThrottleShiftCurve = Float(obj, "throttle_shift_curve", schedule.ThrottleShiftCurve);
        schedule.KickdownThrottle = Float(obj, "kickdown_throttle", schedule.KickdownThrottle);
        schedule.KickdownDownshiftRpm = Float(obj, "kickdown_downshift_rpm", schedule.KickdownDownshiftRpm);
        schedule.GradeUpshiftPenaltyRpmPerMs2 = Float(obj, "grade_upshift_penalty_rpm_per_ms2",
            schedule.GradeUpshiftPenaltyRpmPerMs2);
        schedule.GradeDownshiftAdvanceRpmPerMs2 = Float(obj, "grade_downshift_advance_rpm_per_ms2",
            schedule.GradeDownshiftAdvanceRpmPerMs2);
        schedule.UpshiftDownshiftGapRpm = Float(obj, "upshift_downshift_gap_rpm", schedule.UpshiftDownshiftGapRpm);
        schedule.PostShiftBanSeconds = Float(obj, "post_shift_ban_s", schedule.PostShiftBanSeconds);
        schedule.MinUpshiftSpeedMs = Float(obj, "min_upshift_speed_ms", schedule.MinUpshiftSpeedMs);
        schedule.MinGearDwellSeconds = Float(obj, "min_gear_dwell_s", schedule.MinGearDwellSeconds);
    }

    private static EngineDefinition ParseEngine(JsonObject obj) {
        var engine = new EngineDefinition {
            Id = String(obj, "id", "engine"),
            MaxTorqueNm = Float(obj, "max_torque_nm", 1600f),
            IdleRpm = Float(obj, "idle_rpm", 600f),
            MaxRpm = Float(obj, "max_rpm", 2200f),
            PeakTorqueRpm = Float(obj, "peak_torque_rpm", 1200f),
            IdleTorqueFraction = Float(obj, "idle_torque_fraction", 0.55f),
            MaxRpmTorqueFraction = Float(obj, "max_rpm_torque_fraction", 0.70f),
            InertiaKgM2 = Float(obj, "inertia_kg_m2", 2.5f),
            FrictionTorqueNm = Float(obj, "friction_torque_nm", 60f),
            BrakingCoeffNmPerRadPerSec = Float(obj, "braking_coeff_nm_per_rad_s", 0.9f),
            IdleCreepTorqueNm = Float(obj, "idle_creep_torque_nm", 34f),
            IdleGovernorGainNmPerRpm = Float(obj, "idle_governor_gain_nm_per_rpm", 3f),
            ExhaustBrakeTorqueNm = Float(obj, "exhaust_brake_torque_nm", 420f),
            CrankingDragTorqueNm = Float(obj, "cranking_drag_torque_nm", 140f),
            StarterTorqueNm = Float(obj, "starter_torque_nm", 700f),
            StartRpm = Float(obj, "start_rpm", 420f),
            StartSeconds = Float(obj, "start_seconds", 0.7f),
            StopRpm = Float(obj, "stop_rpm", 150f),
            StallRpm = Float(obj, "stall_rpm", 350f),
            StallSeconds = Float(obj, "stall_seconds", 0.10f),
            MotoringTorqueNm = Float(obj, "motoring_torque_nm", 240f),
            MotoringReferenceRpm = Float(obj, "motoring_reference_rpm", 1000f),
        };
        if (obj["curve"] is JsonArray curve) {
            foreach (JsonNode? point in curve) {
                if (point is JsonArray pair && pair.Count >= 2) {
                    engine.Curve.Add(new EngineCurvePoint(FloatValue(pair[0]), FloatValue(pair[1])));
                }
            }
        }
        return engine;
    }

    private static float FloatValue(JsonNode? node) {
        if (node is JsonValue value) {
            if (value.TryGetValue(out float f)) {
                return f;
            }
            if (value.TryGetValue(out double d)) {
                return (float)d;
            }
        }
        return 0f;
    }

    private static ConverterDefinition ParseConverter(JsonObject obj) {
        return new ConverterDefinition {
            StallTorqueRatio = Float(obj, "stall_torque_ratio", 2.2f),
            CouplingPoint = Float(obj, "coupling_point", 0.90f),
            CapacityFactor = Float(obj, "capacity_factor", 0.040f),
            DragStartRatio = Float(obj, "drag_start_ratio", 0.40f),
            LockupCapacityNm = Float(obj, "lockup_capacity_nm", 2600f),
            LockupEngageSeconds = Float(obj, "lockup_engage_s", 0.35f),
            LockupReleaseSeconds = Float(obj, "lockup_release_s", 0.20f),
            LockupSpeedRatio = Float(obj, "lockup_speed_ratio", 0.80f),
            LockupMinSpeedMs = Float(obj, "lockup_min_speed_ms", 6f),
            LockupMaxThrottle = Float(obj, "lockup_max_throttle", 0.9f),
            OilThermalMassJPerK = Float(obj, "oil_thermal_mass_j_per_k", 20000f),
            OilCoolingWPerK = Float(obj, "oil_cooling_w_per_k", 180f),
            MaxOilTemperatureC = Float(obj, "max_oil_temperature_c", 130f),
        };
    }

    private static PlanetaryDefinition? ParsePlanetary(JsonObject obj, TransmissionCatalog catalog,
        string path) {
        var planetary = new PlanetaryDefinition {
            InputNode = String(obj, "input_node", "IN"),
            OutputNode = String(obj, "output_node", "OUT"),
            Converter = obj["converter"] is JsonObject converter ? ParseConverter(converter) : new ConverterDefinition(),
        };
        if (obj["gearsets"] is JsonArray gearsets) {
            foreach (JsonNode? node in gearsets) {
                if (node is not JsonObject gearset) {
                    continue;
                }
                planetary.Gearsets.Add(new PlanetaryGearsetDefinition {
                    Id = String(gearset, "id", ""),
                    SunNode = String(gearset, "sun_node", ""),
                    RingNode = String(gearset, "ring_node", ""),
                    CarrierNode = String(gearset, "carrier_node", ""),
                    SunTeeth = Int(gearset, "sun_teeth", 0),
                    RingTeeth = Int(gearset, "ring_teeth", 0),
                });
            }
        }
        if (obj["connections"] is JsonArray connections) {
            foreach (JsonNode? node in connections) {
                if (node is JsonArray pair && pair.Count >= 2) {
                    planetary.FixedConnections.Add(new PlanetaryConnection(
                        StringValue(pair[0]), StringValue(pair[1])));
                }
            }
        }
        if (obj["elements"] is JsonArray elements) {
            foreach (JsonNode? node in elements) {
                if (node is not JsonObject element) {
                    continue;
                }
                string typeText = String(element, "type", "clutch");
                PlanetaryElementType type = typeText.ToLowerInvariant() switch {
                    "brake" => PlanetaryElementType.Brake,
                    "one_way" or "one_way_clutch" => PlanetaryElementType.OneWayClutch,
                    _ => PlanetaryElementType.Clutch,
                };
                int oneWaySign = Int(element, "one_way_sign", 0);
                if (type == PlanetaryElementType.OneWayClutch && oneWaySign == 0) {
                    oneWaySign = 1;
                }
                planetary.Elements.Add(new PlanetaryElementDefinition {
                    Id = String(element, "id", ""),
                    Type = type,
                    NodeA = String(element, "node_a", ""),
                    NodeB = String(element, "node_b", ""),
                    CapacityNm = Float(element, "capacity_nm", 1200f),
                    FillSeconds = Float(element, "fill_s", 0.10f),
                    RampSeconds = Float(element, "ramp_s", 0.12f),
                    ThermalMassJPerK = Float(element, "thermal_mass_j_per_k", 12000f),
                    CoolingWPerK = Float(element, "cooling_w_per_k", 25f),
                    MaxTemperatureC = Float(element, "max_temperature_c", 140f),
                    OneWaySign = oneWaySign,
                });
            }
        }
        if (obj["gears"] is JsonArray gears) {
            foreach (JsonNode? node in gears) {
                if (node is not JsonObject gear) {
                    continue;
                }
                planetary.Gears.Add(new PlanetaryGearDefinition {
                    Index = Int(gear, "index", 0),
                    Elements = StringArray(gear, "elements"),
                    ExpectedRatio = Float(gear, "expected_ratio", 0f),
                });
            }
        }
        if (obj["reverse"] is JsonObject reverse) {
            planetary.Reverse = new PlanetaryGearDefinition {
                Index = -1,
                Elements = StringArray(reverse, "elements"),
                ExpectedRatio = Float(reverse, "expected_ratio", 0f),
            };
        }
        _ = catalog;
        _ = path;
        return planetary;
    }

    private static List<string> StringArray(JsonObject obj, string key) {
        var list = new List<string>();
        if (obj[key] is JsonArray array) {
            foreach (JsonNode? node in array) {
                list.Add(StringValue(node));
            }
        }
        return list;
    }

    private static string StringValue(JsonNode? node) {
        if (node is JsonValue value && value.TryGetValue(out string? s)) {
            return s ?? "";
        }
        return "";
    }

    private static PidDefinition ParsePid(JsonObject? obj) {
        var pid = new PidDefinition();
        if (obj == null) {
            return pid;
        }
        pid.Kp = Float(obj, "kp", pid.Kp);
        pid.Ki = Float(obj, "ki", pid.Ki);
        pid.Kd = Float(obj, "kd", pid.Kd);
        pid.DerivativeFilterSeconds = Float(obj, "derivative_filter_s", pid.DerivativeFilterSeconds);
        pid.IntegralLimitFraction = Float(obj, "integral_limit_fraction", pid.IntegralLimitFraction);
        return pid;
    }

    private static AmtDefinition ParseAmt(JsonObject obj) {
        return new AmtDefinition {
            ForwardGearRatios = FloatArray(obj, "forward_gear_ratios"),
            ReverseGearRatio = Float(obj, "reverse_gear_ratio", 6f),
            C1CapacityNm = Float(obj, "c1_capacity_nm", 1800f),
            LaunchSlipRpm = Float(obj, "launch_slip_rpm", 220f),
            LockSlipRpm = Float(obj, "lock_slip_rpm", 35f),
            C1Pid = ParsePid(obj["c1_pid"] as JsonObject),
            SynchroCapacityNm = Float(obj, "synchro_capacity_nm", 450f),
            SynchroLockRpm = Float(obj, "synchro_lock_rpm", 30f),
            SynchroTimeoutSeconds = Float(obj, "synchro_timeout_s", 0.9f),
            ClutchOpenSeconds = Float(obj, "clutch_open_s", 0.12f),
            ClutchCloseSeconds = Float(obj, "clutch_close_s", 0.18f),
            DisengageSeconds = Float(obj, "disengage_s", 0.06f),
            EngageSeconds = Float(obj, "engage_s", 0.08f),
            TorqueReductionSeconds = Float(obj, "torque_reduction_s", 0.12f),
            TorqueRestoreSeconds = Float(obj, "torque_restore_s", 0.15f),
            ShiftTimeoutSeconds = Float(obj, "shift_timeout_s", 2f),
            ClutchThermalMassJPerK = Float(obj, "clutch_thermal_mass_j_per_k", 18000f),
            ClutchCoolingWPerK = Float(obj, "clutch_cooling_w_per_k", 30f),
            ClutchMaxTemperatureC = Float(obj, "clutch_max_temperature_c", 160f),
            HasC0 = Bool(obj, "has_c0", false),
            C0CapacityNm = Float(obj, "c0_capacity_nm", 1600f),
            C0EngageSeconds = Float(obj, "c0_engage_s", 0.16f),
            C0DisengageSeconds = Float(obj, "c0_disengage_s", 0.10f),
            MotorOnCommonShaft = Bool(obj, "motor_on_common_shaft", false),
            ManualClutch = Bool(obj, "manual_clutch", false),
            ClutchPedalFreeCapacityFraction = Float(obj, "clutch_pedal_free_capacity_fraction", 1f),
            ClutchPedalEngageThreshold = Float(obj, "clutch_pedal_engage_threshold", 0.35f),
            ClutchPedalBitePoint = Float(obj, "clutch_pedal_bite_point", 0.10f),
        };
    }

    private static DctDefinition ParseDct(JsonObject obj) {
        return new DctDefinition {
            OddGearRatios = FloatArray(obj, "odd_gear_ratios"),
            EvenGearRatios = FloatArray(obj, "even_gear_ratios"),
            ReverseGearRatio = Float(obj, "reverse_gear_ratio", 5f),
            ReverseShaft = Int(obj, "reverse_shaft", 2),
            K1CapacityNm = Float(obj, "k1_capacity_nm", 1900f),
            K2CapacityNm = Float(obj, "k2_capacity_nm", 1900f),
            LaunchSlipRpm = Float(obj, "launch_slip_rpm", 220f),
            LockSlipRpm = Float(obj, "lock_slip_rpm", 30f),
            LaunchPid = ParsePid(obj["launch_pid"] as JsonObject),
            SynchroCapacityNm = Float(obj, "synchro_capacity_nm", 400f),
            SynchroLockRpm = Float(obj, "synchro_lock_rpm", 25f),
            SynchroTimeoutSeconds = Float(obj, "synchro_timeout_s", 0.8f),
            PreselectSeconds = Float(obj, "preselect_s", 0.35f),
            HandoverSeconds = Float(obj, "handover_s", 0.35f),
            ClutchOpenSeconds = Float(obj, "clutch_open_s", 0.10f),
            ClutchCloseSeconds = Float(obj, "clutch_close_s", 0.16f),
            TorqueReductionSeconds = Float(obj, "torque_reduction_s", 0.10f),
            TorqueRestoreSeconds = Float(obj, "torque_restore_s", 0.12f),
            ShiftTimeoutSeconds = Float(obj, "shift_timeout_s", 2f),
            ClutchThermalMassJPerK = Float(obj, "clutch_thermal_mass_j_per_k", 16000f),
            ClutchCoolingWPerK = Float(obj, "clutch_cooling_w_per_k", 28f),
            ClutchMaxTemperatureC = Float(obj, "clutch_max_temperature_c", 160f),
        };
    }

    private static CvtDefinition ParseCvt(JsonObject obj) {
        var cvt = new CvtDefinition {
            RatioMin = Float(obj, "ratio_min", 0.45f),
            RatioMax = Float(obj, "ratio_max", 2.4f),
            RatioRatePerSec = Float(obj, "ratio_rate_per_s", 0.9f),
            CapacityNm = Float(obj, "capacity_nm", 1500f),
            CapacityAtMaxRatioFraction = Float(obj, "capacity_at_max_ratio_fraction", 0.65f),
            BeltSlipHeatFraction = Float(obj, "belt_slip_heat_fraction", 0.9f),
            LaunchClutchCapacityNm = Float(obj, "launch_clutch_capacity_nm", 1700f),
            LaunchSlipRpm = Float(obj, "launch_slip_rpm", 180f),
            LaunchPid = ParsePid(obj["launch_pid"] as JsonObject),
            DirectionClutchCapacityNm = Float(obj, "direction_clutch_capacity_nm", 1400f),
            DirectionEngageSeconds = Float(obj, "direction_engage_s", 0.12f),
            PrimaryInertiaKgM2 = Float(obj, "primary_inertia_kg_m2", 0.35f),
            SecondaryInertiaKgM2 = Float(obj, "secondary_inertia_kg_m2", 0.25f),
            OilPumpTorqueNm = Float(obj, "oil_pump_torque_nm", 25f),
            OilThermalMassJPerK = Float(obj, "oil_thermal_mass_j_per_k", 14000f),
            OilCoolingWPerK = Float(obj, "oil_cooling_w_per_k", 24f),
            MaxOilTemperatureC = Float(obj, "max_oil_temperature_c", 125f),
            TargetRpmPedalBoost = Float(obj, "target_rpm_pedal_boost", 900f),
            TargetRpmMin = Float(obj, "target_rpm_min", 700f),
            TargetRpmMax = Float(obj, "target_rpm_max", 2200f),
        };
        if (obj["target_map"] is JsonArray map) {
            foreach (JsonNode? point in map) {
                if (point is JsonArray pair && pair.Count >= 2) {
                    cvt.TargetMap.Add(new CvtTargetPoint(FloatValue(pair[0]), FloatValue(pair[1])));
                }
            }
        }
        return cvt;
    }

    private static SingleSpeedDefinition ParseSingleSpeed(JsonObject obj) {
        return new SingleSpeedDefinition {
            Ratio = Float(obj, "ratio", 6.2f),
            Efficiency = Float(obj, "efficiency", 0.96f),
            RegenEfficiency = Float(obj, "regen_efficiency", 0.95f),
            MaxMotorTorqueNm = Float(obj, "max_motor_torque_nm", 2200f),
            MaxRegenTorqueNm = Float(obj, "max_regen_torque_nm", 2200f),
            MaxMotorRpm = Float(obj, "max_motor_rpm", 6000f),
            ReductionIncludesFinalDrive = Bool(obj, "reduction_includes_final_drive", true),
        };
    }
}

/// <summary>Clone support for per-vehicle copies (never mutate the catalog-owned definition).</summary>
public static class TransmissionDefinitionCloning {
    public static TransmissionDefinition CloneForBinding(this TransmissionDefinition source, string bindingSource) {
        var copy = new TransmissionDefinition {
            Id = source.Id,
            Kind = source.Kind,
            DisplayName = source.DisplayName,
            SourceNote = source.SourceNote,
            BindingSource = bindingSource,
            InputInertiaKgM2 = source.InputInertiaKgM2,
            OutputInertiaKgM2 = source.OutputInertiaKgM2,
            Efficiency = source.Efficiency,
            ReverseEfficiency = source.ReverseEfficiency,
            ParasiticTorqueNm = source.ParasiticTorqueNm,
            FinalDriveRatio = source.FinalDriveRatio,
            FinalDriveSource = source.FinalDriveSource,
            Schedule = source.Schedule.Clone(),
            Engine = source.Engine?.Clone(),
            Planetary = source.Planetary,
            Amt = source.Amt,
            Dct = source.Dct,
            Cvt = source.Cvt,
            SingleSpeed = source.SingleSpeed,
        };
        return copy;
    }
}
