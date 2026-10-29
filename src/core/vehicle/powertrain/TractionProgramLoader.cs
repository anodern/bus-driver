using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using BusDriver.Core.Vfs;

namespace BusDriver.Core.Vehicle.Powertrain;

/// <summary>
/// TP1 VFS loader for data-driven traction programs
/// (docs/vvvf-traction-program-design.md §7.1).
///
/// <para><b>Path</b>: <c>powertrain/drive_programs/&lt;id&gt;.json</c>, read only through
/// <see cref="IVirtualFileSystem"/> (the game uses <c>GamePaths.Vfs</c>). Program ids are restricted
/// identifiers; URL schemes, drive letters, absolute paths and <c>..</c> are rejected before any file
/// is opened.</para>
///
/// <para><b>Failure policy</b>: a missing/invalid program never throws and never silently claims the
/// program loaded. <see cref="Load"/> returns null with <see cref="DriveProgramStatus.Legacy"/>
/// (no program configured), <see cref="DriveProgramStatus.InvalidFallback"/> (explicit reference that
/// failed to load/compile) and a human-readable message; the caller then keeps the verified legacy
/// carrier path.</para>
///
/// <para><b>Revision</b>: FNV-1a of the raw JSON, so a reloaded/changed file yields a different
/// <see cref="CompiledTractionProgram.Revision"/> without per-step hashing.</para>
/// </summary>
public static class TractionProgramLoader {
    /// <summary>VFS directory holding program JSON files (project <c>config/powertrain/drive_programs/</c>).</summary>
    public const string DirectoryVfsPath = "powertrain/drive_programs";

    /// <summary>Maximum program file size; larger files are rejected instead of parsed.</summary>
    public const int MaxProgramBytes = 256 * 1024;

    /// <summary>Environment variable used for developer A/B program selection (Godot layer applies it).</summary>
    public const string ProgramOverrideEnvVariable = "BUSDRIVER_DRIVE_PROGRAM";

    /// <summary>Human-readable VFS path for <paramref name="programId"/>.</summary>
    public static string VfsPathFor(string programId) => $"{DirectoryVfsPath}/{programId}.json";

