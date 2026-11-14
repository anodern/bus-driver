using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using BusDriver.Core.fs;
using Microsoft.Win32.SafeHandles;

namespace BusDriver.Core.Vfs;

/// <summary>
/// Read-only reader for SCS <b>HashFS version 2</b> archives: the <c>.scs</c> container used by
/// Euro Truck Simulator 2 / American Truck Simulator 1.50 and newer (including the coach/bus
/// content of ETS2 1.58+).
/// </summary>
/// <remarks>
/// <para>Layout (little-endian, absolute offsets; format documented in <c>docs/scs-hashfs-v2.md</c>):</para>
/// <code>
/// header (0x34 bytes):
///   +0x00 char[4] "SCS#"       +0x04 u16 version = 2      +0x06 u16 salt = 0
///   +0x08 char[4] "CITY"       +0x0C u32 entryCount       +0x10 u32 entryTableSize   (compressed)
///   +0x14 u32 metaWordCount    +0x18 u32 metaTableSize    (compressed)
///   +0x1C u64 entryTableOffset +0x24 u64 metaTableOffset  +0x2C u64 securityOffset
/// entry table at entryTableOffset: zlib stream -> entryCount * 16 bytes:
///   u64 hash, u32 metaIndex (u32-word offset into the metadata table), u16 partCount, u16 flags1
///   flags1: bit0 = directory, bit2 = preload
/// metadata table at metaTableOffset: zlib stream -> metaWordCount * 4 bytes of u32 words.
///   For an entry, partCount 4-byte descriptors at word metaIndex: u16 offLow, u8 offHigh, u8 kind.
///   Part header at word (offLow | offHigh &lt;&lt; 16):
///     kind &amp; 0x80 -> data part, 16 bytes (payload description)
///     kind == 1     -> texture image part, 8 bytes (size / mip / format)
///     kind == 2     -> sampler part, 4 bytes
///   Data part: u16 zsizeLow, u8 zsizeHigh, u8 flags2, u16 sizeLow, u8 sizeHigh, u8 flags3,
///              u32 unknown, u32 blockOffset; payload at blockOffset * 16.
///   compression = flags2 &amp; 0xF0: 0x00 store, 0x10 zlib (RFC 1950), 0x30 GDeflate.
/// </code>
/// <para>
/// Sizes are 24-bit and wrap above 16 MiB. For GDeflate payloads the true compressed size is
/// recovered from the self-describing tile stream; other payload kinds that large are reported in
/// <see cref="Diagnostics"/> rather than guessed (no shipped ETS2 1.58 archive contains one).
/// </para>
/// <para>
/// The archive stores only hashes plus per-directory listings, so names are recovered by walking
/// listings from known roots (some archives are subtrees, e.g. <c>locale.scs</c>). Unrecovered
/// entries stay addressable by hash through <see cref="ReadEntry(ulong)"/>.
/// </para>
/// </remarks>
public sealed class HashFsV2Archive : IVirtualFileSystem, IDisposable {
    public const int HeaderSize = 0x34;
    public const int EntrySize = 0x10;

    public const byte CompressionNone = 0x00;
    public const byte CompressionZlib = 0x10;
    public const byte CompressionGDeflate = 0x30;

    public const uint FlagDirectory = 1;
    public const uint FlagPreload = 4;

    const string Magic = "SCS#";
    const string CityHashMethod = "CITY";

    /// <summary>Data-part header size in the metadata table.</summary>
    const int DataPartHeaderSize = 16;
    const int TexturePartHeaderSize = 8;
    const int SamplerPartHeaderSize = 4;

    /// <summary>
    /// Top-level names in ETS2/ATS archives. The v1 list (<see cref="ScsDataRoots"/>) predates the
    /// v2 layout and misses several modern roots, so the walk is seeded with both.
    /// </summary>
    static readonly string[] DefaultRoots = [
        "",
        "asset",
        "automat",
        "contentbrowser",
        "custom",
        "def",
        "dlc",
        "effect",
        "font",
        "locale",
        "map",
        "material",
        "matrix",
        "model",
        "model2",
        "offline_radio",
        "prefab",
        "prefab2",
        "preview_config",
        "replay",
        "road_template",
        "sound",
        "system",
        "truck",
        "ui",
        "umatlib",
        "unit",
        "vehicle",
        "video",
        "world",
        "sky",
    ];

