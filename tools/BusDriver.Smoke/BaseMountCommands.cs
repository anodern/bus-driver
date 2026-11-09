using BusDriver.Core;
using BusDriver.Core.Vfs;

namespace BusDriver.Smoke;

/// <summary>
/// <c>--base-info [path]</c>: mounts game data exactly like <c>GamePaths.MountGameData</c> and reports
/// the winning layer stack (mods, base directory/archive, config), file totals per top-level directory
/// and <c>ValidateBase</c>. Useful to confirm that mods and a legacy <c>base.scs</c> next to an
/// incomplete <c>base/</c> are picked up.
/// <para>
/// <c>--mods-info [modsDir]</c>: only scans mod discovery (no mounting) and prints the deterministic
/// load order with container kinds plus diagnostics.
/// </para>
/// </summary>
internal static class BaseMountCommands {
    public static int Run(string[] args) {
        string? path = args.Length > 1 ? args[1] : null;

        GamePaths.MountGameData(path);
        var mount = GameDataMount.Describe();

        Console.WriteLine($"base path : {mount.PhysicalBasePath}");
        PrintMods(mount.Mods);
        Console.WriteLine("layers    :");
        foreach (string description in mount.LayerDescriptions) {
            Console.WriteLine($"  - {description}");
        }
        foreach (string warning in mount.Warnings) {
            Console.WriteLine($"  ! {warning}");
        }

        var totals = new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int files = 0;
        foreach (string file in mount.Vfs.EnumerateFiles("")) {
            files++;
            int slash = file.IndexOf('/');
            string top = slash > 0 ? file[..slash] : "<root>";
            totals[top] = totals.GetValueOrDefault(top) + 1;
        }

        Console.WriteLine($"files     : {files}");
        foreach (var (top, count) in totals) {
            Console.WriteLine($"  {top,-12} {count}");
        }

        bool valid = GamePaths.ValidateBase(out string message);
        Console.WriteLine($"validate  : {(valid ? "OK" : "FAIL")} — {message}");
        return valid ? 0 : 1;
    }

    public static int RunModsInfo(string[] args) {
        string? modsOverride = args.Length > 1 ? args[1] : null;
        ModScan scan = GameDataMount.EnumerateMods(modsOverride);

        Console.WriteLine($"mods      : {scan.Mods.Count} (highest priority first)");
        PrintMods(scan.Mods);
        foreach (string warning in scan.Warnings) {
            Console.WriteLine($"  ! {warning}");
        }
        return 0;
    }

    static void PrintMods(IReadOnlyList<ModLocation> mods) {
        if (mods.Count == 0) {
            Console.WriteLine("  (none)");
            return;
        }
        foreach (ModLocation mod in mods) {
            string kind = mod.Kind == ModKind.Directory ? "dir" : "archive";
            Console.WriteLine($"  - [{kind}] {mod.Path}");
        }
    }
}
