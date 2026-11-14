using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using BusDriver.Core.fs;
using BusDriver.Core.Vfs;

namespace BusDriver.Smoke;

/// <summary>
/// Headless probe for the ETS2 1.50+ coach DLC def tree (<c>dlc_bus.scs</c>). Parses every
/// extracted SII text file, expands every <c>@include</c>, verifies the accessory unit
/// inventory, and resolves the full accessory chain (data/chassis/cabin/engine/transmission/
/// interior/wheels/paint/tank/...) for all 19 vehicle defs, with detailed assertions for the
/// three coach configurations (<c>man.lions_24</c>, <c>scania.touring_23</c>, <c>volvo.9700_23</c>).
/// </summary>
internal static class Ets2DefProbe {
    const string DlcRelative = "artifacts/ets2-extract/dlc_bus";
    const string BaseRelative = "artifacts/ets2-extract/def";

    /// <summary>All vehicle definitions in the coach DLC with their <c>accessories[]</c> slot counts.</summary>
    static readonly (string Path, int Slots, string Brand)[] VehicleDefs = {
        ("def/vehicle/bus/fallback.man.sii", 45, "man.lions_24"),
        ("def/vehicle/bus_desktop/man_lions_24.sii", 51, "man.lions_24"),
        ("def/vehicle/bus_desktop/scania_touring_23.sii", 47, "scania.touring_23"),
        ("def/vehicle/bus_desktop/volvo_9700_23.sii", 47, "volvo.9700_23"),
        ("def/vehicle/bus_dealer/man/man_lions_24_121h4_440.sii", 44, "man.lions_24"),
        ("def/vehicle/bus_dealer/man/man_lions_24_121h4_480.sii", 46, "man.lions_24"),
        ("def/vehicle/bus_dealer/man/man_lions_24_139h6_520.sii", 51, "man.lions_24"),
        ("def/vehicle/bus_dealer/scania/scania_touring_23_129h4_450.sii", 40, "scania.touring_23"),
        ("def/vehicle/bus_dealer/scania/scania_touring_23_129h4_450_2.sii", 40, "scania.touring_23"),
        ("def/vehicle/bus_dealer/scania/scania_touring_23_137h6_450.sii", 47, "scania.touring_23"),
        ("def/vehicle/bus_dealer/volvo/volvo_9700_23_143d6_460.sii", 44, "volvo.9700_23"),
        ("def/vehicle/bus_dealer/volvo/volvo_9700_23_143d6_460_2.sii", 44, "volvo.9700_23"),
        ("def/vehicle/bus_dealer/volvo/volvo_9700_23_143d6_500.sii", 47, "volvo.9700_23"),
        ("def/vehicle/bus_line/man_lions_24_121h4_480.sii", 46, "man.lions_24"),
        ("def/vehicle/bus_line/man_lions_24_139h6_520.sii", 50, "man.lions_24"),
        ("def/vehicle/bus_line/scania_touring_23_129h4_450_2.sii", 40, "scania.touring_23"),
        ("def/vehicle/bus_line/scania_touring_23_137h6_450.sii", 47, "scania.touring_23"),
        ("def/vehicle/bus_line/volvo_9700_23_143d6_460_2.sii", 44, "volvo.9700_23"),
        ("def/vehicle/bus_line/volvo_9700_23_143d6_500.sii", 47, "volvo.9700_23"),
    };

    /// <summary>Accessory unit class inventory of the coach DLC (units defined in <c>.sii</c> files).</summary>
    static readonly Dictionary<string, int> ExpectedAccessoryClasses = new(StringComparer.Ordinal) {
        ["accessory_addon_data"] = 186,
        ["accessory_addon_int_data"] = 123,
        ["accessory_paint_job_data"] = 85,
        ["accessory_rim_data"] = 78,
        ["accessory_chassis_data"] = 15,
        ["accessory_transmission_data"] = 10,
        ["accessory_addon_tank_data"] = 7,
        ["accessory_wheel_data"] = 6,
        ["accessory_engine_data"] = 6,
        ["accessory_interior_data"] = 5,
        ["accessory_cabin_data"] = 5,
        ["accessory_addon_int_ui_data"] = 4,
        ["accessory_truck_data"] = 3,
        ["accessory_head_lights_data"] = 3,
        ["accessory_addon_bus_panel_data"] = 3,
    };

