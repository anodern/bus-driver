using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.Vfs;

namespace BusDriver.Smoke;

/// <summary>
/// Headless tests for the two ETS2/ATS mount modes: <c>BUS_DRIVER_ETS2</c> replaces the Bus Driver
/// base layers, while <c>BUS_DRIVER_ETS2_EXTRA</c> / <c>BUS_DRIVER_ETS2_MODE=extra</c> appends the ETS2
/// archive stack <b>below</b> the Bus Driver base layers so a Bus Driver map still loads while coach
/// definitions and models resolve from ETS2. The additive mode is what the drivable-coach mod relies on.
/// </summary>
internal static class Ets2ExtraLayerTests {
    static int _checks;
    static int _failures;

    public static int Run() {
        _checks = 0;
        _failures = 0;

        var saved = SnapshotEnvironment();
        try {
            SyntheticAdditiveOrder();
            SyntheticDlcPriorityShadowing();
            SyntheticReplaceWinsOverExtra();
            SyntheticReplaceIsDefault();
            SyntheticModeExtraFlipsInstallVariable();
            SyntheticMissingExtraIsIgnored();
            LocalConfigParsing();
            SyntheticCoachCatalog();
            RealInstallAdditive();
        } finally {
            RestoreEnvironment(saved);
        }

        Console.WriteLine($"Ets2ExtraLayerTests: {_checks} checks, {_failures} failed");
        return _failures;
    }

    /// <summary>
    /// Additive mode must keep the Bus Driver base layers first (loose <c>base/</c> files, then the
    /// legacy ZIP) and append ETS2 DLCs (priority ordered) + base archives below them; both worlds must
    /// be readable and <c>ValidateBase</c> must still find the Bus Driver <c>prefab.def</c>.
    /// </summary>
    static void SyntheticAdditiveOrder() {
        string busDriver = NewTempDirectory("bd");
        string ets2 = NewTempDirectory("ets2");
        string mods = NewTempDirectory("mods");
        string config = NewTempDirectory("config");

        BuildBusDriverInstall(busDriver);
        BuildEts2Install(ets2);

        Environment.SetEnvironmentVariable(GameDataMount.Ets2ExtraVariable, ets2);
        Environment.SetEnvironmentVariable(GameDataMount.Ets2InstallVariable, null);
        Environment.SetEnvironmentVariable(GameDataMount.Ets2ModeVariable, null);
        Environment.SetEnvironmentVariable(GameDataMount.Ets2DlcVariable, "all");
        Environment.SetEnvironmentVariable("BUS_DRIVER_MODS", mods);
        Environment.SetEnvironmentVariable("BUS_DRIVER_CONFIG", config);

        GamePaths.MountGameData(busDriver, mods);
        MountResult mount = GameDataMount.Describe();

        Check(mount.Ets2Additive, "additive mode reports Ets2Additive");
        Check(mount.Ets2InstallRoot == Path.GetFullPath(ets2), $"additive mode reports the ETS2 install root: {mount.Ets2InstallRoot}");
        Check(mount.PhysicalBasePath.StartsWith(Path.GetFullPath(busDriver), StringComparison.OrdinalIgnoreCase),
              $"physical base path stays on the Bus Driver install: {mount.PhysicalBasePath}");
        Check(mount.Warnings.Count == 0, $"no warnings for a clean additive mount: {string.Join(" | ", mount.Warnings)}");

        int busDir = IndexOf(mount, "base dir:");
        int busZip = IndexOf(mount, "base scs (zip):");
        int dlcB = IndexOf(mount, "ets2 (additive): dlc_b.scs");
        int dlcA = IndexOf(mount, "ets2 (additive): dlc_a.scs");
        int ets2Def = IndexOf(mount, "ets2 (additive): def.scs");
        int ets2Base = IndexOf(mount, "ets2 (additive): base.scs");

        Check(busDir >= 0, "Bus Driver base directory layer is mounted");
        Check(busZip > busDir, $"Bus Driver base archive sits below its directory (dir {busDir}, zip {busZip})");
        Check(dlcB > 0 && dlcA > 0 && ets2Def > 0 && ets2Base > 0, "ETS2 dlc/def/base layers are mounted");
        Check(dlcB > busZip && dlcA > busZip && ets2Def > busZip,
              $"every ETS2 layer sits below the Bus Driver base layers (zip {busZip}, dlc_b {dlcB})");
        Check(dlcB < dlcA, $"DLC layers are ordered by relative_priority (dlc_b {dlcB} above dlc_a {dlcA})");
        Check(ets2Def < ets2Base, $"ETS2 def.scs sits above base.scs (def {ets2Def}, base {ets2Base})");

        Check(ReadText("def/world/prefab.def") == "busdriver-prefab", "Bus Driver prefab.def still resolves from the base directory");
        Check(ReadText("def/vehicle/bus_desktop/synthetic_coach.sii") == "coach-definition",
              "ETS2 coach definition resolves through the additive layers");
        Check(ReadText("vehicle/bus/synthetic/model.pmd") == "coach-mesh", "ETS2 coach model resolves through the additive layers");
        Check(ReadText("automat/aa/0a11111111111111.mat") == "coach-material", "ETS2 shared automat resolves through the additive layers");
        Check(ReadText("ui/synthetic_dlc_icon.dds") == "dlc-icon-b-high-priority", "high-priority DLC payload resolves");
        Check(GamePaths.ValidateBase(out _), "ValidateBase still finds prefab.def on an additive mount");

        var descriptions = string.Join(" -> ", mount.LayerDescriptions);
        Check(mount.LayerDescriptions.Any(d => d.Contains("config dir:", StringComparison.Ordinal)),
              $"config overlay stays the lowest layer: {descriptions}");
        Check(mount.Mods.Count == 0, "no mods were mounted from the empty mods directory");
    }

