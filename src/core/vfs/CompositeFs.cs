namespace BusDriver.Core.Vfs;

/// <summary>
/// Layers are ordered highest-priority first (index 0 wins on <see cref="OpenRead"/>).
/// </summary>
public sealed class CompositeFs : IVirtualFileSystem, IVfsSourceQuery {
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

    public bool TryGetSource(string gameRelativePath, out VfsSourceInfo source) {
        var normalized = VfsPath.Normalize(gameRelativePath);
        for (int i = 0; i < _layers.Length; i++) {
            IVirtualFileSystem layer = _layers[i];
            bool exists;
            try {
                exists = layer.Exists(normalized);
            } catch (Exception) {
                exists = false;
            }
            if (!exists) {
                continue;
            }
            if (layer is IVfsSourceQuery query && query.TryGetSource(normalized, out VfsSourceInfo inner) &&
                inner != null) {
                source = new VfsSourceInfo {
                    GamePath = normalized,
                    LayerLabel = $"[{i}] {inner.LayerLabel}",
                    Container = inner.Container,
                    Category = inner.Category,
                    PhysicalPath = inner.PhysicalPath,
                    ModName = inner.ModName,
                    Tracked = true,
                };
                return true;
            }
            source = new VfsSourceInfo {
                GamePath = normalized,
                LayerLabel = $"[{i}] {layer.GetType().Name}",
                Container = "unknown",
                Tracked = true,
            };
            return true;
        }
        source = null!;
        return false;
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