    /// <summary>
    /// Resolve the effective program id from the profile's configured id plus an optional developer
    /// override. Returns the configured id when <paramref name="overrideValue"/> is empty; a
    /// <c>legacy|none|off|disabled</c> override disables the program (status Legacy, legacy path);
    /// anything else replaces the id for A/B comparison. Never validates the id (the loader does).
    /// </summary>
    public static string ResolveProgramId(string? configuredId, string? overrideValue,
                                          out bool disabled, out string note) {
        disabled = false;
        note = "";
        string configured = (configuredId ?? "").Trim();

        if (!string.IsNullOrWhiteSpace(overrideValue)) {
            string value = overrideValue.Trim();
            if (value.Equals("legacy", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("none", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("off", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("disabled", StringComparison.OrdinalIgnoreCase)) {
                disabled = true;
                note = $"{ProgramOverrideEnvVariable}={value}: drive program disabled for A/B (legacy path)";
                return "";
            }

            note = $"{ProgramOverrideEnvVariable}={value}: program id overridden " +
                   $"(profile configured '{configured}')";
            return value;
        }

        return configured;
    }

    /// <summary>
    /// Load and compile <paramref name="programId"/> from <paramref name="vfs"/>. A null/empty id
    /// yields <see cref="DriveProgramStatus.Legacy"/> (no program configured). Never throws.
    /// </summary>
    public static CompiledTractionProgram? Load(IVirtualFileSystem? vfs, string? programId,
                                                in TractionProgramHardwareLimits limits,
                                                out DriveProgramStatus status, out string message) {
        string id = (programId ?? "").Trim();
        if (id.Length == 0) {
            status = DriveProgramStatus.Legacy;
            message = "no drive program configured: legacy carrier path";
            return null;
        }

        if (!TractionProgramIdentifier.IsValid(id)) {
            status = DriveProgramStatus.InvalidFallback;
            message = $"invalid drive program id '{id}': restricted identifiers only " +
                      "(no path separators, URL schemes, drive letters or '..')";
            return null;
        }

        string vfsPath = VfsPathFor(id);
        if (vfs == null || ReferenceEquals(vfs, NullVfs.Instance)) {
            status = DriveProgramStatus.InvalidFallback;
            message = $"no VFS mounted: drive program '{id}' cannot be read ('{vfsPath}'); legacy path";
            return null;
        }

        string json;
        try {
            if (!vfs.Exists(vfsPath)) {
                status = DriveProgramStatus.InvalidFallback;
                message = $"drive program '{id}' not found at '/{vfsPath}'; legacy path";
                return null;
            }

            json = ReadText(vfs, vfsPath);
        } catch (Exception exception) {
            status = DriveProgramStatus.InvalidFallback;
            message = $"cannot read drive program '/{vfsPath}': {exception.GetType().Name}: " +
                      $"{exception.Message}; legacy path";
            return null;
        }

        return LoadFromText(json, vfsPath, id, limits, out status, out message);
    }

    /// <summary>
    /// Parse/compile program JSON text (no IO). Used by <see cref="Load"/> and by tests/tools that
    /// already have the text. <paramref name="expectedId"/> is the file/id contract; a mismatch is a
    /// configuration error (never silently load a different program than requested).
    /// </summary>
    public static CompiledTractionProgram? LoadFromText(string? json, string sourcePath,
                                                        string? expectedId,
                                                        in TractionProgramHardwareLimits limits,
                                                        out DriveProgramStatus status, out string message) {
        status = DriveProgramStatus.InvalidFallback;
        if (string.IsNullOrWhiteSpace(json)) {
            message = $"{sourcePath}: drive program JSON is empty";
            return null;
        }

        if (json.Length > MaxProgramBytes) {
            message = $"{sourcePath}: drive program exceeds the {MaxProgramBytes} byte limit";
            return null;
        }

        TractionProgramDefinition? definition;
        try {
            definition = TractionProgramJsonParser.Parse(json, sourcePath);
        } catch (FormatException exception) {
            message = exception.Message;
            return null;
        }

        string expected = (expectedId ?? "").Trim();
        if (expected.Length > 0 && definition != null &&
            !string.Equals(definition.Id, expected, StringComparison.OrdinalIgnoreCase)) {
            message = $"{sourcePath} $.id: program id '{definition.Id}' does not match the requested " +
                      $"id '{expected}'";
            return null;
        }

        uint revision = Fnv1a(json);
        if (!TractionProgramCompiler.TryCompile(definition, sourcePath, revision, limits,
                                                out CompiledTractionProgram? program, out string error)) {
            message = error;
            return null;
        }

        status = DriveProgramStatus.Loaded;
        message = $"loaded '{sourcePath}' (id '{program!.Id}', revision {revision:X8}, " +
                  $"{program.StageCount} stages, {program.Transitions.Length} transitions)";
        return program;
    }

    static uint Fnv1a(string text) {
        uint hash = 2166136261u;
        for (int i = 0; i < text.Length; i++) {
            hash ^= text[i];
            hash *= 16777619u;
        }

        return hash;
    }

    static string ReadText(IVirtualFileSystem vfs, string vfsPath) {
        using Stream stream = vfs.OpenRead(vfsPath);
        using var memory = new MemoryStream();
        byte[] buffer = new byte[8192];
        int total = 0;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0) {
            total += read;
            if (total > MaxProgramBytes) {
                throw new FormatException($"'{vfsPath}' exceeds the {MaxProgramBytes} byte read limit");
            }

            memory.Write(buffer, 0, read);
        }

        string json = Encoding.UTF8.GetString(memory.GetBuffer(), 0, (int)memory.Length);
        if (json.Length > 0 && json[0] == '\uFEFF') {
            json = json[1..];
        }

        return json;
    }
}

/// <summary>
/// JSON parser for the traction-program author schema (§7.2). Strict about types, ranges and
/// supported capability values; unknown object keys are ignored for forward compatibility, but an
/// unsupported *known* capability value (overmodulation, six-step, FOC, expression guards) is
/// rejected — it must never be accepted merely because the field could be deserialized.
/// </summary>
internal static class TractionProgramJsonParser {
    const int MaxSchemaVersion = 2;

    public static TractionProgramDefinition Parse(string jsonText, string sourcePath) {
        JsonDocument document;
        try {
            document = JsonDocument.Parse(jsonText, new JsonDocumentOptions {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
        } catch (JsonException exception) {
            throw new FormatException($"{sourcePath} $: invalid JSON: {exception.Message}");
        }

        using (document) {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) {
                throw Error(sourcePath, "$", "root must be a JSON object");
            }

            if (!root.TryGetProperty("schema_version", out JsonElement schemaElement)) {
                throw Error(sourcePath, "$.schema_version", "is required (expected 1 or 2)");
            }

            int schema = ReadInt(schemaElement, sourcePath, "$.schema_version", 1, MaxSchemaVersion);
            var definition = new TractionProgramDefinition { SchemaVersion = schema };

            definition.Id = ReadRequiredString(root, "id", sourcePath, "$");
            if (!TractionProgramIdentifier.IsValid(definition.Id)) {
                throw Error(sourcePath, "$.id", $"'{definition.Id}' is not a valid restricted program id");
            }

            definition.ControlStrategy = ReadControlStrategy(root, sourcePath);
            definition.WaveformFamily = ReadWaveformFamily(root, sourcePath);
            definition.ModulationRegion = ReadModulationRegion(root, sourcePath);
            definition.IdlePolicy = ReadIdlePolicy(root, sourcePath);
            definition.AudioTransitionSeconds = ReadOptionalFloat(
                root, "audio_transition_seconds", 0.08f, sourcePath, "$", 0f,
                TractionProgramLimits.MaxAudioTransitionSeconds);
            if (schema >= 2) {
                definition.Schedule = ParseSchedule(root, sourcePath);
                definition.Source = ParseSource(root, sourcePath);
            }

            definition.Curves = ParseCurves(root, sourcePath);
            definition.Stages = ParseStages(root, sourcePath, schema);
            definition.Branches = ParseBranches(root, sourcePath, schema);
            definition.FallbackStage = ReadOptionalString(root, "fallback_stage") ?? "";
            definition.Synchronization = ParseSynchronization(root, sourcePath);
            return definition;
        }
    }

    static TractionScheduleDefinition ParseSchedule(JsonElement root, string sourcePath) {
        if (!root.TryGetProperty("schedule", out JsonElement element) ||
            element.ValueKind != JsonValueKind.Object) {
            throw Error(sourcePath, "$.schedule", "is required for schema v2");
        }

        var schedule = new TractionScheduleDefinition();
        string axis = (ReadOptionalString(element, "axis") ?? "electrical_hz_abs").Trim();
        switch (axis.ToLowerInvariant()) {
            case "electrical_hz_abs":
                schedule.Axis = TractionScheduleAxis.ElectricalHzAbs;
                schedule.Unit = ReadOptionalString(element, "unit") ?? "Hz";
                break;
            case "vehicle_speed_kph_abs":
                schedule.Axis = TractionScheduleAxis.VehicleSpeedKphAbs;
                schedule.Unit = ReadOptionalString(element, "unit") ?? "km/h";
                break;
            default:
                throw Error(sourcePath, "$.schedule.axis",
                    $"unsupported schedule axis '{axis}' (expected electrical_hz_abs or vehicle_speed_kph_abs)");
        }

        schedule.EntryHysteresis = ReadOptionalFloat(
            element, "entry_hysteresis", 0f, sourcePath, "$.schedule", 0f, 1000f);

        string redispatch = (ReadOptionalString(element, "redispatch") ?? "none").Trim();
        switch (redispatch.ToLowerInvariant()) {
            case "none":
                schedule.Redispatch = TractionRedispatchMode.None;
                break;
            case "window":
                schedule.Redispatch = TractionRedispatchMode.Window;
                break;
            default:
                throw Error(sourcePath, "$.schedule.redispatch",
                    $"unsupported redispatch mode '{redispatch}' (expected none or window)");
        }

        return schedule;
    }

    static TractionSourceMetadataDefinition ParseSource(JsonElement root, string sourcePath) {
        var source = new TractionSourceMetadataDefinition();
        if (!root.TryGetProperty("source", out JsonElement element)) {
            return source;
        }

        if (element.ValueKind != JsonValueKind.Object) {
            throw Error(sourcePath, "$.source", "must be a JSON object");
        }

        source.SourceType = ReadOptionalString(element, "source_type") ?? "";
        source.KnownParameters = ReadOptionalString(element, "known_parameters") ?? "";
        source.AssumptionParameters = ReadOptionalString(element, "assumption_parameters") ?? "";
        source.AlgorithmVersion = ReadOptionalString(element, "algorithm_version") ?? "";
        source.VendorCalibrated = ReadOptionalBool(element, "vendor_calibrated", false);
        return source;
    }

    static List<TractionCurveDefinition> ParseCurves(JsonElement root, string sourcePath) {
        var curves = new List<TractionCurveDefinition>();
        if (!root.TryGetProperty("curves", out JsonElement curvesElement)) {
            return curves;
        }

        if (curvesElement.ValueKind != JsonValueKind.Object) {
            throw Error(sourcePath, "$.curves", "must be an object keyed by curve id");
        }

        int index = 0;
        foreach (JsonProperty property in curvesElement.EnumerateObject()) {
            string path = $"$.curves.{property.Name}";
            if (property.Value.ValueKind != JsonValueKind.Object) {
                throw Error(sourcePath, path, "must be a JSON object");
            }

            var curve = new TractionCurveDefinition {
                Id = property.Name,
                Input = ReadOptionalString(property.Value, "input") ?? "electrical_hz_abs",
                OutputUnit = ReadOptionalString(property.Value, "output_unit") ?? "hz",
                Interpolation = ReadOptionalString(property.Value, "interpolation") ?? "linear_clamped",
            };

            if (!property.Value.TryGetProperty("points", out JsonElement pointsElement)) {
                throw Error(sourcePath, $"{path}.points", "is required");
            }

            if (pointsElement.ValueKind != JsonValueKind.Array) {
                throw Error(sourcePath, $"{path}.points", "must be an array of [x, y] pairs");
            }

            int count = pointsElement.GetArrayLength();
            if (count < 2 || count > TractionProgramLimits.MaxPointsPerCurve) {
                throw Error(sourcePath, $"{path}.points",
                    $"must contain 2..{TractionProgramLimits.MaxPointsPerCurve} points (got {count})");
            }

            int pointIndex = 0;
            foreach (JsonElement point in pointsElement.EnumerateArray()) {
                string pointPath = $"{path}.points[{pointIndex}]";
                if (point.ValueKind != JsonValueKind.Array || point.GetArrayLength() != 2) {
                    throw Error(sourcePath, pointPath, "must be a two-element [x, y] array");
                }

                float x = ReadFloat(point[0], sourcePath, pointPath + "[0]", 0f, 1_000_000f);
                float y = ReadFloat(point[1], sourcePath, pointPath + "[1]", 0f, 20000f);
                curve.Points.Add(new TractionCurvePoint(x, y));
                pointIndex++;
            }

            curves.Add(curve);
            index++;
        }

        _ = index;
        return curves;
    }

    static List<TractionStageDefinition> ParseStages(JsonElement root, string sourcePath, int schema) {
        var stages = new List<TractionStageDefinition>();
        if (!root.TryGetProperty("stages", out JsonElement stagesElement)) {
            throw Error(sourcePath, "$.stages", "is required");
        }

        if (stagesElement.ValueKind != JsonValueKind.Array) {
            throw Error(sourcePath, "$.stages", "must be an array");
        }

        int index = 0;
        foreach (JsonElement element in stagesElement.EnumerateArray()) {
            string path = $"$.stages[{index}]";
            if (element.ValueKind != JsonValueKind.Object) {
                throw Error(sourcePath, path, "must be a JSON object");
            }

            var stage = new TractionStageDefinition {
                Id = ReadRequiredString(element, "id", sourcePath, path),
                MinHoldSeconds = ReadOptionalFloat(
                    element, "min_hold_seconds", 0f, sourcePath, path, 0f, 10f),
                AcousticMap = ReadOptionalString(element, "acoustic_map") ?? "",
            };

            if (schema >= 2) {
                stage.CarrierTransition = ParseCarrierTransition(
                    ReadOptionalString(element, "carrier_transition"), sourcePath,
                    $"{path}.carrier_transition");
                if (!element.TryGetProperty("modulation", out JsonElement modulationElement) ||
                    modulationElement.ValueKind != JsonValueKind.Object) {
                    throw Error(sourcePath, $"{path}.modulation",
                        "is required for schema v2 stages");
                }

                stage.Modulation = ParseStageModulation(modulationElement, sourcePath,
                                                        $"{path}.modulation");
            } else {
                if (!element.TryGetProperty("carrier", out JsonElement carrierElement) ||
                    carrierElement.ValueKind != JsonValueKind.Object) {
                    throw Error(sourcePath, $"{path}.carrier", "is required and must be an object");
                }

                stage.Carrier = ParseCarrier(carrierElement, sourcePath, $"{path}.carrier");
            }

            stages.Add(stage);
            index++;
        }

        return stages;
    }

    static TractionStageModulationDefinition ParseStageModulation(JsonElement element,
                                                                  string sourcePath, string path) {
        var modulation = new TractionStageModulationDefinition {
            Kind = ReadRequiredString(element, "kind", sourcePath, path),
            Algorithm = ReadOptionalString(element, "algorithm") ?? "",
            PulseNumber = ReadOptionalInt(element, "pulse_number", 0, sourcePath, path, 0, 2000),
        };

        string kind = modulation.Kind.Trim().ToLowerInvariant();
        if (kind == "asynchronous_pwm") {
            if (!element.TryGetProperty("carrier", out JsonElement carrierElement) ||
                carrierElement.ValueKind != JsonValueKind.Object) {
                throw Error(sourcePath, $"{path}.carrier", "is required for asynchronous_pwm");
            }

            modulation.Carrier = ParseCarrier(carrierElement, sourcePath, $"{path}.carrier");
        } else if (kind == "corner_fold") {
            if (!element.TryGetProperty("fold_angle_deg", out JsonElement foldElement) ||
                foldElement.ValueKind != JsonValueKind.Array || foldElement.GetArrayLength() != 2) {
                throw Error(sourcePath, $"{path}.fold_angle_deg",
                    "must be a two-element [start, end] array for corner_fold");
            }

            modulation.FoldAngleStartDeg = ReadFloat(foldElement[0], sourcePath,
                $"{path}.fold_angle_deg[0]", 0f, 30f);
            modulation.FoldAngleEndDeg = ReadFloat(foldElement[1], sourcePath,
                $"{path}.fold_angle_deg[1]", 0f, 30f);
        }

        return modulation;
    }

    static CarrierTransitionKind ParseCarrierTransition(string? value, string sourcePath, string path) {
        if (string.IsNullOrWhiteSpace(value)) {
            return CarrierTransitionKind.Slew;
        }

        switch (value.Trim().ToLowerInvariant()) {
            case "slew":
                return CarrierTransitionKind.Slew;
            case "step":
                return CarrierTransitionKind.Step;
            case "phase_boundary":
                return CarrierTransitionKind.PhaseBoundary;
            default:
                throw Error(sourcePath, path,
                    $"unsupported carrier transition '{value}' (expected slew, step or phase_boundary)");
        }
    }

    static TractionCarrierDefinition ParseCarrier(JsonElement element, string sourcePath, string path) {
        var carrier = new TractionCarrierDefinition {
            Relation = ReadRelation(element, sourcePath, path + ".relation"),
            HysteresisHz = ReadOptionalFloat(element, "hysteresis_hz", 4f, sourcePath, path, 0f, 100f),
        };

        string? law = ReadOptionalString(element, "law");
        carrier.Law = carrier.Relation == MotorCarrierRelation.Synchronous && law == null
            ? MotorCarrierLaw.NotApplicable
            : ParseCarrierLaw(law, sourcePath, path + ".law");

        switch (carrier.Relation) {
            case MotorCarrierRelation.Synchronous:
                carrier.PulseRatio = ReadRequiredFloat(
                    element, "pulse_ratio", sourcePath, path, 2f, 2000f);
                break;
            case MotorCarrierRelation.Asynchronous:
                switch (carrier.Law) {
                    case MotorCarrierLaw.Fixed:
                        carrier.FrequencyHz = ReadRequiredFloat(
                            element, "frequency_hz", sourcePath, path, 0.0001f, 20000f);
                        break;
                    case MotorCarrierLaw.Curve:
                        carrier.Curve = ReadRequiredString(element, "curve", sourcePath, path);
                        break;
                    case MotorCarrierLaw.Piecewise:
                        carrier.Segments = ParseSegments(element, sourcePath, path);
                        break;
                }

                break;
            default:
                throw Error(sourcePath, path + ".relation",
                    "must be \"asynchronous\" or \"synchronous\"");
        }

        return carrier;
    }

    static List<TractionCarrierSegmentDefinition> ParseSegments(JsonElement parent, string sourcePath,
                                                                string path) {
        if (!parent.TryGetProperty("segments", out JsonElement array) ||
            array.ValueKind != JsonValueKind.Array) {
            throw Error(sourcePath, path + ".segments", "is required and must be an array");
        }

        var segments = new List<TractionCarrierSegmentDefinition>();
        int index = 0;
        foreach (JsonElement element in array.EnumerateArray()) {
            string segmentPath = $"{path}.segments[{index}]";
            if (element.ValueKind != JsonValueKind.Object) {
                throw Error(sourcePath, segmentPath, "must be a JSON object");
            }

            segments.Add(new TractionCarrierSegmentDefinition(
                ReadRequiredFloat(element, "max_electrical_hz", sourcePath, segmentPath, 0.0001f, 1_000_000f),
                ReadRequiredFloat(element, "carrier_hz", sourcePath, segmentPath, 0.0001f, 20000f)));
            index++;
        }

        return segments;
    }

    static List<TractionBranchDefinition> ParseBranches(JsonElement root, string sourcePath, int schema) {
        var branches = new List<TractionBranchDefinition>();
        if (!root.TryGetProperty("branches", out JsonElement branchesElement)) {
            throw Error(sourcePath, "$.branches", "is required");
        }

        if (branchesElement.ValueKind != JsonValueKind.Object) {
            throw Error(sourcePath, "$.branches", "must be an object keyed by branch kind");
        }

        foreach (JsonProperty property in branchesElement.EnumerateObject()) {
            string path = $"$.branches.{property.Name}";
            TractionBranchKind kind;
            switch (property.Name.ToLowerInvariant()) {
                case "motoring":
                    kind = TractionBranchKind.Motoring;
                    break;
                case "regenerating":
                    kind = TractionBranchKind.Regenerating;
                    break;
                case "coasting":
                    kind = TractionBranchKind.Coasting;
                    break;
                default:
                    throw Error(sourcePath, path,
                        "unknown branch (expected motoring, regenerating or coasting)");
            }

            if (property.Value.ValueKind != JsonValueKind.Object) {
                throw Error(sourcePath, path, "must be a JSON object");
            }

            var branch = new TractionBranchDefinition { Kind = kind, Id = property.Name };
            branch.EntryRegions = ParseEntryRegions(property.Value, sourcePath, path, schema);
            branch.Transitions = ParseTransitions(property.Value, sourcePath, path);
            branches.Add(branch);
        }

        return branches;
    }

    static List<TractionEntryRegionDefinition> ParseEntryRegions(JsonElement branch, string sourcePath,
                                                                 string branchPath, int schema) {
        var regions = new List<TractionEntryRegionDefinition>();
        if (!branch.TryGetProperty("entry_regions", out JsonElement array)) {
            throw Error(sourcePath, branchPath + ".entry_regions", "is required");
        }

        if (array.ValueKind != JsonValueKind.Array) {
            throw Error(sourcePath, branchPath + ".entry_regions", "must be an array");
        }

        int index = 0;
        foreach (JsonElement element in array.EnumerateArray()) {
            string path = $"{branchPath}.entry_regions[{index}]";
            if (element.ValueKind != JsonValueKind.Object) {
                throw Error(sourcePath, path, "must be a JSON object");
            }

            string stage = ReadRequiredString(element, "stage", sourcePath, path);
            string rangeName = schema >= 2 ? "schedule" : "electrical_hz";
            if (!element.TryGetProperty(rangeName, out JsonElement range) &&
                !(schema >= 2 && element.TryGetProperty("electrical_hz", out range))) {
                throw Error(sourcePath, path + "." + rangeName,
                    "must be a two-element [min, max] array");
            }

            if (range.ValueKind != JsonValueKind.Array || range.GetArrayLength() != 2) {
                throw Error(sourcePath, path + "." + rangeName,
                    "must be a two-element [min, max] array");
            }

            float min = ReadFloat(range[0], sourcePath, path + "." + rangeName + "[0]", 0f, 1_000_000f);
            float max = range[1].ValueKind == JsonValueKind.Null
                ? float.PositiveInfinity
                : ReadFloat(range[1], sourcePath, path + "." + rangeName + "[1]", 0f, 1_000_000f);
            if (!float.IsPositiveInfinity(max) && !(max > min)) {
                throw Error(sourcePath, path + "." + rangeName + "[1]",
                    $"must be null or greater than the lower bound ({min:G9})");
            }

            regions.Add(new TractionEntryRegionDefinition(min, max, stage));
            index++;
        }

        return regions;
    }

    static List<TractionTransitionDefinition> ParseTransitions(JsonElement branch, string sourcePath,
                                                               string branchPath) {
        var transitions = new List<TractionTransitionDefinition>();
        if (!branch.TryGetProperty("transitions", out JsonElement array)) {
            throw Error(sourcePath, branchPath + ".transitions", "is required (may be empty)");
        }

        if (array.ValueKind != JsonValueKind.Array) {
            throw Error(sourcePath, branchPath + ".transitions", "must be an array");
        }

        int index = 0;
        foreach (JsonElement element in array.EnumerateArray()) {
            string path = $"{branchPath}.transitions[{index}]";
            if (element.ValueKind != JsonValueKind.Object) {
                throw Error(sourcePath, path, "must be a JSON object");
            }

            var transition = new TractionTransitionDefinition {
                From = ReadRequiredString(element, "from", sourcePath, path),
                To = ReadRequiredString(element, "to", sourcePath, path),
                Priority = ReadOptionalInt(element, "priority", 1, sourcePath, path, 1, 1000),
                GuardHoldSeconds = ReadOptionalFloat(
                    element, "guard_hold_seconds", 0f, sourcePath, path, 0f, 10f),
                Kind = ParseTransitionKind(ReadOptionalString(element, "transition"), sourcePath,
                                           path + ".transition"),
            };

            if (!element.TryGetProperty("when", out JsonElement whenElement) ||
                whenElement.ValueKind != JsonValueKind.Object) {
                throw Error(sourcePath, path + ".when", "is required and must be a typed AND object");
            }

            transition.When = ParseGuard(whenElement, sourcePath, path + ".when");
            transitions.Add(transition);
            index++;
        }

        return transitions;
    }

    static TractionGuardDefinition ParseGuard(JsonElement element, string sourcePath, string path) {
        return new TractionGuardDefinition {
            ElectricalHzGte = ReadOptionalFloatOrNull(element, "electrical_hz_gte", sourcePath, path, 0f, 1_000_000f),
            ElectricalHzLte = ReadOptionalFloatOrNull(element, "electrical_hz_lte", sourcePath, path, 0f, 1_000_000f),
            AbsRpmGte = ReadOptionalFloatOrNull(element, "abs_rpm_gte", sourcePath, path, 0f, 100000f),
            AbsRpmLte = ReadOptionalFloatOrNull(element, "abs_rpm_lte", sourcePath, path, 0f, 100000f),
            ScheduleGte = ReadOptionalFloatOrNull(element, "schedule_gte", sourcePath, path, 0f, 1_000_000f),
            ScheduleLte = ReadOptionalFloatOrNull(element, "schedule_lte", sourcePath, path, 0f, 1_000_000f),
            Load01Gte = ReadOptionalFloatOrNull(element, "load01_gte", sourcePath, path, 0f, 1f),
            Load01Lte = ReadOptionalFloatOrNull(element, "load01_lte", sourcePath, path, 0f, 1f),
        };
    }

    static TractionSynchronizationDefinition ParseSynchronization(JsonElement root, string sourcePath) {
        var synchronization = new TractionSynchronizationDefinition();
        if (!root.TryGetProperty("synchronization", out JsonElement element)) {
            return synchronization;
        }

        if (element.ValueKind != JsonValueKind.Object) {
            throw Error(sourcePath, "$.synchronization", "must be a JSON object");
        }

        synchronization.CaptureTimeoutSeconds = ReadOptionalFloat(
            element, "capture_timeout_seconds", 0.30f, sourcePath, "$.synchronization", 0.0001f, 10f);
        synchronization.FrequencyRatioTolerance = ReadOptionalFloat(
            element, "frequency_ratio_tolerance", 0.002f, sourcePath, "$.synchronization", 0f, 0.5f);

        string? policy = ReadOptionalString(element, "lost_lock_policy");
        if (string.IsNullOrWhiteSpace(policy) ||
            policy.Equals("fallback_stage", StringComparison.OrdinalIgnoreCase)) {
            synchronization.LostLockFallsBack = true;
        } else if (policy.Equals("stay_limited", StringComparison.OrdinalIgnoreCase)) {
            synchronization.LostLockFallsBack = false;
        } else {
            throw Error(sourcePath, "$.synchronization.lost_lock_policy",
                $"unsupported policy '{policy}' (expected \"fallback_stage\" or \"stay_limited\")");
        }

        return synchronization;
    }

    // ---- enum readers (unsupported capabilities are rejected explicitly) ----

    static MotorControlStrategy ReadControlStrategy(JsonElement root, string sourcePath) {
        string value = (ReadOptionalString(root, "control_strategy") ?? "legacy_average_vf").Trim();
        if (value.Equals("legacy_average_vf", StringComparison.OrdinalIgnoreCase)) {
            return MotorControlStrategy.LegacyAverageVf;
        }

        throw Error(sourcePath, "$.control_strategy",
            $"unsupported control strategy '{value}' (only \"legacy_average_vf\" is implemented)");
    }

    static MotorWaveformFamily ReadWaveformFamily(JsonElement root, string sourcePath) {
        string value = (ReadOptionalString(root, "waveform_family") ?? "legacy_average_pwm").Trim();
        if (value.Equals("legacy_average_pwm", StringComparison.OrdinalIgnoreCase)) {
            return MotorWaveformFamily.LegacyAveragePwm;
        }

        throw Error(sourcePath, "$.waveform_family",
            $"unsupported waveform family '{value}' (only \"legacy_average_pwm\" is implemented; " +
            "SPWM/SVPWM/DPWM/six-step are not simulated)");
    }

    static MotorModulationRegion ReadModulationRegion(JsonElement root, string sourcePath) {
        string value = (ReadOptionalString(root, "modulation_region") ?? "linear").Trim();
        if (value.Equals("linear", StringComparison.OrdinalIgnoreCase)) {
            return MotorModulationRegion.Linear;
        }

        throw Error(sourcePath, "$.modulation_region",
            $"unsupported modulation region '{value}' (overmodulation/six-step are future capabilities)");
    }

    static MotorIdlePolicy ReadIdlePolicy(JsonElement root, string sourcePath) {
        string value = (ReadOptionalString(root, "idle_policy") ?? "legacy_excitation").Trim();
        if (value.Equals("legacy_excitation", StringComparison.OrdinalIgnoreCase)) {
            return MotorIdlePolicy.LegacyExcitation;
        }

        throw Error(sourcePath, "$.idle_policy",
            $"unsupported idle policy '{value}' (only \"legacy_excitation\" is implemented)");
    }

    static MotorCarrierRelation ReadRelation(JsonElement element, string sourcePath, string path) {
        string? value = ReadOptionalString(element, "relation");
        if (string.IsNullOrWhiteSpace(value) ||
            value.Equals("asynchronous", StringComparison.OrdinalIgnoreCase)) {
            return MotorCarrierRelation.Asynchronous;
        }

        if (value.Equals("synchronous", StringComparison.OrdinalIgnoreCase)) {
            return MotorCarrierRelation.Synchronous;
        }

        throw Error(sourcePath, path,
            $"unsupported carrier relation '{value}' (expected \"asynchronous\" or \"synchronous\")");
    }

    static MotorCarrierLaw ParseCarrierLaw(string? value, string sourcePath, string path) {
        if (string.IsNullOrWhiteSpace(value)) {
            return MotorCarrierLaw.Fixed;
        }

        if (value.Equals("fixed", StringComparison.OrdinalIgnoreCase)) {
            return MotorCarrierLaw.Fixed;
        }

        if (value.Equals("curve", StringComparison.OrdinalIgnoreCase)) {
            return MotorCarrierLaw.Curve;
        }

        if (value.Equals("piecewise", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("segmented", StringComparison.OrdinalIgnoreCase)) {
            return MotorCarrierLaw.Piecewise;
        }

        throw Error(sourcePath, path,
            $"unsupported carrier law '{value}' (expected fixed, curve or piecewise)");
    }

    static TractionTransitionKind ParseTransitionKind(string? value, string sourcePath, string path) {
        if (string.IsNullOrWhiteSpace(value)) {
            return TractionTransitionKind.StageChange;
        }

        switch (value.Trim().ToLowerInvariant()) {
            case "stage_change":
                return TractionTransitionKind.StageChange;
            case "synchronize":
                return TractionTransitionKind.Synchronize;
            case "release_synchronization":
                return TractionTransitionKind.ReleaseSynchronization;
            case "change_pulse_ratio":
                return TractionTransitionKind.ChangePulseRatio;
            case "carrier_change":
                return TractionTransitionKind.CarrierChange;
            default:
                throw Error(sourcePath, path,
                    $"unsupported transition kind '{value}' (expected stage_change, synchronize, " +
                    "release_synchronization, change_pulse_ratio or carrier_change)");
        }
    }

    // ---- scalar helpers ----

    static string ReadRequiredString(JsonElement parent, string name, string sourcePath, string path) {
        if (!parent.TryGetProperty(name, out JsonElement element) ||
            element.ValueKind != JsonValueKind.String) {
            throw Error(sourcePath, $"{path}.{name}", "is required and must be a string");
        }

        string value = (element.GetString() ?? "").Trim();
        if (value.Length == 0) {
            throw Error(sourcePath, $"{path}.{name}", "must not be empty");
        }

        return value;
    }

    static string? ReadOptionalString(JsonElement parent, string name) {
        if (!parent.TryGetProperty(name, out JsonElement element) ||
            element.ValueKind != JsonValueKind.String) {
            return null;
        }

        return (element.GetString() ?? "").Trim();
    }

    static float ReadRequiredFloat(JsonElement parent, string name, string sourcePath, string path,
                                   float min, float max) {
        if (!parent.TryGetProperty(name, out JsonElement element)) {
            throw Error(sourcePath, $"{path}.{name}", "is required");
        }

        return ReadFloat(element, sourcePath, $"{path}.{name}", min, max);
    }

    static float ReadOptionalFloat(JsonElement parent, string name, float fallback, string sourcePath,
                                   string path, float min, float max) {
        if (!parent.TryGetProperty(name, out JsonElement element) ||
            element.ValueKind == JsonValueKind.Null) {
            return fallback;
        }

        return ReadFloat(element, sourcePath, $"{path}.{name}", min, max);
    }

    static float? ReadOptionalFloatOrNull(JsonElement parent, string name, string sourcePath,
                                          string path, float min, float max) {
        if (!parent.TryGetProperty(name, out JsonElement element) ||
            element.ValueKind == JsonValueKind.Null) {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Number) {
            throw Error(sourcePath, $"{path}.{name}", "must be a finite number");
        }

        return ReadFloat(element, sourcePath, $"{path}.{name}", min, max);
    }

    static bool ReadOptionalBool(JsonElement parent, string name, bool fallback) {
        if (!parent.TryGetProperty(name, out JsonElement element) ||
            element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) {
            return fallback;
        }

        return element.ValueKind == JsonValueKind.True;
    }

    static int ReadOptionalInt(JsonElement parent, string name, int fallback, string sourcePath,
                               string path, int min, int max) {
        if (!parent.TryGetProperty(name, out JsonElement element) ||
            element.ValueKind == JsonValueKind.Null) {
            return fallback;
        }

        return ReadInt(element, sourcePath, $"{path}.{name}", min, max);
    }

    static float ReadFloat(JsonElement element, string sourcePath, string path, float min, float max) {
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetDouble(out double value)) {
            throw Error(sourcePath, path, "must be a finite JSON number");
        }

        float result = (float)value;
        if (!float.IsFinite(result)) {
            throw Error(sourcePath, path, "must be a finite number");
        }

        if (result < min || result > max) {
            throw Error(sourcePath, path, FormattableString.Invariant(
                $"must be in [{min:G9}, {max:G9}], got {result.ToString("G9", CultureInfo.InvariantCulture)}"));
        }

        return result;
    }

    static int ReadInt(JsonElement element, string sourcePath, string path, int min, int max) {
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out int value)) {
            throw Error(sourcePath, path, "must be a JSON integer");
        }

        if (value < min || value > max) {
            throw Error(sourcePath, path, $"must be in [{min}, {max}], got {value}");
        }

        return value;
    }

    static FormatException Error(string sourcePath, string path, string message) =>
        new($"{sourcePath} {path}: {message}");
}