    /// <summary>Files the engine loads from hard-coded paths that appear in no directory listing.</summary>
    static readonly string[] KnownFiles = [
        "def/online_data.sii",
        "def/mod_manager_data.sii",
        "def/online_economy_data.sii",
    ];

    /// <summary>One part descriptor of an entry (data / texture image / sampler).</summary>
    public readonly struct Part {
        public byte Kind { get; init; }
        public uint WordOffset { get; init; }
        public byte[] Header { get; init; }

        /// <summary>Data part (kind bit 7): the 16-byte payload description.</summary>
        public bool IsData => (Kind & 0x80) != 0;
        /// <summary>Texture image part (kind 1): width / height / mips / DXGI format.</summary>
        public bool IsTextureImage => Kind == 1;
        /// <summary>Texture sampler part (kind 2).</summary>
        public bool IsSampler => Kind == 2;
    }

    /// <summary>One 16-byte entry of the archive index (plus decoded data-part fields).</summary>
    public readonly struct Entry {
        public ulong Hash { get; init; }
        public uint MetaIndex { get; init; }
        public ushort PartCount { get; init; }
        public ushort Flags1 { get; init; }

        /// <summary>Absolute file offset of the stored payload (<c>blockOffset * 16</c>).</summary>
        public long Offset { get; init; }
        public uint BlockOffset { get; init; }
        /// <summary>Stored (possibly compressed) size — 24-bit, wraps above 16 MiB.</summary>
        public uint ZSize { get; init; }
        /// <summary>Uncompressed size — 24-bit, wraps above 16 MiB.</summary>
        public uint Size { get; init; }
        /// <summary>Stored <c>flags2</c>; compression is <c>Compression</c> (flags2 &amp; 0xF0).</summary>
        public byte Flags2 { get; init; }
        public byte Flags3 { get; init; }
        /// <summary>Compression id: <see cref="CompressionNone"/>, <see cref="CompressionZlib"/> or <see cref="CompressionGDeflate"/>.</summary>
        public byte Compression { get; init; }
        /// <summary>First part is a texture image part, so the payload is a texel object.</summary>
        public bool IsTexture { get; init; }

        public bool IsDirectory => (Flags1 & FlagDirectory) != 0;
        public bool Preload => (Flags1 & FlagPreload) != 0;
    }

    /// <summary>Texture geometry decoded from the image part (v2 texel object).</summary>
    public readonly struct TextureInfo {
        public int Width { get; init; }
        public int Height { get; init; }
        public int MipMapCount { get; init; }
        /// <summary>High nibble of byte 4: format family flags (DXGI format is derived from both nibbles).</summary>
        public byte FormatFlags { get; init; }
        /// <summary>Byte 5 of the image header: pixel-format selector used together with <see cref="FormatFlags"/>.</summary>
        public byte FormatSelector { get; init; }
        /// <summary>Byte 6: <c>0x80</c> = 2D, <c>0x81</c> = cubemap.</summary>
        public byte Dimensions { get; init; }
        public byte Unused { get; init; }
        /// <summary>Raw 8-byte image header, for callers that reconstruct the DDS themselves.</summary>
        public byte[] Header { get; init; }
        public bool IsCube => (Dimensions & 0x0F) == 1;
    }

    /// <summary>Raw payload bytes plus the entry fields needed to decode them.</summary>
    public sealed class Payload {
        public ulong Hash { get; init; }
        public long Offset { get; init; }
        public byte Compression { get; init; }
        public uint StoredSize { get; init; }
        /// <summary>Uncompressed size field (24-bit; may wrap above 16 MiB).</summary>
        public uint UncompressedSize { get; init; }
        public bool SizeWrapped { get; init; }
        public byte[] Raw { get; init; } = Array.Empty<byte>();
    }

    readonly SafeFileHandle _handle;
    readonly long _length;
    readonly Dictionary<ulong, Entry> _entries;
    readonly Dictionary<ulong, string> _nameByHash = new();
    readonly List<string> _names = new();
    readonly List<string> _directories = new();
    readonly List<string> _diagnostics = new();
    readonly HashSet<ulong> _claimedHashes = new();
    readonly object _treeLock = new();
    byte[] _metaTable = Array.Empty<byte>();
    bool _treeBuilt;
    int _unresolvedEntryCount;

    public string ArchivePath { get; }
    public ushort Version { get; }
    public ushort Salt { get; }
    public string HashMethod { get; }
    public uint EntryCount { get; }
    public uint EntryTableSize { get; }
    public uint MetaWordCount { get; }
    public uint MetaTableSize { get; }
    public long EntryTableOffset { get; }
    public long MetaTableOffset { get; }
    public long SecurityOffset { get; }

