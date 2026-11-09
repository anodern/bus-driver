using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using BusDriver.Core.fs;
using Microsoft.Win32.SafeHandles;

namespace BusDriver.Core.Vfs;

/// <summary>
/// Read-only reader for SCS <b>HashFS version 1</b> archives: the <c>.scs</c> container used by
/// Scania Truck Driving Simulator (and pre-1.50 ETS2 builds). The container is a flat table keyed
/// by the CityHash64 of each asset path; names are recovered by walking directory listings, which
/// is why this reader is not a simple ZIP-like lookup.
/// </summary>
/// <remarks>
/// <para>Layout (little-endian, all offsets absolute):</para>
/// <code>
/// header (20 bytes): char[4] "SCS#", u16 version=1, u16 salt, char[4] hashMethod "CITY",
///                    u32 entryCount, u32 entryTableOffset
/// entry table at entryTableOffset: entryCount * 32 bytes:
///                    u64 hash, u64 offset, u32 flags, u32 crc32(uncompressed), u32 size, u32 zsize
///                    flags: bit0 = directory, bit1 = zlib-compressed (bit2 is always set in
///                    Scania-era archives and carries no meaning here)
/// payload at offset, zsize bytes: raw, or one zlib (RFC 1950) stream inflating to size bytes
/// </code>
/// <para>
/// Directory payloads are UTF-8 text, one name per line; a leading <c>*</c> marks a subdirectory.
/// Version 2 HashFS (GDeflate tiles, binary listings) is <b>not</b> supported — extract those with
/// <c>scs_extractor</c> until a v2 reader lands.
/// </para>
/// <para>
/// Paths are hashed as UTF-8, forward slashes, no leading slash; the archive root is the empty
/// string. Some archives are subtrees (their top directory is e.g. <c>locale</c>), so the walk is
/// seeded with the known SCS top-level names plus the archive's own stem.
/// </para>
/// </remarks>
public sealed class HashFsV1Archive : IVirtualFileSystem, IDisposable {
    public const uint FlagDirectory = 1;
    public const uint FlagCompressed = 2;
    public const int HeaderSize = 0x14;
    public const int EntrySize = 0x20;

    const string Magic = "SCS#";
    const string CityHashMethod = "CITY";

    static readonly string[] KnownTopLevelRoots = {
        "def", "material", "model", "vehicle", "map", "ui", "sound", "automat", "locale", "base",
        "system", "unit", "video", "effect", "font", "matlib", "prefab", "uilab",
    };

    /// <summary>One 32-byte entry of the archive table.</summary>
    public readonly struct Entry {
        public ulong Hash { get; init; }
        public long Offset { get; init; }
        public uint Flags { get; init; }
        public uint Crc { get; init; }
        public uint Size { get; init; }
        public uint ZSize { get; init; }

        public bool IsDirectory => (Flags & FlagDirectory) != 0;
        public bool IsCompressed => (Flags & FlagCompressed) != 0;
    }

    readonly SafeFileHandle _handle;
    readonly long _length;
    readonly Dictionary<ulong, Entry> _entries;
    readonly Dictionary<ulong, string> _nameByHash = new();
    readonly List<string> _names = new();
    readonly List<string> _diagnostics = new();
    readonly object _treeLock = new();
    bool _treeBuilt;
    int _unresolvedEntryCount;

    public string ArchivePath { get; }
    public ushort Version { get; }
    public ushort Salt { get; }
    public string HashMethod { get; }
    public uint EntryCount { get; }
    public long EntryTableOffset { get; }
    public int FileCount { get { EnsureTree(); return _names.Count; } }
    public int DirectoryCount { get; private set; }
    public int UnresolvedEntryCount { get { EnsureTree(); return _unresolvedEntryCount; } }

    /// <summary>Non-fatal problems found while walking directory listings (diagnostics only).</summary>
    public IReadOnlyList<string> Diagnostics { get { EnsureTree(); return _diagnostics; } }

