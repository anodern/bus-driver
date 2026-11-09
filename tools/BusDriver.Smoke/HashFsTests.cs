using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using BusDriver.Core.fs;
using BusDriver.Core.Vfs;

namespace BusDriver.Smoke;

/// <summary>
/// Headless tests for the HashFS v1 <c>.scs</c> reader (Scania Truck Driving Simulator / pre-1.50
/// ETS2 containers):
///  - CityHash64 vectors (the 2011 variant used by SCS, not current CityHash releases);
///  - synthetic-archive round trip: header parsing, directory walk, raw/zlib/empty payloads,
///    case-insensitive resolution, enumeration prefix/pattern, diagnostics;
///  - corruption detection (payload size, CRC) and unsupported-container errors;
///  - <see cref="ScsArchiveFs"/> container dispatch (ZIP vs HashFS v1);
///  - optional real-archive pass when <c>BUS_DRIVER_SCS_ARCHIVE</c> points at a <c>.scs</c> file.
/// </summary>
internal static class HashFsTests {
    static int _checks;
    static int _failures;

    public static int Run() {
        _checks = 0;
        _failures = 0;

        CityHashVectors();
        ThreeNkVectors();
        SyntheticArchiveRoundTrip();
        CaseInsensitiveResolution();
        CorruptionAndErrors();
        ContainerDispatch();
        RealArchiveIfRequested();

        Console.WriteLine($"HashFsTests: {_checks} checks, {_failures} failed");
        return _failures;
    }

    static void CityHashVectors() {
        // Values cross-checked with the open-source Rust/Python ports and with real archive lookups.
        (string Path, ulong Hash)[] vectors = {
            ("", 0x9ae16a3b2f90404fUL),
            ("a", 0x2420662cd003acfaUL),
            ("abc", 0x3a912f483a4ece31UL),
            ("def/city.sii", 0x9a5cb1ebaac98229UL),
            ("version.txt", 0x9df28354d1b80f29UL),
            (new string('x', 17), 0xccde5b4c17d97655UL),
            (new string('x', 24), 0x735f6b4448354744UL),
            ("automat/01/0123456789abc", 0x6bcae856a4d3af07UL),
            (new string('y', 33), 0xf7770436c8c4f917UL),
            (new string('z', 40), 0xce6b56d40ef0bd99UL),
            (new string('a', 63), 0x49a3596eb271b64bUL),
            (new string('a', 64), 0xae3954c21bf053f4UL),
            (new string('a', 65), 0xa93fddd9ea728f69UL),
            ("path/to/some/model/file.pmg" + new string('x', 20), 0x2e95045d700731c8UL),
            ("model/" + new string('q', 90), 0x699ec4aeade686a6UL),
            ("sound/" + new string('r', 128) + ".ogg", 0xae8a844deceefaccUL),
            ("material/environment/terrain.mat", 0xaff9dc54af2e077bUL),
        };

        foreach (var (path, expected) in vectors) {
            ulong actual = CityHash64.Hash(path);
            Check(actual == expected, $"CityHash64(\"{Shorten(path)}\") = 0x{actual:x16}, expected 0x{expected:x16}");
        }
    }

    static void ThreeNkVectors() {
        // base_cfg.scs holds one raw 105-byte 3nK entry; this is its exact payload.
        byte[] encoded = Convert.FromHexString(
            "336e4b0100c142032ad2c0a08e04535901a29ceac6ccde96b262422d57dae99cfe2a0c74537d55640fddfb89b2311e6758d4a6ac8581d1a89c46601d239f87f3d60177163dab92ebcd15342e73c2ec81a0347934061e285474ecb6f7da5565132febdff4f5a5fbf7a9");
        Check(ThreeNk.IsThreeNk(encoded), "3nK magic detected");
        string decoded = Encoding.UTF8.GetString(ThreeNk.Decode(encoded));
        const string expected =
            "SiiNunit\n{\nvalid_langs : .enabled.languages {\n\n\tproject_name: \"SCANIA Truck Driving Simulator\"\n}\n}\n";
        Check(decoded == expected, "3nK payload decodes to base_cfg SiiNunit text");

        Check(!ThreeNk.IsThreeNk(Encoding.UTF8.GetBytes("SiiNunit")), "plain text is not 3nK");
        Throws<InvalidDataException>(() => ThreeNk.Decode(Encoding.UTF8.GetBytes("nope")), "Decode(plain) throws");
    }

