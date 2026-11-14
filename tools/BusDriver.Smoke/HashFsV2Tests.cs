using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using BusDriver.Core.Vfs;

namespace BusDriver.Smoke;

/// <summary>
/// Headless tests for the HashFS v2 <c>.scs</c> reader (Euro Truck Simulator 2 / American Truck
/// Simulator 1.50+ archives, including the coach DLC):
///  - header/index assertions against real ETS2 archives (<c>def.scs</c>, <c>dlc_bus.scs</c>, <c>core.scs</c>);
///  - CityHash64 name resolution (including case-insensitive fallback) and hash round-trips;
///  - directory-tree recovery: file/directory counts, unresolved orphans readable by hash;
///  - payload decoding: zlib byte-exactness against the extracted oracle, store/zlib sizes;
///  - texture metadata advertisement and GDeflate deferral (the texture pipeline owns decoding);
///  - ETS2 install mount composition (<see cref="GameDataMount"/>): DLC priority order, filters, VFS reads.
/// Real-data sections are skipped when no ETS2 install is found (set <c>BUS_DRIVER_ETS2</c>).
/// </summary>
internal static class HashFsV2Tests {
    static int _checks;
    static int _failures;
    static string _ets2Root = "";

    public static int Run() {
        _checks = 0;
        _failures = 0;

        _ets2Root = FindEts2Install();
        if (_ets2Root.Length == 0) {
            Console.WriteLine("HashFsV2Test SKIP (no ETS2 install found; set BUS_DRIVER_ETS2 to run).");
            return 0;
        }

        Console.WriteLine($"ETS2 install: {_ets2Root}");
        DefArchiveHeaderAndTree();
        PayloadByteExactness();
        OrphanEntries();
        DlcBusArchive();
        ContainerDispatch();
        Ets2Mount();

        Console.WriteLine($"HashFsV2Test {(_failures == 0 ? "PASS" : "FAIL")} ({_checks} checks, {_failures} failed)");
        return _failures;
    }

    static string FindEts2Install() {
        string? env = Environment.GetEnvironmentVariable(GameDataMount.Ets2InstallVariable);
        if (!string.IsNullOrWhiteSpace(env)) {
            string? resolved = GameDataMount.ResolveEts2InstallRoot(env);
            if (resolved != null) {
                return resolved;
            }
        }

        const string Default = @"D:\Users\SteamLibrary\steamapps\common\Euro Truck Simulator 2";
        return GameDataMount.ResolveEts2InstallRoot(Default) ?? "";
    }

    static string DefArchive => Path.Combine(_ets2Root, "def.scs");
    static string DlcBusPath => Path.Combine(_ets2Root, "dlc_bus.scs");
    static string CoreArchive => Path.Combine(_ets2Root, "core.scs");

