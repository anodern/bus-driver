using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BusDriver.Core.Vehicle.Powertrain;

/// <summary>
/// One data-driven powertrain profile binding: the vehicle identity keys it applies to plus the
/// engine-independent definition. Created only by <see cref="PowertrainProfileCatalog"/>.
/// </summary>
public sealed class PowertrainProfileBinding {
    /// <summary>Unique profile id from the catalog file.</summary>
    public string Id { get; init; } = "";

    /// <summary>Declared topology (battery electric or parallel hybrid).</summary>
    public PowertrainKind Kind { get; init; }

    /// <summary>Normalized game-relative SII path, e.g. <c>vehicle/driveable/bydbus1.sii</c>.</summary>
    public string VehiclePath { get; init; } = "";

    /// <summary>Optional SII unit name, e.g. <c>vehicle.bydbus1</c>.</summary>
    public string VehicleUnit { get; init; } = "";

    /// <summary>Optional file stem, e.g. <c>bydbus1</c>.</summary>
    public string VehicleStem { get; init; } = "";

    /// <summary>Human-readable display name for UI/logs.</summary>
    public string DisplayName { get; init; } = "";

    /// <summary>Effective parameter provenance note.</summary>
    public string SourceNote { get; init; } = "";

    /// <summary>Deserialized core definition (never null; hybrid entries are <see cref="HybridDefinition"/>).</summary>
    public ElectricPowertrainDefinition Definition { get; init; } = new();

    /// <summary>Hybrid definition when this binding is a parallel hybrid, otherwise null.</summary>
    public HybridDefinition? Hybrid => Definition as HybridDefinition;
}

/// <summary>
/// Engine-independent, data-driven powertrain profile catalog (P3+ operations): parses a JSON file
/// with <c>schema_version</c> and <c>profiles[]</c>, validates every profile with explicit
/// id-qualified errors, and resolves a profile from a vehicle SII path / unit / stem.
///
/// The catalog only converts/validates plain data; the Godot layer owns file/VFS IO and applies the
/// returned definition (it must copy the definition's values, never share mutable runtime state).
/// No Godot references, no file IO, no wall clock or static mutable state.
/// </summary>
public sealed class PowertrainProfileCatalog {
    /// <summary>Current catalog schema version; a different <c>schema_version</c> is rejected.</summary>
    public const int CurrentSchemaVersion = 1;

