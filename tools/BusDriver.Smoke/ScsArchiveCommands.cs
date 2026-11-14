using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using BusDriver.Core.fs;
using BusDriver.Core.Vfs;

namespace BusDriver.Smoke;

/// <summary>
/// Command-line access to SCS archives (ZIP and HashFS v1) for inspecting and extracting game data
/// without the official <c>scs_extractor</c>:
/// <c>--scs-info</c>, <c>--scs-list</c>, <c>--scs-cat</c>, <c>--scs-extract</c>, <c>--scs-verify</c>.
/// </summary>
internal static class ScsArchiveCommands {
    public static int Run(string[] args) {
        string command = args[0];
        try {
            return command switch {
                "--scs-info" => Info(args),
                "--scs-list" => List(args),
                "--scs-cat" => Cat(args),
                "--scs-extract" => Extract(args),
                "--scs-verify" => Verify(args),
                _ => Fail($"Unknown SCS command: {command}"),
            };
        } catch (Exception ex) {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 1;
        }
    }

    static int Info(string[] args) {
        using var archive = new ScsArchiveFs(RequiredArchive(args));
        Console.WriteLine($"archive  : {archive.ArchivePath}");
        Console.WriteLine($"container: {archive.Container}");

        var hashFs = archive.HashFs;
        if (hashFs != null) {
            Console.WriteLine($"version  : {hashFs.Version}");
            Console.WriteLine($"salt     : {hashFs.Salt}");
            Console.WriteLine($"hash     : {hashFs.HashMethod}");
            Console.WriteLine($"entries  : {hashFs.EntryCount} at 0x{hashFs.EntryTableOffset:x}");
        }

        var hashFs2 = archive.HashFsV2;
        if (hashFs2 != null) {
            Console.WriteLine($"version  : {hashFs2.Version}");
            Console.WriteLine($"salt     : {hashFs2.Salt}");
            Console.WriteLine($"hash     : {hashFs2.HashMethod}");
            Console.WriteLine($"entries  : {hashFs2.EntryCount} at 0x{hashFs2.EntryTableOffset:x} " +
                              $"({hashFs2.EntryTableSize} B compressed)");
            Console.WriteLine($"metadata : {hashFs2.MetaWordCount} words at 0x{hashFs2.MetaTableOffset:x} " +
                              $"({hashFs2.MetaTableSize} B compressed)");
            Console.WriteLine($"security : 0x{hashFs2.SecurityOffset:x}");

            var v2Entries = hashFs2.Entries;
            int stored = 0, zlib = 0, gdeflate = 0, otherCompression = 0, textures = 0, directories = 0;
            foreach (var entry in v2Entries) {
                if (entry.IsDirectory) {
                    directories++;
                    continue;
                }
                switch (entry.Compression) {
                    case HashFsV2Archive.CompressionNone: stored++; break;
                    case HashFsV2Archive.CompressionZlib: zlib++; break;
                    case HashFsV2Archive.CompressionGDeflate: gdeflate++; break;
                    default: otherCompression++; break;
                }
                if (entry.IsTexture) {
                    textures++;
                }
            }
            Console.WriteLine($"stored   : {stored}");
            Console.WriteLine($"zlib     : {zlib}");
            Console.WriteLine($"gdeflate : {gdeflate}");
            if (otherCompression > 0) {
                Console.WriteLine($"other    : {otherCompression}");
            }
            Console.WriteLine($"textures : {textures} tobj entries");
            Console.WriteLine($"dirs     : {directories} (index)");
        }

        var files = new List<string>(archive.EnumerateFiles(""));
        long total = 0;
        int readErrors = 0;
        int deferredTextures = 0;
        foreach (var name in files) {
            try {
                using var stream = archive.OpenRead(name);
                total += stream.Length;
            } catch (NotSupportedException) when (hashFs2 != null && name.EndsWith(".tobj", StringComparison.OrdinalIgnoreCase)) {
                deferredTextures++;
            } catch (Exception ex) {
                readErrors++;
                if (readErrors <= 20) {
                    Console.WriteLine($"  read error {name}: {ex.Message}");
                }
            }
        }
        if (readErrors > 20) {
            Console.WriteLine($"  ... {readErrors - 20} more read error(s)");
        }
        if (deferredTextures > 0) {
            Console.WriteLine($"deferred : {deferredTextures} GDeflate texture payload(s) — decode via TobjTexture");
        }

        Console.WriteLine($"files    : {files.Count}");
        Console.WriteLine($"bytes    : {total}");
        if (hashFs != null) {
            Console.WriteLine($"dirs     : {hashFs.DirectoryCount}");
            Console.WriteLine($"unresolved entries: {hashFs.UnresolvedEntryCount}");
            foreach (var diagnostic in hashFs.Diagnostics.Take(20)) {
                Console.WriteLine($"  diagnostic: {diagnostic}");
            }
            Console.WriteLine("top-level directories:");
            foreach (var dir in hashFs.GetDirectoryNames().Where(d => d.Length == 0 || !d.Contains('/')).OrderBy(d => d, StringComparer.Ordinal)) {
                Console.WriteLine($"  {(dir.Length == 0 ? "<root>" : dir)}");
            }
        } else if (hashFs2 != null) {
            Console.WriteLine($"dirs     : {hashFs2.DirectoryCount}");
            Console.WriteLine($"unresolved entries: {hashFs2.UnresolvedEntryCount}");
            var unresolved = hashFs2.UnresolvedHashes;
            if (unresolved.Count > 0) {
                Console.WriteLine("unresolved hashes: " +
                                  string.Join(", ", unresolved.Take(8).Select(h => h.ToString("x16"))));
            }
            foreach (var diagnostic in hashFs2.Diagnostics.Take(20)) {
                Console.WriteLine($"  diagnostic: {diagnostic}");
            }
            Console.WriteLine("top-level directories:");
            foreach (var dir in hashFs2.GetDirectoryNames().Where(d => d.Length == 0 || !d.Contains('/')).OrderBy(d => d, StringComparer.Ordinal)) {
                Console.WriteLine($"  {(dir.Length == 0 ? "<root>" : dir)}");
            }
        }

        Console.WriteLine($"read errors: {readErrors}");
        return readErrors == 0 ? 0 : 1;
    }

