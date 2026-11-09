using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using BusDriver.Core;
using BusDriver.Core.Vfs;

namespace BusDriver.Smoke;

/// <summary>
/// Headless tests for <c>mods/</c> support: loose folders, legacy ZIP <c>.scs</c>/<c>.zip</c> files and
/// HashFS v1 <c>.scs</c> archives (the containers the era SCS titles — 18 Wheels of Steel, Euro Truck
/// Simulator 1 — accepted), plus deterministic load order, wrapper-folder stripping, disabled entries
/// and diagnostics for unsupported containers.
/// </summary>
internal static class ModMountTests {
    static int _checks;
    static int _failures;

    public static int Run() {
        _checks = 0;
        _failures = 0;

        ScanOrderAndFiltering();
        MountPriority();
        DirectoryLayouts();
        ArchiveWrappers();
        HashFsModArchive();
        EnvironmentOverride();
        UnsupportedAndCorrupt();

        Console.WriteLine($"ModMountTests: {_checks} checks, {_failures} failed");
        return _failures;
    }

    /// <summary>Discovery: folders + <c>.scs</c>/<c>.zip</c>, deterministic order, disabled entries skipped.</summary>
    static void ScanOrderAndFiltering() {
        string root = NewTempDirectory();
        try {
            string mods = Path.Combine(root, "mods");
            WriteZip(Path.Combine(mods, "alpha.scs"), new Dictionary<string, string> { ["def/world/prefab.def"] = "alpha" });
            WriteFile(Path.Combine(mods, "beta", "def", "world", "prefab.def"), "beta");
            WriteZip(Path.Combine(mods, "zeta.scs"), new Dictionary<string, string> { ["def/world/prefab.def"] = "zeta" });
            WriteFile(Path.Combine(mods, "readme.txt"), "not a mod");
            WriteZip(Path.Combine(mods, ".hidden.scs"), new Dictionary<string, string> { ["def/world/prefab.def"] = "hidden" });
            WriteZip(Path.Combine(mods, "old.scs.disabled"), new Dictionary<string, string> { ["def/world/prefab.def"] = "old" });
            WriteFile(Path.Combine(mods, "packed.rar"), "not supported");

            ModScan scan = GameDataMount.EnumerateMods(mods);
            Check(scan.Mods.Count == 3, $"scan finds 3 enabled mods, got {scan.Mods.Count}");
            Check(scan.Mods[0].Path == Path.Combine(mods, "zeta.scs"), $"zeta.scs is highest priority, got {Path.GetFileName(scan.Mods[0].Path)}");
            Check(scan.Mods[1].Path == Path.Combine(mods, "beta") && scan.Mods[1].Kind == ModKind.Directory,
                $"directory mod is ordered by name, got {Path.GetFileName(scan.Mods[1].Path)} ({scan.Mods[1].Kind})");
            Check(scan.Mods[2].Path == Path.Combine(mods, "alpha.scs"), $"alpha.scs is lowest priority, got {Path.GetFileName(scan.Mods[2].Path)}");
            Check(!scan.Mods.Any(m => Path.GetFileName(m.Path).StartsWith('.')), ".hidden.scs is skipped");
            Check(!scan.Mods.Any(m => Path.GetFileName(m.Path).EndsWith(".disabled")), "*.disabled mods are skipped");
            Check(scan.Warnings.Any(w => w.Contains("packed.rar", StringComparison.Ordinal)),
                $"unsupported container is reported: {string.Join(" | ", scan.Warnings)}");
        } finally {
            DeleteDirectory(root);
        }
    }

    /// <summary>Mods win over base data; later name wins over earlier name across containers.</summary>
    static void MountPriority() {
        string root = NewTempDirectory();
        try {
            string baseDir = Path.Combine(root, "base");
            WriteFile(Path.Combine(baseDir, "def", "world", "prefab.def"), "base");

            string mods = Path.Combine(root, "mods");
            WriteZip(Path.Combine(mods, "alpha.scs"), new Dictionary<string, string> {
                ["def/world/prefab.def"] = "alpha",
                ["model/alpha.pmg"] = "alpha-model",
            });
            WriteFile(Path.Combine(mods, "beta", "def", "world", "prefab.def"), "beta");
            WriteZip(Path.Combine(mods, "zeta.scs"), new Dictionary<string, string> {
                ["def/world/prefab.def"] = "zeta",
                ["model/zeta.pmg"] = "zeta-model",
            });

            GamePaths.MountGameData(baseDir, mods);
            var mount = GameDataMount.Describe();

            Check(mount.Mods.Count == 3, $"mount reports 3 mods, got {mount.Mods.Count}");
            Check(mount.LayerDescriptions.Count >= 5, $"mods + base + config layers mounted, got {mount.LayerDescriptions.Count}");
            Check(mount.LayerDescriptions[0].StartsWith("mod zip:", StringComparison.Ordinal),
                $"highest layer is a mod archive: {mount.LayerDescriptions[0]}");
            Check(mount.LayerDescriptions[0].Contains("zeta.scs", StringComparison.Ordinal), "zeta.scs mounted first");
            Check(mount.LayerDescriptions[1].StartsWith("mod dir:", StringComparison.Ordinal), $"second layer is the folder mod: {mount.LayerDescriptions[1]}");
            Check(mount.LayerDescriptions[2].Contains("alpha.scs", StringComparison.Ordinal), "alpha.scs mounted third");

            Check(ReadText("def/world/prefab.def") == "zeta", "highest-priority mod shadows base and earlier mods");
            Check(ReadText("model/alpha.pmg") == "alpha-model", "unique file from a lower mod archive resolves");
            Check(ReadText("model/zeta.pmg") == "zeta-model", "unique file from the highest mod archive resolves");
            Check(mount.Warnings.Count == 0, $"valid mods mount without warnings: {string.Join(" | ", mount.Warnings)}");
        } finally {
            DeleteDirectory(root);
        }
    }