    /// <summary>A DLC with a higher manifest priority must shadow the same path in a lower-priority DLC.</summary>
    static void SyntheticDlcPriorityShadowing() {
        string busDriver = NewTempDirectory("bd-shadow");
        string ets2 = NewTempDirectory("ets2-shadow");
        string mods = NewTempDirectory("mods-shadow");

        BuildBusDriverInstall(busDriver);
        BuildEts2Install(ets2, shadowedDlcIcon: true);

        Environment.SetEnvironmentVariable(GameDataMount.Ets2ExtraVariable, ets2);
        Environment.SetEnvironmentVariable(GameDataMount.Ets2InstallVariable, null);
        Environment.SetEnvironmentVariable(GameDataMount.Ets2ModeVariable, null);
        Environment.SetEnvironmentVariable(GameDataMount.Ets2DlcVariable, "all");
        Environment.SetEnvironmentVariable("BUS_DRIVER_MODS", mods);

        GamePaths.MountGameData(busDriver, mods);
        Check(ReadText("ui/synthetic_dlc_icon.dds") == "dlc-icon-b-high-priority",
              "the highest-relative_priority DLC wins a shared path");
    }

    /// <summary>With both variables set and no explicit mode, replace mode wins and a warning explains it.</summary>
    static void SyntheticReplaceWinsOverExtra() {
        string busDriver = NewTempDirectory("bd-both");
        string ets2 = NewTempDirectory("ets2-both");
        string mods = NewTempDirectory("mods-both");

        BuildBusDriverInstall(busDriver);
        BuildEts2Install(ets2);

        Environment.SetEnvironmentVariable(GameDataMount.Ets2ExtraVariable, ets2);
        Environment.SetEnvironmentVariable(GameDataMount.Ets2InstallVariable, ets2);
        Environment.SetEnvironmentVariable(GameDataMount.Ets2ModeVariable, null);
        Environment.SetEnvironmentVariable(GameDataMount.Ets2DlcVariable, "all");
        Environment.SetEnvironmentVariable("BUS_DRIVER_MODS", mods);

        GamePaths.MountGameData(busDriver, mods);
        MountResult mount = GameDataMount.Describe();

        Check(!mount.Ets2Additive, "replace mode takes precedence when both install variables are set");
        Check(mount.Warnings.Any(w => w.Contains(GameDataMount.Ets2ExtraVariable, StringComparison.Ordinal)),
              $"a warning names {GameDataMount.Ets2ExtraVariable}: {string.Join(" | ", mount.Warnings)}");
        Check(IndexOf(mount, "ets2 (additive):") < 0, "no additive ETS2 layers are mounted in replace mode");
        Check(ReadText("def/vehicle/bus_desktop/synthetic_coach.sii") == "coach-definition",
              "replace mode still exposes the ETS2 coach definition");
        Check(!mount.Vfs.Exists("def/world/prefab.def"), "replace mode no longer mounts the Bus Driver prefab.def");
    }