    public int FileCount { get { EnsureTree(); return _names.Count; } }
    public int DirectoryCount { get; private set; }
    public int UnresolvedEntryCount { get { EnsureTree(); return _unresolvedEntryCount; } }

    /// <summary>Non-fatal problems found while indexing or walking directory listings.</summary>
    public IReadOnlyList<string> Diagnostics { get { EnsureTree(); return _diagnostics; } }

    /// <summary>Hashes of entries that no directory listing referenced (readable by hash only).</summary>
    public IReadOnlyList<ulong> UnresolvedHashes {
        get {
            EnsureTree();
            var list = new List<ulong>();
            foreach (ulong hash in _entries.Keys) {
                if (!_claimedHashes.Contains(hash)) {
                    list.Add(hash);
                }
            }
            list.Sort();
            return list;
        }
    }

    /// <summary>All index entries in ascending hash order (deterministic), including names that were not recovered.</summary>
    public IReadOnlyList<Entry> Entries {
        get {
            var list = new List<Entry>(_entries.Count);
            list.AddRange(_entries.Values);
            list.Sort(static (a, b) => a.Hash.CompareTo(b.Hash));
            return list;
        }
    }

    public HashFsV2Archive(string archivePath) {
        if (string.IsNullOrWhiteSpace(archivePath)) {
            throw new ArgumentException("Archive path is required.", nameof(archivePath));
        }

        ArchivePath = Path.GetFullPath(archivePath);
        if (!File.Exists(ArchivePath)) {
            throw new FileNotFoundException($"SCS archive not found: {ArchivePath}", ArchivePath);
        }

        _handle = File.OpenHandle(ArchivePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        try {
            _length = RandomAccess.GetLength(_handle);
            if (_length < HeaderSize) {
                throw new InvalidDataException($"Not a HashFS archive (too short): {ArchivePath}");
            }

            Span<byte> header = stackalloc byte[HeaderSize];
            ReadRaw(0, header);

            if (!header[..4].SequenceEqual(Encoding.ASCII.GetBytes(Magic))) {
                throw new NotSupportedException($"Not a HashFS archive (missing \"SCS#\" magic): {ArchivePath}");
            }

            Version = BinaryPrimitives.ReadUInt16LittleEndian(header[4..]);
            Salt = BinaryPrimitives.ReadUInt16LittleEndian(header[6..]);
            HashMethod = Encoding.ASCII.GetString(header.Slice(8, 4));

            if (Version != 2) {
                throw new NotSupportedException(
                    $"HashFS version {Version} is not handled by HashFsV2Archive (expected version 2): {ArchivePath}");
            }
            if (Salt != 0) {
                throw new NotSupportedException($"Unsupported HashFS v2 salt {Salt}: {ArchivePath}");
            }
            if (HashMethod != CityHashMethod) {
                throw new NotSupportedException(
                    $"Unsupported HashFS hash method \"{HashMethod}\" (expected \"CITY\"): {ArchivePath}");
            }

            EntryCount = BinaryPrimitives.ReadUInt32LittleEndian(header[0x0C..]);
            EntryTableSize = BinaryPrimitives.ReadUInt32LittleEndian(header[0x10..]);
            MetaWordCount = BinaryPrimitives.ReadUInt32LittleEndian(header[0x14..]);
            MetaTableSize = BinaryPrimitives.ReadUInt32LittleEndian(header[0x18..]);
            EntryTableOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(header[0x1C..]);
            MetaTableOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(header[0x24..]);
            SecurityOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(header[0x2C..]);

            if (EntryTableOffset < HeaderSize || EntryTableOffset + EntryTableSize > _length) {
                throw new InvalidDataException(
                    $"HashFS v2 entry table is outside the file (offset {EntryTableOffset}, " +
                    $"size {EntryTableSize}, file length {_length}): {ArchivePath}");
            }
            if (MetaTableOffset < HeaderSize || MetaTableOffset + MetaTableSize > _length) {
                throw new InvalidDataException(
                    $"HashFS v2 metadata table is outside the file (offset {MetaTableOffset}, " +
                    $"size {MetaTableSize}, file length {_length}): {ArchivePath}");
            }

            long entryBytes = (long)EntryCount * EntrySize;
            if (entryBytes > int.MaxValue) {
                throw new InvalidDataException($"HashFS v2 entry table is too large ({entryBytes} bytes): {ArchivePath}");
            }
            long metaBytes = (long)MetaWordCount * 4;
            if (metaBytes > int.MaxValue) {
                throw new InvalidDataException($"HashFS v2 metadata table is too large ({metaBytes} bytes): {ArchivePath}");
            }

            byte[] index1 = InflateIndex(EntryTableOffset, EntryTableSize, (int)entryBytes, "entry");
            byte[] index2 = InflateIndex(MetaTableOffset, MetaTableSize, (int)metaBytes, "metadata");
            _metaTable = index2;

            _entries = new Dictionary<ulong, Entry>((int)Math.Min(EntryCount, int.MaxValue));
            for (int i = 0; i < EntryCount; i++) {
                int at = i * EntrySize;
                ulong hash = BinaryPrimitives.ReadUInt64LittleEndian(index1.AsSpan(at));
                uint metaIndex = BinaryPrimitives.ReadUInt32LittleEndian(index1.AsSpan(at + 8));
                ushort partCount = BinaryPrimitives.ReadUInt16LittleEndian(index1.AsSpan(at + 12));
                ushort flags1 = BinaryPrimitives.ReadUInt16LittleEndian(index1.AsSpan(at + 14));

                var entry = new Entry {
                    Hash = hash,
                    MetaIndex = metaIndex,
                    PartCount = partCount,
                    Flags1 = flags1,
                };

                bool firstIsTexture = false;
                byte[]? dataHeader = null;
                for (int k = 0; k < partCount; k++) {
                    long descriptor = ((long)metaIndex + k) * 4;
                    if (descriptor < 0 || descriptor + 4 > _metaTable.Length) {
                        _diagnostics.Add($"entry #{i}: part descriptor outside metadata table");
                        break;
                    }
                    ushort offLow = BinaryPrimitives.ReadUInt16LittleEndian(_metaTable.AsSpan((int)descriptor));
                    byte offHigh = _metaTable[(int)descriptor + 2];
                    byte kind = _metaTable[(int)descriptor + 3];
                    uint wordOffset = (uint)(offLow | (offHigh << 16));
                    if (k == 0) {
                        firstIsTexture = kind == 1;
                    }

                    int headerSize = (kind & 0x80) != 0 ? DataPartHeaderSize
                        : kind == 1 ? TexturePartHeaderSize
                        : kind == 2 ? SamplerPartHeaderSize
                        : 0;
                    long start = (long)wordOffset * 4;
                    if (headerSize == 0 || start < 0 || start + headerSize > _metaTable.Length) {
                        if ((kind & 0x80) != 0) {
                            _diagnostics.Add($"entry #{i}: data part header outside metadata table");
                        }
                        continue;
                    }
                    if ((kind & 0x80) != 0) {
                        dataHeader = new byte[DataPartHeaderSize];
                        Array.Copy(_metaTable, start, dataHeader, 0, DataPartHeaderSize);
                    }
                }

                if (dataHeader != null) {
                    uint zsize = (uint)(BinaryPrimitives.ReadUInt16LittleEndian(dataHeader) | (dataHeader[2] << 16));
                    byte flags2 = dataHeader[3];
                    uint usize = (uint)(BinaryPrimitives.ReadUInt16LittleEndian(dataHeader.AsSpan(4)) | (dataHeader[6] << 16));
                    byte flags3 = dataHeader[7];
                    uint blockOffset = BinaryPrimitives.ReadUInt32LittleEndian(dataHeader.AsSpan(12));
                    long offset = (long)blockOffset * 16;
                    if (offset < SecurityOffset || offset > _length) {
                        _diagnostics.Add(
                            $"entry #{i}: payload offset 0x{offset:x} outside data region " +
                            $"(security offset 0x{SecurityOffset:x}, file length 0x{_length:x})");
                    }
                    entry = new Entry {
                        Hash = entry.Hash,
                        MetaIndex = entry.MetaIndex,
                        PartCount = entry.PartCount,
                        Flags1 = entry.Flags1,
                        Offset = offset,
                        BlockOffset = blockOffset,
                        ZSize = zsize,
                        Size = usize,
                        Flags2 = flags2,
                        Flags3 = flags3,
                        Compression = (byte)(flags2 & 0xF0),
                        IsTexture = firstIsTexture,
                    };
                } else if (partCount > 0) {
                    _diagnostics.Add($"entry #{i}: no data part found ({partCount} part(s))");
                }

                if (_entries.TryGetValue(hash, out var existing)) {
                    _diagnostics.Add($"duplicate hash {hash:x16} (entries #{i} and an earlier one)");
                    continue;
                }
                _entries.Add(hash, entry);
            }

            ulong rootHash = CityHash64.Hash("");
            if (_entries.TryGetValue(rootHash, out var root) && root.IsDirectory) {
                _nameByHash[rootHash] = "";
            }
        } catch {
            _handle.Dispose();
            throw;
        }
    }

    /// <summary>Normalizes a game-relative path and hashes it (the archive's own key).</summary>
    public ulong HashPath(string gameRelativePath) => CityHash64.Hash(VfsPath.Normalize(gameRelativePath));

    public bool TryGetEntry(ulong hash, out Entry entry) => _entries.TryGetValue(hash, out entry);

    /// <summary>Resolves a game-relative path to its index entry (no directory walk involved).</summary>
    public bool TryResolve(string gameRelativePath, out Entry entry) {
        if (_entries.TryGetValue(HashPath(gameRelativePath), out entry)) {
            return true;
        }

        // Case-insensitive fallback, matching ZIP / HashFS v1 semantics. Hashes are case-sensitive,
        // so this needs the recovered name table.
        string normalized = VfsPath.Normalize(gameRelativePath);
        EnsureTree();
        foreach (var name in _names) {
            if (string.Equals(name, normalized, StringComparison.OrdinalIgnoreCase) &&
                _entries.TryGetValue(CityHash64.Hash(name), out entry)) {
                return true;
            }
        }
        return false;
    }

    public bool Exists(string gameRelativePath) => TryResolve(gameRelativePath, out var entry) && !entry.IsDirectory;

    public Stream OpenRead(string gameRelativePath) {
        if (!TryResolve(gameRelativePath, out var entry)) {
            throw new FileNotFoundException(
                $"File not found in HashFS v2 archive: {VfsPath.Normalize(gameRelativePath)}", ArchivePath);
        }
        if (entry.IsDirectory) {
            throw new FileNotFoundException(
                $"Path is a directory in HashFS v2 archive: {VfsPath.Normalize(gameRelativePath)}", ArchivePath);
        }
        return new MemoryStream(ReadEntry(entry.Hash), writable: false);
    }

    public IEnumerable<string> EnumerateFiles(string prefix, string searchPattern = "*") {
        EnsureTree();
        string normalizedPrefix = VfsPath.Normalize(prefix);
        string? pattern = searchPattern == "*" ? null : searchPattern;

        foreach (var name in _names) {
            if (normalizedPrefix.Length > 0 && !name.StartsWith(normalizedPrefix, StringComparison.OrdinalIgnoreCase)) {
                continue;
            }
            if (pattern != null && !VfsPath.MatchesSimplePattern(Path.GetFileName(name), pattern)) {
                continue;
            }
            yield return name;
        }
    }

    /// <summary>Parts of an entry, decoded from the metadata table on demand.</summary>
    public Part[] GetParts(ulong hash) {
        if (!_entries.TryGetValue(hash, out var entry)) {
            throw new FileNotFoundException($"Hash entry not found in archive: {hash:x16}", ArchivePath);
        }
        var parts = new List<Part>(entry.PartCount);
        for (int k = 0; k < entry.PartCount; k++) {
            long descriptor = ((long)entry.MetaIndex + k) * 4;
            if (descriptor < 0 || descriptor + 4 > _metaTable.Length) {
                break;
            }
            ushort offLow = BinaryPrimitives.ReadUInt16LittleEndian(_metaTable.AsSpan((int)descriptor));
            byte offHigh = _metaTable[(int)descriptor + 2];
            byte kind = _metaTable[(int)descriptor + 3];
            uint wordOffset = (uint)(offLow | (offHigh << 16));
            int headerSize = (kind & 0x80) != 0 ? DataPartHeaderSize
                : kind == 1 ? TexturePartHeaderSize
                : kind == 2 ? SamplerPartHeaderSize
                : 0;
            long start = (long)wordOffset * 4;
            byte[] header = Array.Empty<byte>();
            if (headerSize > 0 && start >= 0 && start + headerSize <= _metaTable.Length) {
                header = new byte[headerSize];
                Array.Copy(_metaTable, start, header, 0, headerSize);
            }
            parts.Add(new Part { Kind = kind, WordOffset = wordOffset, Header = header });
        }
        return parts.ToArray();
    }

    /// <summary>Texture geometry of a texel-object entry, if it has an image part.</summary>
    public bool TryGetTextureInfo(ulong hash, out TextureInfo info) {
        info = default;
        if (!_entries.TryGetValue(hash, out var entry) || !entry.IsTexture) {
            return false;
        }
        foreach (var part in GetParts(hash)) {
            if (!part.IsTextureImage || part.Header.Length < TexturePartHeaderSize) {
                continue;
            }
            var h = part.Header;
            info = new TextureInfo {
                Width = BinaryPrimitives.ReadUInt16LittleEndian(h) + 1,
                Height = BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(2)) + 1,
                MipMapCount = (h[4] & 0x0F) + 1,
                FormatFlags = (byte)(h[4] >> 4),
                FormatSelector = h[5],
                Dimensions = h[6],
                Unused = h[7],
                Header = h,
            };
            return true;
        }
        return false;
    }

