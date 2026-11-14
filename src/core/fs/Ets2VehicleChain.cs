using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using BusDriver.Core.Vfs;

namespace BusDriver.Core.fs;

/// <summary>
/// One resolved accessory slot of an ETS2 vehicle definition: the <c>accessories[]</c> entry
/// (<c>chassis</c>, <c>paint</c>, ...), the def file it points at, and the parsed accessory unit
/// found inside that file.
/// </summary>
public sealed class Ets2AccessorySlot {
    public Ets2AccessorySlot(string slot) {
        Slot = slot;
    }

    public string Slot { get; }

    /// <summary>Game-relative def path without a leading slash (<c>def/vehicle/...</c>).</summary>
    public string DataPath { get; set; } = "";

    public SiiUnit? Unit { get; set; }

    public string UnitClass { get; set; } = "";

    /// <summary>True when the path came from the brand <c>data.sii</c> <c>fallback[]</c> list.</summary>
    public bool FromBrandFallback { get; set; }

    public string? Error { get; set; }

    public bool Resolved => Unit != null;

    public override string ToString() =>
        $"{Slot} -> {DataPath} [{UnitClass}]{(FromBrandFallback ? " (fallback)" : "")}";
}

/// <summary>
/// A fully resolved ETS2 vehicle definition: every accessory slot of the <c>vehicle</c> unit,
/// including slots inherited through the brand <c>data.sii</c> fallback chain.
/// </summary>
public sealed class Ets2VehicleChain {
    public string DefPath { get; set; } = "";
    public string UnitName { get; set; } = "";
    public string Brand { get; set; } = "";
    public string DataDefPath { get; set; } = "";
    public string DataDirectory { get; set; } = "";
    public SiiUnit? VehicleUnit { get; set; }
    public SiiUnit? DataUnit { get; set; }
    public List<Ets2AccessorySlot> Slots { get; } = new();
    public List<string> MissingSlots { get; } = new();
    public List<string> Errors { get; } = new();
    public List<string> Warnings { get; } = new();

    /// <summary>All <c>defaults[]</c> def paths referenced by the resolved accessory units.</summary>
    public List<string> DefaultsPaths { get; } = new();

    /// <summary>Subset of <see cref="DefaultsPaths"/> that does not exist in the mounted VFS.</summary>
    public List<string> MissingDefaultsPaths { get; } = new();

    /// <summary>
    /// Canonical accessory names used by callers versus the abbreviated slot names ETS2 vehicle
    /// defs use in <c>accessories[]</c> / <c>vehicle_*_accessory</c> blocks.
    /// </summary>
    static readonly Dictionary<string, string[]> SlotAliases = new(StringComparer.OrdinalIgnoreCase) {
        ["transmission"] = new[] { "transm" },
        ["transm"] = new[] { "transmission" },
        ["head_light"] = new[] { "headl" },
        ["headl"] = new[] { "head_light" },
        ["paint_job"] = new[] { "paint" },
        ["paint"] = new[] { "paint_job" },
    };

    public Ets2AccessorySlot? Get(string slot) {
        foreach (var entry in Slots) {
            if (string.Equals(entry.Slot, slot, StringComparison.OrdinalIgnoreCase)) {
                return entry;
            }
        }
        if (SlotAliases.TryGetValue(slot, out var aliases)) {
            foreach (var alias in aliases) {
                foreach (var entry in Slots) {
                    if (string.Equals(entry.Slot, alias, StringComparison.OrdinalIgnoreCase)) {
                        return entry;
                    }
                }
            }
        }
        return null;
    }

    public SiiUnit? UnitOf(string slot) => Get(slot)?.Unit;

    public string? ValueOf(string slot, string fieldName) => UnitOf(slot)?.Str(fieldName);

    public double? DoubleOf(string slot, string fieldName) => UnitOf(slot)?.Double(fieldName);

    public int? IntOf(string slot, string fieldName) => UnitOf(slot)?.Int(fieldName);

    public IReadOnlyList<string> StringsOf(string slot, string fieldName) =>
        UnitOf(slot)?.Strings(fieldName) ?? Array.Empty<string>();

    public bool HasMissing => MissingSlots.Count > 0 || Errors.Count > 0;

