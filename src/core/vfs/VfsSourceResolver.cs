namespace BusDriver.Core.Vfs;

/// <summary>
/// Optional capability: report which physical layer/container serves a game-relative path.
/// Implemented by the VFS implementations that know their own backing store. It is deliberately
/// separate from <see cref="IVirtualFileSystem"/> so third-party/custom file systems keep compiling
/// and simply report "unknown source".
/// </summary>
public interface IVfsSourceQuery {
    /// <summary>
    /// True when <paramref name="gameRelativePath"/> exists in this layer and
    /// <paramref name="source"/> describes where it comes from. Labels may be generic when the layer
    /// has no mount description (for example a bare <c>DirectoryFs</c> used by a tool).
    /// </summary>
    bool TryGetSource(string gameRelativePath, out VfsSourceInfo source);
}

/// <summary>
/// Resolves the winning mount layer for a path exactly like <see cref="IVirtualFileSystem.OpenRead"/>
/// does (highest priority first), then turns the mount record into a readable source description.
///
/// <para>The mount table (<see cref="GamePaths.MountInfo"/>) stores the real layer objects and their
/// descriptions, so a mod/archive/config label is never guessed from the requested path. When no
/// mount table exists (tools, synthetic VFS, tests) the resolver falls back to the optional
/// <see cref="IVfsSourceQuery"/> capability and finally reports "tracked but unlabeled".</para>
/// </summary>
public static class VfsSourceResolver {
    /// <summary>
    /// Resolves the source of <paramref name="gameRelativePath"/> under
    /// <paramref name="vfs"/> (normally <see cref="GamePaths.Vfs"/>). Never throws: a denied/broken
    /// layer simply does not match.
    /// </summary>
    public static bool TryResolve(IVirtualFileSystem? vfs, string? gameRelativePath,
        out VfsSourceInfo source) {
        source = Unknown(gameRelativePath);
        string normalized = GamePaths.NormalizeRelativePath(gameRelativePath ?? "");
        if (normalized.Length == 0) {
            return false;
        }

        // The mount table is authoritative when it belongs to the queried composite VFS.
        MountResult? mount = GamePaths.MountInfo;
        if (mount != null && ReferenceEquals(mount.Vfs, vfs) && mount.Layers.Count > 0) {
            foreach (MountLayer layer in mount.Layers) {
                if (!SafeExists(layer.Vfs, normalized)) {
                    continue;
                }
                VfsSourceInfo? inner = null;
                if (layer.Vfs is IVfsSourceQuery layerQuery) {
                    try {
                        if (!layerQuery.TryGetSource(normalized, out inner)) {
                            inner = null;
                        }
                    } catch (Exception) {
                        inner = null;
                    }
                }
                source = DescribeLayer(layer.Description, normalized, layer.Vfs, inner);
                return true;
            }
        }

        if (vfs is IVfsSourceQuery query) {
            try {
                if (query.TryGetSource(normalized, out VfsSourceInfo queried) && queried != null) {
                    source = queried;
                    return true;
                }
            } catch (Exception) {
                // A layer that throws while probing is treated as "not the source".
            }
        }

        if (vfs != null && SafeExists(vfs, normalized)) {
            source = new VfsSourceInfo {
                GamePath = normalized,
                LayerLabel = vfs.GetType().Name,
                Container = "unknown",
                Category = "unknown",
                Tracked = true,
            };
            return true;
        }
        return false;
    }

    /// <summary>Classifies a mount description (the same strings printed by <c>--base-info</c>).</summary>
    public static VfsSourceInfo DescribeLayer(string description, string normalizedPath,
        IVirtualFileSystem layer, VfsSourceInfo? inner = null) {
        string d = description ?? "";
        string lower = d.ToLowerInvariant();
        string category = lower switch {
            _ when lower.StartsWith("mod dir:", StringComparison.Ordinal) ||
                   lower.StartsWith("mod archive:", StringComparison.Ordinal) => "mod",
            _ when lower.StartsWith("config dir:", StringComparison.Ordinal) => "config",
            _ when lower.StartsWith("ets2", StringComparison.Ordinal) => "ets2",
            _ when lower.StartsWith("base dir", StringComparison.Ordinal) ||
                   lower.StartsWith("base scs", StringComparison.Ordinal) ||
                   lower.StartsWith("def scs", StringComparison.Ordinal) => "base",
            _ => "unknown",
        };
        string container = inner?.Container ?? "unknown";
        if (container == "unknown") {
            if (lower.Contains("hashfs2", StringComparison.Ordinal)) {
                container = "hashfs2";
            } else if (lower.Contains("hashfs1", StringComparison.Ordinal)) {
                container = "hashfs1";
            } else if (lower.Contains("zip", StringComparison.Ordinal)) {
                container = "zip";
            } else if (lower.Contains("dir", StringComparison.Ordinal) ||
                       lower.Contains("directory", StringComparison.Ordinal)) {
                container = "dir";
            }
        }

        string modName = "";
        if (category == "mod") {
            int colon = d.IndexOf(':');
            if (colon >= 0 && colon + 1 < d.Length) {
                modName = d[(colon + 1)..].Trim();
            }
        }

        return new VfsSourceInfo {
            GamePath = normalizedPath,
            LayerLabel = d,
            Container = container,
            Category = category,
            PhysicalPath = inner?.PhysicalPath,
            ModName = modName,
            Tracked = true,
        };
    }

    static VfsSourceInfo Unknown(string? path) => new() {
        GamePath = GamePaths.NormalizeRelativePath(path ?? ""),
        LayerLabel = "",
        Container = "unknown",
        Category = "unknown",
        Tracked = false,
    };

    static bool SafeExists(IVirtualFileSystem vfs, string normalizedPath) {
        try {
            return vfs.Exists(normalizedPath);
        } catch (Exception) {
            return false;
        }
    }
}