    static void SyntheticArchiveRoundTrip() {
        string path = Path.Combine(Path.GetTempPath(), $"busdriver-hashfs-{Guid.NewGuid():N}.scs");
        try {
            File.WriteAllBytes(path, BuildArchive(out var written));

            using var archive = new HashFsV1Archive(path);
            Check(archive.Version == 1, $"version = {archive.Version}");
            Check(archive.Salt == 0, $"salt = {archive.Salt}");
            Check(archive.HashMethod == "CITY", $"hash method = {archive.HashMethod}");
            Check(archive.EntryCount == written.Count, $"entry count = {archive.EntryCount}, expected {written.Count}");
            Check(archive.EntryTableOffset == 0x1000, $"entry table offset = 0x{archive.EntryTableOffset:x}");
            Check(archive.FileCount == 3, $"file count = {archive.FileCount}");
            Check(archive.DirectoryCount == 2, $"directory count = {archive.DirectoryCount}");
            Check(archive.UnresolvedEntryCount == 0, $"unresolved entries = {archive.UnresolvedEntryCount}");

            string[] expectedFiles = { "empty.bin", "hello.txt", "sub/data.bin" };
            var names = new List<string>(archive.GetFileNames());
            Check(names.Count == expectedFiles.Length, $"recovered names = {names.Count}");
            foreach (var expected in expectedFiles) {
                Check(names.Contains(expected), $"recovered name missing: {expected}");
            }

            Check(archive.GetDirectoryNames().Contains(""), "root directory recovered");
            Check(archive.GetDirectoryNames().Contains("sub"), "subdirectory recovered");

            Check(archive.Exists("hello.txt"), "Exists(hello.txt)");
            Check(archive.Exists("sub/data.bin"), "Exists(sub/data.bin)");
            Check(!archive.Exists("missing.txt"), "!Exists(missing.txt)");
            Check(archive.Diagnostics.Count == 0, $"diagnostics = {archive.Diagnostics.Count}: {string.Join("; ", archive.Diagnostics)}");

            ReadOnlySpan<byte> hello = Read(archive, "hello.txt");
            Check(hello.SequenceEqual(Encoding.UTF8.GetBytes("hello hashfs\n")), "zlib payload bytes");

            ReadOnlySpan<byte> data = Read(archive, "sub/data.bin");
            Check(data.Length == 256 && data[0] == 0 && data[255] == 255, "raw payload bytes");

            Check(Read(archive, "empty.bin").Length == 0, "empty payload");

            var enumerated = new List<string>(archive.EnumerateFiles("sub"));
            Check(enumerated.Count == 1 && enumerated[0] == "sub/data.bin", "EnumerateFiles(sub)");
            var matched = new List<string>(archive.EnumerateFiles("", "*.bin"));
            Check(matched.Count == 2, $"EnumerateFiles(*.bin) = {matched.Count}");

            Check(archive.TryResolve("hello.txt", out var resolved) && !resolved.IsDirectory && resolved.IsCompressed,
                "TryResolve(hello.txt) reports compressed file");

            Throws<FileNotFoundException>(() => archive.OpenRead("missing.txt"), "OpenRead(missing.txt) throws");
            Throws<FileNotFoundException>(() => archive.OpenRead("sub"), "OpenRead(directory) throws");
            Throws<FileNotFoundException>(() => archive.ReadEntry(0x1234), "ReadEntry(unknown hash) throws");
        } finally {
            TryDelete(path);
        }
    }

    static void CaseInsensitiveResolution() {
        string path = Path.Combine(Path.GetTempPath(), $"busdriver-hashfs-{Guid.NewGuid():N}.scs");
        try {
            File.WriteAllBytes(path, BuildArchive(out _));
            using var archive = new HashFsV1Archive(path);
            Check(archive.Exists("HELLO.TXT"), "case-insensitive Exists(HELLO.TXT)");
            Check(Read(archive, "Sub/Data.Bin").Length == 256, "case-insensitive OpenRead(Sub/Data.Bin)");
        } finally {
            TryDelete(path);
        }
    }