    static void DefArchiveHeaderAndTree() {
        if (!File.Exists(DefArchive)) {
            Check(false, $"def.scs exists: {DefArchive}");
            return;
        }

        using var def = new HashFsV2Archive(DefArchive);
        Check(def.Version == 2, $"def.scs version 2 (got {def.Version})");
        Check(def.Salt == 0, $"def.scs salt 0 (got {def.Salt})");
        Check(def.HashMethod == "CITY", $"def.scs hash method CITY (got \"{def.HashMethod}\")");
        Check(def.SecurityOffset == 0x80, $"def.scs security offset 0x80 (got 0x{def.SecurityOffset:x})");
        Check(def.EntryCount == 68372, $"def.scs entry count 68372 (got {def.EntryCount})");
        Check(def.MetaWordCount == def.EntryCount * 5,
              $"def.scs metadata words = entry count * 5 (got {def.MetaWordCount})");

        // Only the index is needed to answer path lookups; the name tree is built on demand.
        Check(def.TryResolve("def/world/building_model.sii", out var buildingModel), "def.scs resolves def/world/building_model.sii");
        Check(!buildingModel.IsDirectory, "def/world/building_model.sii is a file");
        Check(def.Exists("def/world/building_model.sii"), "def.scs Exists(def/world/building_model.sii)");
        Check(!def.Exists("def/world/this_file_does_not_exist.sii"), "def.scs rejects a missing path");
        Check(def.TryResolve("DEF/WORLD/BUILDING_MODEL.SII", out var upper) && upper.Hash == buildingModel.Hash,
              "def.scs resolves paths case-insensitively");
        Check(def.HashPath("def/world/building_model.sii") == buildingModel.Hash, "HashPath matches the resolved entry hash");

        // Directory entries carry their listing payload.
        Check(def.TryResolve("def", out var defDir) && defDir.IsDirectory, "def.scs resolves the def/ directory");
        Check(def.ReadEntry(defDir.Hash).Length > 0, "def/ directory entry holds a non-empty listing payload");

        // Tree recovery.
        Check(def.FileCount == 66066, $"def.scs recovers 66066 files (got {def.FileCount})");
        Check(def.DirectoryCount == 2306, $"def.scs recovers 2306 directories (got {def.DirectoryCount})");
        Check(def.UnresolvedEntryCount == 0, $"def.scs resolves every entry name (unresolved {def.UnresolvedEntryCount})");
        Check(def.FileCount + def.DirectoryCount == def.EntryCount,
              $"def.scs files + dirs = {def.EntryCount} (got {def.FileCount + def.DirectoryCount})");

        var entries = def.Entries;
        Check(entries.Count == def.EntryCount, $"Entries enumerates {def.EntryCount} entries (got {entries.Count})");
        bool sorted = true;
        for (int i = 1; i < entries.Count; i++) {
            if (entries[i - 1].Hash >= entries[i].Hash) {
                sorted = false;
                break;
            }
        }
        Check(sorted, "Entries are sorted by ascending hash");

        var worldModels = def.EnumerateFiles("def/world", "*.sii").ToList();
        Check(worldModels.Count > 0, "def.scs enumerates def/world/*.sii");
        Check(worldModels.All(n => n.StartsWith("def/world/", StringComparison.Ordinal)), "enumeration keeps the prefix");
        Check(worldModels.Contains("def/world/building_model.sii"), "enumeration includes building_model.sii");

        def.Dispose();
    }

