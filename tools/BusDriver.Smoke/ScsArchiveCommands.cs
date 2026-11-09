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

        var files = new List<string>(archive.EnumerateFiles(""));
        long total = 0;
        int readErrors = 0;
        foreach (var name in files) {
            try {
                using var stream = archive.OpenRead(name);
                total += stream.Length;
            } catch (Exception ex) {
                readErrors++;
                Console.WriteLine($"  read error {name}: {ex.Message}");
            }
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
        if (path.StartsWith('#') && archive.HashFs != null && ulong.TryParse(path[1..], System.Globalization.NumberStyles.HexNumber, null, out ulong rawHash)) {
            // Entries with no directory listing entry (orphans / single-blob archives) are readable by hash.
            data = archive.HashFs.ReadEntry(rawHash);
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
            return Fail("usage: --scs-extract <archive.scs> <outputDir>");
        }
        string outputDir = Path.GetFullPath(args[2]);
        using var archive = new ScsArchiveFs(RequiredArchive(args));
        Directory.CreateDirectory(outputDir);

        int files = 0;
        long bytes = 0;
        foreach (var name in archive.EnumerateFiles("")) {
            string target = Path.Combine(outputDir, name.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using (var stream = archive.OpenRead(name))
            using (var file = File.Create(target)) {
                stream.CopyTo(file);
                bytes += stream.Length;
            }
            files++;
            if (files % 2000 == 0) {
                Console.WriteLine($"  ... {files} files / {bytes} bytes");
            }
        }

        Console.WriteLine($"extracted {files} file(s), {bytes} byte(s) to {outputDir}");
        return 0;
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