    static readonly CoachSpec[] Coaches = {
        new() {
            Context = "man.lions_24",
            DefPath = "def/vehicle/bus_desktop/man_lions_24.sii",
            Slots = 51,
            Brand = "man.lions_24",
            ChassisStem = "139_6x24",
            ChassisModel = "/vehicle/bus/man_lions_24/chassis/chs_139_6x24.pmd",
            ChassisCollision = "/vehicle/bus/man_lions_24/chassis/chs_139_6x24.pmc",
            ChassisSuitable = "139h6.man.lions_24.cabin",
            Powered = new[] { false, true, false },
            Kerb = new[] { 5200.0, 6200.0, 4100.0 },
            Capacity = 56,
            Steering = 53,
            CogHeight = 1.25,
            CabinStem = "139h6",
            CabinModel = "/vehicle/bus/man_lions_24/cabin/cab_139h6.pmd",
            CabinCollision = "/vehicle/bus/man_lions_24/cabin/cab_139h6.pmc",
            EngineStem = "d2676_382",
            EngineVolume = 12.4,
            EngineTorque = 2650,
            EngineRpm = 2100,
            TransmissionStem = "tm1226ddr",
            Differential = 2.53,
            Forward = 12,
            Reverse = 4,
            Retarder = 3,
            FirstForward = 16.69,
            LastForward = 1.0,
            InteriorStem = "std_139h6",
            InteriorModel = "/vehicle/bus/man_lions_24/interior/model/standard_139h6_int.pmd",
            InteriorCollision = "/vehicle/bus/man_lions_24/interior/model/standard_139h6_int.pmc",
            InteriorExtModel = "/vehicle/bus/man_lions_24/interior/model/standard_139h6.pmd",
            TankStem = "525l_185l",
            TankSize = 710.0,
            PaintStem = "color7m_b",
            PaintColor = new[] { 0.010963, 0.152938, 0.238383 },
            PaintPrice = 12800,
            HeadLightStem = "led",
            TireModel = "/vehicle/truck/upgrade/wheel/tire/front_1.pmd",
        },
        new() {
            Context = "scania.touring_23",
            DefPath = "def/vehicle/bus_desktop/scania_touring_23.sii",
            Slots = 47,
            Brand = "scania.touring_23",
            ChassisStem = "137_6x24",
            ChassisModel = "/vehicle/bus/scania_touring_23/chassis/chs_137_6x24.pmd",
            ChassisCollision = "/vehicle/bus/scania_touring_23/chassis/chs_137_6x24.pmc",
            ChassisSuitable = "137h6.scania.touring_23.cabin",
            Powered = new[] { false, true, false },
            Kerb = new[] { 5400.0, 6500.0, 4300.0 },
            Capacity = 57,
            Steering = 51,
            CogHeight = 1.2,
            CabinStem = "137h6",
            CabinModel = "/vehicle/bus/scania_touring_23/cabin/cab_137h6.pmd",
            CabinCollision = "/vehicle/bus/scania_touring_23/cabin/cab_137h6.pmc",
            EngineStem = "dc13_450",
            EngineVolume = 12.7,
            EngineTorque = 2350,
            EngineRpm = 2500,
            TransmissionStem = "grso895_r",
            Differential = 3.08,
            Forward = 12,
            Reverse = 2,
            Retarder = 5,
            FirstForward = 9.13,
            LastForward = 0.8,
            InteriorStem = "std_137h6",
            InteriorModel = "/vehicle/bus/scania_touring_23/interior/model/standard_137h6_int.pmd",
            InteriorCollision = "/vehicle/bus/scania_touring_23/interior/model/standard_137h6_int.pmc",
            InteriorExtModel = "/vehicle/bus/scania_touring_23/interior/standard_137h6.pmd",
            TankStem = "500l",
            TankSize = 460.0,
            PaintStem = "color1_b",
            PaintColor = new[] { 0.752942, 0.752942, 0.752942 },
            PaintPrice = 6000,
            HeadLightStem = "xenon",
            TireModel = "/vehicle/truck/upgrade/wheel/tire/front_1.pmd",
        },
        new() {
            Context = "volvo.9700_23",
            DefPath = "def/vehicle/bus_desktop/volvo_9700_23.sii",
            Slots = 47,
            Brand = "volvo.9700_23",
            ChassisStem = "143_6x24",
            ChassisModel = "/vehicle/bus/volvo_9700_23/chassis/chs_143_6x24.pmd",
            ChassisCollision = "/vehicle/bus/volvo_9700_23/chassis/chs_143_6x24.pmc",
            ChassisSuitable = "143d6.volvo.9700_23.cabin",
            Powered = new[] { false, true, false },
            Kerb = new[] { 6300.0, 7600.0, 5100.0 },
            Capacity = 78,
            Steering = 48,
            CogHeight = 1.4,
            CabinStem = "143d6",
            CabinModel = "/vehicle/bus/volvo_9700_23/cabin/cab_143d6.pmd",
            CabinCollision = "/vehicle/bus/volvo_9700_23/cabin/cab_143d6.pmc",
            EngineStem = "d13k500",
            EngineVolume = 12.8,
            EngineTorque = 2500,
            EngineRpm = 2100,
            TransmissionStem = "at2612f_r",
            Differential = 2.64,
            Forward = 12,
            Reverse = 4,
            Retarder = 3,
            FirstForward = 14.94,
            LastForward = 1.0,
            InteriorStem = "std_143d6",
            InteriorModel = "/vehicle/bus/volvo_9700_23/interior/model/standard_143d6_int.pmd",
            InteriorCollision = "/vehicle/bus/volvo_9700_23/interior/model/standard_143d6_int.pmc",
            InteriorExtModel = "/vehicle/bus/volvo_9700_23/interior/model/standard_143d6.pmd",
            TankStem = "3x205l",
            TankSize = 615.0,
            PaintStem = "color6m_a",
            PaintColor = new[] { 0.168270, 0.167670, 0.162680 },
            PaintPrice = 14800,
            HeadLightStem = "xenon",
            TireModel = "/vehicle/truck/upgrade/wheel/tire/front_1.pmd",
        },
    };

    static int _checks;
    static int _failed;
    static readonly List<string> _failures = new();

