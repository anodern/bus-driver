using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BusDriver.Core.Vfs;

namespace BusDriver.Core.Vehicle.Catalog;

/// <summary>Which loader family owns a catalog entry.</summary>
public enum VehicleLoaderKind {
    /// <summary>Bus Driver <c>vehicle/driveable/*.sii</c> assembled by <c>VehicleLoader</c>.</summary>
    BusDriver,

    /// <summary>ETS2 coach body under <c>def/vehicle/bus_desktop/*.sii</c> (<c>ets2:</c> namespace).</summary>
    Ets2,
}

/// <summary>Whether an entry can currently be switched to.</summary>
public enum VehicleAvailability {
    Available,
    Unavailable,
    Error,
}

/// <summary>Powertrain family as resolved from the effective configuration (never guessed from a name).</summary>
public enum VehiclePowertrainKind {
    Unknown,
    Diesel,
    BatteryElectric,
    Hybrid,
}

/// <summary>Where the winning vehicle definition / resource layer comes from.</summary>
public enum VehicleSourceCategory {
    Unknown,
    BusDriver,
    ProjectConfig,
    Ets2,
    Mod,
}

/// <summary>Provenance/quality of one displayed parameter value.</summary>
public enum VehicleParameterStatus {
    /// <summary>Explicitly configured value.</summary>
    Provided,

    /// <summary>The data does not provide the value; display "not provided", never 0.</summary>
    Missing,

    /// <summary>Derived by this project from other values/geometry.</summary>
    Computed,

    /// <summary>Project calibration (development substitute, not a manufacturer specification).</summary>
    ProjectCalibration,

    /// <summary>Raw value defined by the original game data (private units already calibrated).</summary>
    GameDefined,

    /// <summary>The configuration is invalid; the value cannot be trusted.</summary>
    Error,
}

/// <summary>Load state of the expensive detail snapshot.</summary>
public enum VehicleDetailStatus {
    Ready,
    Loading,
    Failed,
    Unavailable,
}

/// <summary>Detail pages shown by the selection window.</summary>
public enum VehicleDetailTab {
    Overview,
    Powertrain,
    Source,
}

/// <summary>One readable source reference for a definition, model or calibration group.</summary>
public sealed class VehicleSourceRef {
    /// <summary>Game-relative path (empty for a non-file source such as an environment override).</summary>
    public string GamePath { get; init; } = "";

    /// <summary>Mount layer label from the real mount table (empty when untracked).</summary>
    public string LayerLabel { get; init; } = "";

    /// <summary><c>dir</c>, <c>zip</c>, <c>hashfs1</c>, <c>hashfs2</c> or <c>unknown</c>.</summary>
    public string Container { get; init; } = "unknown";

    public VehicleSourceCategory Category { get; init; } = VehicleSourceCategory.Unknown;

    public string ModName { get; init; } = "";

    /// <summary>Optional configuration id inside the source (profile id, transmission definition id).</summary>
    public string ConfigId { get; init; } = "";

    public bool Tracked { get; init; }

    /// <summary>Readable path with a leading slash, or the empty string for non-file sources.</summary>
    public string DisplayPath => GamePath.Length == 0 ? "" : "/" + GamePath.TrimStart('/');

    /// <summary>Maps a VFS source probe into the catalog's source shape.</summary>
    public static VehicleSourceRef From(VfsSourceInfo? info, string configId = "") {
        if (info == null || !info.Tracked) {
            return new VehicleSourceRef { ConfigId = configId, Category = VehicleSourceCategory.Unknown };
        }
        return new VehicleSourceRef {
            GamePath = info.GamePath,
            LayerLabel = info.LayerLabel,
            Container = info.Container,
            Category = info.Category switch {
                "mod" => VehicleSourceCategory.Mod,
                "config" => VehicleSourceCategory.ProjectConfig,
                "ets2" => VehicleSourceCategory.Ets2,
                "base" => VehicleSourceCategory.BusDriver,
                _ => VehicleSourceCategory.Unknown,
            },
            ModName = info.ModName,
            ConfigId = configId,
            Tracked = true,
        };
    }

    /// <summary>Untracked reference for a known game path (reported as "source not identified").</summary>
    public static VehicleSourceRef Untracked(string gamePath, string configId = "") =>
        new() { GamePath = GamePaths.NormalizeRelativePath(gamePath), ConfigId = configId };
}

/// <summary>One semantic parameter row; formatting/localization is the UI's job.</summary>
public sealed class VehicleParameter {
    /// <summary>Stable semantic key used for localization (<c>vehicle_param_&lt;Key&gt;</c>).</summary>
    public string Key { get; init; } = "";

    /// <summary>English fallback label for the row.</summary>
    public string Label { get; init; } = "";

    /// <summary>Numeric value in <see cref="Unit"/>; null when the value is textual or missing.</summary>
    public double? Numeric { get; init; }

    /// <summary>Textual value (or empty when <see cref="Numeric"/> carries the value).</summary>
    public string Text { get; init; } = "";

