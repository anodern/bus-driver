namespace BusDriver.Core.Vfs;

/// <summary>
/// Builds the composite game-data VFS. Layers are ordered highest-priority first:
/// <list type="number">
///   <item><c>mods/*.scs</c> archives (ZIP or HashFS v1)</item>
///   <item>base directory (<c>base/</c>) — extracted or patched files</item>
///   <item>base archive (<c>base.scs</c>) — legacy ZIP (Bus Driver 2007) or HashFS v1 (later SCS titles)</item>
///   <item>the project <c>config/</c> overlay</item>
/// </list>
/// The legacy Bus Driver install ships an <b>incomplete</b> <c>base/</c> next to its <c>base.scs</c>;
/// both are mounted so files missing from the extracted tree still resolve from the archive, while
/// loose/patched files on disk keep winning over archived copies.
/// </summary>
public static class GameDataMount {
    static MountResult? _lastResult;

    public static MountResult Resolve(string? baseOverride = null) {
        _lastResult = BuildMount(baseOverride);
        return _lastResult;
    }

    public static MountResult Describe() {
        if (_lastResult == null) {
            return Resolve();
        }
        return _lastResult;
    }

    /// <summary>
    /// Base data locations in priority order. Each location is a (directory, archive) pair —
    /// <c>base/</c> plus <c>base.scs</c> from one install root, an extracted base directory plus its
    /// sibling <c>&lt;dir&gt;.scs</c>, or just one of the two. Only the first location that has data is mounted.
    /// </summary>
    public static IEnumerable<(string? Directory, string? Archive)> EnumerateBaseLocations(string? baseOverride = null) {
        if (!string.IsNullOrWhiteSpace(baseOverride)) {
            foreach (var location in InterpretPath(Path.GetFullPath(baseOverride.Trim()))) {
                yield return location;
            }
            yield break;
        }

        string? env = Environment.GetEnvironmentVariable("BUS_DRIVER_BASE");
        if (!string.IsNullOrWhiteSpace(env)) {
            foreach (var location in InterpretPath(Path.GetFullPath(env.Trim()))) {
                yield return location;
            }
            yield break;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in DiscoveryRoots()) {
            if (!seen.Add(Path.GetFullPath(root))) {
                continue;
            }

            string directory = Path.GetFullPath(Path.Combine(root, "base"));
            string archive = Path.GetFullPath(Path.Combine(root, "base.scs"));
            bool hasDirectory = Directory.Exists(directory);
            bool hasArchive = File.Exists(archive);
            if (hasDirectory || hasArchive) {
                yield return (hasDirectory ? directory : null, hasArchive ? archive : null);
            }
        }
    }

