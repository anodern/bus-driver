namespace BusDriver.Core.Vfs;

/// <summary>
/// Top-level directory names that identify an SCS game data root (the directories a
/// <c>base/</c> tree or a <c>.scs</c> archive is laid out under).
/// </summary>
/// <remarks>
/// Shared by the HashFS v1 name-recovery walk (subtree archives such as <c>locale.scs</c> or older
/// mod archives whose root listing is missing/empty) and by the mod mount, which recognises a mod
/// directory / ZIP wrapper folder by looking for one of these children.
/// </remarks>
public static class ScsDataRoots {
    static readonly string[] Roots = {
        "def", "material", "model", "vehicle", "map", "ui", "sound", "automat", "locale", "base",
        "system", "unit", "video", "effect", "font", "matlib", "prefab", "uilab", "script",
    };

    static readonly HashSet<string> RootSet = new(Roots, StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<string> KnownTopLevelRoots => Roots;

    public static bool IsKnownTopLevelRoot(string name) => RootSet.Contains(name);

    /// <summary>True when <paramref name="directory"/> contains at least one known data root folder.</summary>
    public static bool ContainsKnownRoot(string directory) {
        foreach (string root in Roots) {
            if (Directory.Exists(Path.Combine(directory, root))) {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// True when <paramref name="directory"/> contains data root folders other than <c>base/</c>.
    /// Used to tell an extracted data tree apart from a game install root that merely contains
    /// <c>base/</c> (and possibly <c>base.scs</c>).
    /// </summary>
    public static bool ContainsKnownRootExceptBase(string directory) {
        foreach (string root in Roots) {
            if (root.Equals("base", StringComparison.OrdinalIgnoreCase)) {
                continue;
            }
            if (Directory.Exists(Path.Combine(directory, root))) {
                return true;
            }
        }
        return false;
    }
}