    public override string ToString() =>
        $"{DefPath} brand={Brand} slots={Slots.Count.ToString(CultureInfo.InvariantCulture)} missing={MissingSlots.Count.ToString(CultureInfo.InvariantCulture)}";
}

/// <summary>
/// Caches parsed/expanded ETS2 def documents and expands <c>@include</c> through
/// <see cref="SiiIncludeResolver"/>.
/// </summary>
public sealed class Ets2DefLibrary {
    readonly IVirtualFileSystem _fs;
    readonly Dictionary<string, SiiDocument> _documents = new(StringComparer.OrdinalIgnoreCase);

    public Ets2DefLibrary(IVirtualFileSystem fs) {
        _fs = fs ?? throw new ArgumentNullException(nameof(fs));
        Includes = new SiiIncludeResolver(fs);
    }

    public SiiIncludeResolver Includes { get; }

    public IReadOnlyDictionary<string, SiiDocument> Documents => _documents;

    public bool Exists(string gameRelativePath) =>
        _fs.Exists(SiiIncludeResolver.NormalizePath(gameRelativePath));

    public SiiDocument Load(string gameRelativePath) {
        var path = SiiIncludeResolver.NormalizePath(gameRelativePath);
        if (_documents.TryGetValue(path, out var existing)) {
            return existing;
        }
        var text = Includes.Expand(path);
        var document = SiiText.Parse(text, path);
        _documents[path] = document;
        return document;
    }

    public bool TryLoad(string gameRelativePath, out SiiDocument document, out string error) {
        var path = SiiIncludeResolver.NormalizePath(gameRelativePath);
        if (!_fs.Exists(path)) {
            document = new SiiDocument(path);
            error = $"file not found: '{path}'";
            return false;
        }
        document = Load(path);
        error = document.Errors.Count > 0 ? document.Errors[0] : "";
        return document.Errors.Count == 0;
    }
}

/// <summary>
/// Resolves the ETS2 coach/truck accessory chain:
/// <c>vehicle def</c> → <c>accessories[]</c> slot list → <c>vehicle_accessory data_path</c> →
/// accessory def unit, with the brand <c>data.sii</c> <c>fallback[]</c> table filling slots the
/// vehicle def does not list explicitly.
/// </summary>
public static class Ets2VehicleChainResolver {
    /// <summary>Fallback table keys differ from slot names for a few accessory kinds.</summary>
    static readonly Dictionary<string, string> FallbackKeyAliases = new(StringComparer.OrdinalIgnoreCase) {
        ["paint"] = "paint_job",
        ["headl"] = "head_light",
        ["transm"] = "transmission",
    };

    public static string? ExpectedClassForSlot(string slot) {
        // Wheel slots are duplicated with a numeric suffix (a_tire, a_tire2, ...).
        var stem = slot.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
        if (stem.EndsWith("_tire", StringComparison.OrdinalIgnoreCase) || string.Equals(stem, "tire", StringComparison.OrdinalIgnoreCase)) {
            return "accessory_wheel_data";
        }
        if (stem.EndsWith("_disc", StringComparison.OrdinalIgnoreCase)
            || stem.EndsWith("_hub", StringComparison.OrdinalIgnoreCase)
            || stem.EndsWith("_nuts", StringComparison.OrdinalIgnoreCase)
            || stem.EndsWith("_cover", StringComparison.OrdinalIgnoreCase)) {
            return "accessory_rim_data";
        }
        return slot.ToLowerInvariant() switch {
            "data" => "accessory_truck_data",
            "chassis" => "accessory_chassis_data",
            "cabin" => "accessory_cabin_data",
            "engine" => "accessory_engine_data",
            "transm" => "accessory_transmission_data",
            "interior" => "accessory_interior_data",
            "headl" => "accessory_head_lights_data",
            "paint" => "accessory_paint_job_data",
            "tank" => "accessory_addon_tank_data",
            _ => null,
        };
    }