    /// <summary>Unit suffix appended to numeric values (kg, N·m, rpm, kW, kWh, m, …); empty for ratios/counts.</summary>
    public string Unit { get; init; } = "";

    public VehicleParameterStatus Status { get; init; } = VehicleParameterStatus.Provided;

    /// <summary>Short provenance/calibration note shown under the value (English fallback).</summary>
    public string Note { get; init; } = "";

    /// <summary>Winning source for this value, when it is specifically traceable.</summary>
    public VehicleSourceRef? Source { get; init; }

    /// <summary>True when a numeric or textual value can be shown.</summary>
    public bool HasValue => Numeric.HasValue || !string.IsNullOrEmpty(Text);

    /// <summary>Invariant numeric formatting used by tests and the UI.</summary>
    public string FormatNumeric(CultureInfo? culture = null) {
        if (!Numeric.HasValue) {
            return Text;
        }
        culture ??= CultureInfo.InvariantCulture;
        string format = Math.Abs(Numeric.Value - Math.Round(Numeric.Value)) < 0.0001
            ? "N0"
            : "N1";
        return Numeric.Value.ToString(format, culture) + (Unit.Length == 0 ? "" : " " + Unit);
    }
}

/// <summary>A titled group of parameters on one detail page.</summary>
public sealed class VehicleParameterGroup {
    public string TitleKey { get; init; } = "";

    public string TitleFallback { get; init; } = "";

    public string Note { get; init; } = "";

    public List<VehicleParameter> Parameters { get; init; } = new();

    /// <summary>Convenience factory used by the adapter and tests.</summary>
    public static VehicleParameterGroup Of(string key, string fallback, params VehicleParameter[] rows) =>
        new() { TitleKey = key, TitleFallback = fallback, Parameters = rows.ToList() };
}

/// <summary>One node in the textual powertrain topology (engine → clutch → AMT → wheels).</summary>
public sealed class VehicleTopologyNode {
    public string Key { get; init; } = "";

    public string Label { get; init; } = "";

    /// <summary>Optional short detail (e.g. "3 × 2", "2.53 final drive").</summary>
    public string Detail { get; init; } = "";
}

/// <summary>One known integration limitation / note shown on the source page.</summary>
public sealed class VehicleLimitation {
    public string Text { get; init; } = "";

    /// <summary>Where the note came from (profile <c>source_note</c>, parser diagnostics, …).</summary>
    public string Origin { get; init; } = "";
}

/// <summary>
/// One drivable vehicle configuration: a full canonical definition path plus the loader namespace.
/// The id is exactly the string the console host's <c>SwitchVehicle</c> accepts.
/// </summary>
public sealed class VehicleCatalogEntry {
    /// <summary>Canonical switch id: <c>vehicle/driveable/x.sii</c> or <c>ets2:def/vehicle/bus_desktop/x.sii</c>.</summary>
    public string Id { get; init; } = "";

    /// <summary>Game-relative definition path (ETS2 entries keep the <c>ets2:</c> marker off).</summary>
    public string DefinitionPath { get; init; } = "";

    public VehicleLoaderKind Loader { get; init; } = VehicleLoaderKind.BusDriver;

    /// <summary>Readable vehicle name (body), e.g. <c>XMQ6127</c>.</summary>
    public string DisplayName { get; init; } = "";

    /// <summary>Configuration variant label (AT/AMT/MT, BEV, ETS2 trim, …).</summary>
    public string ConfigName { get; init; } = "";

    /// <summary>Short source summary for the list row, e.g. <c>Bus Driver</c> or <c>ETS2</c>.</summary>
    public string SourceLabel { get; init; } = "";

    public VehicleSourceCategory SourceCategory { get; init; } = VehicleSourceCategory.Unknown;

    public VehiclePowertrainKind Powertrain { get; init; } = VehiclePowertrainKind.Unknown;

    public VehicleAvailability Availability { get; init; } = VehicleAvailability.Available;

    /// <summary>Why the entry is unavailable; empty for available entries.</summary>
    public string Diagnostic { get; init; } = "";

    /// <summary>Winning definition source (path + mount layer).</summary>
    public VehicleSourceRef? DefinitionSource { get; init; }

    /// <summary>Precomputed case-insensitive search blob (display name + config + id + path).</summary>
    public string SearchText { get; init; } = "";

    /// <summary>Stable sort name (display name, then config, then id).</summary>
    public string SortName => (DisplayName + " " + ConfigName).Trim();

    public static string BuildSearchText(string displayName, string configName, string id, string path) =>
        (displayName + "\n" + configName + "\n" + id + "\n" + path).ToLowerInvariant();
}

/// <summary>Expensive selected-vehicle detail snapshot (replaceable; the view never owns parsers).</summary>
public sealed class VehicleDetailsSnapshot {
    public string EntryId { get; init; } = "";

    public VehicleDetailStatus Status { get; init; } = VehicleDetailStatus.Loading;

    /// <summary>Error/diagnostic when <see cref="Status"/> is not Ready.</summary>
    public string Error { get; init; } = "";

    public string DisplayName { get; init; } = "";

