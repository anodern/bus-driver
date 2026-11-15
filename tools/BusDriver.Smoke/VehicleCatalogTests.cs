using System;
using System.Collections.Generic;
using BusDriver.Core.Vehicle.Catalog;
using BusDriver.Core.Vfs;

namespace BusDriver.Smoke;

/// <summary>
/// Headless tests for the engine-free vehicle-catalog contracts:
///  - canonical ids/search text, source mapping and parameter formatting;
///  - search/source/powertrain filtering, current-first ordering and duplicate-id collapse;
///  - selection preservation after a filter change;
///  - unknown powertrain values are kept browsable (never coerced to diesel).
/// </summary>
internal static class VehicleCatalogTests {
    static int _checks;
    static int _failures;

    public static int Run() {
        _checks = 0;
        _failures = 0;

        var entries = new List<VehicleCatalogEntry> {
            Entry("vehicle/driveable/xuq1.sii", "XMQ6127", "planetary_at",
                VehicleSourceCategory.BusDriver, VehiclePowertrainKind.Diesel),
            Entry("vehicle/driveable/xmq6127amt.sii", "XMQ6127", "amt",
                VehicleSourceCategory.ProjectConfig, VehiclePowertrainKind.Diesel),
            Entry("vehicle/driveable/bydbus1.sii", "BYD Bus 1", "single_speed",
                VehicleSourceCategory.BusDriver, VehiclePowertrainKind.BatteryElectric),
            Entry("vehicle/driveable/bydbus2.sii", "BYD Bus 2", "amt",
                VehicleSourceCategory.ProjectConfig, VehiclePowertrainKind.Hybrid),
            Entry("vehicle/driveable/unknown.sii", "Unknown unit", "",
                VehicleSourceCategory.Mod, VehiclePowertrainKind.Unknown),
            Entry("ets2:def/vehicle/bus_desktop/man_lions_24.sii", "MAN Lion's Coach", "12AMT",
                VehicleSourceCategory.Ets2, VehiclePowertrainKind.Diesel),
            // Duplicate canonical id: only the first occurrence may survive filtering.
            Entry("vehicle/driveable/xuq1.sii", "XMQ6127 duplicate", "at",
                VehicleSourceCategory.BusDriver, VehiclePowertrainKind.Diesel),
        };

        Check(entries[0].SearchText.Contains("xuq1", StringComparison.Ordinal),
            "entry search text includes the definition id/path");
        Check(VehicleCatalogFilter.MatchesSearch(entries[0], "XmQ"),
            "search matching is case-insensitive");
        Check(VehicleCatalogFilter.MatchesSearch(entries[0], "planetary"),
            "search matching covers the configuration label");
        Check(!VehicleCatalogFilter.MatchesSearch(entries[0], "BYD"),
            "search does not match unrelated entries");

        List<VehicleCatalogEntry> diesel = VehicleCatalogFilter.Apply(entries, "", null,
            VehiclePowertrainKind.Diesel, "");
        Check(diesel.Count == 3,
            $"powertrain filter keeps diesel entries only ({diesel.Count})");
        List<VehicleCatalogEntry> config = VehicleCatalogFilter.Apply(entries, "",
            VehicleSourceCategory.ProjectConfig, null, "");
        Check(config.Count == 2 && config.TrueForAll(e => e.SourceCategory == VehicleSourceCategory.ProjectConfig),
            "source filter keeps only project-config entries");
        List<VehicleCatalogEntry> unknown = VehicleCatalogFilter.Apply(entries, "", null,
            VehiclePowertrainKind.Unknown, "");
        Check(unknown.Count == 1 && unknown[0].Powertrain == VehiclePowertrainKind.Unknown,
            "unknown powertrain entries stay browsable and are not coerced to diesel");

        List<VehicleCatalogEntry> all = VehicleCatalogFilter.Apply(entries, "", null, null, "");
        Check(all.Count == 6, $"duplicate canonical ids are collapsed ({all.Count} rows)");
        Check(all[0].Id == "vehicle/driveable/bydbus1.sii",
            "non-current ordering is by display/config name");

        List<VehicleCatalogEntry> currentFirst = VehicleCatalogFilter.Apply(entries, "", null, null,
            "ets2:def/vehicle/bus_desktop/man_lions_24.sii");
        Check(currentFirst[0].Id == "ets2:def/vehicle/bus_desktop/man_lions_24.sii",
            "the current vehicle sorts first");
        Check(VehicleCatalogFilter.ResolveSelection(currentFirst,
                "vehicle/driveable/bydbus2.sii", "")?.Id == "vehicle/driveable/bydbus2.sii",
            "filtering preserves the previous selection while it remains visible");
        Check(VehicleCatalogFilter.ResolveSelection(diesel, "vehicle/driveable/bydbus2.sii", "")?.Id ==
              "ets2:def/vehicle/bus_desktop/man_lions_24.sii",
            "a filtered-out selection falls back to the first visible row");
        Check(VehicleCatalogFilter.ResolveSelection(new List<VehicleCatalogEntry>(), "x", "y") == null,
            "an empty result clears the selection");

        var source = new VfsSourceInfo {
            GamePath = "vehicle/driveable/bydbus2.sii",
            LayerLabel = "config dir: D:/repo/config",
            Container = "dir",
            Category = "config",
            Tracked = true,
        };
        VehicleSourceRef mapped = VehicleSourceRef.From(source, "bydbus2-hybrid");
        Check(mapped.Category == VehicleSourceCategory.ProjectConfig &&
              mapped.DisplayPath == "/vehicle/driveable/bydbus2.sii" &&
              mapped.ConfigId == "bydbus2-hybrid",
            "VFS source probes map to readable catalog source refs");
        Check(VehicleSourceRef.Untracked("vehicle/driveable/x.sii").Tracked == false,
            "an untracked source is reported explicitly instead of guessed");

        var parameter = new VehicleParameter { Key = "mass", Label = "Mass", Numeric = 13500, Unit = "kg",
            Status = VehicleParameterStatus.Computed };
        Check(parameter.FormatNumeric(System.Globalization.CultureInfo.InvariantCulture) == "13,500 kg",
            "numeric parameters format with their unit");
        Check(!new VehicleParameter { Key = "missing", Label = "Missing" }.HasValue,
            "missing parameters have no value (never 0)");

        Console.WriteLine($"VehicleCatalogTests {(_failures == 0 ? "PASS" : "FAIL")} " +
                          $"({_checks} checks, {_failures} failures)");
        return _failures == 0 ? 0 : 1;
    }

    static VehicleCatalogEntry Entry(string id, string display, string config,
        VehicleSourceCategory source, VehiclePowertrainKind power) {
        string path = id.StartsWith("ets2:", StringComparison.Ordinal)
            ? id["ets2:".Length..]
            : id;
        return new VehicleCatalogEntry {
            Id = id,
            DefinitionPath = path,
            DisplayName = display,
            ConfigName = config,
            SourceCategory = source,
            Powertrain = power,
            Availability = VehicleAvailability.Available,
            SearchText = VehicleCatalogEntry.BuildSearchText(display, config, id, path),
        };
    }

    static void Check(bool condition, string message) {
        _checks++;
        if (condition) {
            Console.WriteLine("  [ok] " + message);
            return;
        }
        _failures++;
        Console.WriteLine("  [FAIL] " + message);
    }
}