    /// <summary>The default (no environment) path keeps the historical replace-mode auto detection.</summary>
    static void SyntheticReplaceIsDefault() {
        string ets2 = NewTempDirectory("ets2-replace");
        string mods = NewTempDirectory("mods-replace");
        BuildEts2Install(ets2);

        Environment.SetEnvironmentVariable(GameDataMount.Ets2ExtraVariable, null);
        Environment.SetEnvironmentVariable(GameDataMount.Ets2InstallVariable, ets2);
        Environment.SetEnvironmentVariable(GameDataMount.Ets2ModeVariable, null);
        Environment.SetEnvironmentVariable(GameDataMount.Ets2DlcVariable, "all");
        Environment.SetEnvironmentVariable("BUS_DRIVER_MODS", mods);

        GamePaths.MountGameData(ets2, mods);
        MountResult mount = GameDataMount.Describe();

        Check(!mount.Ets2Additive, "an install passed as the base override uses replace mode by default");
        Check(mount.PhysicalBasePath == Path.GetFullPath(ets2), $"physical base path is the ETS2 install: {mount.PhysicalBasePath}");
        Check(IndexOf(mount, "base dir:") < 0 || IndexOf(mount, "ets2 (additive):") < 0,
              "replace mode mounts no Bus Driver base directory layer");
    }

    /// <summary><c>BUS_DRIVER_ETS2_MODE=extra</c> turns the same path into an additive mount.</summary>
    static void SyntheticModeExtraFlipsInstallVariable() {
        string busDriver = NewTempDirectory("bd-mode");
        string ets2 = NewTempDirectory("ets2-mode");
        string mods = NewTempDirectory("mods-mode");

        BuildBusDriverInstall(busDriver);
        BuildEts2Install(ets2);

        Environment.SetEnvironmentVariable(GameDataMount.Ets2ExtraVariable, null);
        Environment.SetEnvironmentVariable(GameDataMount.Ets2InstallVariable, ets2);
        Environment.SetEnvironmentVariable(GameDataMount.Ets2ModeVariable, "extra");
        Environment.SetEnvironmentVariable(GameDataMount.Ets2DlcVariable, "none");
        Environment.SetEnvironmentVariable("BUS_DRIVER_MODS", mods);

        GamePaths.MountGameData(busDriver, mods);
        MountResult mount = GameDataMount.Describe();

        Check(mount.Ets2Additive, "BUS_DRIVER_ETS2_MODE=extra mounts the install additively");
        Check(mount.PhysicalBasePath.StartsWith(Path.GetFullPath(busDriver), StringComparison.OrdinalIgnoreCase),
              $"physical base path stays on the Bus Driver install: {mount.PhysicalBasePath}");
        Check(IndexOf(mount, "ets2 (additive):") > 0, "additive ETS2 layers are mounted");
        Check(IndexOf(mount, "ets2 (additive): dlc_") < 0, "BUS_DRIVER_ETS2_DLC=none mounts no DLC layers");
        Check(ReadText("def/world/prefab.def") == "busdriver-prefab", "Bus Driver prefab.def still resolves");
        Check(ReadText("def/vehicle/bus_desktop/synthetic_coach.sii") == "coach-definition",
              "coach definition resolves even without any DLC mounted");
    }

