using System.IO.Compression;

namespace BusDriver.Core.Vfs;

/// <summary>
/// Read-only ZIP-based .scs archive mount. HashFS archives are not supported in Phase 0.
/// </summary>
public sealed class ScsArchiveFs : IVirtualFileSystem, IDisposable {
    const string HashFsMessage =
        "HashFS .scs format is not supported yet (Phase 5). " +
        "Extract with scs_extractor into a base/ directory instead.";

    readonly string _archivePath;
    readonly FileStream _fileStream;
    readonly ZipArchive _archive;
    readonly Dictionary<string, ZipArchiveEntry> _entries;

    public string ArchivePath => _archivePath;

    public ScsArchiveFs(string archivePath) {
        if (string.IsNullOrWhiteSpace(archivePath)) {
            throw new ArgumentException("Archive path is required.", nameof(archivePath));
        }

        _archivePath = Path.GetFullPath(archivePath);
        if (!File.Exists(_archivePath)) {
            throw new FileNotFoundException($"SCS archive not found: {_archivePath}");
        }

        if (!IsZipArchive(_archivePath)) {
            throw new NotSupportedException(HashFsMessage);
        }

        _fileStream = new FileStream(_archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        _archive = new ZipArchive(_fileStream, ZipArchiveMode.Read, leaveOpen: true);
        _entries = BuildEntryIndex(_archive);
    }

    public bool Exists(string gameRelativePath) {
        var normalized = VfsPath.Normalize(gameRelativePath);
        return _entries.ContainsKey(normalized);
    }

    public Stream OpenRead(string gameRelativePath) {
        var normalized = VfsPath.Normalize(gameRelativePath);
        if (!_entries.TryGetValue(normalized, out ZipArchiveEntry? entry)) {
            throw new FileNotFoundException($"File not found in SCS archive: {normalized}", _archivePath);
        }

        var source = entry.Open();
        var copy = new MemoryStream((int)Math.Min(entry.Length, int.MaxValue));
        source.CopyTo(copy);
        source.Dispose();
        copy.Position = 0;
        return copy;
    }

    public IEnumerable<string> EnumerateFiles(string prefix, string searchPattern = "*") {
        var normalizedPrefix = VfsPath.Normalize(prefix);
        var hasPrefix = normalizedPrefix.Length > 0;
        var pattern = searchPattern == "*" ? null : searchPattern;

        foreach (var path in _entries.Keys) {
            if (hasPrefix && !path.StartsWith(normalizedPrefix, StringComparison.OrdinalIgnoreCase)) {
                continue;
            }
            if (pattern != null) {
                var fileName = Path.GetFileName(path);
                if (!MatchesSimplePattern(fileName, pattern)) {
                    continue;
                }
            }
            yield return path;
        }
    }

    public void Dispose() {
        _archive.Dispose();
        _fileStream.Dispose();
    }

    static bool IsZipArchive(string path) {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length < 4) {
            return false;
        }
        Span<byte> header = stackalloc byte[4];
        stream.ReadExactly(header);
        return header[0] == 0x50 && header[1] == 0x4B && header[2] == 0x03 && header[3] == 0x04;
    }

    static Dictionary<string, ZipArchiveEntry> BuildEntryIndex(ZipArchive archive) {
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries) {
            if (string.IsNullOrEmpty(entry.Name)) {
                continue;
            }
            var normalized = VfsPath.Normalize(entry.FullName);
            entries[normalized] = entry;
        }
        return entries;
    }

    static bool MatchesSimplePattern(string fileName, string pattern) {
        if (pattern == "*") {
            return true;
        }
        if (pattern.StartsWith("*.", StringComparison.Ordinal)) {
            return fileName.EndsWith(pattern[1..], StringComparison.OrdinalIgnoreCase);
        }
        return string.Equals(fileName, pattern, StringComparison.OrdinalIgnoreCase);
    }
}