    /// <summary>Folder layouts: plain data root, nested <c>base/</c>, single wrapper folder, known-root child.</summary>
    static void DirectoryLayouts() {
        string root = NewTempDirectory();
        try {
            string baseDir = Path.Combine(root, "base");
            WriteFile(Path.Combine(baseDir, "def", "world", "prefab.def"), "base");

            string mods = Path.Combine(root, "mods");
            WriteFile(Path.Combine(mods, "install-like", "base", "def", "world", "prefab.def"), "install-like");
            WriteFile(Path.Combine(mods, "wrapped-folder", "planetmod", "def", "world", "prefab.def"), "wrapped-folder");
            WriteFile(Path.Combine(mods, "root-child", "vehicle", "vehicle_one.sii"), "vehicle-one");
            Directory.CreateDirectory(Path.Combine(mods, "blank"));

            GamePaths.MountGameData(baseDir, mods);
            var mount = GameDataMount.Describe();

            Check(mount.Mods.Count == 4, $"all four folder mods are discovered, got {mount.Mods.Count}");
            Check(ReadText("def/world/prefab.def") == "wrapped-folder", "wrapper-folder mod is stripped and wins by name");
            Check(ReadText("vehicle/vehicle_one.sii") == "vehicle-one", "known-root child folder is mounted as-is");
            Check(mount.LayerDescriptions.Any(d => d.Contains("install-like", StringComparison.Ordinal) && d.Contains("(root:", StringComparison.Ordinal)),
                $"nested base/ is resolved as the mod root: {string.Join(" | ", mount.LayerDescriptions)}");
            Check(mount.LayerDescriptions.Any(d => d.Contains("wrapped-folder", StringComparison.Ordinal) && d.Contains("(root:", StringComparison.Ordinal)),
                "single wrapper folder is resolved as the mod root");
            Check(mount.Warnings.Any(w => w.Contains("empty", StringComparison.Ordinal)),
                $"empty mod folder is reported: {string.Join(" | ", mount.Warnings)}");
        } finally {
            DeleteDirectory(root);
        }
    }

    /// <summary>ZIP mods packed inside a wrapper folder are mounted with the wrapper stripped.</summary>
    static void ArchiveWrappers() {
        string root = NewTempDirectory();
        try {
            string baseDir = Path.Combine(root, "base");
            WriteFile(Path.Combine(baseDir, "def", "world", "prefab.def"), "base");

            string mods = Path.Combine(root, "mods");
            WriteZip(Path.Combine(mods, "wrapped.zip"), new Dictionary<string, string> {
                ["planetmod/def/world/prefab.def"] = "wrapped",
                ["planetmod/model/planet.pmg"] = "planet-model",
            });
            WriteZip(Path.Combine(mods, "aligned.scs"), new Dictionary<string, string> {
                ["def/world/prefab.def"] = "aligned",
                ["model/aligned.pmg"] = "aligned-model",
            });

            GamePaths.MountGameData(baseDir, mods);
            var mount = GameDataMount.Describe();

            Check(mount.LayerDescriptions.Any(d => d.Contains("wrapped.zip", StringComparison.Ordinal) && d.Contains("wrapper 'planetmod' stripped", StringComparison.Ordinal)),
                $"wrapper folder is stripped from wrapped.zip: {string.Join(" | ", mount.LayerDescriptions)}");
            Check(ReadText("def/world/prefab.def") == "wrapped", "wrapped.zip wins by name (w > a)");
            Check(ReadText("model/planet.pmg") == "planet-model", "wrapper-stripped model path resolves");
            Check(ReadText("model/aligned.pmg") == "aligned-model", "root-aligned archive is mounted unchanged");
        } finally {
            DeleteDirectory(root);
        }
    }

