using BusDriver.Core;
using BusDriver.Core.Vfs;

namespace BusDriver.Smoke;

/// <summary>
/// <c>--base-info [path]</c>: mounts game data exactly like <c>GamePaths.MountGameData</c> and reports
/// the winning layer stack, file totals per top-level directory and <c>ValidateBase</c>.
/// Useful to confirm that a legacy <c>base.scs</c> next to an incomplete <c>base/</c> is picked up.
/// </summary>
internal static class BaseMountCommands {
    public static int Run(string[] args) {
        string? path = args.Length > 1 ? args[1] : null;

        GamePaths.MountGameData(path);
        var mount = GameDataMount.Describe();

        Console.WriteLine($"base path : {mount.PhysicalBasePath}");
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
}
