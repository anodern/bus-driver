namespace BusDriver.Core.Vfs;

internal static class VfsPath {
    public static string Normalize(string gameRelativePath) =>
        GamePaths.NormalizeRelativePath(gameRelativePath);

    public static string ToPhysicalPath(string rootDirectory, string gameRelativePath) {
        var normalized = Normalize(gameRelativePath);
        if (normalized.Length == 0) {
            return rootDirectory;
        }
        return Path.Combine(rootDirectory, normalized.Replace('/', Path.DirectorySeparatorChar));
    }
}
