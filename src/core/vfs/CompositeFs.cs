namespace BusDriver.Core.Vfs;

/// <summary>
/// Layers are ordered highest-priority first (index 0 wins on <see cref="OpenRead"/>).
/// </summary>
public sealed class CompositeFs : IVirtualFileSystem {
    readonly IVirtualFileSystem[] _layers;

    public CompositeFs(IReadOnlyList<IVirtualFileSystem> layers) {
        if (layers == null || layers.Count == 0) {
            throw new ArgumentException("At least one VFS layer is required.", nameof(layers));
        }
        _layers = layers.ToArray();
    }

    public IReadOnlyList<IVirtualFileSystem> Layers => _layers;

    public bool Exists(string gameRelativePath) {
        var normalized = VfsPath.Normalize(gameRelativePath);
        foreach (var layer in _layers) {
            if (layer.Exists(normalized)) {
                return true;
            }
        }
        return false;
    }

    public Stream OpenRead(string gameRelativePath) {
        var normalized = VfsPath.Normalize(gameRelativePath);
        foreach (var layer in _layers) {
            if (layer.Exists(normalized)) {
                return layer.OpenRead(normalized);
            }
        }
        throw new FileNotFoundException($"File not found in composite VFS: {normalized}");
    }

    public IEnumerable<string> EnumerateFiles(string prefix, string searchPattern = "*") {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = _layers.Length - 1; i >= 0; i--) {
            foreach (var path in _layers[i].EnumerateFiles(prefix, searchPattern)) {
                seen.Add(path);
            }
        }
        return seen;
    }
}
