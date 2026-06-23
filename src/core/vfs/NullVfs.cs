namespace BusDriver.Core.Vfs;

/// <summary>Placeholder before <see cref="GamePaths.MountGameData"/> runs.</summary>
public sealed class NullVfs : IVirtualFileSystem {
    public static NullVfs Instance { get; } = new();

    NullVfs() { }

    public bool Exists(string gameRelativePath) => false;

    public Stream OpenRead(string gameRelativePath) =>
        throw new FileNotFoundException($"VFS not mounted: {VfsPath.Normalize(gameRelativePath)}");

    public IEnumerable<string> EnumerateFiles(string prefix, string searchPattern = "*") =>
        Array.Empty<string>();
}