    static void PayloadByteExactness() {
        if (!File.Exists(DefArchive)) {
            return;
        }

        using var def = new HashFsV2Archive(DefArchive);
        Check(def.TryResolve("def/world/building_model.sii", out var entry), "building_model.sii entry resolved for payload check");

        byte[] bytes = def.ReadEntry(entry.Hash);
        Check(bytes.Length == 198845, $"building_model.sii is 198845 bytes (got {bytes.Length})");
        Check(Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 8)) == "SiiNunit", "building_model.sii starts with SiiNunit");

        var oracle = Path.Combine(OracleRoot("def"), "def/world/building_model.sii");
        if (File.Exists(oracle)) {
            Check(bytes.SequenceEqual(File.ReadAllBytes(oracle)), "building_model.sii is byte-identical to the scs_extractor oracle");
        } else {
            Console.WriteLine($"  (oracle missing, skipped byte comparison: {oracle})");
        }

        var payload = def.ReadPayload(entry.Hash);
        Check(payload.Raw.Length > 0, "ReadPayload returns raw stored bytes");
        if (payload.Compression == HashFsV2Archive.CompressionZlib) {
            Check(!payload.SizeWrapped, "zlib entry does not report a wrapped 24-bit size");
            Check(payload.StoredSize == (uint)payload.Raw.Length,
                  $"payload stored size matches raw length ({payload.StoredSize} vs {payload.Raw.Length})");
            using var source = new MemoryStream(payload.Raw, writable: false);
            using var inflater = new ZLibStream(source, CompressionMode.Decompress);
            using var output = new MemoryStream();
            inflater.CopyTo(output);
            byte[] inflated = output.ToArray();
            Check(payload.UncompressedSize == (uint)inflated.Length,
                  $"payload uncompressed size matches the zlib stream ({payload.UncompressedSize} vs {inflated.Length})");
            Check(inflated.SequenceEqual(bytes), "zlib payload inflates to the entry bytes");
        }
    }

    static void OrphanEntries() {
        if (!File.Exists(CoreArchive)) {
            return;
        }

        // core.scs has an empty root: a handful of entries are not reachable from any directory listing.
        using var core = new HashFsV2Archive(CoreArchive);
        var orphans = core.UnresolvedHashes;
        Check(orphans.Count > 0 && orphans.Count <= 32, $"core.scs reports a few orphan entries (got {orphans.Count})");

        bool readable = true;
        foreach (ulong hash in orphans) {
            try {
                if (core.ReadEntry(hash).Length == 0) {
                    readable = false;
                }
            } catch (Exception) {
                readable = false;
            }
        }
        Check(readable, "every orphan entry is readable by hash");
    }

    static void DlcBusArchive() {
        if (!File.Exists(DlcBusPath)) {
            Check(false, $"dlc_bus.scs exists: {DlcBusPath}");
            return;
        }

        using var dlc = new HashFsV2Archive(DlcBusPath);
        Check(dlc.EntryCount == 4501, $"dlc_bus.scs entry count 4501 (got {dlc.EntryCount})");
        Check(dlc.FileCount == 3845, $"dlc_bus.scs recovers 3845 files (got {dlc.FileCount})");
        Check(dlc.DirectoryCount == 656, $"dlc_bus.scs recovers 656 directories (got {dlc.DirectoryCount})");
        Check(dlc.UnresolvedEntryCount == 0, $"dlc_bus.scs resolves every entry name (unresolved {dlc.UnresolvedEntryCount})");

        int stored = 0, zlib = 0, gdeflate = 0, other = 0, textures = 0;
        foreach (var entry in dlc.Entries) {
            if (entry.IsDirectory) {
                continue;
            }
            switch (entry.Compression) {
                case HashFsV2Archive.CompressionNone: stored++; break;
                case HashFsV2Archive.CompressionZlib: zlib++; break;
                case HashFsV2Archive.CompressionGDeflate: gdeflate++; break;
                default: other++; break;
            }
            if (entry.IsTexture) {
                textures++;
            }
        }
        Check(stored == 111, $"dlc_bus.scs stored payloads 111 (got {stored})");
        Check(zlib == 2805, $"dlc_bus.scs zlib payloads 2805 (got {zlib})");
        Check(gdeflate == 929, $"dlc_bus.scs GDeflate payloads 929 (got {gdeflate})");
        Check(other == 0, $"dlc_bus.scs has no unknown compression codes (got {other})");
        Check(textures == 929, $"dlc_bus.scs texture entries 929 (got {textures})");

        // Coach meshes are plain zlib entries and must read out. ETS2 1.50+ writes a new model
        // container magic (0x15 0x67 0x6d 0x50 = u32 0x506d6715) instead of the classic "PMD"/"PMG"
        // text magic, so the archive layer only records the bytes; model decoding is a later milestone.
        Check(dlc.TryResolve("vehicle/bus/man_lions_24/chassis/chs_121_4x2.pmd", out var pmd), "dlc_bus.scs resolves the MAN chassis .pmd");
        byte[] pmdBytes = dlc.ReadEntry(pmd.Hash);
        Check(pmdBytes.Length == 145, $"MAN chassis .pmd is 145 bytes (got {pmdBytes.Length})");
        byte[] pmgBytes = dlc.ReadEntry(dlc.HashPath("vehicle/bus/man_lions_24/chassis/chs_121_4x2.pmg"));
        Check(pmgBytes.Length > 1000, $"MAN chassis .pmg holds a real mesh payload (got {pmgBytes.Length} bytes)");
        Check(pmgBytes.Length >= 4 && pmgBytes[0] == 0x15 && pmgBytes[1] == 0x67 && pmgBytes[2] == 0x6d && pmgBytes[3] == 0x50,
              "chassis .pmg starts with the ETS2 1.50 model magic (15 67 6d 50)");

        // Coach definition text is byte-identical to the extracted oracle.
        Check(dlc.TryResolve("def/vehicle/bus/fallback.man.sii", out var fallback), "dlc_bus.scs resolves the MAN vehicle def");
        byte[] fallbackBytes = dlc.ReadEntry(fallback.Hash);
        Check(fallbackBytes.Length == 6406, $"fallback.man.sii is 6406 bytes (got {fallbackBytes.Length})");
        var fallbackOracle = Path.Combine(OracleRoot("dlc_bus"), "def/vehicle/bus/fallback.man.sii");
        if (File.Exists(fallbackOracle)) {
            Check(fallbackBytes.SequenceEqual(File.ReadAllBytes(fallbackOracle)),
                  "fallback.man.sii is byte-identical to the extracted oracle");
        }

        // DLC manifest drives the mount priority.
        Check(dlc.TryResolve("dlc_bus.manifest.sii", out var manifest), "dlc_bus.scs resolves its manifest");
        string manifestText = Encoding.UTF8.GetString(dlc.ReadEntry(manifest.Hash));
        Check(manifestText.Contains("relative_priority") && manifestText.Contains("107"),
              "dlc_bus manifest carries relative_priority 107");
        Check(manifestText.Contains("eut2_coaches"), "dlc_bus manifest declares the coaches package id");

        // Texture entries advertise image metadata; texels are GDeflate and deferred to the texture pipeline.
        Check(dlc.TryResolve("vehicle/bus/scania_touring_23/interior/curtain_orange_difspec.tobj", out var tobj),
              "dlc_bus.scs resolves a coach interior .tobj");
        Check(tobj.IsTexture, "curtain_orange_difspec.tobj is a texture entry");
        Check(tobj.Compression == HashFsV2Archive.CompressionGDeflate, "curtain_orange_difspec.tobj uses GDeflate");
        Check(dlc.TryGetTextureInfo(tobj.Hash, out var texture), "texture metadata is exposed");
        Check(texture.Width == 256 && texture.Height == 256, $"texture is 256x256 (got {texture.Width}x{texture.Height})");
        Check(texture.MipMapCount == 9, $"texture has 9 mips (got {texture.MipMapCount})");
        Check(!texture.IsCube, "texture is a 2D image");

        var texturePayload = dlc.ReadPayload(tobj.Hash);
        Check(texturePayload.Compression == HashFsV2Archive.CompressionGDeflate, "texture payload reports GDeflate");
        Check(texturePayload.StoredSize == (uint)texturePayload.Raw.Length,
              $"texture stored size matches raw length ({texturePayload.StoredSize} vs {texturePayload.Raw.Length})");
        Check(texturePayload.UncompressedSize == 90640, $"texture unpacks to 90640 bytes (got {texturePayload.UncompressedSize})");
        Check(texturePayload.Raw.Length >= 8 && texturePayload.Raw[0] == 0x04 && texturePayload.Raw[1] == 0xFB,
              "texture payload starts with the GDeflate tile-stream header (0x04 0xFB)");
        Throws<NotSupportedException>(() => dlc.ReadEntry(tobj.Hash),
              "ReadEntry refuses GDeflate payloads (decode via the texture pipeline)");
    }

    static void ContainerDispatch() {
        if (!File.Exists(DlcBusPath)) {
            return;
        }

        using var archive = new ScsArchiveFs(DlcBusPath);
        Check(archive.Container == "hashfs2", $"ScsArchiveFs reports container \"hashfs2\" (got \"{archive.Container}\")");
        Check(archive.HashFsV2 != null, "ScsArchiveFs exposes the HashFsV2 reader");
        Check(archive.HashFs == null && archive.Zip == null, "HashFsV2 archives are not reported as v1/ZIP");
        Check(archive.Exists("vehicle/bus/man_lions_24/chassis/chs_121_4x2.pmd"), "ScsArchiveFs.Exists works through v2");
    }

    static void Ets2Mount() {
        string? savedInstall = Environment.GetEnvironmentVariable(GameDataMount.Ets2InstallVariable);
        string? savedDlc = Environment.GetEnvironmentVariable(GameDataMount.Ets2DlcVariable);
        string? savedBase = Environment.GetEnvironmentVariable("BUS_DRIVER_BASE");
        try {
            Check(GameDataMount.ResolveEts2InstallRoot(_ets2Root) == _ets2Root, "ResolveEts2InstallRoot accepts the install root");
            Check(GameDataMount.ResolveEts2InstallRoot(Path.Combine(_ets2Root, "base.scs")) == _ets2Root,
                  "ResolveEts2InstallRoot maps an archive path to its install root");
            // Clear the fallbacks first: with BUS_DRIVER_ETS2 exported the lookup would legitimately
            // fall back to that install and mask the rejection we are asserting here.
            Environment.SetEnvironmentVariable(GameDataMount.Ets2InstallVariable, null);
            Environment.SetEnvironmentVariable("BUS_DRIVER_BASE", null);
            Check(GameDataMount.ResolveEts2InstallRoot(Path.GetTempPath()) == null,
                  "ResolveEts2InstallRoot rejects a directory that is not an ETS2 install");
            Environment.SetEnvironmentVariable(GameDataMount.Ets2InstallVariable, savedInstall);
            Environment.SetEnvironmentVariable("BUS_DRIVER_BASE", savedBase);

            Environment.SetEnvironmentVariable(GameDataMount.Ets2InstallVariable, _ets2Root);
            Environment.SetEnvironmentVariable(GameDataMount.Ets2DlcVariable, "bus");

            var mount = GameDataMount.Resolve();
            Check(mount.PhysicalBasePath == _ets2Root, "ETS2 mount reports the install root as its base path");
            Check(mount.LayerDescriptions.Any(d => d.Contains("dlc_bus.scs (hashfs2", StringComparison.Ordinal)),
                  "ETS2 mount includes dlc_bus.scs as a hashfs2 layer");
            Check(mount.LayerDescriptions.Any(d => d.Contains("priority 107", StringComparison.Ordinal)),
                  "dlc_bus.scs layer reports its relative priority");

            int dlcIndex = mount.LayerDescriptions.ToList().FindIndex(d => d.Contains("dlc_bus.scs", StringComparison.Ordinal));
            int defIndex = mount.LayerDescriptions.ToList().FindIndex(d => d.StartsWith("def.scs", StringComparison.Ordinal));
            int baseIndex = mount.LayerDescriptions.ToList().FindIndex(d => d.StartsWith("base.scs", StringComparison.Ordinal));
            Check(dlcIndex >= 0 && defIndex > dlcIndex, "DLC layers sit above def.scs");
            Check(defIndex > dlcIndex && baseIndex > defIndex, "def.scs sits above base.scs");
            Check(mount.Warnings.All(w => !w.Contains("dlc_bus.scs", StringComparison.Ordinal)),
                  "no warnings for the mounted coach DLC");

            Check(mount.Vfs.Exists("def/vehicle/bus/fallback.man.sii"), "mounted VFS resolves a coach def from dlc_bus.scs");
            Check(mount.Vfs.Exists("vehicle/bus/man_lions_24/chassis/chs_121_4x2.pmd"), "mounted VFS resolves the coach chassis mesh");
            Check(mount.Vfs.Exists("def/world/building_model.sii"), "mounted VFS resolves a definition from def.scs");
            Check(mount.Vfs.Exists("base/vehicle/wheel/steel/front.pmd") || mount.Vfs.Exists("vehicle/wheel/steel/front.pmd"),
                  "mounted VFS reaches shared wheel assets in base_vehicle.scs");

            byte[] coachDef = ReadAll(mount.Vfs, "def/vehicle/bus/fallback.man.sii");
            Check(coachDef.Length == 6406, $"composite VFS reads the coach def (got {coachDef.Length} bytes)");
            Check(Encoding.UTF8.GetString(coachDef, 0, Math.Min(8, coachDef.Length)) == "SiiNunit", "composite read starts with SiiNunit");

            // DLC filtering: "none" mounts no DLC at all.
            Environment.SetEnvironmentVariable(GameDataMount.Ets2DlcVariable, "none");
            var bare = GameDataMount.Resolve();
            Check(!bare.LayerDescriptions.Any(d => d.Contains("dlc_", StringComparison.Ordinal)),
                  "BUS_DRIVER_ETS2_DLC=none mounts no DLC archives");
            Check(bare.Vfs.Exists("def/world/building_model.sii"), "base-only ETS2 mount still resolves def.scs");

            // A comma separated filter selects exactly one DLC.
            Environment.SetEnvironmentVariable(GameDataMount.Ets2DlcVariable, "dlc_bus.scs");
            var selected = GameDataMount.Resolve();
            var dlcLayers = selected.LayerDescriptions.Where(d => d.Contains(".scs (hashfs2, priority", StringComparison.Ordinal)).ToList();
            Check(dlcLayers.Count == 1 && dlcLayers[0].Contains("dlc_bus.scs", StringComparison.Ordinal),
                  $"BUS_DRIVER_ETS2_DLC=dlc_bus.scs mounts exactly one DLC (got {dlcLayers.Count})");
        } finally {
            Environment.SetEnvironmentVariable(GameDataMount.Ets2InstallVariable, savedInstall);
            Environment.SetEnvironmentVariable(GameDataMount.Ets2DlcVariable, savedDlc);
        }
    }

    static byte[] ReadAll(IVirtualFileSystem vfs, string path) {
        using var stream = vfs.OpenRead(path);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    static string OracleRoot(string archiveStem) {
        string candidate = Path.GetFullPath(Path.Combine("artifacts", "ets2-extract", archiveStem));
        return candidate;
    }

    static bool Throws<T>(Action action, string what) where T : Exception {
        try {
            action();
        } catch (T) {
            Check(true, what);
            return true;
        } catch (Exception ex) {
            Check(false, $"{what} (threw {ex.GetType().Name}: {ex.Message})");
            return false;
        }
        Check(false, $"{what} (no exception)");
        return false;
    }

    static void Check(bool condition, string message) {
        _checks++;
        if (!condition) {
            _failures++;
            Console.WriteLine($"  FAIL: {message}");
        }
    }
}