    public HashFsV1Archive(string archivePath) {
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
            EntryCount = BinaryPrimitives.ReadUInt32LittleEndian(header[12..]);
            EntryTableOffset = BinaryPrimitives.ReadUInt32LittleEndian(header[16..]);

            if (Version != 1) {
                throw new NotSupportedException(
                    $"HashFS version {Version} is not supported (only version 1 / \"SCS#\" CITY archives). " +
                    $"Extract this archive with scs_extractor into a base/ directory instead: {ArchivePath}");
            }
            if (HashMethod != CityHashMethod) {
                throw new NotSupportedException(
                    $"Unsupported HashFS hash method \"{HashMethod}\" (expected \"CITY\"): {ArchivePath}");
            }

            long tableBytes = (long)EntryCount * EntrySize;
            if (tableBytes > int.MaxValue) {
                throw new InvalidDataException($"HashFS entry table is too large ({tableBytes} bytes): {ArchivePath}");
            }
            if (EntryTableOffset < HeaderSize || EntryTableOffset + tableBytes > _length) {
                throw new InvalidDataException(
                    $"HashFS entry table is outside the file (offset {EntryTableOffset}, {EntryCount} entries, " +
                    $"file length {_length}): {ArchivePath}");
            }

            var table = new byte[tableBytes];
            ReadRaw(EntryTableOffset, table);

            _entries = new Dictionary<ulong, Entry>((int)EntryCount);
            for (int i = 0; i < EntryCount; i++) {
                int at = i * EntrySize;
                var entry = new Entry {
                    Hash = BinaryPrimitives.ReadUInt64LittleEndian(table.AsSpan(at)),
                    Offset = (long)BinaryPrimitives.ReadUInt64LittleEndian(table.AsSpan(at + 8)),
                    Flags = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(at + 16)),
                    Crc = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(at + 20)),
                    Size = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(at + 24)),
                    ZSize = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(at + 28)),
                };
                if (entry.Offset < 0 || entry.Offset + entry.ZSize > _length) {
                    throw new InvalidDataException(
                        $"HashFS entry #{i} points outside the file (offset {entry.Offset}, zsize {entry.ZSize}): {ArchivePath}");
                }
                _entries[entry.Hash] = entry;
            }
        } catch {
            _handle.Dispose();
            throw;
        }
    }

    /// <summary>Normalizes a game-relative path and hashes it (the archive's own key).</summary>
    public ulong HashPath(string gameRelativePath) => CityHash64.Hash(VfsPath.Normalize(gameRelativePath));

    public bool TryGetEntry(ulong hash, out Entry entry) => _entries.TryGetValue(hash, out entry);

    /// <summary>Resolves a game-relative path to its table entry (no directory walk involved).</summary>
    public bool TryResolve(string gameRelativePath, out Entry entry) {
        if (_entries.TryGetValue(HashPath(gameRelativePath), out entry)) {
            return true;
        }

        // Case-insensitive fallback, matching the ZIP-backed ScsArchiveFs semantics. This needs the
        // recovered name table (hashes are case-sensitive and cannot be probed).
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

    public bool Exists(string gameRelativePath) {
        return TryResolve(gameRelativePath, out var entry) && !entry.IsDirectory;
    }

    public Stream OpenRead(string gameRelativePath) {
        if (!TryResolve(gameRelativePath, out var entry)) {
            throw new FileNotFoundException(
                $"File not found in HashFS archive: {VfsPath.Normalize(gameRelativePath)}", ArchivePath);
        }
        if (entry.IsDirectory) {
            throw new FileNotFoundException(
                $"Path is a directory in HashFS archive: {VfsPath.Normalize(gameRelativePath)}", ArchivePath);
        }
        var data = ReadEntry(entry.Hash);
        return new MemoryStream(data, writable: false);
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

    /// <summary>
    /// Reads one payload by hash (directories return their listing). Decompresses and verifies the
    /// stored size and CRC-32, so corruption surfaces as <see cref="InvalidDataException"/>.
    /// </summary>
    public byte[] ReadEntry(ulong hash) {
        if (!_entries.TryGetValue(hash, out var entry)) {
            throw new FileNotFoundException($"Hash entry not found in archive: {hash:x16}", ArchivePath);
        }

        byte[] raw = entry.ZSize == 0 ? Array.Empty<byte>() : ReadRaw(entry.Offset, entry.ZSize);
        byte[] data;
        if (entry.IsCompressed && raw.Length > 0) {
            data = Inflate(raw, entry.Size);
        } else {
            data = raw;
        }

        if (entry.Size != 0 && data.Length != entry.Size) {
            throw new InvalidDataException(
                $"HashFS entry {hash:x16} decompressed to {data.Length} bytes, expected {entry.Size}: {ArchivePath}");
        }
        if (entry.Crc != 0) {
            uint actual = Crc32.Compute(data);
            if (actual != entry.Crc) {
                throw new InvalidDataException(
                    $"HashFS entry {hash:x16} CRC mismatch (0x{actual:x8} != 0x{entry.Crc:x8}): {ArchivePath}");
            }
        }
        return data;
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

    readonly List<string> _directories = new();

    public void Dispose() => _handle.Dispose();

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
        var seenHashes = new HashSet<ulong>();
        var queue = new List<string>();

        void EnqueueDirectory(string path) {
            ulong hash = CityHash64.Hash(path);
            if (_entries.TryGetValue(hash, out var entry) && entry.IsDirectory && seenHashes.Add(hash)) {
                queue.Add(path);
            }
        }

        EnqueueDirectory("");
        foreach (var root in KnownTopLevelRoots) {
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
            } catch (Exception ex) when (ex is InvalidDataException or IOException) {
                _diagnostics.Add($"{dirPath}: {ex.Message}");
                continue;
            }

            string prefix = dirPath.Length == 0 ? "" : dirPath + "/";
            foreach (var line in SplitListing(listing)) {
                if (line.Length == 0) {
                    continue;
                }
                if (line[0] == '*') {
                    EnqueueDirectory(prefix + line[1..]);
                    continue;
                }

                string filePath = prefix + line;
                ulong hash = CityHash64.Hash(filePath);
                if (_entries.ContainsKey(hash)) {
                    files.Add(filePath);
                    _nameByHash[hash] = filePath;
                } else {
                    _diagnostics.Add($"{filePath}: listed but not present in the entry table");
                }
            }
        }

        files.Sort(StringComparer.Ordinal);
        _names.AddRange(files);
        _directories.AddRange(dirs);
        DirectoryCount = dirs.Count;

        int claimed = 0;
        foreach (var hash in _entries.Keys) {
            if (seenHashes.Contains(hash) || _nameByHash.ContainsKey(hash)) {
                claimed++;
            }
        }
        _unresolvedEntryCount = _entries.Count - claimed;
    }

    static IEnumerable<string> SplitListing(byte[] listing) {
        if (listing.Length == 0) {
            yield break;
        }

        string text = Encoding.UTF8.GetString(listing);
        foreach (var rawLine in text.Split('\n')) {
            var line = rawLine.TrimEnd('\r');
            if (line.Length > 0) {
                yield return line;
            }
        }
    }

    static byte[] Inflate(byte[] raw, uint expectedSize) {
        using var source = new MemoryStream(raw, writable: false);
        using var inflater = new ZLibStream(source, CompressionMode.Decompress);
        using var output = new MemoryStream(expectedSize is > 0 and <= int.MaxValue ? (int)expectedSize : 0);
        inflater.CopyTo(output);
        return output.ToArray();
    }

    void ReadRaw(long offset, Span<byte> destination) {
        int read = 0;
        while (read < destination.Length) {
            int n = RandomAccess.Read(_handle, destination[read..], offset + read);
            if (n <= 0) {
                throw new EndOfStreamException(
                    $"Unexpected end of HashFS archive at {offset + read} (wanted {destination.Length} bytes): {ArchivePath}");
            }
            read += n;
        }
    }

    byte[] ReadRaw(long offset, long length) {
        if (length < 0 || length > int.MaxValue) {
            throw new NotSupportedException(
                $"HashFS payload of {length} bytes is too large to read in one buffer: {ArchivePath}");
        }
        var buffer = new byte[length];
        ReadRaw(offset, buffer);
        return buffer;
    }
}