    /// <summary>A path that does not look like an install is ignored (no crash, no ETS2 layers).</summary>
    static void SyntheticMissingExtraIsIgnored() {
        string busDriver = NewTempDirectory("bd-invalid");
        string bogus = NewTempDirectory("bogus");
        string mods = NewTempDirectory("mods-invalid");

        BuildBusDriverInstall(busDriver);
        File.WriteAllText(Path.Combine(bogus, "not_ets2.txt"), "x");

        Environment.SetEnvironmentVariable(GameDataMount.Ets2ExtraVariable, bogus);
        Environment.SetEnvironmentVariable(GameDataMount.Ets2InstallVariable, null);
        Environment.SetEnvironmentVariable(GameDataMount.Ets2ModeVariable, null);
        Environment.SetEnvironmentVariable(GameDataMount.Ets2DlcVariable, "all");
        Environment.SetEnvironmentVariable("BUS_DRIVER_MODS", mods);

        GamePaths.MountGameData(busDriver, mods);
        MountResult mount = GameDataMount.Describe();

        Check(!mount.Ets2Additive, "an invalid BUS_DRIVER_ETS2_EXTRA value does not enable additive mode");
        Check(mount.Ets2InstallRoot == null, "an invalid BUS_DRIVER_ETS2_EXTRA value reports no ETS2 install");
        Check(mount.Warnings.Count == 0, $"an invalid optional extra path is not a warning: {string.Join(" | ", mount.Warnings)}");
        Check(ReadText("def/world/prefab.def") == "busdriver-prefab", "the Bus Driver mount still works");
    }

    /// <summary>
    /// <c>ets2.local.cfg</c> is the editor-only fallback that lets an F6 run mount ETS2 without shell
    /// environment variables (the Godot editor inherits none). Verify the grammar, the implied additive
    /// mode and the diagnostics.
    /// </summary>
    static void LocalConfigParsing() {
        var warnings = new List<string>();
        Ets2LocalConfig? config = Ets2LocalConfig.Parse(new[] {
            "# ETS2 install for editor F6 runs",
            "",
            "  ; also a comment",
            "install = \"C:\\Games\\ETS2\"",
            "dlc = bus,iceland",
            "mode = replace",
        }, null, warnings);
        Check(config != null, "local config parsed");
        Check(config?.Install == "C:\\Games\\ETS2", "install value parsed and quotes stripped");
        Check(config?.Extra == null, "install-only config has no extra root");
        Check(config?.Dlc == "bus,iceland", "dlc list preserved verbatim");
        Check(config?.Mode == "replace", "explicit replace mode parsed");
        Check(warnings.Count == 0, "valid config produces no warnings");

        // A lone extra= is the common drivable-coach case: it implies additive mode.
        warnings.Clear();
        config = Ets2LocalConfig.Parse(new[] { "extra=D:\\ETS2" }, null, warnings);
        Check(config?.Extra == "D:\\ETS2", "extra root parsed");
        Check(config?.Mode == "extra", "extra implies mode=extra");
        Check(warnings.Count == 0, "lone extra= is not ambiguous");

        // Both roots configured: additive wins and the developer is told to clean the file.
        warnings.Clear();
        config = Ets2LocalConfig.Parse(new[] { "install=D:\\A", "extra=D:\\B" }, null, warnings);
        Check(config?.Install == null, "install dropped when extra is also set");
        Check(config?.Extra == "D:\\B", "extra wins over install");
        Check(warnings.Any(w => w.Contains("extra", StringComparison.OrdinalIgnoreCase)), "both-roots warning emitted");

        // Colon separators, case-insensitive keys, last duplicate wins.
        warnings.Clear();
        config = Ets2LocalConfig.Parse(new[] { "INSTALL: D:\\first", "install = D:\\second" }, null, warnings);
        Check(config?.Install == "D:\\second", "last duplicate wins");
        Check(warnings.Count == 0, "duplicate keys are not warnings");

        // Diagnostics must not throw on malformed input and must point at the offending line.
        warnings.Clear();
        config = Ets2LocalConfig.Parse(new[] { "nonsense", "unknown_key = 1", "mode = fast", "dlc =" }, null, warnings);
        Check(warnings.Count == 4, $"malformed lines warn (got {warnings.Count})");
        Check(config?.Mode == null, "invalid mode rejected");
        Check(warnings[0].Contains(":1:"), "warning carries the line number");

        // A comment-only file is not a config at all.
        warnings.Clear();
        Check(Ets2LocalConfig.Parse(new[] { "", "# nothing" }, null, warnings) == null, "comment-only file yields no config");

        // Load(): a missing file is silent, an existing file is read, a non-ETS2 directory warns.
        string missing = Path.Combine(NewTempDirectory("cfg"), Ets2LocalConfig.FileName);
        warnings.Clear();
        Check(Ets2LocalConfig.Load(missing, warnings) == null, "missing file returns null");
        Check(warnings.Count == 0, "missing file is silent");

        string directory = NewTempDirectory("cfg-present");
        string path = Path.Combine(directory, Ets2LocalConfig.FileName);
        WriteFile(path, $"extra = {directory}{Environment.NewLine}dlc = none{Environment.NewLine}");
        warnings.Clear();
        Ets2LocalConfig? loaded = Ets2LocalConfig.Load(path, warnings);
        Check(loaded?.Dlc == "none", "existing file loaded from disk");
        Check(
            warnings.Any(w => w.Contains("base.scs", StringComparison.OrdinalIgnoreCase)),
            "a non-ETS2 path warns about base.scs/def.scs");
    }