    static int List(string[] args) {
        using var archive = new ScsArchiveFs(RequiredArchive(args));
        string prefix = args.Length > 2 ? args[2] : "";
        string pattern = args.Length > 3 ? args[3] : "*";
        int shown = 0;
        foreach (var name in archive.EnumerateFiles(prefix, pattern)) {
            Console.WriteLine(name);
            shown++;
        }
        Console.WriteLine($"# {shown} file(s)");
        return 0;
    }

    static int Cat(string[] args) {
        if (args.Length < 3) {
            return Fail("usage: --scs-cat <archive.scs> <game/path> [outFile]");
        }
        using var archive = new ScsArchiveFs(RequiredArchive(args));
        string path = args[2];
        byte[] data;
        if (path.StartsWith('#') && ulong.TryParse(path[1..], System.Globalization.NumberStyles.HexNumber, null, out ulong rawHash) &&
            (archive.HashFs != null || archive.HashFsV2 != null)) {
            // Entries with no directory listing entry (orphans / single-blob archives) are readable by hash.
            data = archive.HashFs != null ? archive.HashFs.ReadEntry(rawHash) : archive.HashFsV2!.ReadEntry(rawHash);
        } else {
            using var stream = archive.OpenRead(path);
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            data = buffer.ToArray();
        }

        if (args.Length > 3) {
            File.WriteAllBytes(args[3], data);
            Console.WriteLine($"wrote {data.Length} bytes to {args[3]}");
            return 0;
        }

        if (ThreeNk.IsThreeNk(data)) {
            Console.WriteLine($"# {path}: {data.Length} byte(s), 3nK-encoded → decoding");
            data = ThreeNk.Decode(data);
        } else {
            Console.WriteLine($"# {path}: {data.Length} byte(s)");
        }

        if (LooksLikeText(data)) {
            Console.Write(Encoding.UTF8.GetString(data));
            if (data.Length > 0 && data[^1] != (byte)'\n') {
                Console.WriteLine();
            }
        } else {
            HexDump(data, maxBytes: 1024);
        }
        return 0;
    }