    static MountResult BuildMount(string? baseOverride) {
        var layers = new List<IVirtualFileSystem>();
        var layerDescriptions = new List<string>();
        var warnings = new List<string>();

        foreach (var modPath in DiscoverModArchives()) {
            if (TryOpenArchive(modPath, out IVirtualFileSystem? modArchive, out string? error)) {
                layers.Add(modArchive!);
                layerDescriptions.Add($"mod: {modPath}");
            } else {
                warnings.Add($"mod archive ignored ({error}): {modPath}");
            }
        }

        var baseLayers = ResolveBaseLayers(baseOverride, warnings);
        foreach (var baseLayer in baseLayers) {
            layers.Add(baseLayer.Vfs);
            layerDescriptions.Add(baseLayer.Description);
        }

        string physicalBasePath;
        if (baseLayers.Count > 0) {
            physicalBasePath = baseLayers[0].PhysicalPath;
        } else {
            physicalBasePath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "base"));
            layers.Add(new DirectoryFs(physicalBasePath));
            layerDescriptions.Add($"base dir (fallback): {physicalBasePath}");
        }

        // Project configuration overlay (additive data only): mounted as the LOWEST-priority layer so
        // game data/mods always win on path collisions. It carries the data-driven powertrain profile
        // catalog and optional vehicle-definition overlays; it never replaces base resources.
        string? configDirectory = DiscoverConfigDirectory();
        if (configDirectory != null) {
            layers.Add(new DirectoryFs(configDirectory));
            layerDescriptions.Add($"config dir: {configDirectory}");
        }

        var composite = layers.Count == 1 ? layers[0] : new CompositeFs(layers);
        return new MountResult {
            Vfs = composite,
            PhysicalBasePath = physicalBasePath,
            LayerDescriptions = layerDescriptions,
            ConfigDirectory = configDirectory,
            Warnings = warnings,
        };
    }

    static List<BaseLayer> ResolveBaseLayers(string? baseOverride, List<string> warnings) {
        var result = new List<BaseLayer>();

        foreach (var (directory, archive) in EnumerateBaseLocations(baseOverride)) {
            bool added = false;

            if (directory != null && Directory.Exists(directory)) {
                result.Add(new BaseLayer(new DirectoryFs(directory), directory, $"base dir: {directory}"));
                added = true;
            }

            if (archive != null && File.Exists(archive)) {
                if (TryOpenArchive(archive, out IVirtualFileSystem? archiveVfs, out string? error)) {
                    string container = archiveVfs is ScsArchiveFs scs ? scs.Container : "archive";
                    result.Add(new BaseLayer(archiveVfs!, archive, $"base scs ({container}): {archive}"));
                    added = true;
                } else {
                    warnings.Add($"base archive ignored ({error}): {archive}");
                }
            }

            if (added) {
                return result;
            }
        }

        return result;
    }

    /// <summary>
    /// Interprets an explicit override/environment path as one location:
    /// an <c>.scs</c> file, an install root that contains <c>base/</c> and/or <c>base.scs</c>,
    /// or an extracted base directory (then <c>&lt;dir&gt;.scs</c> next to it is the fallback archive).
    /// </summary>
    static IEnumerable<(string? Directory, string? Archive)> InterpretPath(string path) {
        if (File.Exists(path) && path.EndsWith(".scs", StringComparison.OrdinalIgnoreCase)) {
            yield return (null, path);
            yield break;
        }

        if (Directory.Exists(path)) {
            string nestedDirectory = Path.Combine(path, "base");
            string nestedArchive = Path.Combine(path, "base.scs");
            bool hasNestedDirectory = Directory.Exists(nestedDirectory);
            bool hasNestedArchive = File.Exists(nestedArchive);

            if ((hasNestedDirectory || hasNestedArchive) && !LooksLikeBaseDataDirectory(path)) {
                yield return (hasNestedDirectory ? nestedDirectory : null,
                              hasNestedArchive ? nestedArchive : null);
                yield break;
            }

            string siblingArchive = path + ".scs";
            yield return (path, File.Exists(siblingArchive) ? siblingArchive : null);
            yield break;
        }

        // Missing path: keep the pre-existing behaviour (a DirectoryFs that simply answers nothing).
        yield return (path, null);
    }

    static bool LooksLikeBaseDataDirectory(string directory) {
        return Directory.Exists(Path.Combine(directory, "def")) ||
               Directory.Exists(Path.Combine(directory, "model")) ||
               Directory.Exists(Path.Combine(directory, "automat")) ||
               Directory.Exists(Path.Combine(directory, "material"));
    }

    static IEnumerable<string> DiscoveryRoots() {
        yield return AppContext.BaseDirectory;
        yield return Path.Combine(AppContext.BaseDirectory, "..");
        yield return Path.Combine(AppContext.BaseDirectory, "..", "..");
        yield return Environment.CurrentDirectory;
    }

    static bool TryOpenArchive(string archivePath, out IVirtualFileSystem? vfs, out string? error) {
        try {
            vfs = new ScsArchiveFs(archivePath);
            error = null;
            return true;
        } catch (Exception exception) when (exception is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException) {
            vfs = null;
            error = $"{exception.GetType().Name}: {exception.Message}";
            return false;
        }
    }

    static string? DiscoverConfigDirectory() {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(GamePaths.ConfigPathOverride)) {
            candidates.Add(GamePaths.ConfigPathOverride.Trim());
        }

        var env = Environment.GetEnvironmentVariable("BUS_DRIVER_CONFIG");
        if (!string.IsNullOrWhiteSpace(env)) {
            candidates.Add(env.Trim());
        }

        candidates.Add(Path.Combine(Environment.CurrentDirectory, "config"));
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "config"));
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "..", "config"));

        foreach (var candidate in candidates) {
            if (string.IsNullOrWhiteSpace(candidate)) {
                continue;
            }

            try {
                string full = Path.GetFullPath(candidate);
                if (Directory.Exists(full)) {
                    return full;
                }
            } catch (Exception) {
                // Invalid path (bad characters etc.) is not fatal: try the next candidate.
            }
        }

        return null;
    }

    static IEnumerable<string> DiscoverModArchives() {
        var modsDirs = new[] {
            Path.Combine(AppContext.BaseDirectory, "mods"),
            Path.Combine(AppContext.BaseDirectory, "..", "mods"),
            Path.Combine(Environment.CurrentDirectory, "mods"),
        };

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var modFiles = new List<string>();

        foreach (var modsDir in modsDirs) {
            var fullModsDir = Path.GetFullPath(modsDir);
            if (!Directory.Exists(fullModsDir) || !seen.Add(fullModsDir)) {
                continue;
            }

            modFiles.AddRange(Directory.GetFiles(fullModsDir, "*.scs"));
        }

        modFiles.Sort(StringComparer.OrdinalIgnoreCase);
        modFiles.Reverse();
        return modFiles;
    }

    readonly record struct BaseLayer(IVirtualFileSystem Vfs, string PhysicalPath, string Description);
}