    static readonly JsonSerializerOptions JsonOptions = new() {
        IncludeFields = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    static readonly StringComparer KeyComparer = StringComparer.OrdinalIgnoreCase;

    readonly string _sourceName;
    readonly IReadOnlyList<PowertrainProfileBinding> _profiles;

    PowertrainProfileCatalog(string sourceName, IReadOnlyList<PowertrainProfileBinding> profiles) {
        _sourceName = sourceName;
        _profiles = profiles;
    }

    /// <summary>Logical source name of the catalog (file name / VFS path label), used in errors and notes.</summary>
    public string SourceName => _sourceName;

    /// <summary>Parsed and validated profiles, in file order.</summary>
    public IReadOnlyList<PowertrainProfileBinding> Profiles => _profiles;

    /// <summary>
    /// Parse and validate a catalog document. Returns false with an actionable, source-qualified error
    /// for empty/invalid JSON, bad schema version, empty profile list, invalid profile fields,
    /// duplicate ids or duplicate binding keys. Never throws for bad input.
    /// </summary>
    public static bool TryParse(string? json, string sourceName, out PowertrainProfileCatalog? catalog,
                                out string error) {
        catalog = null;
        string source = string.IsNullOrWhiteSpace(sourceName) ? "<catalog>" : sourceName.Trim();
        if (string.IsNullOrWhiteSpace(json)) {
            error = $"catalog '{source}': JSON is empty";
            return false;
        }

        CatalogDocument? document;
        try {
            document = JsonSerializer.Deserialize<CatalogDocument>(json, JsonOptions);
        } catch (JsonException exception) {
            error = $"catalog '{source}': invalid JSON: {exception.Message}";
            return false;
        }

        if (document == null) {
            error = $"catalog '{source}': JSON did not contain a catalog object";
            return false;
        }

        if (document.SchemaVersion == null) {
            error = $"catalog '{source}': missing schema_version (expected {CurrentSchemaVersion})";
            return false;
        }

        if (document.SchemaVersion.Value != CurrentSchemaVersion) {
            error = $"catalog '{source}': unsupported schema_version {document.SchemaVersion.Value} " +
                    $"(expected {CurrentSchemaVersion})";
            return false;
        }

        if (document.Profiles == null || document.Profiles.Count == 0) {
            error = $"catalog '{source}': catalog contains no profiles";
            return false;
        }

        var profiles = new List<PowertrainProfileBinding>(document.Profiles.Count);
        for (int index = 0; index < document.Profiles.Count; index++) {
            JsonElement element = document.Profiles[index];
            if (element.ValueKind != JsonValueKind.Object) {
                error = $"catalog '{source}': profile #{index + 1} is not an object";
                return false;
            }

            ProfileBindingDto? header;
            try {
                header = element.Deserialize<ProfileBindingDto>(JsonOptions);
            } catch (JsonException exception) {
                error = $"catalog '{source}': profile #{index + 1} has invalid JSON fields: " +
                        exception.Message;
                return false;
            }

            if (header == null) {
                error = $"catalog '{source}': profile #{index + 1} is empty";
                return false;
            }

            string id = CleanScalar(header.Id);
            if (id.Length == 0) {
                error = $"catalog '{source}': profile #{index + 1} is missing a non-empty id";
                return false;
            }

            if (!TryParseKind(header.Kind, out PowertrainKind kind, out string kindError)) {
                error = $"catalog '{source}': profile '{id}': {kindError}";
                return false;
            }

            string vehiclePath = NormalizePath(header.VehiclePath);
            string vehicleUnit = CleanScalar(header.VehicleUnit);
            string vehicleStem = CleanScalar(header.VehicleStem);
            if (vehiclePath.Length == 0 && vehicleUnit.Length == 0 && vehicleStem.Length == 0) {
                error = $"catalog '{source}': profile '{id}': at least one binding key is required " +
                        "(vehicle_path, vehicle_unit or vehicle_stem)";
                return false;
            }

            Type definitionType = kind == PowertrainKind.ParallelHybrid
                ? typeof(HybridDefinition)
                : typeof(ElectricPowertrainDefinition);
            ElectricPowertrainDefinition? definition;
            try {
                definition = (ElectricPowertrainDefinition?)element.Deserialize(definitionType, JsonOptions);
            } catch (JsonException exception) {
                error = $"catalog '{source}': profile '{id}': invalid definition JSON: " +
                        exception.Message;
                return false;
            }

            if (definition == null) {
                error = $"catalog '{source}': profile '{id}': definition could not be deserialized";
                return false;
            }

            definition.Kind = kind;
            string sourceNote = CleanScalar(header.SourceNote);
            if (sourceNote.Length == 0) {
                sourceNote = $"config: {source}";
            }

            definition.SourceNote = sourceNote;
            profiles.Add(new PowertrainProfileBinding {
                Id = id,
                Kind = kind,
                VehiclePath = vehiclePath,
                VehicleUnit = vehicleUnit,
                VehicleStem = vehicleStem,
                DisplayName = CleanScalar(header.DisplayName),
                SourceNote = sourceNote,
                Definition = definition,
            });
        }

        if (!ValidateUniqueIds(source, profiles, out error)) {
            return false;
        }

        if (!ValidateUniqueBindings(source, profiles, out error)) {
            return false;
        }

        foreach (PowertrainProfileBinding profile in profiles) {
            if (!TryValidateProfile(profile, out string validationError)) {
                error = $"catalog '{source}': profile '{profile.Id}': {validationError}";
                return false;
            }
        }

        catalog = new PowertrainProfileCatalog(source, profiles);
        error = "";
        return true;
    }

    /// <summary>Parse a catalog document, throwing <see cref="InvalidOperationException"/> with the reason.</summary>
    public static PowertrainProfileCatalog Parse(string json, string sourceName) {
        if (!TryParse(json, sourceName, out PowertrainProfileCatalog? catalog, out string error)) {
            throw new InvalidOperationException(error);
        }

        return catalog!;
    }

    /// <summary>
    /// Resolve a profile from the vehicle path / unit / stem keys. Precedence is
    /// path &gt; unit &gt; stem. A key with no match falls through to the next key; a key with multiple
    /// matches is a configuration ambiguity and returns false with an explicit error. No match at all
    /// returns true with <paramref name="binding"/> = null (diesel / unconfigured vehicle).
    /// </summary>
    public bool TryResolve(string? vehiclePath, string? vehicleUnit, string? vehicleStem,
                           out PowertrainProfileBinding? binding, out string error) {
        binding = null;
        error = "";

        string path = NormalizePath(vehiclePath);
        if (path.Length > 0) {
            if (TryMatchKey("vehicle_path", path, FindByKey(p => p.VehiclePath, path),
                            out binding, out error)) {
                return true;
            }

            if (error.Length > 0) {
                return false;
            }
        }

        string unit = CleanScalar(vehicleUnit);
        if (unit.Length > 0) {
            if (TryMatchKey("vehicle_unit", unit, FindByKey(p => p.VehicleUnit, unit),
                            out binding, out error)) {
                return true;
            }

            if (error.Length > 0) {
                return false;
            }
        }

        string stem = CleanScalar(vehicleStem);
        if (stem.Length > 0) {
            if (TryMatchKey("vehicle_stem", stem, FindByKey(p => p.VehicleStem, stem),
                            out binding, out error)) {
                return true;
            }

            if (error.Length > 0) {
                return false;
            }
        }

        return true; // no usable key or no match => unconfigured vehicle (diesel)
    }

    List<PowertrainProfileBinding> FindByKey(Func<PowertrainProfileBinding, string> selector, string key) {
        var matches = new List<PowertrainProfileBinding>();
        foreach (PowertrainProfileBinding profile in _profiles) {
            string candidate = selector(profile);
            if (candidate.Length > 0 && KeyComparer.Equals(candidate, key)) {
                matches.Add(profile);
            }
        }

        return matches;
    }

    static bool TryMatchKey(string keyName, string key,
                            List<PowertrainProfileBinding> matches,
                            out PowertrainProfileBinding? binding, out string error) {
        binding = null;
        error = "";
        if (matches.Count == 0) {
            return false;
        }

        if (matches.Count > 1) {
            var ids = new List<string>(matches.Count);
            foreach (PowertrainProfileBinding match in matches) {
                ids.Add(match.Id);
            }

            error = $"ambiguous {keyName} '{key}': matched profiles {string.Join(", ", ids)}";
            return false;
        }

        binding = matches[0];
        return true;
    }

    static bool ValidateUniqueIds(string source, List<PowertrainProfileBinding> profiles,
                                  out string error) {
        var ids = new Dictionary<string, PowertrainProfileBinding>(KeyComparer);
        foreach (PowertrainProfileBinding profile in profiles) {
            if (ids.TryGetValue(profile.Id, out PowertrainProfileBinding? existing)) {
                error = $"catalog '{source}': duplicate profile id '{profile.Id}' " +
                        $"(profiles '{existing.Id}' and '{profile.Id}')";
                return false;
            }

            ids.Add(profile.Id, profile);
        }

        error = "";
        return true;
    }

    static bool ValidateUniqueBindings(string source, List<PowertrainProfileBinding> profiles,
                                       out string error) {
        var keys = new Dictionary<string, string>(KeyComparer); // key -> profile id
        foreach (PowertrainProfileBinding profile in profiles) {
            if (!AddBindingKey(source, keys, "vehicle_path", profile.VehiclePath, profile.Id,
                               out error) ||
                !AddBindingKey(source, keys, "vehicle_unit", profile.VehicleUnit, profile.Id,
                               out error) ||
                !AddBindingKey(source, keys, "vehicle_stem", profile.VehicleStem, profile.Id,
                               out error)) {
                return false;
            }
        }

        error = "";
        return true;
    }

    static bool AddBindingKey(string source, Dictionary<string, string> keys, string keyName,
                              string value, string profileId, out string error) {
        if (value.Length == 0) {
            error = "";
            return true;
        }

        string composite = keyName + ":" + value;
        if (keys.TryGetValue(composite, out string? existingProfileId)) {
            error = $"catalog '{source}': duplicate {keyName} '{value}' on profiles " +
                    $"'{existingProfileId}' and '{profileId}'";
            return false;
        }

        keys.Add(composite, profileId);
        error = "";
        return true;
    }

    // ---------------------------------------------------------------------------------------
    // Validation
    // ---------------------------------------------------------------------------------------

    static bool TryValidateProfile(PowertrainProfileBinding profile, out string error) {
        var failures = new List<string>();
        ElectricPowertrainDefinition definition = profile.Definition;
        ElectricMotorDefinition motor = definition.Motor;
        BatteryDefinition battery = definition.Battery;
        ElectricDrivetrainDefinition drivetrain = definition.Drivetrain;
        TractionControlDefinition traction = definition.Traction;
        ChargingDefinition charging = definition.Charging;
        AccessoryDefinition accessories = definition.Accessories;
        HighVoltageDefinition highVoltage = definition.HighVoltage;
        var hybrid = definition as HybridDefinition;

        Positive(failures, "motor.peak_torque_nm", motor.PeakTorqueNm);
        NonNegative(failures, "motor.continuous_torque_nm", motor.ContinuousTorqueNm);
        Positive(failures, "motor.peak_power_kw", motor.PeakPowerKw);
        Positive(failures, "motor.max_speed_rpm", motor.MaxSpeedRpm);
        NonNegative(failures, "motor.inertia_kg_m2", motor.InertiaKgM2);
        Efficiency(failures, "motor.drive_efficiency", motor.DriveEfficiency);
        Efficiency(failures, "motor.regen_efficiency", motor.RegenEfficiency);
        NonNegative(failures, "motor.torque_response_tau_seconds", motor.TorqueResponseTauSeconds);
        NonNegative(failures, "motor.idle_electronics_kw", motor.IdleElectronicsKw);
        NonNegative(failures, "motor.standstill_loss_kw_at_peak", motor.StandstillLossKwAtPeak);
        Positive(failures, "motor.thermal_capacity_kj_per_kelvin", motor.ThermalCapacityKjPerKelvin);
        NonNegative(failures, "motor.cooling_kw_per_kelvin", motor.CoolingKwPerKelvin);
        Finite(failures, "motor.ambient_temp_c", motor.AmbientTempC);
        Finite(failures, "motor.derate_start_c", motor.DerateStartC);
        Finite(failures, "motor.derate_end_c", motor.DerateEndC);
        NonNegative(failures, "motor.max_regen_torque_nm", motor.MaxRegenTorqueNm);

        if (!System.Enum.IsDefined(typeof(MotorDriveModel), motor.DriveModel)) {
            failures.Add($"motor.drive_model value '{(int)motor.DriveModel}' is not a known MotorDriveModel");
        }

        if (!System.Enum.IsDefined(typeof(MotorAudioModel), definition.AudioModel)) {
            failures.Add($"audio_model value '{(int)definition.AudioModel}' is not a known MotorAudioModel");
        }

        if (motor.DriveModel == MotorDriveModel.ImVvvf) {
            InductionMotorDefinition induction = motor.Induction ?? new InductionMotorDefinition();
            if (induction.PolePairs < 1 || induction.PolePairs > 32) {
                failures.Add("motor.induction.pole_pairs must be within [1, 32]");
            }
            Positive(failures, "motor.induction.rated_slip", induction.RatedSlip);
            Positive(failures, "motor.induction.breakdown_slip", induction.BreakdownSlip);
            if (!(induction.BreakdownSlip > induction.RatedSlip)) {
                failures.Add("motor.induction.breakdown_slip must be greater than rated_slip");
            }
            Positive(failures, "motor.induction.base_frequency_hz", induction.BaseFrequencyHz);
            Positive(failures, "motor.induction.base_voltage_v", induction.BaseVoltageV);
            Positive(failures, "motor.induction.dc_bus_nominal_v", induction.DcBusNominalV);
            NonNegative(failures, "motor.induction.stator_resistance_ohm", induction.StatorResistanceOhm);
            NonNegative(failures, "motor.induction.iron_loss_kw_at_base", induction.IronLossKwAtBase);
            NonNegative(failures, "motor.induction.switching_loss_kw_at_nominal_carrier",
                        induction.SwitchingLossKwAtNominalCarrier);
            Positive(failures, "motor.induction.carrier_nominal_hz", induction.CarrierNominalHz);
            Positive(failures, "motor.induction.carrier_min_hz", induction.CarrierMinHz);
            Positive(failures, "motor.induction.carrier_max_hz", induction.CarrierMaxHz);
            if (!(induction.CarrierMaxHz > induction.CarrierMinHz)) {
                failures.Add("motor.induction.carrier_max_hz must be greater than carrier_min_hz");
            }
            if (!System.Enum.IsDefined(typeof(MotorModulationMode), induction.CarrierMode)) {
                failures.Add("motor.induction.carrier_mode is not a known MotorModulationMode");
            }
            Positive(failures, "motor.induction.synchronous_pulse_ratio", induction.SynchronousPulseRatio);
            if (!(induction.SegmentEdgeHighHz > induction.SegmentEdgeLowHz)) {
                failures.Add("motor.induction.segment_edge_high_hz must be greater than segment_edge_low_hz");
            }
            Positive(failures, "motor.induction.segment_carrier_low_hz", induction.SegmentCarrierLowHz);
            Positive(failures, "motor.induction.segment_carrier_mid_hz", induction.SegmentCarrierMidHz);
            Positive(failures, "motor.induction.segment_carrier_high_hz", induction.SegmentCarrierHighHz);
            NonNegative(failures, "motor.induction.segment_hysteresis_hz", induction.SegmentHysteresisHz);
            Positive(failures, "motor.induction.carrier_slew_hz_per_second",
                     induction.CarrierSlewHzPerSecond);
            NonNegative(failures, "motor.induction.stator_current_reference_arms",
                        induction.StatorCurrentReferenceArms);
            if (!string.IsNullOrWhiteSpace(induction.DriveProgram) &&
                !TractionProgramIdentifier.IsValid(induction.DriveProgram)) {
                failures.Add("motor.induction.drive_program must be a restricted program id " +
                             "(letters/digits/_/-/. only, no path separators or '..')");
            }
        }

        Positive(failures, "battery.usable_capacity_kwh", battery.UsableCapacityKwh);
        UnitInterval(failures, "battery.initial_soc", battery.InitialSoc);
        UnitInterval(failures, "battery.min_operating_soc", battery.MinOperatingSoc);
        UnitInterval(failures, "battery.max_operating_soc", battery.MaxOperatingSoc);
        if (failures.Count == 0 && !(battery.MinOperatingSoc < battery.MaxOperatingSoc)) {
            failures.Add("battery SOC operating window must satisfy min_operating_soc < max_operating_soc");
        }

        if (failures.Count == 0 &&
            (battery.InitialSoc < battery.MinOperatingSoc || battery.InitialSoc > battery.MaxOperatingSoc)) {
            failures.Add("battery.initial_soc must be inside [min_operating_soc, max_operating_soc]");
        }

        Positive(failures, "battery.max_discharge_power_kw", battery.MaxDischargePowerKw);
        Positive(failures, "battery.max_charge_power_kw", battery.MaxChargePowerKw);
        Efficiency(failures, "battery.discharge_efficiency", battery.DischargeEfficiency);
        Efficiency(failures, "battery.charge_efficiency", battery.ChargeEfficiency);
        Positive(failures, "battery.thermal_capacity_kj_per_kelvin", battery.ThermalCapacityKjPerKelvin);
        NonNegative(failures, "battery.cooling_kw_per_kelvin", battery.CoolingKwPerKelvin);
        Finite(failures, "battery.ambient_temp_c", battery.AmbientTempC);
        Finite(failures, "battery.discharge_derate_start_c", battery.DischargeDerateStartC);
        Finite(failures, "battery.discharge_derate_end_c", battery.DischargeDerateEndC);
        Finite(failures, "battery.charge_derate_start_c", battery.ChargeDerateStartC);
        Finite(failures, "battery.charge_derate_end_c", battery.ChargeDerateEndC);
        Finite(failures, "battery.charge_derate_start_low_c", battery.ChargeDerateStartLowC);
        Finite(failures, "battery.charge_derate_end_low_c", battery.ChargeDerateEndLowC);

        NonNegative(failures, "high_voltage.precharge_seconds", highVoltage.PrechargeSeconds);
        NonNegative(failures, "high_voltage.ready_seconds", highVoltage.ReadySeconds);
        NonNegative(failures, "high_voltage.shutdown_seconds", highVoltage.ShutdownSeconds);
        NonNegative(failures, "high_voltage.fault_reset_seconds", highVoltage.FaultResetSeconds);
        NonNegative(failures, "high_voltage.plug_engage_seconds", highVoltage.PlugEngageSeconds);
        NonNegative(failures, "high_voltage.plug_release_seconds", highVoltage.PlugReleaseSeconds);

        NonNegative(failures, "accessories.steady_low_voltage_kw", accessories.SteadyLowVoltageKw);
        NonNegative(failures, "accessories.power_steering_kw", accessories.PowerSteeringKw);
        NonNegative(failures, "accessories.hvac_kw", accessories.HvacKw);
        NonNegative(failures, "accessories.hvac_heating_kw", accessories.HvacHeatingKw);
        Finite(failures, "accessories.hvac_heating_below_c", accessories.HvacHeatingBelowC);
        NonNegative(failures, "accessories.battery_heater_kw", accessories.BatteryHeaterKw);
        Finite(failures, "accessories.battery_heater_below_c", accessories.BatteryHeaterBelowC);
        NonNegative(failures, "accessories.cooling_fan_base_kw", accessories.CoolingFanBaseKw);
        NonNegative(failures, "accessories.cooling_fan_per_kelvin_kw",
                    accessories.CoolingFanPerKelvinKw);
        NonNegative(failures, "accessories.air_compressor_kw", accessories.AirCompressorKw);
        Finite(failures, "accessories.compressor_on_pressure_bar",
               accessories.CompressorOnPressureBar);
        Finite(failures, "accessories.compressor_off_pressure_bar",
               accessories.CompressorOffPressureBar);

        Positive(failures, "drivetrain.reduction_ratio", drivetrain.ReductionRatio);
        Efficiency(failures, "drivetrain.drive_efficiency", drivetrain.DriveEfficiency);
        Efficiency(failures, "drivetrain.regen_efficiency", drivetrain.RegenEfficiency);
        Positive(failures, "drivetrain.wheel_radius_m", drivetrain.WheelRadiusM);
        if (drivetrain.DrivenAxleCount < 1) {
            failures.Add("drivetrain.driven_axle_count must be >= 1");
        }

        NonNegative(failures, "traction.max_torque_slope_nm_per_second",
                    traction.MaxTorqueSlopeNmPerSecond);
        NonNegative(failures, "traction.creep_torque_nm", traction.CreepTorqueNm);
        NonNegative(failures, "traction.creep_full_torque_speed_ms", traction.CreepFullTorqueSpeedMs);
        NonNegative(failures, "traction.creep_max_speed_ms", traction.CreepMaxSpeedMs);
        NonNegative(failures, "traction.direction_change_max_speed_ms",
                    traction.DirectionChangeMaxSpeedMs);
        NonNegative(failures, "traction.regen_coast_torque_nm", traction.RegenCoastTorqueNm);
        NonNegative(failures, "traction.regen_pedal_torque_nm", traction.RegenPedalTorqueNm);
        UnitInterval(failures, "traction.regen_blend_start_fraction", traction.RegenBlendStartFraction);
        UnitInterval(failures, "traction.regen_blend_full_fraction", traction.RegenBlendFullFraction);
        NonNegative(failures, "traction.regen_min_speed_ms", traction.RegenMinSpeedMs);
        NonNegative(failures, "traction.regen_fade_speed_ms", traction.RegenFadeSpeedMs);
        NonNegative(failures, "traction.max_regen_power_kw", traction.MaxRegenPowerKw);

        Positive(failures, "charging.max_charge_power_kw", charging.MaxChargePowerKw);
        NonNegative(failures, "charging.plug_in_seconds", charging.PlugInSeconds);
        UnitInterval(failures, "charging.plateau_soc", charging.PlateauSoc);
        UnitInterval(failures, "charging.cutoff_soc", charging.CutoffSoc);
        Positive(failures, "charging.taper_exponent", charging.TaperExponent);
        if (failures.Count == 0 && !(charging.PlateauSoc < charging.CutoffSoc)) {
            failures.Add("charging curve must satisfy plateau_soc < cutoff_soc");
        }

        NonNegative(failures, "battery_mass_kg", definition.BatteryMassKg);
        NonNegative(failures, "motor_mass_kg", definition.MotorMassKg);

        if (hybrid != null) {
            Positive(failures, "engine_idle_rpm", hybrid.EngineIdleRpm);
            Positive(failures, "engine_start_rpm", hybrid.EngineStartRpm);
            Positive(failures, "engine_start_seconds", hybrid.EngineStartSeconds);
            Positive(failures, "engine_stop_seconds", hybrid.EngineStopSeconds);
            Positive(failures, "engine_crank_torque_nm", hybrid.EngineCrankTorqueNm);
            Positive(failures, "engine_inertia_kg_m2", hybrid.EngineInertiaKgM2);
            Positive(failures, "c0_capacity_nm", hybrid.C0CapacityNm);
            UnitInterval(failures, "soc_start_engine_below", hybrid.SocStartEngineBelow);
            UnitInterval(failures, "soc_stop_engine_above", hybrid.SocStopEngineAbove);
            UnitInterval(failures, "soc_force_start_below", hybrid.SocForceStartBelow);
            NonNegative(failures, "min_engine_run_seconds", hybrid.MinEngineRunSeconds);
            NonNegative(failures, "min_engine_off_seconds", hybrid.MinEngineOffSeconds);
            NonNegative(failures, "engine_start_min_speed_ms", hybrid.EngineStartMinSpeedMs);
            UnitInterval(failures, "assist_soc_floor", hybrid.AssistSocFloor);
            UnitInterval(failures, "charge_soc_ceiling", hybrid.ChargeSocCeiling);
            Positive(failures, "amt_shift_seconds", hybrid.AmtShiftSeconds);
            Positive(failures, "amt_torque_ramp_seconds", hybrid.AmtTorqueRampSeconds);

            if (failures.Count == 0 &&
                !(hybrid.SocForceStartBelow < hybrid.SocStartEngineBelow &&
                  hybrid.SocStartEngineBelow < hybrid.SocStopEngineAbove)) {
                failures.Add("hybrid SOC thresholds must satisfy soc_force_start_below < " +
                             "soc_start_engine_below < soc_stop_engine_above");
            }
        } else if (profile.Kind == PowertrainKind.ParallelHybrid) {
            failures.Add("parallel_hybrid profile definition is not a HybridDefinition");
        }

        error = failures.Count == 0 ? "" : string.Join("; ", failures);
        return failures.Count == 0;
    }

    static void Positive(List<string> failures, string name, float value) {
        if (!float.IsFinite(value) || !(value > 0f)) {
            failures.Add($"{name} must be > 0 and finite");
        }
    }

    static void NonNegative(List<string> failures, string name, float value) {
        if (!float.IsFinite(value) || value < 0f) {
            failures.Add($"{name} must be >= 0 and finite");
        }
    }

    static void Finite(List<string> failures, string name, float value) {
        if (!float.IsFinite(value)) {
            failures.Add($"{name} must be finite");
        }
    }

    static void UnitInterval(List<string> failures, string name, float value) {
        if (!float.IsFinite(value) || value < 0f || value > 1f) {
            failures.Add($"{name} must be inside [0,1]");
        }
    }

    static void Efficiency(List<string> failures, string name, float value) {
        if (!float.IsFinite(value) || !(value > 0f) || value > 1f) {
            failures.Add($"{name} must be in (0,1]");
        }
    }

    // ---------------------------------------------------------------------------------------
    // Small helpers
    // ---------------------------------------------------------------------------------------

    static bool TryParseKind(string? raw, out PowertrainKind kind, out string error) {
        string normalized = CleanScalar(raw).ToLowerInvariant();
        switch (normalized) {
            case "battery_electric":
                kind = PowertrainKind.BatteryElectric;
                error = "";
                return true;
            case "parallel_hybrid":
                kind = PowertrainKind.ParallelHybrid;
                error = "";
                return true;
            case "":
                kind = PowertrainKind.Diesel;
                error = "missing kind (expected battery_electric or parallel_hybrid)";
                return false;
            case "diesel":
                kind = PowertrainKind.Diesel;
                error = "kind 'diesel' is not an electrified profile " +
                        "(expected battery_electric or parallel_hybrid)";
                return false;
            default:
                kind = PowertrainKind.Diesel;
                error = $"unknown kind '{CleanScalar(raw)}' " +
                        "(expected battery_electric or parallel_hybrid)";
                return false;
        }
    }

    static string NormalizePath(string? raw) {
        string path = CleanScalar(raw).Replace('\\', '/');
        while (path.StartsWith('/')) {
            path = path.Substring(1);
        }

        return path.Trim();
    }

    static string CleanScalar(string? raw) => raw == null ? "" : raw.Trim().Trim('"', '\'').Trim();

    // ---------------------------------------------------------------------------------------
    // JSON DTOs (binding-level fields only; definition fields deserialize into the definition)
    // ---------------------------------------------------------------------------------------

    sealed class CatalogDocument {
        public int? SchemaVersion { get; set; }

        public List<JsonElement>? Profiles { get; set; }
    }

    sealed class ProfileBindingDto {
        public string? Id { get; set; }

        public string? Kind { get; set; }

        public string? VehiclePath { get; set; }

        public string? VehicleUnit { get; set; }

        public string? VehicleStem { get; set; }

        public string? DisplayName { get; set; }

        public string? SourceNote { get; set; }
    }
}
