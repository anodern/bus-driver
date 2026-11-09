namespace BusDriver.Core.Vfs;

/// <summary>
/// Read-only mount of an SCS <c>.scs</c> archive. Two container families are recognised from the
/// magic bytes, exactly like the official tooling:
/// <list type="bullet">
/// <item><description><b>ZIP</b> (<c>PK</c>) — pre-HashFS archives, still what most mods ship.</description></item>
/// <item><description><b>HashFS version 1</b> (<c>SCS#</c>, version 1, hash method <c>CITY</c>) — the
/// container used by Scania Truck Driving Simulator and pre-1.50 ETS2, read by
/// <see cref="HashFsV1Archive"/>. Version 2 (<c>SCS#</c> version 2, GDeflate) is not supported yet.</description></item>
/// </list>
/// </summary>
public sealed class ScsArchiveFs : IVirtualFileSystem, IDisposable {
    const string UnsupportedMessage =
        "Unsupported .scs container. Expected ZIP (\"PK\") or HashFS v1 (\"SCS#\" version 1 with CITY " +
        "hash). HashFS v2 archives must be extracted with scs_extractor for now.";

    readonly IVirtualFileSystem _inner;

    public string ArchivePath { get; }

    /// <summary><c>"zip"</c> or <c>"hashfs1"</c>, the detected container family.</summary>
    public string Container { get; }

    public ScsArchiveFs(string archivePath) {
        if (string.IsNullOrWhiteSpace(archivePath)) {
            throw new ArgumentException("Archive path is required.", nameof(archivePath));
        }

        ArchivePath = Path.GetFullPath(archivePath);
        if (!File.Exists(ArchivePath)) {
            throw new FileNotFoundException($"SCS archive not found: {ArchivePath}");
        }

        Span<byte> magic = stackalloc byte[4];
        using (var stream = new FileStream(ArchivePath, FileMode.Open, FileAccess.Read, FileShare.Read)) {
            if (stream.Length < 4) {
                throw new NotSupportedException($"{UnsupportedMessage} Archive: {ArchivePath}");
            }
            stream.ReadExactly(magic);
        }

        if (magic[0] == (byte)'P' && magic[1] == (byte)'K') {
            _inner = new ScsZipArchiveFs(ArchivePath);
            Container = "zip";
            return;
        }

        if (magic[0] == (byte)'S' && magic[1] == (byte)'C' && magic[2] == (byte)'S' && magic[3] == (byte)'#') {
            _inner = new HashFsV1Archive(ArchivePath);
            Container = "hashfs1";
            return;
        }

        throw new NotSupportedException($"{UnsupportedMessage} Archive: {ArchivePath}");
    }

    /// <summary>The HashFS reader when this archive is HashFS v1; otherwise null.</summary>
    public HashFsV1Archive? HashFs => _inner as HashFsV1Archive;

    /// <summary>The ZIP reader when this archive is a ZIP archive; otherwise null.</summary>
    public ScsZipArchiveFs? Zip => _inner as ScsZipArchiveFs;

    public bool Exists(string gameRelativePath) => _inner.Exists(gameRelativePath);

    public Stream OpenRead(string gameRelativePath) => _inner.OpenRead(gameRelativePath);

    public IEnumerable<string> EnumerateFiles(string prefix, string searchPattern = "*") =>
        _inner.EnumerateFiles(prefix, searchPattern);

    public void Dispose() => (_inner as IDisposable)?.Dispose();
}
