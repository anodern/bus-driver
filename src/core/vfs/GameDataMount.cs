namespace BusDriver.Core.Vfs;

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

    static MountResult BuildMount(string? baseOverride) {
        var layerDescriptions = new List<string>();
        var layers = new List<IVirtualFileSystem>();

        foreach (var modPath in DiscoverModArchives()) {
            layers.Add(new ScsArchiveFs(modPath));
            layerDescriptions.Add($"mod: {modPath}");
        }

        var baseCandidate = ResolveBaseCandidate(baseOverride);
        layers.Add(baseCandidate.Vfs);
        layerDescriptions.Add(baseCandidate.Description);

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
            PhysicalBasePath = baseCandidate.PhysicalPath,
            LayerDescriptions = layerDescriptions,
            ConfigDirectory = configDirectory,
        };
    }

    /// <summary>
    /// First existing project configuration directory: explicit override
    /// (<see cref="GamePaths.ConfigPathOverride"/>), <c>BUS_DRIVER_CONFIG</c>, then <c>./config</c>,
    /// the executable directory and its parent. Returns null when none exists (the game then runs on
    /// base data only).
    /// </summary>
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

    static (IVirtualFileSystem Vfs, string PhysicalPath, string Description) ResolveBaseCandidate(string? baseOverride) {
        foreach (var candidate in EnumerateBaseCandidates(baseOverride)) {
            if (Directory.Exists(candidate)) {
                return (new DirectoryFs(candidate), candidate, $"base dir: {candidate}");
            }
            if (File.Exists(candidate) && candidate.EndsWith(".scs", StringComparison.OrdinalIgnoreCase)) {
                return (new ScsArchiveFs(candidate), candidate, $"base scs: {candidate}");
            }
        }

        var fallback = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "base"));
        return (new DirectoryFs(fallback), fallback, $"base dir (fallback): {fallback}");
    }

    static IEnumerable<string> EnumerateBaseCandidates(string? baseOverride) {
        if (!string.IsNullOrWhiteSpace(baseOverride)) {
            yield return Path.GetFullPath(baseOverride.Trim());
            yield break;
        }

        var env = Environment.GetEnvironmentVariable("BUS_DRIVER_BASE");
        if (!string.IsNullOrWhiteSpace(env)) {
            yield return Path.GetFullPath(env.Trim());
        }

        yield return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "base"));
        yield return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "base"));
        yield return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "base"));
        yield return Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, "base"));
        yield return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "base.scs"));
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
}