    /// <summary>
    /// Raw stored bytes of an entry's payload (still compressed) plus the fields needed to decode
    /// them. Used by the texture pipeline, where GDeflate decoding is owned by
    /// <c>src/core/fs/TobjTexture.cs</c>, and by extraction tools.
    /// </summary>
    public Payload ReadPayload(ulong hash) {
        if (!_entries.TryGetValue(hash, out var entry)) {
            throw new FileNotFoundException($"Hash entry not found in archive: {hash:x16}", ArchivePath);
        }
        if (entry.IsDirectory) {
            throw new FileNotFoundException($"Hash entry {hash:x16} is a directory: {ArchivePath}");
        }

        long readSize = entry.ZSize;
        bool wrapped = false;
        if (entry.Compression == CompressionGDeflate) {
            long trueSize = GDeflateTrueStoredSize(entry.Offset, entry.ZSize);
            if (trueSize > 0 && trueSize != entry.ZSize) {
                wrapped = true;
                readSize = trueSize;
            }
        }
        if (readSize < 0 || readSize > int.MaxValue) {
            throw new NotSupportedException($"HashFS v2 payload of {readSize} bytes is too large: {ArchivePath}");
        }
        byte[] raw = readSize == 0 ? Array.Empty<byte>() : ReadRaw(entry.Offset, readSize);
        return new Payload {
            Hash = hash,
            Offset = entry.Offset,
            Compression = entry.Compression,
            StoredSize = entry.ZSize,
            UncompressedSize = entry.Size,
            SizeWrapped = wrapped,
            Raw = raw,
        };
    }

