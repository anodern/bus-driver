using System;
using System.Collections.Generic;
using BusDriver.Core.Vfs;

namespace BusDriver.Core.fs;

/// <summary>
/// Catalog of drivable ETS2 coach bodies (<c>def/vehicle/bus_desktop/*.sii</c>, shipped by the Coaches
/// DLC — <c>man_lions_24</c>, <c>scania_touring_23</c>, <c>volvo_9700_23</c> in the retail DLC).
///
/// <para>Bus Driver's own drivable units live under <c>vehicle/driveable/*.sii</c> and are spawned by
/// <c>VehicleLoader</c>; ETS2 bodies are composed by <c>Ets2CoachDriveRig</c> instead, so the console
/// needs a stable way to tell the two families apart. Every catalog entry is written as
/// <c>ets2:def/vehicle/bus_desktop/man_lions_24.sii</c> — the <c>ets2:</c> prefix never occurs in
/// game data, so it cannot shadow a real SII path.</para>
///
/// <para>Engine-independent: the caller passes the mount it wants listed (normally
/// <c>GamePaths.Vfs</c>), and a null/empty VFS simply yields no entries. Nothing here throws: a VFS
/// that fails while enumerating (truncated archive, denied directory) is reported as an empty list,
/// exactly like <c>VehicleSiiLibrary.ListDriveableSii</c>.</para>
/// </summary>
public static class Ets2CoachCatalog {
    /// <summary>Console/VFS-agnostic marker for an ETS2 coach definition (<c>ets2:...</c>).</summary>
    public const string EntryPrefix = "ets2:";

    /// <summary>Game-relative folder holding the coach vehicle definitions in ETS2 1.50+.</summary>
    public const string DefinitionFolder = "def/vehicle/bus_desktop";

    /// <summary>Enumerate pattern for the definitions.</summary>
    public const string DefinitionPattern = "*.sii";

    const string SiiExtension = ".sii";

    /// <summary>
    /// Every <c>def/vehicle/bus_desktop/*.sii</c> of the mounted data as sorted <c>ets2:&lt;path&gt;</c>
    /// entries (case-insensitive, one per definition). Empty when ETS2/Coaches DLC are not mounted.
    /// Only direct children are listed: the folder holds one file per coach body.
    /// </summary>
    public static IReadOnlyList<string> List(IVirtualFileSystem? vfs) {
        var entries = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        if (vfs == null) {
            return Array.Empty<string>();
        }

        try {
            foreach (string path in vfs.EnumerateFiles(DefinitionFolder, DefinitionPattern)) {
                string normalized = GamePaths.NormalizeRelativePath(path);
                if (!TryGetDefinitionName(normalized, out _)) {
                    continue;
                }
                entries.Add(EntryPrefix + normalized);
            }
        } catch (Exception) {
            // A broken/absent VFS is reported as "no ETS2 coach" by the console layer, not as a crash.
        }

        return new List<string>(entries);
    }

    /// <summary>True when <paramref name="path"/> is an <c>ets2:...</c> catalog entry.</summary>
    public static bool IsEntry(string? path) =>
        path != null && path.TrimStart().StartsWith(EntryPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Game-relative definition path of an entry (<c>ets2:def/.../x.sii</c> → <c>def/.../x.sii</c>).</summary>
    public static string DefinitionPath(string entryPath) {
        string path = IsEntry(entryPath) ? entryPath.TrimStart()[EntryPrefix.Length..] : entryPath ?? "";
        return GamePaths.NormalizeRelativePath(path);
    }

    /// <summary>File name without directory/extension of an entry (<c>ets2:def/.../man_lions_24.sii</c> → <c>man_lions_24</c>).</summary>
    public static string EntryStem(string entryPath) {
        string path = DefinitionPath(entryPath);
        if (path.Length == 0) {
            return "";
        }
        int slash = path.LastIndexOf('/');
        string name = slash >= 0 ? path[(slash + 1)..] : path;
        return name.EndsWith(SiiExtension, StringComparison.OrdinalIgnoreCase)
            ? name[..^SiiExtension.Length]
            : name;
    }

    /// <summary>
    /// Resolves a console argument to a catalog entry. Accepted spellings:
    /// <list type="bullet">
    /// <item><c>ets2:man_lions_24</c> / <c>ets2:man_lions_24.sii</c> (stem under the coach folder),</item>
    /// <item><c>ets2:def/vehicle/bus_desktop/man_lions_24.sii</c> or the same path with a leading slash,</item>
    /// <item>the bare stem (<c>man_lions_24</c>) or bare definition path — callers try Bus Driver's
    ///       <c>vehicle/driveable/*.sii</c> library first, so a base unit of the same name wins.</item>
    /// </list>
    /// Definitions outside <see cref="DefinitionFolder"/> are rejected, so a stray truck/trailer def
    /// cannot be fed to the coach rig by accident.
    /// </summary>
    public static bool TryResolve(IVirtualFileSystem? vfs, string? argument, out string entryPath) {
        entryPath = "";
        if (vfs == null || string.IsNullOrWhiteSpace(argument)) {
            return false;
        }

        string text = argument.Trim();
        string candidate = GamePaths.NormalizeRelativePath(
            IsEntry(text) ? text[EntryPrefix.Length..] : text);
        if (candidate.Length == 0) {
            return false;
        }

        // Full game-relative definition path (with or without the ets2: marker).
        if (candidate.EndsWith(SiiExtension, StringComparison.OrdinalIgnoreCase)) {
            if (candidate.Contains('/')) {
                if (!TryGetDefinitionName(candidate, out _) || !Exists(vfs, candidate)) {
                    return false;
                }
                entryPath = EntryPrefix + candidate;
                return true;
            }

            // A bare file name is the same as its stem.
            candidate = candidate[..^SiiExtension.Length];
        }

        if (candidate.Contains('/')) {
            return false;
        }

        // Bare stem: only stems the catalog actually lists (case-insensitive), and return the canonical
        // spelling so the active-vehicle marker matches the listing byte for byte.
        foreach (string entry in List(vfs)) {
            if (string.Equals(EntryStem(entry), candidate, StringComparison.OrdinalIgnoreCase)) {
                entryPath = entry;
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Validates a game-relative path as a coach definition: direct child of
    /// <see cref="DefinitionFolder"/> with the <c>.sii</c> extension. Returns the file stem.
    /// </summary>
    static bool TryGetDefinitionName(string normalizedPath, out string stem) {
        stem = "";
        if (string.IsNullOrEmpty(normalizedPath) ||
            !normalizedPath.StartsWith(DefinitionFolder + "/", StringComparison.OrdinalIgnoreCase) ||
            !normalizedPath.EndsWith(SiiExtension, StringComparison.OrdinalIgnoreCase)) {
            return false;
        }

        string name = normalizedPath[(DefinitionFolder.Length + 1)..];
        if (name.Length == 0 || name.Contains('/')) {
            return false;
        }

        stem = name[..^SiiExtension.Length];
        return stem.Length > 0;
    }

    static bool Exists(IVirtualFileSystem vfs, string path) {
        try {
            return vfs.Exists(path);
        } catch (Exception) {
            return false;
        }
    }
}