    public static int Run(string[] args) {
        var repoRoot = FindRepoRoot();
        var dlcRoot = ResolveRoot(args, 1, "--ets2-bus-def", "BUSDRIVER_ETS2_BUS_DEF", repoRoot, DlcRelative);
        var baseRoot = ResolveRoot(args, 2, "--ets2-base-def", "BUSDRIVER_ETS2_BASE_DEF", repoRoot, BaseRelative);

        Console.WriteLine("Ets2DefTest: ETS2 1.50+ coach DLC SII def tree (dlc_bus.scs)");
        Console.WriteLine($"  DLC def tree : {dlcRoot}");
        Console.WriteLine($"  base def tree: {(Directory.Exists(baseRoot) ? baseRoot : baseRoot + " (missing)")}");

        if (!Directory.Exists(dlcRoot)) {
            Console.WriteLine("Ets2DefTest FAIL: extracted coach DLC def tree not found.");
            Console.WriteLine("  regenerate it with:");
            Console.WriteLine("    python recon/ets2/scs_v2.py extract \"<ETS2 dir>/dlc_bus.scs\" artifacts/ets2-extract/dlc_bus def/");
            return 1;
        }

        var layers = new List<IVirtualFileSystem> { new DirectoryFs(dlcRoot) };
        if (Directory.Exists(baseRoot)) {
            layers.Add(new DirectoryFs(baseRoot));
        }
        var fs = new CompositeFs(layers);
        var library = new Ets2DefLibrary(fs);

        var files = layers[0].EnumerateFiles("", "*")
            .Select(SiiIncludeResolver.NormalizePath)
            .Where(path => path.Length > 0)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToList();
        var siiFiles = files.Where(path => path.EndsWith(".sii", StringComparison.OrdinalIgnoreCase)).ToList();
        var suiFiles = files.Where(path => path.EndsWith(".sui", StringComparison.OrdinalIgnoreCase)).ToList();
        var soundRefFiles = files.Where(path => path.EndsWith(".soundref", StringComparison.OrdinalIgnoreCase)).ToList();

        Console.WriteLine($"  files        : {files.Count} ({siiFiles.Count} .sii, {suiFiles.Count} .sui, {soundRefFiles.Count} .soundref)");
        CheckEqual(780, files.Count, "extracted DLC file count");
        CheckEqual(574, siiFiles.Count, ".sii file count");
        CheckEqual(110, suiFiles.Count, ".sui fragment count");
        CheckEqual(96, soundRefFiles.Count, ".soundref file count");

        // --- Parse every SII text file (with @include expansion) -----------------------------
        var parseErrors = new List<string>();
        var emptySii = new List<string>();
        var emptySui = new List<string>();
        var suiWithUnits = 0;
        foreach (var path in siiFiles.Concat(suiFiles)) {
            var document = library.Load(path);
            foreach (var error in document.Errors) {
                parseErrors.Add($"{path}: {error}");
            }
            var isSui = path.EndsWith(".sui", StringComparison.OrdinalIgnoreCase);
            if (document.Units.Count == 0) {
                if (isSui) {
                    emptySui.Add(path);
                } else {
                    emptySii.Add(path);
                }
            } else if (isSui) {
                suiWithUnits++;
            }
        }
        Check(parseErrors.Count == 0, $"all {siiFiles.Count + suiFiles.Count} SII text files parse without errors ({parseErrors.Count} errors)");
        for (var i = 0; i < Math.Min(8, parseErrors.Count); i++) {
            Console.WriteLine("    parse error: " + parseErrors[i]);
        }
        Check(emptySii.Count == 0, $"every .sii document defines at least one unit ({emptySii.Count} empty)");
        if (emptySii.Count > 0) {
            Console.WriteLine("    empty: " + string.Join(", ", emptySii.Take(8)));
        }
        // `.sui` files are mixins: most are field-only fragments spliced into unit bodies
        // (sound/settings includes); the rest define units at the top level (camera/glass/wiper).
        CheckEqual(87, emptySui.Count, "field-only .sui mixin fragments");
        CheckEqual(23, suiWithUnits, ".sui fragments defining units");

        // `.soundref` files are plain text (not SII units): validate their payload.
        var badSoundRefs = new List<string>();
        foreach (var path in soundRefFiles) {
            var text = ReadText(fs, path);
            if (!text.Contains("source=", StringComparison.Ordinal)) {
                badSoundRefs.Add(path);
            }
        }
        Check(badSoundRefs.Count == 0, $"all {soundRefFiles.Count} .soundref files carry a source= line ({badSoundRefs.Count} bad)");

        // --- @include resolution statistics --------------------------------------------------
        var includes = library.Includes;
        Console.WriteLine($"  includes     : {includes.IncludeDirectives} directives, {includes.IncludesResolved} resolved, " +
                          $"{includes.IncludesMissing} missing, {includes.FilesRead} files read, {includes.Errors.Count} errors");
        CheckEqual(186, includes.IncludeDirectives, "@include directive count");
        CheckEqual(186, includes.IncludesResolved, "@include resolved count");
        CheckEqual(0, includes.IncludesMissing, "@include missing count");
        CheckEqual(0, includes.Errors.Count, "@include error count");
        for (var i = 0; i < Math.Min(8, includes.Errors.Count); i++) {
            Console.WriteLine("    include error: " + includes.Errors[i]);
        }
        // The library caches documents that were explicitly requested: 574 .sii + 110 .sui.
        CheckEqual(684, library.Documents.Count, "expanded document cache covers all DLC SII files");
        // One extra file is read through the base-def layer: def/vehicle/ai/drivers_generic.sui,
        // included by the 10 def/vehicle/ai/*.sui mixins that the DLC does not ship itself.
        CheckEqual(685, includes.FilesRead, "SII files read including one base-def-layer @include");

        // Include semantics: absolute /def/ include merges common_bus_data.sui into brand data defs.
        var brandDefaults = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) {
            ["man.lions_24"] = 14,
            ["scania.touring_23"] = 12,
            ["volvo.9700_23"] = 5,
        };
        foreach (var brand in new[] { "man.lions_24", "scania.touring_23", "volvo.9700_23" }) {
            var dataPath = $"def/vehicle/bus/{brand}/data.sii";
            var dataUnit = library.Load(dataPath).UnitsOfClass("accessory_truck_data").FirstOrDefault();
            Check(dataUnit != null, $"{brand}: brand data def has an accessory_truck_data unit");
            if (dataUnit != null) {
                // data.sii contributes pin_group[]: tank; common_bus_data.sui adds r_light and r_mudflap.
                CheckEqual(3, dataUnit.Strings("pin_group").Count, $"{brand}: absolute @include merges pin_group[] from common_bus_data.sui");
                CheckEqual(15, dataUnit.Strings("fallback").Count, $"{brand}: fallback[] entry count");
                CheckEqual(brandDefaults[brand], dataUnit.Strings("defaults").Count, $"{brand}: defaults[] entry count");
                Check(dataUnit.Str("info") != null && dataUnit.Str("info")!.StartsWith("@@", StringComparison.Ordinal),
                    $"{brand}: localization token kept raw ({dataUnit.Str("info")})");
            }
        }

        // Relative include merges paint settings (price/base_color) into the paint job unit.
        var manPaintUnit = library.Load("def/vehicle/bus/man.lions_24/paint_job/color7m_b.sii")
            .UnitsOfClass("accessory_paint_job_data").FirstOrDefault();
        Check(manPaintUnit != null, "relative @include merges color7m_settings.sui into color7m_b paint job unit");
        if (manPaintUnit != null) {
            CheckEqual(12800, manPaintUnit.Int("price"), "paint settings @include supplies price");
            CheckClose(0.010963, manPaintUnit.Tuple("base_color").ElementAtOrDefault(0), "paint settings @include supplies base_color.r");
            CheckEqual(3, manPaintUnit.Tuple("base_color").Count, "paint base_color tuple component count");
        }

