namespace BusDriver.Core.Vfs;

public sealed class DirectoryFs : IVirtualFileSystem, IVfsSourceQuery {
    public string RootDirectory { get; }

    public DirectoryFs(string rootDirectory) {
        if (string.IsNullOrWhiteSpace(rootDirectory)) {
            throw new ArgumentException("Root directory is required.", nameof(rootDirectory));
        }
        RootDirectory = Path.GetFullPath(rootDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    }

    public bool Exists(string gameRelativePath) {
        var physical = VfsPath.ToPhysicalPath(RootDirectory, gameRelativePath);
        return File.Exists(physical);
    }

    public Stream OpenRead(string gameRelativePath) {
        var normalized = VfsPath.Normalize(gameRelativePath);
        var physical = VfsPath.ToPhysicalPath(RootDirectory, normalized);
        if (!File.Exists(physical)) {
            throw new FileNotFoundException($"File not found in directory VFS: {normalized}", physical);
        }
        return new FileStream(physical, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    /// <inheritdoc />
    public bool TryGetSource(string gameRelativePath, out VfsSourceInfo source) {
        var normalized = VfsPath.Normalize(gameRelativePath);
        if (!Exists(normalized)) {
            source = null!;
            return false;
        }
        source = new VfsSourceInfo {
            GamePath = normalized,
            LayerLabel = "dir: " + RootDirectory,
            Container = "dir",
            PhysicalPath = RootDirectory,
            Tracked = true,
        };
        return true;
    }

    public IEnumerable<string> EnumerateFiles(string prefix, string searchPattern = "*") {
        var normalizedPrefix = VfsPath.Normalize(prefix);
        var physicalDir = normalizedPrefix.Length == 0
            ? RootDirectory
            : VfsPath.ToPhysicalPath(RootDirectory, normalizedPrefix);

        if (!Directory.Exists(physicalDir)) {
            yield break;
        }

        foreach (var file in Directory.EnumerateFiles(physicalDir, searchPattern, SearchOption.AllDirectories)) {
            var relative = Path.GetRelativePath(RootDirectory, file).Replace('\\', '/');
            yield return relative;
        }
    }
}