    public static Ets2VehicleChain Resolve(Ets2DefLibrary library, string vehicleDefPath) {
        if (library == null) {
            throw new ArgumentNullException(nameof(library));
        }
        var chain = new Ets2VehicleChain {
            DefPath = SiiIncludeResolver.NormalizePath(vehicleDefPath),
        };
        var document = library.Load(chain.DefPath);
        foreach (var error in document.Errors) {
            chain.Errors.Add($"vehicle def parse error: {error}");
        }

        var vehicleUnit = PickVehicleUnit(document);
        if (vehicleUnit == null) {
            chain.Errors.Add("no 'vehicle' unit with accessories[] found");
            return chain;
        }
        chain.VehicleUnit = vehicleUnit;
        chain.UnitName = vehicleUnit.Name;

        var slotNames = new List<string>();
        foreach (var field in vehicleUnit.All("accessories")) {
            var slot = field.Value.Trim().TrimStart('.');
            if (slot.Length > 0) {
                slotNames.Add(slot);
            }
        }
        if (slotNames.Count == 0) {
            chain.Errors.Add("vehicle unit has no accessories[] entries");
            return chain;
        }

        var explicitPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var unit in document.Units) {
            // Slot accessory blocks use per-kind unit classes: vehicle_accessory (data/chassis/...),
            // vehicle_paint_job_accessory, vehicle_addon_accessory, vehicle_wheel_accessory,
            // vehicle_drv_plate_accessory, ...
            if (!unit.ClassName.StartsWith("vehicle", StringComparison.Ordinal)
                || !unit.ClassName.EndsWith("accessory", StringComparison.OrdinalIgnoreCase)) {
                continue;
            }
            var slot = unit.Name.Trim().TrimStart('.');
            var dataPath = unit.Str("data_path");
            if (slot.Length > 0 && !string.IsNullOrEmpty(dataPath)) {
                explicitPaths[slot] = SiiIncludeResolver.NormalizePath(dataPath);
            }
        }

        // The 'data' slot points at the brand's accessory_truck_data (fallback defaults + cameras).
        var fallbackPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (explicitPaths.TryGetValue("data", out var dataDefPath)) {
            chain.DataDefPath = dataDefPath;
            chain.DataDirectory = SiiIncludeResolver.DirectoryOf(dataDefPath);
            var dataDocument = library.Load(dataDefPath);
            foreach (var error in dataDocument.Errors) {
                chain.Errors.Add($"data def parse error: {error}");
            }
            var dataUnit = PickDataUnit(dataDocument);
            chain.DataUnit = dataUnit;
            if (dataUnit == null) {
                chain.Errors.Add("brand data def has no accessory_truck_data unit");
            } else {
                chain.Brand = StripVehiclePrefix(dataUnit.Name);
                foreach (var field in dataUnit.All("fallback")) {
                    var separator = field.Value.IndexOf('|');
                    if (separator <= 0) {
                        chain.Warnings.Add($"malformed fallback[] entry '{field.Value}'");
                        continue;
                    }
                    var key = field.Value.Substring(0, separator).Trim();
                    var file = field.Value.Substring(separator + 1).Trim();
                    if (key.Length == 0 || file.Length == 0) {
                        continue;
                    }
                    fallbackPaths[key] = ResolveFallbackCandidate(library, chain.DataDirectory, key, file);
                }
            }
        } else {
            chain.Errors.Add("vehicle def has no '.data' accessory slot");
        }

        foreach (var slot in slotNames) {
            var entry = new Ets2AccessorySlot(slot);
            chain.Slots.Add(entry);

            if (explicitPaths.TryGetValue(slot, out var explicitPath)) {
                entry.DataPath = explicitPath;
            } else if (TryGetFallback(fallbackPaths, slot, out var fallbackPath)) {
                entry.DataPath = fallbackPath;
                entry.FromBrandFallback = true;
            } else {
                entry.Error = "no data_path and no brand fallback[] entry";
                chain.MissingSlots.Add(slot);
                chain.Errors.Add($"slot '{slot}': {entry.Error}");
                continue;
            }

            if (!library.TryLoad(entry.DataPath, out var accessoryDocument, out var loadError)) {
                entry.Error = loadError;
                chain.Errors.Add($"slot '{slot}': {loadError}");
                continue;
            }
            if (string.Equals(slot, "data", StringComparison.OrdinalIgnoreCase) && chain.DataUnit != null) {
                entry.Unit = chain.DataUnit;
            } else {
                entry.Unit = PickAccessoryUnit(accessoryDocument, slot, entry.DataPath);
            }
            entry.UnitClass = entry.Unit?.ClassName ?? "";
            if (entry.Unit == null) {
                entry.Error = "no accessory unit found in def file";
                chain.Errors.Add($"slot '{slot}': {entry.Error} ({entry.DataPath})");
                continue;
            }

            foreach (var defaults in entry.Unit.All("defaults")) {
                var path = SiiIncludeResolver.NormalizePath(defaults.Value);
                if (path.Length > 0 && !chain.DefaultsPaths.Contains(path, StringComparer.OrdinalIgnoreCase)) {
                    chain.DefaultsPaths.Add(path);
                }
            }
        }