    /// <summary>
    /// Reads one payload by hash (directories return their listing as well). Decompresses store and
    /// zlib payloads; GDeflate payloads are rejected here because the decoder lives in the texture
    /// layer — use <see cref="ReadPayload"/> plus <see cref="TryGetTextureInfo"/> for those.
    /// </summary>
    public byte[] ReadEntry(ulong hash) {
        if (!_entries.TryGetValue(hash, out var entry)) {
            throw new FileNotFoundException($"Hash entry not found in archive: {hash:x16}", ArchivePath);
        }
        if (entry.ZSize == 0) {
            return Array.Empty<byte>();
        }

        switch (entry.Compression) {
            case CompressionNone: {
                if (entry.Size == 0xFFFFFF || entry.ZSize == 0xFFFFFF) {
                    _diagnostics.Add($"entry {hash:x16}: 24-bit size field wrapped; payload may be truncated");
                }
                byte[] raw = ReadRaw(entry.Offset, entry.ZSize);
                CheckSize(hash, entry.Size, raw.Length);
                return raw;
            }
            case CompressionZlib: {
                byte[] data = InflatePayload(entry);
                CheckSize(hash, entry.Size, data.Length);
                return data;
            }
            case CompressionGDeflate:
                throw new NotSupportedException(
                    $"HashFS v2 entry {hash:x16} uses GDeflate; decode it through the texture pipeline " +
                    $"(ReadPayload + TobjTexture): {ArchivePath}");
            default:
                throw new NotSupportedException(
                    $"HashFS v2 entry {hash:x16} uses unknown compression 0x{entry.Compression:x2}: {ArchivePath}");
        }
    }

