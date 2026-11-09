namespace BusDriver.Core.Vfs;

/// <summary>
/// Read-only view of another VFS with one leading path segment stripped. Used to mount mod archives
/// that were packed inside a wrapper folder (<c>mymod/def/...</c> → <c>def/...</c>), which is common
/// for ZIP mods distributed for the era SCS titles.
/// </summary>
internal sealed class PrefixedFs : IVirtualFileSystem {
    readonly IVirtualFileSystem _inner;
    readonly string _prefix; // normalized, ends with '/'

    public PrefixedFs(IVirtualFileSystem inner, string prefix) {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        string normalized = VfsPath.Normalize(prefix).TrimEnd('/');
        if (normalized.Length == 0) {
            throw new ArgumentException("A non-empty prefix is required.", nameof(prefix));
        }
        _prefix = normalized + "/";
    }

    public string Prefix => _prefix;

    public bool Exists(string gameRelativePath) =>
        _inner.Exists(_prefix + VfsPath.Normalize(gameRelativePath));

    public Stream OpenRead(string gameRelativePath) =>
        _inner.OpenRead(_prefix + VfsPath.Normalize(gameRelativePath));

    public IEnumerable<string> EnumerateFiles(string prefix, string searchPattern = "*") {
        string normalized = VfsPath.Normalize(prefix);
        foreach (string path in _inner.EnumerateFiles(_prefix + normalized, searchPattern)) {
            if (path.Length > _prefix.Length) {
                yield return path[_prefix.Length..];
            }
        }
    }
}