    /// <summary>
    /// The console vehicle list merges the ETS2 coach bodies into one namespace
    /// (<c>ets2:def/vehicle/bus_desktop/&lt;name&gt;.sii</c>). Verify discovery, all accepted argument
    /// spellings/canonicalisation, the folder boundary, and the "no ETS2 mount → empty" case.
    /// </summary>
    static void SyntheticCoachCatalog() {
        string busDriver = NewTempDirectory("bd-catalog");
        string ets2 = NewTempDirectory("ets2-catalog");
        string mods = NewTempDirectory("mods-catalog");

        BuildBusDriverInstall(busDriver);
        BuildEts2Install(ets2);

        Environment.SetEnvironmentVariable(GameDataMount.Ets2ExtraVariable, ets2);
        Environment.SetEnvironmentVariable(GameDataMount.Ets2InstallVariable, null);
        Environment.SetEnvironmentVariable(GameDataMount.Ets2ModeVariable, null);
        Environment.SetEnvironmentVariable(GameDataMount.Ets2DlcVariable, "all");
        Environment.SetEnvironmentVariable("BUS_DRIVER_MODS", mods);

        GamePaths.MountGameData(busDriver, mods);
        MountResult mount = GameDataMount.Describe();

        const string entry = "ets2:def/vehicle/bus_desktop/synthetic_coach.sii";
        IReadOnlyList<string> entries = Ets2CoachCatalog.List(mount.Vfs);
        Check(entries.Count == 1, $"the catalog lists the synthetic coach ({entries.Count} entries)");
        Check(entries.Count == 1 && entries[0] == entry, $"entry spelling is 'ets2:<game path>': " +
                                                         $"{(entries.Count > 0 ? entries[0] : "<none>")}");
        Check(Ets2CoachCatalog.DefinitionPath(entry) == "def/vehicle/bus_desktop/synthetic_coach.sii",
              "the entry maps back to the game-relative definition path");
        Check(Ets2CoachCatalog.EntryStem(entry) == "synthetic_coach", "the entry stem drops the folders");
        Check(Ets2CoachCatalog.IsEntry(entry) && !Ets2CoachCatalog.IsEntry("vehicle/driveable/remark1.sii"),
              "IsEntry only accepts the ets2: marker");

        Check(Resolve(mount.Vfs, "ets2:synthetic_coach") == entry, "ets2:<stem> resolves");
        Check(Resolve(mount.Vfs, "ets2:synthetic_coach.sii") == entry, "ets2:<stem>.sii resolves");
        Check(Resolve(mount.Vfs, "synthetic_coach") == entry, "the bare stem resolves");
        Check(Resolve(mount.Vfs, "SYNTHETIC_COACH") == entry,
              "a different case resolves to the canonical entry spelling");
        Check(Resolve(mount.Vfs, entry) == entry, "the full ets2:<path> entry resolves");
        Check(Resolve(mount.Vfs, "ets2:/def/vehicle/bus_desktop/synthetic_coach.sii") == entry,
              "a leading slash after the marker resolves");
        Check(Resolve(mount.Vfs, "def/vehicle/bus_desktop/synthetic_coach.sii") == entry,
              "the bare definition path resolves");
        Check(Resolve(mount.Vfs, "ets2:def/vehicle/bus/synthetic/chassis.sii").Length == 0,
              "a definition outside the coach folder is rejected");
        Check(Resolve(mount.Vfs, "ets2:no_such_coach").Length == 0, "an unknown stem is rejected");
        Check(Resolve(mount.Vfs, "no_such_coach").Length == 0, "an unknown bare stem is rejected");
        Check(Resolve(mount.Vfs, "  ").Length == 0, "blank input is rejected");
        Check(Ets2CoachCatalog.List(null).Count == 0, "a null VFS lists no coaches");
        Check(!Ets2CoachCatalog.TryResolve(null, entry, out _), "a null VFS resolves nothing");

        // A Bus Driver-only mount must not invent coach entries (the feature is inert without ETS2).
        Environment.SetEnvironmentVariable(GameDataMount.Ets2ExtraVariable, null);
        Environment.SetEnvironmentVariable(GameDataMount.Ets2InstallVariable, null);
        GamePaths.MountGameData(busDriver, mods);
        Check(Ets2CoachCatalog.List(GamePaths.Vfs).Count == 0,
              "a Bus Driver-only mount exposes no ETS2 coach entries");
        Check(Resolve(GamePaths.Vfs, "synthetic_coach").Length == 0,
              "a Bus Driver-only mount resolves no ETS2 coach stem");
    }