        foreach (var path in chain.DefaultsPaths) {
            if (!library.Exists(path)) {
                chain.MissingDefaultsPaths.Add(path);
            }
        }

        if (string.IsNullOrEmpty(chain.Brand) && chain.DataUnit != null) {
            chain.Brand = StripVehiclePrefix(chain.DataUnit.Name);
        }
        return chain;
    }

    static bool TryGetFallback(Dictionary<string, string> fallbackPaths, string slot, out string path) {
        path = "";
        if (fallbackPaths.TryGetValue(slot, out var direct)) {
            path = direct;
            return true;
        }
        if (FallbackKeyAliases.TryGetValue(slot, out var alias) && fallbackPaths.TryGetValue(alias, out var aliased)) {
            path = aliased;
            return true;
        }
        return false;
    }

    static string ResolveFallbackCandidate(Ets2DefLibrary library, string dataDirectory, string key, string file) {
        var local = SiiIncludeResolver.NormalizePath(dataDirectory + "/" + key + "/" + file);
        if (library.Exists(local)) {
            return local;
        }
        var shared = SiiIncludeResolver.NormalizePath("def/vehicle/" + key + "/" + file);
        return library.Exists(shared) ? shared : local;
    }

    static SiiUnit? PickVehicleUnit(SiiDocument document) {
        foreach (var unit in document.Units) {
            if (string.Equals(unit.ClassName, "vehicle", StringComparison.Ordinal)) {
                return unit;
            }
        }
        return document.FirstUnitWithField("accessories");
    }

    static SiiUnit? PickDataUnit(SiiDocument document) {
        foreach (var unit in document.Units) {
            if (string.Equals(unit.ClassName, "accessory_truck_data", StringComparison.Ordinal)) {
                return unit;
            }
        }
        return document.FirstUnitOfClassPrefix("accessory_truck");
    }

    static SiiUnit? PickAccessoryUnit(SiiDocument document, string slot, string dataPath) {
        var expected = ExpectedClassForSlot(slot);
        var fileName = dataPath;
        var slash = fileName.LastIndexOf('/');
        if (slash >= 0) {
            fileName = fileName.Substring(slash + 1);
        }
        var dot = fileName.LastIndexOf('.');
        var stem = dot > 0 ? fileName.Substring(0, dot) : fileName;

        SiiUnit? expectedMatch = null;
        SiiUnit? stemMatch = null;
        SiiUnit? stemAndExpected = null;
        SiiUnit? anyAccessory = null;
        foreach (var unit in document.Units) {
            if (!unit.ClassName.StartsWith("accessory_", StringComparison.Ordinal)) {
                continue;
            }
            var classMatches = expected != null && string.Equals(unit.ClassName, expected, StringComparison.OrdinalIgnoreCase);
            var stemMatches = unit.Name.Equals(stem, StringComparison.OrdinalIgnoreCase)
                              || unit.Name.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase);
            if (classMatches && stemMatches) {
                stemAndExpected = unit;
                break;
            }
            if (classMatches && expectedMatch == null) {
                expectedMatch = unit;
            }
            if (stemMatches && stemMatch == null) {
                stemMatch = unit;
            }
            anyAccessory ??= unit;
        }
        return stemAndExpected ?? expectedMatch ?? stemMatch ?? anyAccessory;
    }

    static string StripVehiclePrefix(string name) {
        const string prefix = "vehicle.";
        return name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? name.Substring(prefix.Length)
            : name;
    }
}