    static int Extract(string[] args) {
        if (args.Length < 3) {
            return Fail("usage: --scs-extract <archive.scs> <outputDir> [prefix]");
        }
        string outputDir = Path.GetFullPath(args[2]);
        string? prefix = args.Length > 3 && args[3].Length > 0 ? args[3] : null;
        using var archive = new ScsArchiveFs(RequiredArchive(args));
        Directory.CreateDirectory(outputDir);

        int files = 0;
        int deferred = 0;
        int failures = 0;
        long bytes = 0;
        foreach (var name in archive.EnumerateFiles("")) {
            if (prefix != null && !name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) {
                continue;
            }
            string target = Path.Combine(outputDir, name.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            try {
                using (var stream = archive.OpenRead(name))
                using (var file = File.Create(target)) {
                    stream.CopyTo(file);
                    bytes += stream.Length;
                }
                files++;
            } catch (NotSupportedException) when (archive.HashFsV2 != null && IsGDeflate(archive.HashFsV2, name)) {
                // HashFS v2 stores textures as GDeflate tile streams; the texture pipeline decodes them
                // to DDS. Keep the raw stream on disk (and the image metadata beside it) so a failed
                // decode can be retried without re-opening the archive.
                var payload = archive.HashFsV2.ReadPayload(archive.HashFsV2.HashPath(name));
                File.WriteAllBytes(target + ".gdeflate", payload.Raw);
                archive.HashFsV2.TryGetTextureInfo(archive.HashFsV2.HashPath(name), out var info);
                File.WriteAllText(target + ".gdeflate.txt",
                    $"width={info.Width}\nheight={info.Height}\nmips={info.MipMapCount}\n" +
                    $"cube={info.IsCube}\nformatFlags=0x{info.FormatFlags:x2}\nformatSelector={info.FormatSelector}\n" +
                    $"storedSize={payload.StoredSize}\nuncompressedSize={payload.UncompressedSize}\n");
                deferred++;
            } catch (Exception ex) {
                failures++;
                Console.WriteLine($"  extract error {name}: {ex.Message}");
            }
            if (files % 2000 == 0 && files > 0) {
                Console.WriteLine($"  ... {files} files / {bytes} bytes");
            }
        }

        Console.WriteLine($"extracted {files} file(s), {bytes} byte(s) to {outputDir}");
        if (deferred > 0) {
            Console.WriteLine($"deferred {deferred} GDeflate texture payload(s) as <name>.gdeflate (+ metadata sidecar)");
        }
        if (failures > 0) {
            Console.WriteLine($"failed {failures} entr(ies)");
        }
        return failures == 0 ? 0 : 1;
    }

    static bool IsGDeflate(HashFsV2Archive archive, string name) {
        return archive.TryResolve(name, out var entry) && entry.IsTexture &&
               entry.Compression == HashFsV2Archive.CompressionGDeflate;
    }

    static int Verify(string[] args) {
        using var archive = new ScsArchiveFs(RequiredArchive(args));
        string? extractedDir = args.Length > 2 ? Path.GetFullPath(args[2]) : null;

        var archiveFiles = new List<string>(archive.EnumerateFiles(""));
        var diskFiles = extractedDir != null ? EnumerateDiskFiles(extractedDir) : null;

        int missingOnDisk = 0;
        int mismatched = 0;
        int readErrors = 0;
        long bytes = 0;
        foreach (var name in archiveFiles) {
            byte[] data;
            try {
                using var stream = archive.OpenRead(name);
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                data = buffer.ToArray();
            } catch (Exception ex) {
                readErrors++;
                Console.WriteLine($"  read error {name}: {ex.Message}");
                continue;
            }
            bytes += data.Length;

            if (diskFiles == null) {
                continue;
            }

            if (!diskFiles.TryGetValue(name, out string? diskPath)) {
                missingOnDisk++;
                if (missingOnDisk <= 20) {
                    Console.WriteLine($"  missing on disk: {name}");
                }
                continue;
            }

            byte[] diskData = File.ReadAllBytes(diskPath);
            if (!data.AsSpan().SequenceEqual(diskData)) {
                mismatched++;
                if (mismatched <= 20) {
                    Console.WriteLine($"  content mismatch: {name} (archive {data.Length} B, disk {diskData.Length} B)");
                }
            }
        }

        Console.WriteLine($"archive files: {archiveFiles.Count}, bytes: {bytes}, read errors: {readErrors}");
        if (diskFiles != null) {
            int extraOnDisk = diskFiles.Keys.Count(name => !archiveFiles.Contains(name, StringComparer.Ordinal));
            Console.WriteLine(
                $"compared with {extractedDir}: missing on disk {missingOnDisk}, content mismatches {mismatched}, " +
                $"extra on disk {extraOnDisk}");
            if (extraOnDisk > 0) {
                foreach (var extra in diskFiles.Keys.Where(name => !archiveFiles.Contains(name, StringComparer.Ordinal)).Take(20)) {
                    Console.WriteLine($"  extra on disk: {extra}");
                }
            }
            return readErrors == 0 && missingOnDisk == 0 && mismatched == 0 && extraOnDisk == 0 ? 0 : 1;
        }

        return readErrors == 0 ? 0 : 1;
    }

    static Dictionary<string, string> EnumerateDiskFiles(string root) {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) {
            string relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            result[relative] = file;
        }
        return result;
    }

    static string RequiredArchive(string[] args) {
        if (args.Length < 2) {
            throw new ArgumentException("usage: --scs-* <archive.scs> ...");
        }
        if (!File.Exists(args[1])) {
            throw new FileNotFoundException($"archive not found: {args[1]}");
        }
        return args[1];
    }

    static bool LooksLikeText(byte[] data) {
        int limit = Math.Min(data.Length, 4096);
        if (limit == 0) {
            return true;
        }
        int printable = 0;
        for (int i = 0; i < limit; i++) {
            byte b = data[i];
            if (b == (byte)'\n' || b == (byte)'\r' || b == (byte)'\t' || (b >= 0x20 && b < 0x7F)) {
                printable++;
            }
        }
        return printable >= limit * 0.95;
    }

    static void HexDump(byte[] data, int maxBytes) {
        int count = Math.Min(data.Length, maxBytes);
        for (int i = 0; i < count; i += 16) {
            var line = new StringBuilder($"  {i:x8}  ");
            for (int j = 0; j < 16; j++) {
                int at = i + j;
                line.Append(at < count ? $"{data[at]:x2} " : "   ");
                if (j == 7) {
                    line.Append(' ');
                }
            }
            line.Append(" |");
            for (int j = 0; j < 16 && i + j < count; j++) {
                byte b = data[i + j];
                line.Append(b >= 0x20 && b < 0x7F ? (char)b : '.');
            }
            line.Append('|');
            Console.WriteLine(line.ToString());
        }
        if (data.Length > count) {
            Console.WriteLine($"  ... ({data.Length} bytes total)");
        }
    }

    static int Fail(string message) {
        Console.Error.WriteLine(message);
        return 1;
    }
}
