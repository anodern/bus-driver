using System.IO.Compression;

namespace BusDriver.Core.Vfs;

/// <summary>
/// Read-only ZIP-backed <c>.scs</c> mount: the pre-HashFS container that mods still use.
/// </summary>
/// <remarks>
/// Created through <see cref="ScsArchiveFs"/>, which sniffs the container family first.
/// </remarks>
public sealed class ScsZipArchiveFs : IVirtualFileSystem, System.IDisposable {
    readonly FileStream _fileStream;
    readonly ZipArchive _archive;
    readonly Dictionary<string, ZipArchiveEntry> _entries;

    public string ArchivePath { get; }

    public ScsZipArchiveFs(string archivePath) {
        ArchivePath = Path.GetFullPath(archivePath);
        _fileStream = new FileStream(ArchivePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        _archive = new ZipArchive(_fileStream, ZipArchiveMode.Read, leaveOpen: true);
        _entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in _archive.Entries) {
            if (string.IsNullOrEmpty(entry.Name)) {
                continue;
            }
            _entries[VfsPath.Normalize(entry.FullName)] = entry;
        }
    }

    public bool Exists(string gameRelativePath) =>
        _entries.ContainsKey(VfsPath.Normalize(gameRelativePath));

    public Stream OpenRead(string gameRelativePath) {
        var normalized = VfsPath.Normalize(gameRelativePath);
        if (!_entries.TryGetValue(normalized, out ZipArchiveEntry? entry)) {
            throw new FileNotFoundException($"File not found in SCS archive: {normalized}", ArchivePath);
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
            if (pattern != null && !VfsPath.MatchesSimplePattern(Path.GetFileName(path), pattern)) {
                continue;
            }
            yield return path;
        }
    }

    public void Dispose() {
        _archive.Dispose();
        _fileStream.Dispose();
    }
}
