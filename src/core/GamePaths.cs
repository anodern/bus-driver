using System;
using System.IO;

namespace BusDriver.Core;

/// <summary>Replaces Unity GamePaths.BasePath / G.DataPath for fs and game data.</summary>
public static class GamePaths {
    public static string BasePath {
        get => _basePath ?? ResolveBasePath();
        set => _basePath = Normalize(value);
    }

    public static string DataPath {
        get => _dataPath ??= Normalize(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "Bus Driver"));
        set => _dataPath = Normalize(value);
    }

    static string? _basePath;
    static string? _dataPath;

    public static string CombineBase(string relativePath) {
        if (string.IsNullOrEmpty(relativePath)) {
            return BasePath;
        }
        var p = relativePath.Replace('\\', '/');
        if (p.StartsWith('/')) {
            p = p[1..];
        }
        return Path.Combine(BasePath, p.Replace('/', Path.DirectorySeparatorChar));
    }

    public static bool ValidateBase(out string message) {
        if (!Directory.Exists(BasePath)) {
            message = $"Base path not found: {BasePath}";
            return false;
        }
        var prefabDef = CombineBase("def/world/prefab.def");
        if (!File.Exists(prefabDef)) {
            message = $"Missing prefab.def at {prefabDef}";
            return false;
        }
        message = $"OK: {BasePath}";
        return true;
    }

    static string ResolveBasePath() {
        var env = Environment.GetEnvironmentVariable("BUS_DRIVER_BASE");
        if (!string.IsNullOrWhiteSpace(env) && Directory.Exists(env)) {
            return _basePath = Normalize(env);
        }

        var candidates = new[] {
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "base")),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "base")),
            @"E:\Unity\Bus Driver Unity\base",
            Path.Combine(Environment.CurrentDirectory, "base"),
        };

        foreach (var c in candidates) {
            if (Directory.Exists(c)) {
                return _basePath = Normalize(c);
            }
        }

        return _basePath = Normalize(Path.Combine(AppContext.BaseDirectory, "base"));
    }

    static string Normalize(string path) => Path.GetFullPath(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
}