    static string Resolve(IVirtualFileSystem vfs, string argument) =>
        Ets2CoachCatalog.TryResolve(vfs, argument, out string entry) ? entry : "";

    /// <summary>
    /// Real-data check against this machine: the ETS2 coach definition must resolve while the Bus
    /// Driver map data (bus1 + prefab.def) still comes from the Bus Driver installation. Skips silently
    /// when either install is unavailable.
    /// </summary>
    static void RealInstallAdditive() {
        string? ets2 = ResolveRealEts2();
        string? busDriver = ResolveRealBusDriverBase();
        if (ets2 == null || busDriver == null) {
            Console.WriteLine($"Ets2ExtraLayerTests SKIP real install (ETS2={ets2 ?? "not found"}, Bus Driver base={busDriver ?? "not found"})");
            return;
        }

        string mods = NewTempDirectory("mods-real");
        Environment.SetEnvironmentVariable(GameDataMount.Ets2ExtraVariable, ets2);
        Environment.SetEnvironmentVariable(GameDataMount.Ets2InstallVariable, null);
        Environment.SetEnvironmentVariable(GameDataMount.Ets2ModeVariable, null);
        Environment.SetEnvironmentVariable(GameDataMount.Ets2DlcVariable, "bus");
        Environment.SetEnvironmentVariable("BUS_DRIVER_MODS", mods);

        GamePaths.MountGameData(busDriver, mods);
        MountResult mount = GameDataMount.Describe();

        Check(mount.Ets2Additive, "real install mounts additively");
        Check(mount.Warnings.Count == 0, $"real additive mount has no warnings: {string.Join(" | ", mount.Warnings)}");
        Check(mount.Vfs.Exists("def/vehicle/bus_desktop/man_lions_24.sii"), "MAN Lion's Coach desktop def resolves");
        Check(mount.Vfs.Exists("def/vehicle/bus/man.lions_24/chassis/121_4x2.sii"),
              "MAN chassis def resolves with BUS_DRIVER_ETS2_DLC=bus");
        Check(mount.Vfs.Exists("vehicle/bus/man_lions_24/cabin/cab_121h4.pmg"), "coach cabin PMG resolves");
        Check(GamePaths.ValidateBase(out _), "Bus Driver prefab.def still resolves in additive mode");
        Check(mount.Vfs.Exists("map/bus1.mbd"), "the Bus Driver bus1 map still resolves");
        Check(mount.LayerDescriptions.Any(d => d.Contains("priority 107", StringComparison.Ordinal)),
              "the coaches DLC is mounted with its manifest priority");

        // Console catalog: the mounted retail data must expose the Coaches DLC bodies, and the MAN used by
        // the drive scene must resolve from its stem (this is what `vehicle ets2:man_lions_24` executes).
        IReadOnlyList<string> coaches = Ets2CoachCatalog.List(mount.Vfs);
        const string man = "ets2:def/vehicle/bus_desktop/man_lions_24.sii";
        Check(coaches.Count >= 3, $"the real mount lists the Coaches DLC bodies ({coaches.Count} entries)");
        Check(coaches.Contains(man), $"the MAN Lion's Coach is in the catalog ({string.Join(", ", coaches)})");
        Check(Resolve(mount.Vfs, "man_lions_24") == man, "the MAN stem resolves to its catalog entry");
        Check(Resolve(mount.Vfs, "ets2:scania_touring_23") ==
              "ets2:def/vehicle/bus_desktop/scania_touring_23.sii",
              "a second coach of the DLC resolves from its stem");
    }