    static void CorruptionAndErrors() {
        // Wrong CRC is detected when the payload is read.
        string badCrc = Path.Combine(Path.GetTempPath(), $"busdriver-hashfs-{Guid.NewGuid():N}.scs");
        try {
            File.WriteAllBytes(badCrc, BuildArchive(out _, corruptCrc: true));
            using var archive = new HashFsV1Archive(badCrc);
            Throws<InvalidDataException>(() => archive.OpenRead("hello.txt"), "CRC mismatch throws");
        } finally {
            TryDelete(badCrc);
        }

        // Truncated / foreign files are rejected up front.
        string shortFile = Path.Combine(Path.GetTempPath(), $"busdriver-hashfs-{Guid.NewGuid():N}.scs");
        try {
            File.WriteAllBytes(shortFile, new byte[] { 1, 2, 3 });
            Throws<InvalidDataException>(() => new HashFsV1Archive(shortFile), "too-short archive throws");
            Throws<NotSupportedException>(() => new ScsArchiveFs(shortFile), "unknown container throws");
        } finally {
            TryDelete(shortFile);
        }
    }

    static void ContainerDispatch() {
        string hashFsPath = Path.Combine(Path.GetTempPath(), $"busdriver-hashfs-{Guid.NewGuid():N}.scs");
        string zipPath = Path.Combine(Path.GetTempPath(), $"busdriver-zip-{Guid.NewGuid():N}.scs");
        try {
            File.WriteAllBytes(hashFsPath, BuildArchive(out _));
            using (var scs = new ScsArchiveFs(hashFsPath)) {
                Check(scs.Container == "hashfs1", $"ScsArchiveFs container = {scs.Container}");
                Check(scs.HashFs != null && scs.Zip == null, "HashFS dispatch exposes HashFs reader");
                Check(scs.Exists("hello.txt"), "ScsArchiveFs.Exists through HashFS reader");
                Check(new StreamReader(scs.OpenRead("hello.txt")).ReadToEnd() == "hello hashfs\n",
                    "ScsArchiveFs.OpenRead through HashFS reader");
                Check(new List<string>(scs.EnumerateFiles("sub")).Count == 1, "ScsArchiveFs.EnumerateFiles through HashFS reader");
            }

            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create)) {
                using var writer = new StreamWriter(zip.CreateEntry("def/example.sii").Open());
                writer.Write("SiiNunit\n");
            }

