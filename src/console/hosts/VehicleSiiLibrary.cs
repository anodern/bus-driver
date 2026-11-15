using System;
using System.Collections.Generic;
using System.IO;
using BusDriver.Core;
using BusDriver.Core.Vfs;

namespace BusDriver.ConsoleHosts;

/// <summary>
/// Helpers for the drivable-vehicle SII library (<c>vehicle/driveable/*.sii</c>). Used by
/// <see cref="VehicleConsoleCommands"/> and by the dev scenes' <see cref="IVehicleConsoleHost"/>
/// implementations so path/name resolution is identical everywhere.
/// </summary>
public static class VehicleSiiLibrary {
    /// <summary>Game-relative directory holding the drivable vehicle units.</summary>
    public const string DriveablePrefix = "vehicle/driveable";

    const string SiiExtension = ".sii";

    /// <summary>
    /// Every <c>vehicle/driveable/*.sii</c> under the mounted game data, as sorted game-relative
    /// paths without duplicate layers. Empty when the VFS is not mounted (e.g. headless tests
    /// without game data).
    /// </summary>
    public static IReadOnlyList<string> ListDriveableSii() {
        var paths = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        try {
            foreach (string path in GamePaths.Vfs.EnumerateFiles(DriveablePrefix, "*" + SiiExtension)) {
                string normalized = NormalizePath(path);
                if (!normalized.EndsWith(SiiExtension, StringComparison.OrdinalIgnoreCase)) {
                    continue;
                }
                // Model folders ship localization placeholder files such as
                // "vehicle/driveable/<body>/!desc.sii". They are not vehicles; listing them produced
                // one bogus, unparsable row per body in both the window and `vehicle list`.
                string fileName = Path.GetFileName(normalized);
                if (fileName.StartsWith("!", StringComparison.Ordinal)) {
                    continue;
                }
                // ETS2 mounts its own legacy vehicle/driveable folder (truck placeholders). Those are
                // not drivable Bus Driver units; the ETS2 coaches this port can drive are listed by
                // Ets2CoachCatalog under the ets2: namespace instead.
                if (VfsSourceResolver.TryResolve(GamePaths.Vfs, normalized, out VfsSourceInfo source) &&
                    string.Equals(source.Category, "ets2", StringComparison.OrdinalIgnoreCase)) {
                    continue;
                }
                paths.Add(normalized);
            }
        } catch (Exception) {
            // A broken/absent VFS is reported by the command layer as "no vehicle", not as a crash.
        }
        return new List<string>(paths);
    }

    /// <summary>File name without the <c>.sii</c> extension (<c>vehicle/driveable/remark1.sii</c> → <c>remark1</c>).</summary>
    public static string Stem(string path) {
        if (string.IsNullOrWhiteSpace(path)) {
            return "";
        }
        string name = Path.GetFileName(NormalizePath(path));
        return name.EndsWith(SiiExtension, StringComparison.OrdinalIgnoreCase)
            ? name[..^SiiExtension.Length]
            : name;
    }

    /// <summary>
    /// Resolves a console argument (SII stem, game-relative path, or <c>/vehicle/driveable/x.sii</c>)
    /// to an existing game-relative SII path. Stems are matched case-insensitively against the
    /// library; paths are accepted as-is when the VFS has them.
    /// </summary>
    public static bool TryResolve(string argument, out string resolvedPath) {
        resolvedPath = "";
        if (string.IsNullOrWhiteSpace(argument)) {
            return false;
        }

        string candidate = NormalizePath(argument);
        if (candidate.Length == 0) {
            return false;
        }

        // Full or game-relative path.
        if (candidate.EndsWith(SiiExtension, StringComparison.OrdinalIgnoreCase)) {
            if (Exists(candidate)) {
                resolvedPath = candidate;
                return true;
            }
            if (!candidate.Contains('/') && Exists(DriveablePrefix + "/" + candidate)) {
                resolvedPath = DriveablePrefix + "/" + candidate;
                return true;
            }
            return false;
        }

        // Bare stem: match the library first, then probe the driveable folder.
        foreach (string path in ListDriveableSii()) {
            if (string.Equals(Stem(path), candidate, StringComparison.OrdinalIgnoreCase)) {
                resolvedPath = path;
                return true;
            }
        }

        string probe = DriveablePrefix + "/" + candidate + SiiExtension;
        if (Exists(probe)) {
            resolvedPath = probe;
            return true;
        }
        return false;
    }

    /// <summary>True when the path exists in the mounted game data.</summary>
    public static bool Exists(string path) {
        try {
            return GamePaths.Vfs.Exists(NormalizePath(path));
        } catch (Exception) {
            return false;
        }
    }

    /// <summary>Normalises a console/file path to the VFS spelling (no leading slash, forward slashes).</summary>
    public static string NormalizePath(string path) => GamePaths.NormalizeRelativePath(path);
}