    // ------------------------------------------------------------------ helpers

    static void BuildBusDriverInstall(string root) {
        WriteFile(Path.Combine(root, "base", "def", "world", "prefab.def"), "busdriver-prefab");
        WriteFile(Path.Combine(root, "base", "map", "bus1.mbd"), "busdriver-map");
        WriteZip(Path.Combine(root, "base.scs"), new Dictionary<string, string> {
            ["def/world/prefab.def"] = "busdriver-prefab-zip",
            ["model/bus_only.pmg"] = "busdriver-model",
        });
    }

    static void BuildEts2Install(string root, bool shadowedDlcIcon = false) {
        WriteZip(Path.Combine(root, "def.scs"), new Dictionary<string, string> {
            ["def/vehicle/bus_desktop/synthetic_coach.sii"] = "coach-definition",
            ["def/vehicle/bus/synthetic/chassis.sii"] = "coach-chassis",
        });
        WriteZip(Path.Combine(root, "base.scs"), new Dictionary<string, string> {
            ["vehicle/bus/synthetic/model.pmd"] = "coach-mesh",
            ["automat/aa/0a11111111111111.mat"] = "coach-material",
        });
        WriteZip(Path.Combine(root, "dlc_a.scs"), new Dictionary<string, string> {
            ["dlc_a.manifest.sii"] = "dlc_package : _nameless.dlc.a {\n\tid: synthetic_a\n\trelative_priority: 10\n}\n",
            ["ui/synthetic_dlc_icon.dds"] = "dlc-icon-a-low-priority",
        });
        WriteZip(Path.Combine(root, "dlc_b.scs"), new Dictionary<string, string> {
            ["dlc_b.manifest.sii"] = "dlc_package : _nameless.dlc.b {\n\tid: synthetic_b\n\trelative_priority: 200\n}\n",
            ["ui/synthetic_dlc_icon.dds"] = "dlc-icon-b-high-priority",
        });
        if (shadowedDlcIcon) {
            // The high-priority DLC must win; keep both archives so the priority sort is exercised.
            WriteZip(Path.Combine(root, "dlc_a.scs"), new Dictionary<string, string> {
                ["dlc_a.manifest.sii"] = "dlc_package : _nameless.dlc.a {\n\tid: synthetic_a\n\trelative_priority: 10\n}\n",
                ["ui/synthetic_dlc_icon.dds"] = "dlc-icon-a-low-priority",
            });
        }
    }