            using (var scs = new ScsArchiveFs(zipPath)) {
                Check(scs.Container == "zip", $"ZIP container = {scs.Container}");
                Check(scs.Zip != null && scs.HashFs == null, "ZIP dispatch exposes Zip reader");
                Check(scs.Exists("def/example.sii"), "ZIP Exists");
                Check(new StreamReader(scs.OpenRead("def/example.sii")).ReadToEnd() == "SiiNunit\n", "ZIP OpenRead");
            }
        } finally {
            TryDelete(hashFsPath);
            TryDelete(zipPath);
        }
    }

    static void RealArchiveIfRequested() {
        string? archivePath = Environment.GetEnvironmentVariable("BUS_DRIVER_SCS_ARCHIVE");
        if (string.IsNullOrWhiteSpace(archivePath)) {
            Console.WriteLine("HashFsTests: real-archive pass skipped (BUS_DRIVER_SCS_ARCHIVE unset)");
            return;
        }

        using var archive = new HashFsV1Archive(archivePath);
        Check(archive.Version == 1, $"real archive version = {archive.Version}");
        Check(archive.HashMethod == "CITY", $"real archive hash method = {archive.HashMethod}");
        Check(archive.UnresolvedEntryCount == 0, $"real archive unresolved entries = {archive.UnresolvedEntryCount}");

        long totalBytes = 0;
        foreach (var name in archive.GetFileNames()) {
            var entry = archive.HashPath(name);
            byte[] data = archive.ReadEntry(entry);
            totalBytes += data.Length;
        }
        Console.WriteLine(
            $"HashFsTests: real archive {Path.GetFileName(archivePath)}: entries={archive.EntryCount} " +
            $"files={archive.FileCount} dirs={archive.DirectoryCount} bytes={totalBytes}");
    }

    /// <summary>
    /// Builds a small HashFS v1 archive: root dir listing (compressed) → hello.txt (zlib),
    /// empty.bin (raw, zero bytes), sub/data.bin (raw); sub directory listing (raw).
    /// </summary>
    internal static byte[] BuildArchive(out List<(string Name, bool Directory, bool Compressed)> written, bool corruptCrc = false) {
        var writtenList = new List<(string, bool, bool)>();

        byte[] hello = Encoding.UTF8.GetBytes("hello hashfs\n");
        byte[] data = new byte[256];
        for (int i = 0; i < data.Length; i++) {
            data[i] = (byte)i;
        }

        var entries = new List<(string Name, bool Directory, bool Compressed, byte[] Data)>();
        void AddDir(string name, string listing, bool compressed) {
            entries.Add((name, true, compressed, Encoding.UTF8.GetBytes(listing)));
            writtenList.Add((name, true, compressed));
        }

        void AddFile(string name, byte[] content, bool compressed) {
            entries.Add((name, false, compressed, content));
            writtenList.Add((name, false, compressed));
        }

        AddDir("", "*sub\nhello.txt\nempty.bin\n", compressed: true);
        AddDir("sub", "data.bin\n", compressed: false);
        AddFile("hello.txt", hello, compressed: true);
        AddFile("empty.bin", Array.Empty<byte>(), compressed: false);
        AddFile("sub/data.bin", data, compressed: false);

        int count = entries.Count;
        const int tableOffset = 0x1000;
        int payloadOffset = tableOffset + count * HashFsV1Archive.EntrySize;

        var payloads = new List<byte[]>(count);
        foreach (var entry in entries) {
            byte[] stored = entry.Compressed && entry.Data.Length > 0 ? Deflate(entry.Data) : entry.Data;
            payloads.Add(stored);
        }

        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, Encoding.ASCII, leaveOpen: true)) {
            writer.Write(Encoding.ASCII.GetBytes("SCS#"));
            writer.Write((ushort)1);
            writer.Write((ushort)0);
            writer.Write(Encoding.ASCII.GetBytes("CITY"));
            writer.Write((uint)count);
            writer.Write((uint)tableOffset);
            writer.Write(new byte[tableOffset - (int)buffer.Position]);
            for (int i = 0; i < count; i++) {
                var entry = entries[i];
                uint crc = Crc32.Compute(entry.Data);
                if (corruptCrc && entry.Name == "hello.txt") {
                    crc ^= 0xDEADBEEF;
                }
                writer.Write(CityHash64.Hash(entry.Name));
                writer.Write((ulong)payloadOffset);
                writer.Write(((entry.Directory ? HashFsV1Archive.FlagDirectory : 0u) |
                              (entry.Compressed ? HashFsV1Archive.FlagCompressed : 0u)) | 4u);
                writer.Write(crc);
                writer.Write((uint)entry.Data.Length);
                writer.Write((uint)payloads[i].Length);
                payloadOffset += payloads[i].Length;
            }
            foreach (var payload in payloads) {
                writer.Write(payload);
            }
        }
        written = writtenList;
        return buffer.ToArray();
    }

    static byte[] Deflate(byte[] data) {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true)) {
            zlib.Write(data);
        }
        return output.ToArray();
    }

    static ReadOnlySpan<byte> Read(HashFsV1Archive archive, string name) {
        if (!archive.TryResolve(name, out var entry)) {
            throw new FileNotFoundException($"hashfs test path not found: {name}");
        }
        return archive.ReadEntry(entry.Hash);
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

    static string Shorten(string value) => value.Length <= 40 ? value : value[..37] + "...";

    static void TryDelete(string path) {
        try {
            if (File.Exists(path)) {
                File.Delete(path);
            }
        } catch (IOException) {
            // Temp file cleanup is best-effort.
        }
    }
}
