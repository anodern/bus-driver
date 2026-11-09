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

    /// <summary>Simple archive enumeration pattern: <c>*</c>, <c>*.ext</c> or an exact file name.</summary>
    public static bool MatchesSimplePattern(string fileName, string pattern) {
        if (pattern == "*") {
            return true;
        }
        if (pattern.StartsWith("*.", StringComparison.Ordinal)) {
            return fileName.EndsWith(pattern[1..], StringComparison.OrdinalIgnoreCase);
        }
        return string.Equals(fileName, pattern, StringComparison.OrdinalIgnoreCase);
    }
}
