namespace BusDriver.Core.Vfs;

/// <summary>
/// Read-only mount of an SCS <c>.scs</c> archive. Three container families are recognised from the
/// header, exactly like the official tooling:
/// <list type="bullet">
/// <item><description><b>ZIP</b> (<c>PK</c>) — pre-HashFS archives, still what most mods ship.</description></item>
/// <item><description><b>HashFS version 1</b> (<c>SCS#</c>, version 1, hash method <c>CITY</c>) — the
/// container used by Scania Truck Driving Simulator and pre-1.50 ETS2, read by
/// <see cref="HashFsV1Archive"/>.</description></item>
/// <item><description><b>HashFS version 2</b> (<c>SCS#</c>, version 2) — Euro Truck Simulator 2 /
/// American Truck Simulator 1.50+ (including the ETS2 coach DLC), read by
/// <see cref="HashFsV2Archive"/>. Texture payloads use GDeflate tiles and are decoded by the
/// texture pipeline (<c>TobjTexture</c>) rather than by a plain file read.</description></item>
/// </list>
/// </summary>
public sealed class ScsArchiveFs : IVirtualFileSystem, IVfsSourceQuery, IDisposable {
    const string UnsupportedMessage =
        "Unsupported .scs container. Expected ZIP (\"PK\") or HashFS (\"SCS#\" with CITY hash, " +
        "version 1 or 2).";

    readonly IVirtualFileSystem _inner;

    public string ArchivePath { get; }

    /// <summary><c>"zip"</c>, <c>"hashfs1"</c> or <c>"hashfs2"</c>: the detected container family.</summary>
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
        ushort version = 0;
        using (var stream = new FileStream(ArchivePath, FileMode.Open, FileAccess.Read, FileShare.Read)) {
            if (stream.Length < 4) {
                throw new NotSupportedException($"{UnsupportedMessage} Archive: {ArchivePath}");
            }
            stream.ReadExactly(magic);
            if (magic[0] == (byte)'S' && magic[1] == (byte)'C' && magic[2] == (byte)'S' && magic[3] == (byte)'#') {
                if (stream.Length < 6) {
                    throw new NotSupportedException($"{UnsupportedMessage} Archive: {ArchivePath}");
                }
                Span<byte> versionBytes = stackalloc byte[2];
                stream.ReadExactly(versionBytes);
                version = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(versionBytes);
            }
        }

        if (magic[0] == (byte)'P' && magic[1] == (byte)'K') {
            _inner = new ScsZipArchiveFs(ArchivePath);
            Container = "zip";
            return;
        }

        if (magic[0] == (byte)'S' && magic[1] == (byte)'C' && magic[2] == (byte)'S' && magic[3] == (byte)'#') {
            switch (version) {
                case 1:
                    _inner = new HashFsV1Archive(ArchivePath);
                    Container = "hashfs1";
                    return;
                case 2:
                    _inner = new HashFsV2Archive(ArchivePath);
                    Container = "hashfs2";
                    return;
                default:
                    throw new NotSupportedException(
                        $"{UnsupportedMessage} Found HashFS version {version}: {ArchivePath}");
            }
        }

        throw new NotSupportedException($"{UnsupportedMessage} Archive: {ArchivePath}");
    }

    /// <summary>The HashFS v1 reader when this archive is HashFS v1; otherwise null.</summary>
    public HashFsV1Archive? HashFs => _inner as HashFsV1Archive;

    /// <summary>The HashFS v2 reader when this archive is HashFS v2; otherwise null.</summary>
    public HashFsV2Archive? HashFsV2 => _inner as HashFsV2Archive;

    /// <summary>The ZIP reader when this archive is a ZIP archive; otherwise null.</summary>
    public ScsZipArchiveFs? Zip => _inner as ScsZipArchiveFs;

    public bool Exists(string gameRelativePath) => _inner.Exists(gameRelativePath);

    public Stream OpenRead(string gameRelativePath) => _inner.OpenRead(gameRelativePath);

    public IEnumerable<string> EnumerateFiles(string prefix, string searchPattern = "*") =>
        _inner.EnumerateFiles(prefix, searchPattern);

    public bool TryGetSource(string gameRelativePath, out VfsSourceInfo source) {
        string normalized = VfsPath.Normalize(gameRelativePath);
        if (!_inner.Exists(normalized)) {
            source = null!;
            return false;
        }
        source = new VfsSourceInfo {
            GamePath = normalized,
            LayerLabel = $"{Container}: {ArchivePath}",
            Container = Container,
            PhysicalPath = ArchivePath,
            Tracked = true,
        };
        return true;
    }

    public void Dispose() => (_inner as IDisposable)?.Dispose();
}