    /// <summary>All recovered file names, sorted ordinally (built by walking directory listings).</summary>
    public IReadOnlyList<string> GetFileNames() {
        EnsureTree();
        return _names;
    }

    /// <summary>Directory paths recovered by the walk (root first when present).</summary>
    public IReadOnlyList<string> GetDirectoryNames() {
        EnsureTree();
        return _directories;
    }

    public void Dispose() => _handle.Dispose();

    void CheckSize(ulong hash, uint expected, int actual) {
        // Both fields are 24-bit and wrap above 16 MiB, so compare modulo 2^24 only.
        if (expected != 0 && (actual & 0xFFFFFF) != (expected & 0xFFFFFF)) {
            throw new InvalidDataException(
                $"HashFS v2 entry {hash:x16} decompressed to {actual} bytes, expected {expected} " +
                $"(mod 2^24): {ArchivePath}");
        }
    }

    /// <summary>
    /// The GDeflate tile stream is self-describing, so a wrapped (<c>&amp; 0xFFFFFF</c>) stored size can be
    /// recovered from its header and tile-offset table.
    /// </summary>
    long GDeflateTrueStoredSize(long entryOffset, uint storedField) {
        Span<byte> head = stackalloc byte[8];
        if (entryOffset < 0 || entryOffset + 8 > _length) {
            return storedField;
        }
        ReadRaw(entryOffset, head);
        if (head[0] != 0x04 || head[1] != 0xFB) {
            return storedField; // not a tile stream; trust the index
        }
        int numTiles = BinaryPrimitives.ReadUInt16LittleEndian(head[2..]);
        if (numTiles == 0) {
            return storedField;
        }
        long tableBytes = (long)numTiles * 4;
        if (entryOffset + 8 + tableBytes > _length) {
            return storedField;
        }
        byte[] table = ReadRaw(entryOffset + 8, tableBytes);
        uint Word(int index) => BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(index * 4));
        // Header + table + last tile offset + last tile size (stored in slot 0).
        long trueSize = 8 + tableBytes + Word(numTiles - 1) + Word(0);
        return (trueSize & 0xFFFFFF) == storedField ? trueSize : storedField;
    }

    byte[] InflatePayload(Entry entry) {
        // The stored size field wraps above 16 MiB. Start from the indexed size and grow the read
        // window until zlib completes, so a wrapped entry still decodes.
        long window = Math.Max(entry.ZSize, 64L * 1024);
        long maxWindow = Math.Min(_length - entry.Offset, int.MaxValue);
        for (int attempt = 0; attempt < 12; attempt++) {
            if (window > maxWindow) {
                window = maxWindow;
            }
            byte[] raw = ReadRaw(entry.Offset, window);
            try {
                using var source = new MemoryStream(raw, writable: false);
                using var inflater = new ZLibStream(source, CompressionMode.Decompress);
                using var output = new MemoryStream();
                inflater.CopyTo(output);
                return output.ToArray();
            } catch (Exception ex) when (attempt < 11 && ex is InvalidDataException or EndOfStreamException) {
                if (window >= maxWindow) {
                    throw new InvalidDataException(
                        $"HashFS v2 entry {entry.Hash:x16} did not decompress: {ex.Message}: {ArchivePath}", ex);
                }
                window = Math.Min(window * 2, maxWindow);
            }
        }
        throw new InvalidDataException($"HashFS v2 entry {entry.Hash:x16} did not decompress: {ArchivePath}");
    }

    byte[] InflateIndex(long offset, uint compressedSize, int expectedSize, string what) {
        if (compressedSize == 0 || compressedSize > int.MaxValue) {
            throw new InvalidDataException($"HashFS v2 {what} table size is invalid ({compressedSize}): {ArchivePath}");
        }
        byte[] raw = ReadRaw(offset, compressedSize);
        using var source = new MemoryStream(raw, writable: false);
        using var inflater = new ZLibStream(source, CompressionMode.Decompress);
        using var output = new MemoryStream(expectedSize);
        inflater.CopyTo(output);
        byte[] data = output.ToArray();
        if (data.Length != expectedSize) {
            throw new InvalidDataException(
                $"HashFS v2 {what} table at 0x{offset:x} inflated to {data.Length} bytes, " +
                $"expected {expectedSize}: {ArchivePath}");
        }
        return data;
    }

    void EnsureTree() {
        if (Volatile.Read(ref _treeBuilt)) {
            return;
        }
        lock (_treeLock) {
            if (_treeBuilt) {
                return;
            }
            BuildTree();
            _treeBuilt = true;
        }
    }

    void BuildTree() {
        var files = new List<string>();
        var dirs = new List<string>();
        var seenHashes = _claimedHashes;
        var queue = new List<string>();

        void EnqueueDirectory(string path) {
            ulong hash = CityHash64.Hash(path);
            if (_entries.TryGetValue(hash, out var entry) && entry.IsDirectory && seenHashes.Add(hash)) {
                queue.Add(path);
            }
        }

        foreach (var root in DefaultRoots) {
            EnqueueDirectory(root);
        }
        string stem = Path.GetFileNameWithoutExtension(ArchivePath);
        if (stem.Length > 0) {
            EnqueueDirectory(stem);
            int underscore = stem.IndexOf('_');
            if (underscore > 0) {
                EnqueueDirectory(stem[..underscore]);
            }
        }

        for (int i = 0; i < queue.Count; i++) {
            string dirPath = queue[i];
            dirs.Add(dirPath);

            byte[] listing;
            try {
                listing = ReadEntry(CityHash64.Hash(dirPath));
            } catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException) {
                _diagnostics.Add($"{dirPath}: {ex.Message}");
                continue;
            }

            if (!TryParseDirectoryListing(listing, out var subdirs, out var dirFiles)) {
                _diagnostics.Add($"{dirPath}: malformed directory listing");
                continue;
            }

            string prefix = dirPath.Length == 0 ? "" : dirPath + "/";
            foreach (string subdir in subdirs) {
                EnqueueDirectory(prefix + subdir);
            }
            foreach (string file in dirFiles) {
                string filePath = prefix + file;
                ulong hash = CityHash64.Hash(filePath);
                if (_entries.ContainsKey(hash)) {
                    files.Add(filePath);
                    _nameByHash[hash] = filePath;
                    _claimedHashes.Add(hash);
                } else {
                    _diagnostics.Add($"{filePath}: listed but not present in the index");
                }
            }
        }

        foreach (string known in KnownFiles) {
            ulong hash = CityHash64.Hash(known);
            if (_entries.ContainsKey(hash) && !_nameByHash.ContainsKey(hash)) {
                files.Add(known);
                _nameByHash[hash] = known;
                _claimedHashes.Add(hash);
            }
        }

        files.Sort(StringComparer.Ordinal);
        _names.AddRange(files);
        _directories.AddRange(dirs);
        DirectoryCount = dirs.Count;

        _unresolvedEntryCount = _entries.Count - _claimedHashes.Count;
    }

    static bool TryParseDirectoryListing(byte[] data, out List<string> subdirs, out List<string> files) {
        subdirs = new List<string>();
        files = new List<string>();
        if (data.Length < 4) {
            return data.Length == 0;
        }
        long count = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if (count > data.Length - 4) {
            return false;
        }
        long offset = 4 + count;
        for (int i = 0; i < count; i++) {
            int length = data[4 + i];
            if (offset + length > data.Length) {
                return false;
            }
            string name = Encoding.UTF8.GetString(data, (int)offset, length);
            offset += length;
            if (name.Length > 0 && name[0] == '/') {
                subdirs.Add(name[1..]);
            } else {
                files.Add(name);
            }
        }
        return true;
    }

    void ReadRaw(long offset, Span<byte> destination) {
        int read = 0;
        while (read < destination.Length) {
            int n = RandomAccess.Read(_handle, destination[read..], offset + read);
            if (n <= 0) {
                throw new EndOfStreamException(
                    $"Unexpected end of HashFS v2 archive at {offset + read} " +
                    $"(wanted {destination.Length} bytes): {ArchivePath}");
            }
            read += n;
        }
    }

    byte[] ReadRaw(long offset, long length) {
        if (length < 0 || length > int.MaxValue) {
            throw new NotSupportedException(
                $"HashFS v2 payload of {length} bytes is too large to read in one buffer: {ArchivePath}");
        }
        var buffer = new byte[length];
        ReadRaw(offset, buffer);
        return buffer;
    }

    /// <summary>Human-readable one-line description of the archive header.</summary>
    public string Describe() => string.Create(
        CultureInfo.InvariantCulture,
        $"HashFS v2 \"{Path.GetFileName(ArchivePath)}\": {EntryCount} entries, " +
        $"{EntryTableSize} B entry table @0x{EntryTableOffset:x}, {MetaWordCount} meta words " +
        $"({MetaTableSize} B) @0x{MetaTableOffset:x}, security offset 0x{SecurityOffset:x}, " +
        $"{DirectoryCount} dirs / {FileCount} named files / {UnresolvedEntryCount} unresolved");
}