    /// <summary>HashFS v1 <c>.scs</c> mod archive (the era mod container) mounts through the same path.</summary>
    static void HashFsModArchive() {
        string root = NewTempDirectory();
        try {
            string baseDir = Path.Combine(root, "base");
            WriteFile(Path.Combine(baseDir, "def", "world", "prefab.def"), "base");

            string mods = Path.Combine(root, "mods");
            Directory.CreateDirectory(mods);
            File.WriteAllBytes(Path.Combine(mods, "hashfs_mod.scs"), HashFsTests.BuildArchive(out _));

            GamePaths.MountGameData(baseDir, mods);
            var mount = GameDataMount.Describe();

            Check(mount.Mods.Count == 1 && mount.Mods[0].Kind == ModKind.Archive, "HashFS v1 mod archive is discovered");
            Check(mount.LayerDescriptions[0].StartsWith("mod hashfs1:", StringComparison.Ordinal),
                $"HashFS v1 container is reported in the mount layer: {mount.LayerDescriptions[0]}");
            Check(ReadText("hello.txt") == "hello hashfs\n", "HashFS v1 mod payload reads through the composite VFS");
            Check(GamePaths.Vfs.Exists("sub/data.bin"), "HashFS v1 mod directory tree is recovered");
        } finally {
            DeleteDirectory(root);
        }
    }

    /// <summary><c>BUS_DRIVER_MODS</c> overrides discovery roots.</summary>
    static void EnvironmentOverride() {
        string root = NewTempDirectory();
        string? previous = Environment.GetEnvironmentVariable("BUS_DRIVER_MODS");
        try {
            string mods = Path.Combine(root, "custom-mods");
            WriteZip(Path.Combine(mods, "env.scs"), new Dictionary<string, string> { ["def/world/prefab.def"] = "env" });
            Environment.SetEnvironmentVariable("BUS_DRIVER_MODS", mods);

            ModScan scan = GameDataMount.EnumerateMods();
            Check(scan.Mods.Count == 1 && scan.Mods[0].Path == Path.Combine(mods, "env.scs"),
                "BUS_DRIVER_MODS selects the mod directory");
            Check(scan.Warnings.Count == 0, $"no warnings for an existing override: {string.Join(" | ", scan.Warnings)}");

            Environment.SetEnvironmentVariable("BUS_DRIVER_MODS", Path.Combine(root, "missing"));
            ModScan missing = GameDataMount.EnumerateMods();
            Check(missing.Mods.Count == 0 && missing.Warnings.Any(w => w.Contains("not found", StringComparison.Ordinal)),
                "missing mods override is reported instead of failing");
        } finally {
            Environment.SetEnvironmentVariable("BUS_DRIVER_MODS", previous);
            DeleteDirectory(root);
        }
    }

    /// <summary>Corrupt mod archive is a warning; the rest still mounts.</summary>
    static void UnsupportedAndCorrupt() {
        string root = NewTempDirectory();
        try {
            string baseDir = Path.Combine(root, "base");
            WriteFile(Path.Combine(baseDir, "def", "world", "prefab.def"), "base");

            string mods = Path.Combine(root, "mods");
            Directory.CreateDirectory(mods);
            File.WriteAllText(Path.Combine(mods, "broken.scs"), "this is not an archive");
            File.WriteAllText(Path.Combine(mods, "legacy.7z"), "7zip");

            GamePaths.MountGameData(baseDir, mods);
            var mount = GameDataMount.Describe();

            Check(mount.Warnings.Any(w => w.Contains("mod archive ignored", StringComparison.Ordinal)),
                $"corrupt mod archive is reported: {string.Join(" | ", mount.Warnings)}");
            Check(mount.Warnings.Any(w => w.Contains("legacy.7z", StringComparison.Ordinal)),
                ".7z mod is reported as unsupported");
            Check(ReadText("def/world/prefab.def") == "base", "base data still mounts after a bad mod");
        } finally {
            DeleteDirectory(root);
        }
    }

    static string ReadText(string path) {
        using var stream = GamePaths.Vfs.OpenRead(path);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    static void WriteFile(string path, string content) {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
    }

    static void WriteZip(string path, IReadOnlyDictionary<string, string> files) {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var (name, content) in files) {
            var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
            using var entryStream = entry.Open();
            byte[] bytes = Encoding.UTF8.GetBytes(content);
            entryStream.Write(bytes, 0, bytes.Length);
        }
    }

    static string NewTempDirectory() {
        string path = Path.Combine(Path.GetTempPath(), $"busdriver-mods-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    static void DeleteDirectory(string path) {
        try {
            if (Directory.Exists(path)) {
                Directory.Delete(path, recursive: true);
            }
        } catch (IOException) {
            // Temp cleanup is best-effort.
        }
    }

    static void Check(bool condition, string message) {
        _checks++;
        if (!condition) {
            _failures++;
            Console.WriteLine($"  FAIL {message}");
        }
    }
}