        // --- Accessory unit class inventory --------------------------------------------------
        var classCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var path in siiFiles) {
            foreach (var unit in library.Load(path).Units) {
                if (unit.ClassName.StartsWith("accessory_", StringComparison.Ordinal)) {
                    classCounts[unit.ClassName] = classCounts.GetValueOrDefault(unit.ClassName) + 1;
                }
            }
        }
        var inventoryMismatches = new List<string>();
        foreach (var pair in ExpectedAccessoryClasses) {
            var actual = classCounts.GetValueOrDefault(pair.Key);
            if (actual != pair.Value) {
                inventoryMismatches.Add($"{pair.Key}: expected {pair.Value}, got {actual}");
            }
        }
        foreach (var pair in classCounts) {
            if (!ExpectedAccessoryClasses.ContainsKey(pair.Key)) {
                inventoryMismatches.Add($"{pair.Key}: unexpected class with {pair.Value} units");
            }
        }
        Check(inventoryMismatches.Count == 0, $"accessory unit class inventory matches ({classCounts.Values.Sum()} units)");
        foreach (var mismatch in inventoryMismatches.Take(8)) {
            Console.WriteLine("    inventory: " + mismatch);
        }

        // --- Vehicle defs + accessory chains --------------------------------------------------
        var discoveredDefs = new List<string>();
        foreach (var path in siiFiles) {
            if (library.Load(path).Units.Any(unit => string.Equals(unit.ClassName, "vehicle", StringComparison.Ordinal))) {
                discoveredDefs.Add(path);
            }
        }
        CheckEqual(VehicleDefs.Length, discoveredDefs.Count, "vehicle def count");
        var expectedDefSet = new HashSet<string>(VehicleDefs.Select(def => def.Path), StringComparer.OrdinalIgnoreCase);
        var unexpectedDefs = discoveredDefs.Where(path => !expectedDefSet.Contains(path)).ToList();
        var missingDefs = VehicleDefs.Select(def => def.Path)
            .Where(path => !discoveredDefs.Contains(path, StringComparer.OrdinalIgnoreCase)).ToList();
        Check(unexpectedDefs.Count == 0 && missingDefs.Count == 0,
            $"vehicle def file set matches ({unexpectedDefs.Count} unexpected, {missingDefs.Count} missing)");
        foreach (var path in unexpectedDefs.Take(5)) {
            Console.WriteLine("    unexpected def: " + path);
        }
        foreach (var path in missingDefs.Take(5)) {
            Console.WriteLine("    missing def: " + path);
        }

        var totalAccessoryUnits = 0;
        var totalSlots = 0;
        var totalExplicit = 0;
        var totalFallback = 0;
        var allDefaults = new List<string>();
        Console.WriteLine("  accessory chains:");
        foreach (var def in VehicleDefs) {
            var chain = Ets2VehicleChainResolver.Resolve(library, def.Path);
            var context = def.Path;
            CheckEqual(def.Slots, chain.Slots.Count, $"{context}: accessories[] slot count");
            CheckEqual(def.Brand, chain.Brand, $"{context}: brand");
            CheckEqual(".bus", chain.UnitName, $"{context}: vehicle unit name");
            Check(!chain.HasMissing,
                $"{context}: accessory chain complete ({chain.MissingSlots.Count} missing, {chain.Errors.Count} errors)");
            for (var i = 0; i < Math.Min(4, chain.Errors.Count); i++) {
                Console.WriteLine($"    chain error: {context}: {chain.Errors[i]}");
            }
            Check(chain.MissingDefaultsPaths.Count == 0,
                $"{context}: defaults[] paths exist ({chain.MissingDefaultsPaths.Count} missing)");
            CheckEqual($"def/vehicle/bus/{def.Brand}/data.sii", chain.DataDefPath, $"{context}: brand data def path");
            CheckEqual(0, chain.Slots.Count(slot => slot.FromBrandFallback),
                $"{context}: all accessories[] slots are explicit vehicle_*_accessory blocks");
            Check(chain.DataUnit != null && chain.DataUnit.Strings("fallback").Count == 15,
                $"{context}: brand fallback table loaded");

            foreach (var slot in chain.Slots) {
                if (!slot.Resolved) {
                    continue;
                }
                var expectedClass = Ets2VehicleChainResolver.ExpectedClassForSlot(slot.Slot);
                if (expectedClass != null) {
                    CheckEqual(expectedClass, slot.UnitClass, $"{context} slot '{slot.Slot}': accessory unit class");
                } else {
                    Check(slot.UnitClass.StartsWith("accessory_", StringComparison.Ordinal),
                        $"{context} slot '{slot.Slot}': accessory unit class ({slot.UnitClass})");
                }
            }

            totalSlots += chain.Slots.Count;
            totalExplicit += chain.Slots.Count(slot => !slot.FromBrandFallback);
            totalFallback += chain.Slots.Count(slot => slot.FromBrandFallback);
            foreach (var path in chain.DefaultsPaths) {
                if (!allDefaults.Contains(path, StringComparer.OrdinalIgnoreCase)) {
                    allDefaults.Add(path);
                }
            }
            totalAccessoryUnits += chain.VehicleUnit?.Fields.Count(field => field.Name == "accessories") ?? 0;
            Console.WriteLine($"    [chain] {chain.DefPath}: slots={chain.Slots.Count} brand={chain.Brand} " +
                              $"fallback={chain.Slots.Count(slot => slot.FromBrandFallback)} defaults={chain.DefaultsPaths.Count}");
        }
        CheckEqual(867, totalSlots, "total accessories[] slots across all vehicle defs");
        CheckEqual(867, totalExplicit, "explicit vehicle_*_accessory data_path slots");
        CheckEqual(0, totalFallback, "brand data.sii fallback[] slots (none needed by this DLC)");
        CheckEqual(867, totalAccessoryUnits, "vehicle unit accessories[] entries");
        Check(allDefaults.Count > 0, $"defaults[] paths collected across chains ({allDefaults.Count} distinct)");

        // Every vehicle_*_accessory unit declared by the 19 vehicle defs must be consumed by
        // exactly the slot it declares (the per-def sum equals the accessories[] slot total).
        var accessoryBlockCount = 0;
        foreach (var def in VehicleDefs) {
            foreach (var unit in library.Load(def.Path).Units) {
                if (unit.ClassName.StartsWith("vehicle", StringComparison.Ordinal)
                    && unit.ClassName.EndsWith("accessory", StringComparison.OrdinalIgnoreCase)
                    && unit.Has("data_path")) {
                    accessoryBlockCount++;
                }
            }
        }
        CheckEqual(867, accessoryBlockCount, "vehicle_*_accessory slot blocks with data_path in the 19 vehicle defs");

        // Local unit cross-references inside expanded docs (glass panes, toy data, animations).
        var referenceFields = new HashSet<string>(StringComparer.Ordinal) { "glass_panes", "data", "animation", "animations", "cameras" };
        var referenceCount = 0;
        var unresolvedReferences = new List<string>();
        foreach (var path in siiFiles) {
            var document = library.Load(path);
            foreach (var unit in document.Units) {
                foreach (var field in unit.Fields) {
                    if (!referenceFields.Contains(field.Name)) {
                        continue;
                    }
                    var value = field.Value.Trim();
                    if (!value.StartsWith(".", StringComparison.Ordinal)) {
                        continue;
                    }
                    referenceCount++;
                    if (document.FindUnit(value) == null) {
                        unresolvedReferences.Add($"{path}: {unit.Name}.{field.Name} -> {value}");
                    }
                }
            }
        }
        Check(referenceCount > 0 && unresolvedReferences.Count == 0,
            $"local unit cross-references resolve ({referenceCount} refs, {unresolvedReferences.Count} unresolved)");
        foreach (var reference in unresolvedReferences.Take(8)) {
            Console.WriteLine("    unresolved ref: " + reference);
        }

        // --- fallback.man.sii baseline vehicle ------------------------------------------------
        AssertFallbackVehicle(library);

        // --- Three coaches: detailed accessory chains -----------------------------------------
        Ets2VehicleChain? manChain = null;
        foreach (var coach in Coaches) {
            var chain = AssertCoach(library, coach);
            if (coach.Context == "man.lions_24") {
                manChain = chain;
            }
            PrintCoachSummary(coach, chain);
        }

        if (manChain != null) {
            Console.WriteLine("  man.lions_24 resolved accessory slots:");
            foreach (var slot in manChain.Slots) {
                var unit = slot.Unit;
                var model = unit?.Str("model") ?? unit?.Str("exterior_model") ?? "";
                Console.WriteLine($"    {slot.Slot,-14} {slot.UnitClass,-34} {(slot.FromBrandFallback ? "fb" : "  ")} " +
                                  $"{Truncate(slot.DataPath, 78)} model={Truncate(model, 52)}");
            }
        }

        Console.WriteLine();
        if (_failed == 0) {
            Console.WriteLine($"Ets2DefTest PASS ({_checks} checks)");
            return 0;
        }
        Console.WriteLine($"Ets2DefTest FAIL ({_failed} of {_checks} checks failed)");
        return 1;
    }

    static void AssertFallbackVehicle(Ets2DefLibrary library) {
        const string path = "def/vehicle/bus/fallback.man.sii";
        var chain = Ets2VehicleChainResolver.Resolve(library, path);
        CheckEqual(45, chain.Slots.Count, $"{path}: accessories[] slot count");
        CheckEqual("man.lions_24", chain.Brand, $"{path}: brand");
        Check(!chain.HasMissing, $"{path}: accessory chain complete ({string.Join(", ", chain.MissingSlots)})");

        var chassis = SlotUnit(chain, "chassis", path);
        if (chassis != null) {
            CheckEqual("accessory_chassis_data", chain.Get("chassis")?.UnitClass, $"{path}: chassis class");
            Check(chassis.Name.StartsWith("121_4x2.", StringComparison.Ordinal), $"{path}: chassis unit name '{chassis.Name}'");
            CheckEqual("/vehicle/bus/man_lions_24/chassis/chs_121_4x2.pmd", chassis.Str("model"), $"{path}: chassis model");
            CheckEqual("/vehicle/bus/man_lions_24/chassis/chs_121_4x2.pmc", chassis.Str("collision"), $"{path}: chassis collision");
            CheckSequence(new[] { false, true }, chassis.Bools("powered_axle"),
                $"{path}: powered_axle[] (2 entries, no trailing axles)");
            CheckSequence(new[] { 4420.0, 8900.0 }, chassis.Doubles("kerb_weight"), $"{path}: kerb_weight[]");
            CheckEqual(48, chassis.Int("passenger_capacity"), $"{path}: passenger_capacity");
            CheckEqual(53, chassis.Int("max_steering_angle"), $"{path}: max_steering_angle");
            Check(chassis.Strings("suitable_for").Contains("121h4.man.lions_24.cabin"), $"{path}: chassis suitable_for");
        }

        var cabin = SlotUnit(chain, "cabin", path);
        if (cabin != null) {
            CheckEqual("/vehicle/bus/man_lions_24/cabin/cab_121h4.pmd", cabin.Str("model"), $"{path}: cabin model");
            CheckEqual(2, cabin.Int("doors"), $"{path}: cabin doors");
        }

        var engine = SlotUnit(chain, "engine", path);
        if (engine != null) {
            Check(engine.Name.StartsWith("d2676_324.", StringComparison.Ordinal), $"{path}: engine unit name '{engine.Name}'");
            CheckClose(2250, engine.Double("torque"), $"{path}: engine torque");
            Check(engine.Ints("torque_curve").Count + engine.All("torque_curve").Count() > 0, $"{path}: engine torque_curve");
        }

        var transmission = SlotUnit(chain, "transmission", path);
        if (transmission != null) {
            Check(transmission.Name.StartsWith("tm1226ddr.", StringComparison.Ordinal),
                $"{path}: transmission unit name '{transmission.Name}'");
            CheckClose(2.53, transmission.Double("differential_ratio"), $"{path}: differential_ratio");
        }

        var tank = SlotUnit(chain, "tank", path);
        if (tank != null) {
            Check(tank.Name.StartsWith("400l.", StringComparison.Ordinal), $"{path}: tank unit name '{tank.Name}'");
            CheckClose(400.0, tank.Double("fuel_tank_size"), $"{path}: tank fuel_tank_size");
        }

        var paint = SlotUnit(chain, "paint", path);
        if (paint != null) {
            // Brand data.sii points the fallback paint slot at color0_a.sii (not color1_a).
            Check(paint.Name.StartsWith("color0_a.", StringComparison.Ordinal), $"{path}: paint unit name '{paint.Name}'");
        }
    }

    static Ets2VehicleChain AssertCoach(Ets2DefLibrary library, CoachSpec spec) {
        var chain = Ets2VehicleChainResolver.Resolve(library, spec.DefPath);
        var context = spec.Context;

        CheckEqual(spec.Slots, chain.Slots.Count, $"{context}: accessories[] slot count");
        CheckEqual(spec.Brand, chain.Brand, $"{context}: brand");
        CheckEqual(".bus", chain.UnitName, $"{context}: vehicle unit name");
        Check(!chain.HasMissing, $"{context}: accessory chain complete " +
                                   $"({chain.MissingSlots.Count} missing, {chain.Errors.Count} errors)");
        foreach (var error in chain.Errors.Take(4)) {
            Console.WriteLine($"    chain error: {context}: {error}");
        }
        Check(chain.MissingDefaultsPaths.Count == 0,
            $"{context}: defaults[] paths exist ({string.Join(", ", chain.MissingDefaultsPaths.Take(4))})");
        CheckEqual($"def/vehicle/bus/{spec.Brand}/data.sii", chain.DataDefPath, $"{context}: brand data def path");
        CheckEqual($"def/vehicle/bus/{spec.Brand}", chain.DataDirectory, $"{context}: brand data directory");

        // --- chassis ---------------------------------------------------------------------
        var chassis = SlotUnit(chain, "chassis", context);
        if (chassis != null) {
            CheckEqual("accessory_chassis_data", chain.Get("chassis")?.UnitClass, $"{context}: chassis class");
            Check(chassis.Name.StartsWith(spec.ChassisStem + ".", StringComparison.Ordinal),
                $"{context}: chassis unit name '{chassis.Name}'");
            CheckEqual(spec.ChassisModel, chassis.Str("model"), $"{context}: chassis model");
            CheckEqual(spec.ChassisCollision, chassis.Str("collision"), $"{context}: chassis collision");
            CheckSequence(spec.Powered, chassis.Bools("powered_axle"), $"{context}: powered_axle[]");
            CheckSequence(spec.Kerb, chassis.Doubles("kerb_weight"), $"{context}: kerb_weight[]");
            CheckEqual(spec.Capacity, chassis.Int("passenger_capacity"), $"{context}: passenger_capacity");
            CheckEqual(spec.Steering, chassis.Int("max_steering_angle"), $"{context}: max_steering_angle");
            CheckClose(spec.CogHeight, chassis.Double("cog_height"), $"{context}: cog_height");
            Check(chassis.Strings("suitable_for").Contains(spec.ChassisSuitable), $"{context}: chassis suitable_for");
            Check(chassis.Has("variant") && chassis.Has("look"), $"{context}: chassis variant/look");
            var declaredSounds = chassis.Int("sounds") ?? 0;
            Check(declaredSounds > 0, $"{context}: chassis sounds declared ({declaredSounds})");
            CheckEqual(declaredSounds, chassis.Strings("sounds").Count, $"{context}: chassis sounds[] entries (sound.sui @include)");
        }

        // --- cabin -----------------------------------------------------------------------
        var cabin = SlotUnit(chain, "cabin", context);
        if (cabin != null) {
            CheckEqual("accessory_cabin_data", chain.Get("cabin")?.UnitClass, $"{context}: cabin class");
            Check(cabin.Name.StartsWith(spec.CabinStem + ".", StringComparison.Ordinal),
                $"{context}: cabin unit name '{cabin.Name}'");
            CheckEqual(spec.CabinModel, cabin.Str("model"), $"{context}: cabin model");
            CheckEqual(spec.CabinCollision, cabin.Str("collision"), $"{context}: cabin collision");
            CheckEqual(2, cabin.Int("doors"), $"{context}: cabin doors");
            Check(!string.IsNullOrEmpty(cabin.Str("wiper_model")), $"{context}: cabin wiper_model");
            Check(!string.IsNullOrEmpty(cabin.Str("windows_model")), $"{context}: cabin windows_model");
        }

        // --- engine ----------------------------------------------------------------------
        var engine = SlotUnit(chain, "engine", context);
        if (engine != null) {
            CheckEqual("accessory_engine_data", chain.Get("engine")?.UnitClass, $"{context}: engine class");
            Check(engine.Name.StartsWith(spec.EngineStem + ".", StringComparison.Ordinal),
                $"{context}: engine unit name '{engine.Name}'");
            CheckClose(spec.EngineVolume, engine.Double("volume"), $"{context}: engine volume");
            CheckClose(spec.EngineTorque, engine.Double("torque"), $"{context}: engine torque");
            CheckEqual(spec.EngineRpm, engine.Int("rpm_limit"), $"{context}: engine rpm_limit");
            Check(engine.All("torque_curve").Any(), $"{context}: engine torque_curve[]");
            Check(!string.IsNullOrEmpty(engine.Str("name")) && engine.Str("name")!.StartsWith("@@", StringComparison.Ordinal),
                $"{context}: engine localized name kept raw");
        }

        // --- transmission ----------------------------------------------------------------
        var transmission = SlotUnit(chain, "transmission", context);
        if (transmission != null) {
            CheckEqual("accessory_transmission_data", chain.Get("transmission")?.UnitClass, $"{context}: transmission class");
            Check(transmission.Name.StartsWith(spec.TransmissionStem + ".", StringComparison.Ordinal),
                $"{context}: transmission unit name '{transmission.Name}'");
            CheckClose(spec.Differential, transmission.Double("differential_ratio"), $"{context}: differential_ratio");
            var forward = transmission.Doubles("ratios_forward");
            var reverse = transmission.Doubles("ratios_reverse");
            CheckEqual(spec.Forward, forward.Count, $"{context}: forward gear count");
            CheckEqual(spec.Reverse, reverse.Count, $"{context}: reverse gear count");
            CheckClose(spec.FirstForward, forward.FirstOrDefault(), $"{context}: ratios_forward[0]");
            CheckClose(spec.LastForward, forward.LastOrDefault(), $"{context}: ratios_forward[last]");
            CheckEqual(spec.Retarder, transmission.Int("retarder"), $"{context}: retarder stages");
        }

        // --- interior --------------------------------------------------------------------
        var interior = SlotUnit(chain, "interior", context);
        if (interior != null) {
            CheckEqual("accessory_interior_data", chain.Get("interior")?.UnitClass, $"{context}: interior class");
            Check(interior.Name.StartsWith(spec.InteriorStem + ".", StringComparison.Ordinal),
                $"{context}: interior unit name '{interior.Name}'");
            CheckEqual(spec.InteriorModel, interior.Str("model"), $"{context}: interior model");
            CheckEqual(spec.InteriorCollision, interior.Str("collision"), $"{context}: interior collision");
            Check(!string.IsNullOrEmpty(interior.Str("animated_model")), $"{context}: interior animated_model");
            CheckEqual(spec.InteriorExtModel, interior.Str("ext_model"), $"{context}: interior ext_model");
            var interiorPath = chain.Get("interior")?.DataPath ?? "";
            var interiorDocument = interiorPath.Length > 0 ? library.Load(interiorPath) : null;
            foreach (var pane in interior.Strings("glass_panes")) {
                Check(pane.StartsWith(".", StringComparison.Ordinal), $"{context}: glass_panes[] is a unit ref ({pane})");
                Check(interiorDocument?.FindUnit(pane) != null,
                    $"{context}: glass pane unit '{pane}' resolves in {interiorPath}");
            }
        }

        // --- tank ------------------------------------------------------------------------
        var tank = SlotUnit(chain, "tank", context);
        if (tank != null) {
            CheckEqual("accessory_addon_tank_data", chain.Get("tank")?.UnitClass, $"{context}: tank class");
            Check(tank.Name.StartsWith(spec.TankStem + ".", StringComparison.Ordinal), $"{context}: tank unit name '{tank.Name}'");
            CheckClose(spec.TankSize, tank.Double("fuel_tank_size"), $"{context}: tank fuel_tank_size");
            Check(!string.IsNullOrEmpty(tank.Str("exterior_model")), $"{context}: tank exterior_model");
            // The man long-range tank restricts itself to the 6x24 chassis; scania/volvo tanks
            // declare no suitable_for[] at all and are valid for their single chassis.
            var tankSuitable = tank.Strings("suitable_for");
            Check(tankSuitable.Count == 0 || tankSuitable.Contains(spec.ChassisStem + "." + spec.Brand + ".chassis"),
                $"{context}: tank suitable_for chassis");
        }

        // --- paint -----------------------------------------------------------------------
        var paint = SlotUnit(chain, "paint", context);
        if (paint != null) {
            CheckEqual("accessory_paint_job_data", chain.Get("paint")?.UnitClass, $"{context}: paint class");
            Check(paint.Name.StartsWith(spec.PaintStem + ".", StringComparison.Ordinal), $"{context}: paint unit name '{paint.Name}'");
            CheckEqual(spec.PaintPrice, paint.Int("price"), $"{context}: paint price");
            var color = paint.Tuple("base_color");
            CheckEqual(3, color.Count, $"{context}: paint base_color component count");
            for (var i = 0; i < Math.Min(3, color.Count); i++) {
                CheckClose(spec.PaintColor[i], color[i], $"{context}: paint base_color[{i}]");
            }
            Check(paint.Bool("stock") == true, $"{context}: paint stock");
            Check(paint.Strings("suitable_for").Contains(spec.CabinStem + "." + spec.Brand + ".cabin"),
                $"{context}: paint suitable_for cabin");
        }

        // --- head lights -----------------------------------------------------------------
        var headLight = SlotUnit(chain, "headl", context);
        if (headLight != null) {
            CheckEqual("accessory_head_lights_data", chain.Get("headl")?.UnitClass, $"{context}: head_light class");
            Check(headLight.Name.StartsWith(spec.HeadLightStem + ".", StringComparison.Ordinal),
                $"{context}: head_light unit name '{headLight.Name}'");
            Check(headLight.Has("part_type"), $"{context}: head_light part_type");
            Check(headLight.Has("reflectors_offset"), $"{context}: head_light reflectors_offset tuple");
        }

        // --- wheels / rims ---------------------------------------------------------------
        var wheelSlots = chain.Slots.Where(slot => IsWheelSlot(slot.Slot)).ToList();
        CheckEqual(15, wheelSlots.Count, $"{context}: wheel slot count");
        foreach (var slot in wheelSlots) {
            Check(slot.Resolved, $"{context}: wheel slot '{slot.Slot}' resolved");
            if (!slot.Resolved) {
                continue;
            }
            var expectedWheelClass = Ets2VehicleChainResolver.ExpectedClassForSlot(slot.Slot);
            if (expectedWheelClass != null) {
                CheckEqual(expectedWheelClass, slot.UnitClass, $"{context}: wheel slot '{slot.Slot}' class");
            }
            Check(!string.IsNullOrEmpty(slot.Unit!.Str("model")), $"{context}: wheel slot '{slot.Slot}' model");
        }
        var frontTire = chain.UnitOf("a_tire");
        Check(frontTire != null, $"{context}: a_tire slot resolved");
        if (frontTire != null) {
            CheckEqual(spec.TireModel, frontTire.Str("model"), $"{context}: a_tire model");
        }

        return chain;
    }

    static void PrintCoachSummary(CoachSpec spec, Ets2VehicleChain chain) {
        var chassis = chain.UnitOf("chassis");
        var cabin = chain.UnitOf("cabin");
        var engine = chain.UnitOf("engine");
        var transmission = chain.UnitOf("transmission");
        var interior = chain.UnitOf("interior");
        var tank = chain.UnitOf("tank");
        var paint = chain.UnitOf("paint");
        var headLight = chain.UnitOf("headl");
        Console.WriteLine($"[coach] {spec.Context}: slots={chain.Slots.Count}/{spec.Slots} brand={chain.Brand}");
        Console.WriteLine("        chassis      : " + Describe(chassis, "model"));
        Console.WriteLine("        cabin        : " + Describe(cabin, "model"));
        Console.WriteLine("        engine       : " + Describe(engine, "torque", "rpm_limit", "volume"));
        Console.WriteLine("        transmission : " + Describe(transmission, "differential_ratio", "retarder"));
        Console.WriteLine("        interior     : " + Describe(interior, "model"));
        Console.WriteLine("        tank         : " + Describe(tank, "fuel_tank_size"));
        Console.WriteLine("        paint        : " + Describe(paint, "base_color", "price"));
        Console.WriteLine("        head_light   : " + Describe(headLight, "part_type"));
        Console.WriteLine("        cap/steer/kerb: " + $"{Fmt(chassis?.Int("passenger_capacity"))} passengers, " +
                          $"{Fmt(chassis?.Int("max_steering_angle"))} deg, kerb " +
                          string.Join("/", chassis?.Ints("kerb_weight") ?? Array.Empty<int>()));
    }

    static string Describe(SiiUnit? unit, params string[] fields) {
        if (unit == null) {
            return "<unresolved>";
        }
        var parts = new List<string> { unit.Name, unit.ClassName };
        foreach (var field in fields) {
            var value = unit.Str(field);
            if (!string.IsNullOrEmpty(value)) {
                parts.Add($"{field}={value}");
            }
        }
        return string.Join(" ", parts);
    }

    static SiiUnit? SlotUnit(Ets2VehicleChain chain, string slot, string context) {
        var unit = chain.UnitOf(slot);
        Check(unit != null, $"{context}: accessory slot '{slot}' is resolved");
        return unit;
    }

    static bool IsWheelSlot(string slot) {
        var stem = slot.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
        return stem.EndsWith("_tire", StringComparison.OrdinalIgnoreCase)
               || stem.EndsWith("_disc", StringComparison.OrdinalIgnoreCase)
               || stem.EndsWith("_hub", StringComparison.OrdinalIgnoreCase)
               || stem.EndsWith("_nuts", StringComparison.OrdinalIgnoreCase)
               || stem.EndsWith("_cover", StringComparison.OrdinalIgnoreCase);
    }

    static void Check(bool condition, string message) {
        _checks++;
        if (condition) {
            return;
        }
        _failed++;
        _failures.Add(message);
        if (_failures.Count <= 60) {
            Console.WriteLine("  FAIL " + message);
        }
    }

    static void CheckEqual<T>(T expected, T actual, string what) {
        Check(EqualityComparer<T>.Default.Equals(expected, actual), $"{what}: expected '{expected}', got '{actual}'");
    }

    static void CheckClose(double expected, double actual, string what, double tolerance = 1e-6) {
        Check(Math.Abs(expected - actual) <= tolerance,
            $"{what}: expected '{expected.ToString(CultureInfo.InvariantCulture)}', got '{actual.ToString(CultureInfo.InvariantCulture)}'");
    }

    static void CheckClose(double expected, double? actual, string what, double tolerance = 1e-6) {
        Check(actual.HasValue && Math.Abs(expected - actual.Value) <= tolerance,
            $"{what}: expected '{expected.ToString(CultureInfo.InvariantCulture)}', got '{(actual.HasValue ? actual.Value.ToString(CultureInfo.InvariantCulture) : "<null>")}'");
    }

    static void CheckSequence<T>(IReadOnlyList<T> expected, IReadOnlyList<T> actual, string what) {
        var same = expected.Count == actual.Count;
        if (same) {
            for (var i = 0; i < expected.Count; i++) {
                if (!EqualityComparer<T>.Default.Equals(expected[i], actual[i])) {
                    same = false;
                    break;
                }
            }
        }
        Check(same, $"{what}: expected [{string.Join(", ", expected)}], got [{string.Join(", ", actual)}]");
    }

    static string Fmt(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "?";
    static string Fmt(double? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "?";

    static string Truncate(string text, int max) => text.Length <= max ? text : text.Substring(0, max - 1) + "…";

    static string ReadText(IVirtualFileSystem fs, string path) {
        using var stream = fs.OpenRead(path);
        using var reader = new StreamReader(stream, new System.Text.UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    static string ResolveRoot(string[] args, int argIndex, string argSwitch, string envName, string repoRoot, string relative) {
        var fromEnv = Environment.GetEnvironmentVariable(envName);
        if (!string.IsNullOrWhiteSpace(fromEnv)) {
            return Path.GetFullPath(fromEnv);
        }
        for (var i = 1; i < args.Length; i++) {
            if (string.Equals(args[i], argSwitch, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) {
                return Path.GetFullPath(args[i + 1]);
            }
        }
        if (argIndex < args.Length && !args[argIndex].StartsWith("--", StringComparison.Ordinal)) {
            return Path.GetFullPath(args[argIndex]);
        }
        return Path.GetFullPath(Path.Combine(repoRoot, relative));
    }

    static string FindRepoRoot() {
        var candidates = new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() };
        foreach (var start in candidates) {
            var directory = start;
            for (var depth = 0; depth < 10 && !string.IsNullOrEmpty(directory); depth++) {
                if (Directory.Exists(Path.Combine(directory, "src", "core"))
                    && Directory.Exists(Path.Combine(directory, "tools", "BusDriver.Smoke"))) {
                    return directory;
                }
                directory = Path.GetDirectoryName(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? "";
            }
        }
        return Directory.GetCurrentDirectory();
    }

    sealed class CoachSpec {
        public string Context = "";
        public string DefPath = "";
        public int Slots;
        public string Brand = "";
        public string ChassisStem = "";
        public string ChassisModel = "";
        public string ChassisCollision = "";
        public string ChassisSuitable = "";
        public bool[] Powered = Array.Empty<bool>();
        public double[] Kerb = Array.Empty<double>();
        public int Capacity;
        public int Steering;
        public double CogHeight;
        public string CabinStem = "";
        public string CabinModel = "";
        public string CabinCollision = "";
        public string EngineStem = "";
        public double EngineVolume;
        public double EngineTorque;
        public int EngineRpm;
        public string TransmissionStem = "";
        public double Differential;
        public int Forward;
        public int Reverse;
        public int Retarder;
        public double FirstForward;
        public double LastForward;
        public string InteriorStem = "";
        public string InteriorModel = "";
        public string InteriorCollision = "";
        public string InteriorExtModel = "";

        public string TankStem = "";
        public double TankSize;
        public string PaintStem = "";
        public double[] PaintColor = Array.Empty<double>();
        public int PaintPrice;
        public string HeadLightStem = "";
        public string TireModel = "";
    }
}