    public string ConfigName { get; init; } = "";

    public VehicleLoaderKind Loader { get; init; } = VehicleLoaderKind.BusDriver;

    public string DefinitionPath { get; init; } = "";

    public string SourceSummary { get; init; } = "";

    public VehiclePowertrainKind Powertrain { get; init; } = VehiclePowertrainKind.Unknown;

    public VehicleAvailability Availability { get; init; } = VehicleAvailability.Available;

    /// <summary>True when an environment/scene powertrain override changed the result.</summary>
    public bool DebugOverrideApplied { get; init; }

    public string DebugOverrideNote { get; init; } = "";

    public List<VehicleParameterGroup> Overview { get; init; } = new();

    public List<VehicleParameterGroup> PowertrainGroups { get; init; } = new();

    public List<VehicleTopologyNode> Topology { get; init; } = new();

    public List<VehicleSourceRef> Sources { get; init; } = new();

    public List<VehicleLimitation> Limitations { get; init; } = new();

    /// <summary>Free-form notes that do not belong to a single parameter (English fallback).</summary>
    public List<string> Notes { get; init; } = new();

    public static VehicleDetailsSnapshot Failed(string entryId, string error, VehicleLoaderKind loader = VehicleLoaderKind.BusDriver) =>
        new() {
            EntryId = entryId,
            Status = VehicleDetailStatus.Failed,
            Error = error,
            Loader = loader,
            Availability = VehicleAvailability.Error,
        };
}

/// <summary>
/// Pure search/filter/sort rules for the selection list. Kept engine-free so the behavior is covered
/// by the headless smoke tests instead of only by widget construction.
/// </summary>
public static class VehicleCatalogFilter {
    /// <summary>Case-insensitive match over display name, variant, id and definition path.</summary>
    public static bool MatchesSearch(VehicleCatalogEntry entry, string? search) {
        if (entry == null) {
            return false;
        }
        string text = (search ?? "").Trim().ToLowerInvariant();
        if (text.Length == 0) {
            return true;
        }
        return (entry.SearchText ?? "").Contains(text, StringComparison.Ordinal);
    }

    /// <summary>Applies search + source + powertrain filters; null filter values mean "all".</summary>
    public static bool Matches(VehicleCatalogEntry entry, string? search,
        VehicleSourceCategory? source, VehiclePowertrainKind? powertrain) {
        if (entry == null) {
            return false;
        }
        if (source.HasValue && entry.SourceCategory != source.Value) {
            return false;
        }
        if (powertrain.HasValue && entry.Powertrain != powertrain.Value) {
            return false;
        }
        return MatchesSearch(entry, search);
    }

    /// <summary>
    /// Filtered, sorted view: the current vehicle first, then display/config name, then id. Duplicate
    /// ids are collapsed to the first occurrence so a path overridden by several layers is one row.
    /// </summary>
    public static List<VehicleCatalogEntry> Apply(IEnumerable<VehicleCatalogEntry> entries, string? search,
        VehicleSourceCategory? source, VehiclePowertrainKind? powertrain, string? currentId) {
        var result = new List<VehicleCatalogEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (VehicleCatalogEntry entry in entries ?? Enumerable.Empty<VehicleCatalogEntry>()) {
            if (entry == null || !seen.Add(entry.Id) ||
                !Matches(entry, search, source, powertrain)) {
                continue;
            }
            result.Add(entry);
        }
        string current = (currentId ?? "").Trim();
        result.Sort((a, b) => {
            bool aCurrent = string.Equals(a.Id, current, StringComparison.OrdinalIgnoreCase);
            bool bCurrent = string.Equals(b.Id, current, StringComparison.OrdinalIgnoreCase);
            if (aCurrent != bCurrent) {
                return aCurrent ? -1 : 1;
            }
            int byName = string.Compare(a.SortName, b.SortName, StringComparison.OrdinalIgnoreCase);
            return byName != 0 ? byName : string.Compare(a.Id, b.Id, StringComparison.OrdinalIgnoreCase);
        });
        return result;
    }

    /// <summary>
    /// Returns the row to select after a filter change: the previous selection when it is still
    /// visible, otherwise the current vehicle, otherwise the first row (or null when empty).
    /// </summary>
    public static VehicleCatalogEntry? ResolveSelection(IReadOnlyList<VehicleCatalogEntry> visible,
        string? previousId, string? currentId) {
        if (visible == null || visible.Count == 0) {
            return null;
        }
        string previous = (previousId ?? "").Trim();
        if (previous.Length > 0) {
            foreach (VehicleCatalogEntry entry in visible) {
                if (string.Equals(entry.Id, previous, StringComparison.OrdinalIgnoreCase)) {
                    return entry;
                }
            }
        }
        string current = (currentId ?? "").Trim();
        if (current.Length > 0) {
            foreach (VehicleCatalogEntry entry in visible) {
                if (string.Equals(entry.Id, current, StringComparison.OrdinalIgnoreCase)) {
                    return entry;
                }
            }
        }
        return visible[0];
    }
}