    static string? ResolveRealEts2() {
        const string defaultInstall = @"D:\Users\SteamLibrary\steamapps\common\Euro Truck Simulator 2";
        foreach (string? candidate in new[] {
                     Environment.GetEnvironmentVariable(GameDataMount.Ets2ExtraVariable),
                     Environment.GetEnvironmentVariable(GameDataMount.Ets2InstallVariable),
                     defaultInstall,
                 }) {
            if (string.IsNullOrWhiteSpace(candidate)) {
                continue;
            }
            string path = candidate.Trim();
            if (File.Exists(Path.Combine(path, "base.scs")) && File.Exists(Path.Combine(path, "def.scs"))) {
                return path;
            }
        }
        return null;
    }

    static string? ResolveRealBusDriverBase() {
        string? env = Environment.GetEnvironmentVariable("BUS_DRIVER_BASE");
        if (!string.IsNullOrWhiteSpace(env) && LooksLikeBusDriver(env.Trim())) {
            return env.Trim();
        }

        foreach (var (directory, archive) in GameDataMount.EnumerateBaseLocations()) {
            if (directory != null && LooksLikeBusDriver(directory)) {
                return directory;
            }
            if (archive != null && File.Exists(archive)) {
                return archive;
            }
        }

        return null;
    }

    static bool LooksLikeBusDriver(string root) {
        if (Directory.Exists(root)) {
            return File.Exists(Path.Combine(root, "base", "def", "world", "prefab.def")) ||
                   File.Exists(Path.Combine(root, "def", "world", "prefab.def")) ||
                   File.Exists(Path.Combine(root, "base.scs"));
        }
        return false;
    }

    static Dictionary<string, string?> SnapshotEnvironment() => new(StringComparer.Ordinal) {
        [GameDataMount.Ets2ExtraVariable] = Environment.GetEnvironmentVariable(GameDataMount.Ets2ExtraVariable),
        [GameDataMount.Ets2InstallVariable] = Environment.GetEnvironmentVariable(GameDataMount.Ets2InstallVariable),
        [GameDataMount.Ets2ModeVariable] = Environment.GetEnvironmentVariable(GameDataMount.Ets2ModeVariable),
        [GameDataMount.Ets2DlcVariable] = Environment.GetEnvironmentVariable(GameDataMount.Ets2DlcVariable),
        ["BUS_DRIVER_MODS"] = Environment.GetEnvironmentVariable("BUS_DRIVER_MODS"),
        ["BUS_DRIVER_BASE"] = Environment.GetEnvironmentVariable("BUS_DRIVER_BASE"),
        ["BUS_DRIVER_CONFIG"] = Environment.GetEnvironmentVariable("BUS_DRIVER_CONFIG"),
    };

    static void RestoreEnvironment(Dictionary<string, string?> snapshot) {
        foreach (var (name, value) in snapshot) {
            Environment.SetEnvironmentVariable(name, value);
        }
    }

    static int IndexOf(MountResult mount, string fragment) {
        for (int i = 0; i < mount.LayerDescriptions.Count; i++) {
            if (mount.LayerDescriptions[i].Contains(fragment, StringComparison.OrdinalIgnoreCase)) {
                return i;
            }
        }
        return -1;
    }

    static string ReadText(string path) {
        using Stream stream = GamePaths.Vfs.OpenRead(path);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    static string NewTempDirectory(string tag) {
        string path = Path.Combine(Path.GetTempPath(), $"bd-ets2-extra-{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    static void WriteFile(string path, string content) {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
    }

    static void WriteZip(string path, Dictionary<string, string> entries) {
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var (name, content) in entries) {
            ZipArchiveEntry entry = zip.CreateEntry(name);
            using Stream entryStream = entry.Open();
            byte[] bytes = Encoding.UTF8.GetBytes(content);
            entryStream.Write(bytes, 0, bytes.Length);
        }
    }

    static void Check(bool condition, string description) {
        _checks++;
        if (!condition) {
            _failures++;
            Console.WriteLine($"  FAIL: {description}");
        }
    }
}
