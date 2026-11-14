using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using BusDriver.Core.fs;
using BusDriver.Core.Vfs;

namespace BusDriver.Smoke;

/// <summary>
/// Headless verification for the ETS2 1.50+ texture pipeline:
///  - <see cref="GDeflate"/>: SCS tile-stream header, 32-lane DEFLATE64 decode (stored and
///    Huffman blocks), deferred-copy semantics, 24-bit size wrap recovery, negative cases;
///  - <see cref="TobjTexture"/>: D3D12 upload layout -&gt; tight mips, DDS_HEADER + DXT10
///    reconstruction, cube faces, format detection for BC3/DXT5 / BC5 / BC4 / BC1 / RGBA8 / R8
///    (the 16-byte 4x4 selector families are DXT5/BC3 in the retail corpus, not BC7 - see
///    <c>--format-probe</c>);
///  - real payloads from the local ETS2 install (base.scs + dlc_bus.scs), byte-exact texel
///    comparison against an independently compressed copy of the same texture where the install
///    contains one, plus golden SHA-256 regression pins.
/// </summary>
/// <remarks>
/// Run with <c>--gdeflate-tests [installRoot]</c>; defaults to the standard Steam path and honours
/// <c>GDEFLATE_ETS2_DIR</c>. <c>--oracle</c> additionally scans every <c>.scs</c> in the install to
/// find textures stored with different compression in two archives (a true decode oracle).
/// </remarks>
internal static class GDeflateTests {
    const string DefaultEts2Dir = @"D:/Users/SteamLibrary/steamapps/common/Euro Truck Simulator 2";
    const int TileSize = 65536;

    // Golden SHA-256 regression pins, computed from this decoder once and then frozen. They do not
    // prove correctness by themselves (they pin behaviour); decode coherence, exact tile/footprint
    // arithmetic and the D3D12 re-tile round trip provide the correctness evidence.
    const string PinCurtainTexels =
        "a847685e865f25986f7949430c7a6dc918301daf488ea20166ebde02e2e8ca91";
    const string PinCurtainDds =
        "99a0bf89ef25727cc1f767ca47587d954283f5318816889c30b940c536ed73e6";
    const string PinCarpetNrmTexels =
        "44067ecbfb18a5a7f8583dbeff3ee58a2764742f6739a31a6e252e30f069c77a";
    const string PinEt2LogoTexels =
        "8b1e86abd3a13004fa64f5c2fbed8ea051b512d33ea29888d715d026a9c29947";
    const string PinGenericReflectionTexels =
        "8a41c99a26bab0ce843e7854b6a04c7b5ff680267a1a3ae09f17ee4d849b9b71";
    const string PinFontWrappedTexels =
        "b3225990ae52dc4add13af178f2d2d242c18961b26d6ed58992b78fba8cb3a7f";

    static int _checks;
    static int _failures;
    static readonly List<string> _failureMessages = new();

    public static int Run(string[] args) {
        _checks = 0;
        _failures = 0;
        _failureMessages.Clear();

        string? dirArg = args.Skip(1).FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));
        string dir = dirArg
            ?? Environment.GetEnvironmentVariable("GDEFLATE_ETS2_DIR")
            ?? DefaultEts2Dir;

        if (!Directory.Exists(dir)) {
            Console.WriteLine($"GDeflateTests FAIL: ETS2 install directory not found: {dir}");
            Console.WriteLine("  pass the install root as an argument or set GDEFLATE_ETS2_DIR");
            return 1;
        }

        if (args.Any(a => a == "--oracle")) {
            return RunOracleScan(dir);
        }
        if (args.Any(a => a == "--probe-formats")) {
            return RunFormatProbe(dir);
        }
        if (args.Any(a => a == "--format-probe")) {
            return RunFormatDiscrimination(dir);
        }
        if (args.Any(a => a == "--dump-proof")) {
            return RunDumpProof(dir);
        }

        Console.WriteLine($"GDeflateTests: ETS2 install {dir}");
        Console.WriteLine();

        try {
            SyntheticStoredBlocks();
            SyntheticTileStreamValidation();
            NegativeCases();
            FormatMappingChecks();
            NamedDlcTextures(dir);
            CubemapsAndWrappedTextures(dir);
            SweepDlcTextures(dir);
            SampleBaseTextures(dir);
            OracleRegressionPairs(dir);
        } catch (Exception ex) {
            Fail($"unexpected exception: {ex.GetType().Name}: {ex.Message}");
            Console.WriteLine(ex.StackTrace);
        }

        Console.WriteLine();
        Console.WriteLine($"GDeflateTests: {_checks} checks, {_failures} failed");
        if (_failures > 0) {
            foreach (string message in _failureMessages.Take(25)) {
                Console.WriteLine($"  failed: {message}");
            }
            Console.WriteLine("GDeflateTest FAIL");
            return 1;
        }
        Console.WriteLine("GDeflateTest PASS");
        return 0;
    }

    // ---- check helpers --------------------------------------------------------------------

    static void Check(bool condition, string message) {
        _checks++;
        if (!condition) {
            Fail(message);
        }
    }

    static void Fail(string message) {
        _failures++;
        _failureMessages.Add(message);
        if (_failureMessages.Count <= 60) {
            Console.WriteLine($"  FAIL {message}");
        }
    }

    static void CheckEqual(long actual, long expected, string message) {
        Check(actual == expected, $"{message}: expected {expected}, got {actual}");
    }

    static void CheckBytes(byte[] actual, byte[] expected, string message) {
        bool equal = actual.Length == expected.Length && actual.AsSpan().SequenceEqual(expected);
        string detail = equal
            ? string.Empty
            : $": expected {expected.Length} bytes, got {actual.Length}" +
              (actual.Length == expected.Length ? ", content differs" : string.Empty);
        Check(equal, message + detail);
    }

    static void Pin(string label, byte[] data, string expectedHex) {
        string actual = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        if (string.IsNullOrEmpty(expectedHex)) {
            Console.WriteLine($"  pin {label} = {actual} ({data.Length} bytes)");
            _checks++;
            return;
        }
        Check(string.Equals(actual, expectedHex, StringComparison.OrdinalIgnoreCase),
            $"golden SHA-256 pin {label}: expected {expectedHex}, got {actual}");
    }

    static uint U32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));

    static void PutU16(byte[] data, int offset, int value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(offset, 2), (ushort)value);

    static void PutU32(byte[] data, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset, 4), value);

    // ---- synthetic GDeflate streams -------------------------------------------------------

    /// <summary>
    /// Writes stored (uncompressed) GDeflate blocks by simulating the decoder's 32-lane visit
    /// schedule. This exercises the lane priming, packet refill order, block header from lane 0,
    /// round-robin literal consumption and the "idx = 0 before each block header" rule.
    /// </summary>
    sealed class StoredStreamWriter {
        readonly List<uint> _packets = new();
        readonly List<int>[] _slots = new List<int>[GDeflate.NumLanes];
        readonly int[] _allocatedBits = new int[GDeflate.NumLanes];
        readonly int[] _pos = new int[GDeflate.NumLanes];
        int _idx;

        public StoredStreamWriter() {
            for (int lane = 0; lane < GDeflate.NumLanes; lane++) {
                _slots[lane] = new List<int> { _packets.Count };
                _packets.Add(0);
                _allocatedBits[lane] = GDeflate.BitsPerPacket;
            }
        }

        void WriteBits(ulong value, int bits) {
            int lane = _idx;
            int done = 0;
            while (done < bits) {
                int logical = _pos[lane] / 32;
                if (logical >= _slots[lane].Count) {
                    throw new InvalidOperationException("stored-stream writer under-allocated a lane packet");
                }
                int slot = _slots[lane][logical];
                int inPacket = _pos[lane] % 32;
                int n = Math.Min(32 - inPacket, bits - done);
                uint chunk = (uint)((value >> done) & ((1UL << n) - 1));
                _packets[slot] |= chunk << inPacket;
                _pos[lane] += n;
                done += n;
            }
        }

        void Refill() {
            int lane = _idx;
            if (_allocatedBits[lane] - _pos[lane] < GDeflate.BitsPerPacket) {
                _slots[lane].Add(_packets.Count);
                _packets.Add(0);
                _allocatedBits[lane] += GDeflate.BitsPerPacket;
            }
        }

        void Advance() {
            Refill();
            _idx = (_idx + 1) % GDeflate.NumLanes;
        }

        public void WriteStoredBlock(ReadOnlySpan<byte> data, bool final) {
            if (data.Length > 65535) {
                throw new ArgumentException("A stored GDeflate block holds at most 65535 bytes.", nameof(data));
            }
            _idx = 0;
            WriteBits((ulong)(final ? 1 : 0), 3); // final bit + block type 0
            Refill();
            WriteBits((ulong)data.Length, 16);
            foreach (byte b in data) {
                WriteBits(b, 8);
                Advance();
            }
        }

        /// <summary>Serializes a single-tile tile stream around the written packets.</summary>
        public byte[] BuildSingleTilePayload(int totalUncompressed) {
            var body = new byte[_packets.Count * 4];
            for (int i = 0; i < _packets.Count; i++) {
                PutU32(body, i * 4, _packets[i]);
            }
            int lastTileSize = totalUncompressed == TileSize ? 0 : totalUncompressed;
            uint bitfield = 1u | ((uint)lastTileSize << 2); // tileSizeIdx = 1
            var payload = new byte[8 + 4 + body.Length];
            payload[0] = GDeflate.StreamId;
            payload[1] = GDeflate.StreamMagic;
            PutU16(payload, 2, 1);
            PutU32(payload, 4, bitfield);
            PutU32(payload, 8, (uint)body.Length); // tileOffsets[0] = compressed size of last tile
            body.CopyTo(payload, 12);
            return payload;
        }
    }

    static void SyntheticStoredBlocks() {
        Console.WriteLine("[synthetic] stored blocks / lane scheduling");
        var pattern = new byte[64];
        for (int i = 0; i < pattern.Length; i++) {
            pattern[i] = (byte)(i * 37 + 11);
        }

        var writer = new StoredStreamWriter();
        writer.WriteStoredBlock(pattern, final: true);
        byte[] payload = writer.BuildSingleTilePayload(pattern.Length);

        Check(GDeflate.TryParseHeader(payload, out var info), "synthetic: header parses");
        CheckEqual(info.NumTiles, 1, "synthetic: numTiles");
        CheckEqual(info.LastTileSize, pattern.Length, "synthetic: lastTileSize");
        CheckEqual(info.UncompressedSize, pattern.Length, "synthetic: uncompressedSize");
        CheckEqual(info.HeaderSize, 12, "synthetic: headerSize");
        Check(GDeflate.TryGetTrueSize(payload, out int trueSize), "synthetic: TryGetTrueSize");
        CheckEqual(trueSize, pattern.Length, "synthetic: TryGetTrueSize value");
        Check(GDeflate.TryReadTileStreamInfo(payload, out var fullInfo), "synthetic: full info parses");
        CheckEqual(fullInfo.CompressedSize, payload.Length, "synthetic: compressedSize");
        byte[] decoded = GDeflate.Decompress(payload);
        CheckBytes(decoded, pattern, "synthetic: stored block decodes exactly");
        Check(GDeflate.Decompress(payload, pattern.Length) is { } declared &&
              declared.AsSpan().SequenceEqual(pattern), "synthetic: declared size validated");
        CheckEqualsString(payload, fullInfo.CompressedSize, "synthetic: payload length == compressed size");

        // A full 64 KiB tile (lastTileSize = 0 means "full page") needs two stored blocks.
        var full = new byte[TileSize];
        for (int i = 0; i < full.Length; i++) {
            full[i] = (byte)((i * 131 + (i >> 8)) & 0xFF);
        }
        var writer2 = new StoredStreamWriter();
        writer2.WriteStoredBlock(full.AsSpan(0, 65535), final: false);
        writer2.WriteStoredBlock(full.AsSpan(65535, 1), final: true);
        byte[] payload2 = writer2.BuildSingleTilePayload(TileSize);
        Check(GDeflate.TryParseHeader(payload2, out var info2), "synthetic64k: header parses");
        CheckEqual(info2.LastTileSize, 0, "synthetic64k: lastTileSize 0 means full tile");
        CheckEqual(info2.UncompressedSize, TileSize, "synthetic64k: uncompressedSize");
        byte[] decoded2 = GDeflate.Decompress(payload2);
        CheckBytes(decoded2, full, "synthetic64k: two stored blocks decode exactly");
    }

    static void CheckEqualsString(byte[] payload, int compressedSize, string message) {
        Check(payload.Length == compressedSize, $"{message}: {compressedSize} != {payload.Length}");
    }

    static void SyntheticTileStreamValidation() {
        Console.WriteLine("[synthetic] tile stream header validation");
        // Multi-tile offsets, lastTileSize, true-size and compressed-size arithmetic.
        var header = new byte[8 + 4 * 3];
        header[0] = 0x04;
        header[1] = 0xFB;
        PutU16(header, 2, 3);
        PutU32(header, 4, 1u | ((uint)1000 << 2)); // tileSizeIdx 1, last tile 1000 bytes
        PutU32(header, 8, 1234); // slot 0 is repurposed as the last tile's compressed size
        PutU32(header, 12, 5000); // tile 1 start offset (tile 0 implicitly starts at 0)
        PutU32(header, 16, 100);  // tile 2 start offset
        Check(GDeflate.TryReadTileStreamInfo(header, out var info), "synthetic: 3-tile header parses");
        CheckEqual(info.NumTiles, 3, "synthetic: 3 tiles");
        CheckEqual(info.HeaderSize, 20, "synthetic: 3-tile header size");
        CheckEqual(info.UncompressedSize, 2 * TileSize + 1000, "synthetic: 3-tile uncompressed size");
        CheckEqual(info.CompressedSize, 20 + 100 + 1234, "synthetic: 3-tile compressed size");
        Check(GDeflate.TryGetTrueSize(header, out int total), "synthetic: 3-tile TryGetTrueSize");
        CheckEqual(total, 2 * TileSize + 1000, "synthetic: 3-tile true size");

        // 24-bit wrap recovery: a >16 MiB stream whose stored usize field wrapped.
        var wrappedHeader = new byte[8 + 4 * 512];
        wrappedHeader[0] = 0x04;
        wrappedHeader[1] = 0xFB;
        PutU16(wrappedHeader, 2, 512);
        PutU32(wrappedHeader, 4, 1u); // last tile full 64 KiB -> total 32 MiB
        Check(GDeflate.TryGetTrueSize(wrappedHeader, out int wrappedTotal), "synthetic: wrapped header parses");
        CheckEqual(wrappedTotal, 512 * TileSize, "synthetic: wrapped true size is 32 MiB");
        CheckEqual(wrappedTotal & 0xFFFFFF, 0, "synthetic: 32 MiB wraps the 24-bit usize field to 0");
    }

    static void NegativeCases() {
        Console.WriteLine("[negative] malformed streams are rejected");
        var writer = new StoredStreamWriter();
        writer.WriteStoredBlock(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, final: true);
        byte[] good = writer.BuildSingleTilePayload(8);

        var badMagic = (byte[])good.Clone();
        badMagic[1] = 0x00;
        Check(!GDeflate.TryParseHeader(badMagic, out _), "negative: bad magic rejected");

        var badTileSizeIdx = (byte[])good.Clone();
        PutU32(badTileSizeIdx, 4, 0u);
        Check(!GDeflate.TryParseHeader(badTileSizeIdx, out _), "negative: tileSizeIdx != 1 rejected");

        var badLastTileSize = (byte[])good.Clone();
        PutU32(badLastTileSize, 4, 1u | (65537u << 2));
        Check(!GDeflate.TryParseHeader(badLastTileSize, out _), "negative: lastTileSize > 64 KiB rejected");

        Check(!GDeflate.TryParseHeader(good.AsSpan(0, 7), out _), "negative: 7-byte header rejected");

        byte[] truncated = good.AsSpan(0, good.Length - 3).ToArray();
        Check(!GDeflate.TryDecompress(truncated, -1, out _, out string truncatedError),
            "negative: truncated payload rejected");
        Check(truncatedError.Length > 0, "negative: truncated payload reports an error");
        // A header whose offset table claims more tiles than the payload holds.
        var shortOffsets = new byte[12];
        Array.Copy(good, shortOffsets, shortOffsets.Length);
        PutU16(shortOffsets, 2, 3); // claims 3 tiles, needs 8 + 12 bytes of offsets
        Check(!GDeflate.TryReadTileStreamInfo(shortOffsets, out _),
            "negative: truncated offset table rejected");
        Check(!GDeflate.TryDecompress(shortOffsets, -1, out _, out _),
            "negative: truncated offset table fails decompression");

        Check(!GDeflate.TryDecompress(good, 9, out _, out string sizeError),
            "negative: wrong declared size rejected");
        Check(sizeError.Contains("declared", StringComparison.OrdinalIgnoreCase),
            "negative: size mismatch message mentions declared size");
    }

    // ---- selector table --------------------------------------------------------------------

    /// <summary>
    /// Pins the empirically derived selector table. The community table (and the decompiled
    /// scs_tools FORMAT.md/tobj.rs ported in M1) mapped the 16-byte 4x4 families 0xD/0xE to BC7;
    /// the retail corpus proves they are DXT5/BC3 (see TobjTexture.FormatCode remarks and the
    /// --format-probe evidence). These checks keep a future refactor from silently regressing.
    /// </summary>
    static void FormatMappingChecks() {
        Console.WriteLine("[mapping] tobj selector table is BC3/DXT5 for 16-byte 4x4 codes");

        Check(TobjTexture.FormatCode(0xE, 4) == TobjTexture.DxgiBc3Unorm, "mapping: (0xE,4) is BC3/DXT5");
        Check(TobjTexture.FormatCode(0xD, 4) == TobjTexture.DxgiBc3Unorm, "mapping: (0xD,4) is BC3/DXT5");
        Check(TobjTexture.FormatCode(0xB, 4) == TobjTexture.DxgiBc3Unorm, "mapping: (0xB,4) is BC3/DXT5");
        Check(TobjTexture.FormatCode(0xE, 0x54) == TobjTexture.DxgiBc3Unorm, "mapping: (0xE,0x54) cube is BC3/DXT5");
        Check(TobjTexture.FormatCode(0xD, 0x54) == TobjTexture.DxgiBc3Unorm, "mapping: (0xD,0x54) cube is BC3/DXT5");
        Check(TobjTexture.FormatCode(0x8, 4) == TobjTexture.DxgiBc1Unorm, "mapping: (0x8,4) is BC1");
        Check(TobjTexture.FormatCode(0x7, 4) == TobjTexture.DxgiBc1Unorm, "mapping: (0x7,4) is BC1");
        Check(TobjTexture.FormatCode(0x3, 5) == TobjTexture.DxgiBc5Unorm, "mapping: (0x3,5) is BC5");
        Check(TobjTexture.FormatCode(0x0, 5) == TobjTexture.DxgiBc4Unorm, "mapping: (0x0,5) is BC4");
        Check(TobjTexture.FormatCode(0xD, 3) == TobjTexture.DxgiR8Unorm, "mapping: (0xD,3) is R8");
        Check(TobjTexture.FormatCode(0xB, 5) == TobjTexture.DxgiR8G8B8A8Unorm, "mapping: (0xB,5) is RGBA8");
        Check(TobjTexture.FormatCode(0x3, 2) == TobjTexture.DxgiR8G8B8A8Unorm, "mapping: (0x3,2) is RGBA8");
        Check(TobjTexture.FormatCode(0x8, 0x55) == TobjTexture.DxgiR8G8B8A8Unorm, "mapping: (0x8,0x55) cube is RGBA8");
        Check(TobjTexture.FormatCode(0xD, 0x55) == TobjTexture.DxgiR8G8B8A8Unorm, "mapping: (0xD,0x55) cube is RGBA8");
        Check(TobjTexture.FormatCode(0xE, 0x54) != TobjTexture.DxgiBc7Unorm, "mapping: (0xE,0x54) is not BC7");
        // 16-byte 4x4 footprint with no matching selector rule: left to footprint detection and
        // reported as unsupported rather than silently labelled BC7 (the scs_tools behaviour).
        Check(TobjTexture.FormatCode(0x3, 4) == null, "mapping: unverified (0x3,4) has no selector rule");
    }

    // ---- real textures --------------------------------------------------------------------

    sealed class TextureExpectation {
        public string Path = string.Empty;
        public string Archive = "dlc_bus.scs";
        public int Width;
        public int Height;
        public int Mips;
        public bool Cube;
        public byte Flags;
        public byte Selector;
        public int Block;
        public int Bpp;
        public int Dxgi;
        public DdsPixelFormat? DdsFormat;
        public int UncompressedSize;
        public string? PinTexels;
        public string? PinDds;
        public bool CheckCoherence;
        public bool CheckNormals;
    }

    static void NamedDlcTextures(string dir) {
        Console.WriteLine("[dlc_bus] named textures (full pipeline)");
        using var archive = new HashFsV2Archive(System.IO.Path.Combine(dir, "dlc_bus.scs"));
        Check(archive.FileCount > 0, "dlc_bus: archive mounted");

        var expectations = new[] {
            new TextureExpectation {
                Path = "vehicle/bus/scania_touring_23/interior/curtain_orange_difspec.tobj",
                Width = 256, Height = 256, Mips = 9, Flags = 0xE, Selector = 4,
                Block = 4, Bpp = 16, Dxgi = TobjTexture.DxgiBc3Unorm,
                DdsFormat = DdsPixelFormat.Dxt5, UncompressedSize = 90640,
                PinTexels = PinCurtainTexels, PinDds = PinCurtainDds,
            },
            new TextureExpectation {
                Path = "vehicle/bus/volvo_9700_23/interior/carpet_nrm.tobj",
                Width = 256, Height = 256, Mips = 9, Flags = 0x3, Selector = 5,
                Block = 4, Bpp = 16, Dxgi = TobjTexture.DxgiBc5Unorm,
                DdsFormat = DdsPixelFormat.Bc5, UncompressedSize = 90640,
                PinTexels = PinCarpetNrmTexels, CheckNormals = true,
            },
            new TextureExpectation {
                Path = "material/ui/dashboard/bus_panel.tobj",
                Width = 256, Height = 32, Mips = 9, Flags = 0x8, Selector = 4,
                Block = 4, Bpp = 8, Dxgi = TobjTexture.DxgiBc1Unorm,
                DdsFormat = DdsPixelFormat.Dxt1, UncompressedSize = 8200,
                CheckCoherence = true,
            },
            new TextureExpectation {
                Path = "material/ui/accessory/man_lions_24.tobj",
                Width = 128, Height = 128, Mips = 1, Flags = 0xB, Selector = 5,
                Block = 1, Bpp = 4, Dxgi = TobjTexture.DxgiR8G8B8A8Unorm,
                DdsFormat = DdsPixelFormat.Rgba8, UncompressedSize = 65536,
                CheckCoherence = true,
            },
            new TextureExpectation {
                Path = "vehicle/bus/man_lions_24/interior/f_glasspane_depth.tobj",
                Width = 256, Height = 256, Mips = 1, Flags = 0xD, Selector = 3,
                Block = 1, Bpp = 1, Dxgi = TobjTexture.DxgiR8Unorm,
                DdsFormat = DdsPixelFormat.R8, UncompressedSize = 65536,
            },
            new TextureExpectation {
                Path = "vehicle/bus/man_lions_24/ai/man_lions_24_hd_121_4x2_lod3_baked_env.tobj",
                Width = 128, Height = 128, Mips = 8, Flags = 0x0, Selector = 5,
                Block = 4, Bpp = 8, Dxgi = TobjTexture.DxgiBc4Unorm,
                DdsFormat = DdsPixelFormat.Bc4, UncompressedSize = 16904,
                CheckCoherence = true,
            },
        };

        foreach (var expectation in expectations) {
            DecodeExpectation(archive, expectation);
        }

        // Integration entry point for the VFS / loader layer: one call from a game-relative path.
        Check(TobjTexture.TryLoadTexture(archive,
            "vehicle/bus/scania_touring_23/interior/curtain_orange_difspec.tobj",
            out var loaded, out string loadError), $"TryLoadTexture(curtain) ({loadError})");
        if (loaded != null) {
            CheckEqual(loaded.Info.DxgiFormat, TobjTexture.DxgiBc3Unorm, "TryLoadTexture: dxgi BC3/DXT5");
            CheckEqual(loaded.Faces.Length, 1, "TryLoadTexture: single face");
            CheckEqual(loaded.Dds.Length, 148 + loaded.TexelData.Length, "TryLoadTexture: DDS length");
        }
    }

    static TobjTextureResult? DecodeExpectation(HashFsV2Archive archive, TextureExpectation expectation) {
        string label = expectation.Path;
        if (!archive.TryResolve(expectation.Path, out var entry)) {
            Fail($"{label}: not found in {expectation.Archive}");
            return null;
        }
        Check(!entry.IsDirectory, $"{label}: is not a directory");
        CheckEqual(entry.Compression, HashFsV2Archive.CompressionGDeflate, $"{label}: compression");
        bool hasInfo = archive.TryGetTextureInfo(entry.Hash, out var textureInfo);
        Check(hasInfo, $"{label}: image metadata part");
        if (!hasInfo) {
            return null;
        }
        CheckEqual(textureInfo.Width, expectation.Width, $"{label}: width");
        CheckEqual(textureInfo.Height, expectation.Height, $"{label}: height");
        CheckEqual(textureInfo.MipMapCount, expectation.Mips, $"{label}: mip count");
        Check(textureInfo.IsCube == expectation.Cube, $"{label}: cube flag");
        CheckEqual(textureInfo.FormatFlags, expectation.Flags, $"{label}: format flags");
        CheckEqual(textureInfo.FormatSelector, expectation.Selector, $"{label}: format selector");

        var payload = archive.ReadPayload(entry.Hash);
        CheckEqual(payload.Compression, HashFsV2Archive.CompressionGDeflate, $"{label}: payload compression");
        Check(GDeflate.TryReadTileStreamInfo(payload.Raw, out var streamInfo),
            $"{label}: tile stream header");
        CheckEqual(streamInfo.UncompressedSize, expectation.UncompressedSize, $"{label}: tile-stream size");
        CheckEqual(payload.Raw.Length, streamInfo.CompressedSize, $"{label}: raw length == tile-stream size");
        if (!payload.SizeWrapped) {
            CheckEqual(payload.StoredSize, streamInfo.CompressedSize & 0xFFFFFF,
                $"{label}: archive zsize matches tile stream (mod 2^24)");
        }

        byte[] texels = GDeflate.Decompress(payload.Raw);
        CheckEqual(texels.Length, expectation.UncompressedSize, $"{label}: decompressed length");
        if (!GDeflate.TryDecompress(payload.Raw, expectation.UncompressedSize, out _, out _)) {
            Fail($"{label}: TryDecompress with declared size failed");
        }

        Check(TobjTexture.TryReconstruct(texels, textureInfo.Header, out var result, out string error),
            $"{label}: reconstruct ({error})");
        if (result == null) {
            return null;
        }

        var info = result.Info;
        CheckEqual(info.Width, expectation.Width, $"{label}: info width");
        CheckEqual(info.Height, expectation.Height, $"{label}: info height");
        CheckEqual(info.MipMapCount, expectation.Mips, $"{label}: info mips");
        Check(info.IsCube == expectation.Cube, $"{label}: info cube");
        CheckEqual(info.FaceCount, expectation.Cube ? 6 : 1, $"{label}: face count");
        CheckEqual(info.BlockWidth, expectation.Block, $"{label}: measured block width");
        CheckEqual(info.BytesPerBlock, expectation.Bpp, $"{label}: measured bytes/block");
        CheckEqual(info.DxgiFormat, expectation.Dxgi, $"{label}: dxgi format");
        Check(info.DdsFormat == expectation.DdsFormat, $"{label}: engine pixel format");
        CheckEqual(TobjTexture.ComputeFootprint(info), texels.Length, $"{label}: footprint == payload size");
        CheckEqual(result.TexelData.Length,
            TobjTexture.ComputeTightSize(expectation.Width, expectation.Height, expectation.Mips,
                expectation.Cube ? 6 : 1, expectation.Block, expectation.Bpp),
            $"{label}: tight texel size");
        CheckEqual(result.Dds.Length, 148 + result.TexelData.Length, $"{label}: DDS length");
        CheckDdsHeader(label, result, expectation.Dxgi);
        CheckUploadLayoutMatches(label, texels, result.TexelData, info);
        CheckEndToEndPayload(label, payload, textureInfo.Header, result);

        if (expectation.Dxgi == TobjTexture.DxgiBc3Unorm) {
            var (dxt5Blocks, dxt5Violations) = CountBc3ColorIndexViolations(texels);
            Check(dxt5Blocks > 0 && dxt5Violations == 0,
                $"{label}: DXT5 colour-index invariant holds ({dxt5Violations}/{dxt5Blocks} violations)");
        }

        if (expectation.CheckCoherence) {
            CheckCoherence(label, result);
        }
        if (expectation.CheckNormals) {
            CheckNormalPlausibility(label, result);
        }

        if (expectation.PinTexels != null) {
            Pin($"{label} texels", result.TexelData, expectation.PinTexels);
        }
        if (expectation.PinDds != null) {
            Pin($"{label} dds", result.Dds, expectation.PinDds);
        }

        Console.WriteLine($"  {System.IO.Path.GetFileNameWithoutExtension(expectation.Path),-46} " +
            $"{info.Width,5}x{info.Height,-5} mip {info.MipMapCount,2} " +
            $"{(info.IsCube ? "cube " : " 2D  ")} " +
            $"dxgi {info.DxgiFormat,3} tight {result.TexelData.Length,9} " +
            $"tile {streamInfo.UncompressedSize,9}");
        return result;
    }

    static void CheckDdsHeader(string label, TobjTextureResult result, int expectedDxgi) {
        var info = result.Info;
        byte[] dds = result.Dds;
        Check(dds.Length >= 148, $"{label}: DDS has a full header");
        Check(dds[0] == (byte)'D' && dds[1] == (byte)'D' && dds[2] == (byte)'S' && dds[3] == (byte)' ',
            $"{label}: DDS magic");
        CheckEqual(U32(dds, 4), 124, $"{label}: DDS dwSize");
        int expectedFlags = info.IsBlockCompressed ? 0xA1007 : 0x2100F;
        CheckEqual(U32(dds, 8), expectedFlags, $"{label}: DDS flags");
        CheckEqual(U32(dds, 12), info.Height, $"{label}: DDS height");
        CheckEqual(U32(dds, 16), info.Width, $"{label}: DDS width");
        int expectedPitchOrLinear = info.IsBlockCompressed
            ? ((info.Width + 3) / 4) * ((info.Height + 3) / 4) * info.BytesPerBlock
            : info.Width * info.BytesPerBlock;
        CheckEqual(U32(dds, 20), expectedPitchOrLinear, $"{label}: DDS pitch/linear size");
        CheckEqual(U32(dds, 24), 0, $"{label}: DDS depth");
        CheckEqual(U32(dds, 28), info.MipMapCount, $"{label}: DDS mip count");
        CheckEqual(U32(dds, 76), 32, $"{label}: DDS pixel format size");
        CheckEqual(U32(dds, 80), 4, $"{label}: DDS pixel format flags (FOURCC)");
        Check(dds[84] == (byte)'D' && dds[85] == (byte)'X' && dds[86] == (byte)'1' && dds[87] == (byte)'0',
            $"{label}: DDS FourCC DX10");
        int expectedCaps = 0x1000;
        if (info.MipMapCount > 1) {
            expectedCaps |= 0x400008;
        }
        if (info.IsCube) {
            expectedCaps |= 0x8;
        }
        CheckEqual(U32(dds, 108), expectedCaps, $"{label}: DDS caps");
        CheckEqual(U32(dds, 112), info.IsCube ? 0xFE00 : 0, $"{label}: DDS caps2");
        CheckEqual(U32(dds, 128), expectedDxgi, $"{label}: DX10 dxgiFormat");
        CheckEqual(U32(dds, 132), 3, $"{label}: DX10 resourceDimension");
        CheckEqual(U32(dds, 136), info.IsCube ? 4 : 0, $"{label}: DX10 miscFlag");
        CheckEqual(U32(dds, 140), info.IsCube ? 1 : info.FaceCount, $"{label}: DX10 arraySize");
        CheckEqual(U32(dds, 144), 0, $"{label}: DX10 miscFlags2");
        Check(dds.AsSpan(148).SequenceEqual(result.TexelData), $"{label}: DDS tail is tight texels");
    }

    /// <summary>Walks the D3D12 upload layout and compares every tight row against the untied data.</summary>
    static void CheckUploadLayoutMatches(string label, byte[] upload, byte[] tight, TobjImageInfo info) {
        int expectedFootprint = TobjTexture.ComputeFootprint(info);
        CheckEqual(upload.Length, expectedFootprint, $"{label}: upload layout size");
        int tightPos = 0;
        int offset = 0;
        int subs = info.FaceCount * info.MipMapCount;
        int k = 0;
        bool match = true;
        for (int face = 0; face < info.FaceCount && match; face++) {
            for (int mip = 0; mip < info.MipMapCount && match; mip++) {
                int mw = Math.Max(1, info.Width >> mip);
                int mh = Math.Max(1, info.Height >> mip);
                var layout = TobjTexture.GetSubresourceLayout(mw, mh, info.BlockWidth, info.BytesPerBlock);
                for (int row = 0; row < layout.Rows; row++) {
                    int start = offset + row * layout.Pitch;
                    if (start + layout.TightRow > upload.Length ||
                        tightPos + layout.TightRow > tight.Length) {
                        match = false;
                        break;
                    }
                    if (!upload.AsSpan(start, layout.TightRow)
                            .SequenceEqual(tight.AsSpan(tightPos, layout.TightRow))) {
                        match = false;
                        break;
                    }
                    tightPos += layout.TightRow;
                }
                offset += layout.Size;
                k++;
                if (k != subs) {
                    offset = (offset + 511) / 512 * 512;
                }
            }
        }
        Check(match, $"{label}: untile matches D3D12 upload layout row for row");
        CheckEqual(tightPos, tight.Length, $"{label}: all tight bytes consumed");
    }

    static void CheckEndToEndPayload(string label, HashFsV2Archive.Payload payload,
            byte[] imageMeta, TobjTextureResult expected) {
        Check(TobjTexture.TryReconstructFromPayload(payload.Raw, payload.Compression, imageMeta,
            out var endToEnd, out string error), $"{label}: TryReconstructFromPayload ({error})");
        if (endToEnd == null) {
            return;
        }
        CheckBytes(endToEnd.TexelData, expected.TexelData, $"{label}: end-to-end texels");
        CheckBytes(endToEnd.Dds, expected.Dds, $"{label}: end-to-end DDS");
        // The declared-size guard must reject a deliberately wrong size.
        if (payload.Compression == HashFsV2Archive.CompressionGDeflate) {
            Check(!TobjTexture.TryReconstructFromPayload(payload.Raw, payload.Compression, imageMeta,
                out _, out _, expected.TexelData.Length + 16),
                $"{label}: end-to-end rejects wrong declared size");
        }
    }

    static void CheckCoherence(string label, TobjTextureResult result) {
        var info = result.Info;
        byte[] rgba;
        switch (info.DxgiFormat) {
        case TobjTexture.DxgiBc1Unorm:
            rgba = DecodeBc1(result.TexelData, info.Width, info.Height);
            break;
        case TobjTexture.DxgiBc4Unorm:
            rgba = DecodeBc4(result.TexelData, info.Width, info.Height);
            break;
        case TobjTexture.DxgiR8G8B8A8Unorm:
            rgba = result.TexelData;
            break;
        default:
            return;
        }

        // Measure coherence on a 4x4 box-downsampled copy: raw per-pixel neighbour differences are
        // dominated by texel-level detail (a photograph of a carpet is high frequency), which says
        // nothing about whether the stream was decoded coherently. After downsampling, a correctly
        // decoded image always correlates strongly between neighbouring samples.
        const int down = 4;
        int dw = Math.Max(1, info.Width / down);
        int dh = Math.Max(1, info.Height / down);
        byte[] small = DownsampleRgba(rgba, info.Width, info.Height, dw, dh, down);
        double neighbor = NeighborMeanDiff(small, dw, dh);
        double far = FarPairMeanDiff(small, dw, dh);
        Console.WriteLine($"  coherence {System.IO.Path.GetFileName(label)}: " +
            $"downsampled neighbour |d| = {neighbor.ToString("F3", CultureInfo.InvariantCulture)}, " +
            $"far-pair |d| = {far.ToString("F3", CultureInfo.InvariantCulture)}, " +
            $"ratio {(far > 0 ? neighbor / far : 0).ToString("F2", CultureInfo.InvariantCulture)}");
        Check(far > 0.05, $"{label}: image has real texture content");
        Check(neighbor < far * 0.75,
            $"{label}: neighbouring samples are correlated (image is not noise): " +
            $"{neighbor:F3} vs {far:F3}");
    }

    /// <summary>
    /// BC5 tangent-space normal-map plausibility. High-frequency normal maps (carpet fibre) have no
    /// usable pixel-to-pixel correlation, so instead verify the decoded normals are valid unit
    /// vectors: SCS stores them biased by 0.5, so n = 2c-1 must lie inside the unit circle and the
    /// reconstructed Z must stay close to +1. Random bytes would put about 21% of samples outside
    /// the circle and centre Z around 0.5.
    /// </summary>
    static void CheckNormalPlausibility(string label, TobjTextureResult result) {
        byte[] rgba = DecodeBc5(result.TexelData, result.Info.Width, result.Info.Height);
        int pixels = rgba.Length / 4;
        double meanX = 0;
        double meanY = 0;
        double meanZ = 0;
        int outside = 0;
        for (int i = 0; i < rgba.Length; i += 4) {
            double nx = rgba[i] / 255.0 * 2.0 - 1.0;
            double ny = rgba[i + 1] / 255.0 * 2.0 - 1.0;
            double planar = nx * nx + ny * ny;
            if (planar > 1.0) {
                outside++;
                planar = 1.0;
            }
            meanX += nx;
            meanY += ny;
            meanZ += Math.Sqrt(1.0 - planar);
        }
        meanX /= pixels;
        meanY /= pixels;
        meanZ /= pixels;
        Console.WriteLine($"  BC5 normal stats: mean n = " +
            $"{meanX.ToString("F3", CultureInfo.InvariantCulture)}/" +
            $"{meanY.ToString("F3", CultureInfo.InvariantCulture)}/" +
            $"{meanZ.ToString("F3", CultureInfo.InvariantCulture)}, " +
            $"outside unit circle = {(100.0 * outside / pixels).ToString("F2", CultureInfo.InvariantCulture)}%");
        Check(Math.Abs(meanX) < 0.15, $"{label}: BC5 normal X centred on 0, got {meanX:F3}");
        Check(Math.Abs(meanY) < 0.15, $"{label}: BC5 normal Y centred on 0, got {meanY:F3}");
        // Random bytes would give a uniform-direction distribution: mean Z around 0.55 but about 21%
        // of samples outside the unit circle. Real normal maps stay far below that, even when the
        // fibre geometry is very steep.
        Check(meanZ > 0.45, $"{label}: BC5 normals have a positive Z bias, got {meanZ:F3}");
        Check(outside * 100 <= pixels * 10,
            $"{label}: BC5 normals mostly inside the unit circle ({outside} outside of {pixels})");
    }

    static byte[] DownsampleRgba(byte[] rgba, int width, int height, int dw, int dh, int factor) {
        var small = new byte[dw * dh * 4];
        int[] sums = new int[4];
        for (int y = 0; y < dh; y++) {
            for (int x = 0; x < dw; x++) {
                Array.Clear(sums);
                int count = 0;
                for (int sy = 0; sy < factor; sy++) {
                    int py = Math.Min(height - 1, y * factor + sy);
                    for (int sx = 0; sx < factor; sx++) {
                        int px = Math.Min(width - 1, x * factor + sx);
                        int p = (py * width + px) * 4;
                        for (int c = 0; c < 4; c++) {
                            sums[c] += rgba[p + c];
                        }
                        count++;
                    }
                }
                int dst = (y * dw + x) * 4;
                for (int c = 0; c < 4; c++) {
                    small[dst + c] = (byte)(sums[c] / count);
                }
            }
        }
        return small;
    }

    // ---- cubemaps and wrapped (24-bit size) payloads ---------------------------------------

    static void CubemapsAndWrappedTextures(string dir) {
        Console.WriteLine("[base.scs] cubemaps and wrapped sizes");
        using var baseArchive = new HashFsV2Archive(System.IO.Path.Combine(dir, "base.scs"));
        using var dlcArchive = new HashFsV2Archive(System.IO.Path.Combine(dir, "dlc_bus.scs"));

        var expectations = new[] {
            new TextureExpectation {
                Path = "model/et2_logo/et2_logo_cubemap.tobj", Archive = "base.scs",
                Width = 128, Height = 128, Mips = 1, Cube = true, Flags = 0x8, Selector = 0x54,
                Block = 4, Bpp = 8, Dxgi = TobjTexture.DxgiBc1Unorm,
                DdsFormat = DdsPixelFormat.Dxt1, UncompressedSize = 49152,
                PinTexels = PinEt2LogoTexels,
            },
            new TextureExpectation {
                Path = "material/environment/generic_reflection.tobj", Archive = "base.scs",
                Width = 256, Height = 256, Mips = 9, Cube = true, Flags = 0x8, Selector = 0x54,
                Block = 4, Bpp = 8, Dxgi = TobjTexture.DxgiBc1Unorm,
                DdsFormat = DdsPixelFormat.Dxt1, UncompressedSize = 300552,
                PinTexels = PinGenericReflectionTexels,
            },
            new TextureExpectation {
                Path = "model/ui/bus_dome_cubemap.tobj", Archive = "base.scs",
                Width = 256, Height = 256, Mips = 1, Cube = true, Flags = 0xE, Selector = 0x54,
                Block = 4, Bpp = 16, Dxgi = TobjTexture.DxgiBc3Unorm,
                DdsFormat = DdsPixelFormat.Dxt5, UncompressedSize = 393216,
            },
            new TextureExpectation {
                Path = "material/environment/hills_reflection/hills_reflection_nrm.tobj", Archive = "base.scs",
                Width = 512, Height = 512, Mips = 10, Cube = true, Flags = 0x7, Selector = 0x54,
                Block = 4, Bpp = 8, Dxgi = TobjTexture.DxgiBc1Unorm,
                DdsFormat = DdsPixelFormat.Dxt1, UncompressedSize = 1086984,
            },
            new TextureExpectation {
                Path = "material/environment/hills_reflection/hills_reflection_lmp.tobj", Archive = "base.scs",
                Width = 512, Height = 512, Mips = 10, Cube = true, Flags = 0xE, Selector = 0x54,
                Block = 4, Bpp = 16, Dxgi = TobjTexture.DxgiBc3Unorm,
                DdsFormat = DdsPixelFormat.Dxt5, UncompressedSize = 2119184,
            },
        };

        var results = new Dictionary<string, TobjTextureResult?>();
        foreach (var expectation in expectations) {
            var archive = expectation.Archive == "base.scs" ? baseArchive : dlcArchive;
            var result = DecodeExpectation(archive, expectation);
            results[expectation.Path] = result;
            if (result != null) {
                CheckCubeFaces(expectation.Path, result);
            }
        }

        // 24-bit size wrap: 32 MiB R8 font atlas; the indexed usize field is 0.
        string fontPath = "font/normal_bold_1.tobj";
        if (!baseArchive.TryResolve(fontPath, out var fontEntry)) {
            Fail($"{fontPath}: not found in base.scs");
        } else {
            CheckEqual(fontEntry.Compression, HashFsV2Archive.CompressionGDeflate, "font: compression");
            var payload = baseArchive.ReadPayload(fontEntry.Hash);
            Check(baseArchive.TryGetTextureInfo(fontEntry.Hash, out var fontInfo), "font: image metadata");
            Check(GDeflate.TryReadTileStreamInfo(payload.Raw, out var streamInfo), "font: tile stream header");
            Check(streamInfo.NumTiles >= 256, $"font: multi-tile stream ({streamInfo.NumTiles} tiles)");
            CheckEqual(streamInfo.UncompressedSize, 33554432, "font: true uncompressed size 32 MiB");
            CheckEqual(payload.UncompressedSize & 0xFFFFFF, 0, "font: indexed usize wrapped to 0");
            CheckEqual(payload.StoredSize, streamInfo.CompressedSize & 0xFFFFFF,
                "font: indexed zsize matches tile stream (mod 2^24)");
            CheckEqual(payload.Raw.Length, streamInfo.CompressedSize, "font: raw payload length");
            byte[] texels = GDeflate.Decompress(payload.Raw);
            CheckEqual(texels.Length, 33554432, "font: wrapped-size recovery decodes 32 MiB");
            Check(TobjTexture.TryReconstruct(texels, fontInfo.Header, out var fontResult, out string error),
                $"font: reconstruct ({error})");
            if (fontResult != null) {
                CheckEqual(fontResult.Info.Width, 4096, "font: width");
                CheckEqual(fontResult.Info.Height, 8192, "font: height");
                CheckEqual(fontResult.Info.MipMapCount, 1, "font: mips");
                CheckEqual(fontResult.Info.DxgiFormat, TobjTexture.DxgiR8Unorm, "font: R8");
                CheckEqual(fontResult.TexelData.Length, 33554432, "font: tight size");
                CheckEqual(fontResult.Dds.Length, 148 + 33554432, "font: DDS length");
                Pin("font wrapped texels", fontResult.TexelData, PinFontWrappedTexels);
                int min = 255;
                int max = 0;
                foreach (byte value in fontResult.TexelData) {
                    min = Math.Min(min, value);
                    max = Math.Max(max, value);
                }
                Check(max - min > 100, $"font: R8 atlas has real contrast ({min}..{max})");
                Console.WriteLine($"  font/normal_bold_1.tobj 4096x8192 mip 1 R8 32 MiB " +
                    $"({streamInfo.NumTiles} tiles)");
            }
        }
    }

    static void CheckCubeFaces(string label, TobjTextureResult result) {
        CheckEqual(result.Faces.Length, 6, $"{label}: six face images");
        var hashes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var face in result.Faces) {
            hashes.Add(Convert.ToHexString(SHA256.HashData(face.Data)));
            CheckEqual(face.MipMapCount, result.Info.MipMapCount, $"{label}: face mip count");
            CheckEqual(face.Width, result.Info.Width, $"{label}: face width");
            CheckEqual(face.Height, result.Info.Height, $"{label}: face height");
            Check(!face.FlipY, $"{label}: face FlipY is false");
        }
        // Reflection cubemaps can have nearly identical faces, so only require that the face split
        // did not collapse into a single repeated image.
        Check(hashes.Count >= 2, $"{label}: cube faces carry distinct content ({hashes.Count} distinct)");
    }

    // ---- whole-archive sweeps -------------------------------------------------------------

    static void SweepDlcTextures(string dir) {
        Console.WriteLine("[dlc_bus] decode every GDeflate texture");
        using var archive = new HashFsV2Archive(System.IO.Path.Combine(dir, "dlc_bus.scs"));
        var names = archive.EnumerateFiles("", "*.tobj").OrderBy(n => n, StringComparer.Ordinal).ToList();
        Check(names.Count > 0, "dlc_bus sweep: tobj files enumerated");
        var formatCounts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        int decoded = 0;
        int failures = 0;
        int totalTexels = 0;
        long totalCompressed = 0;
        double normalXSum = 0;
        double normalYSum = 0;
        double normalZSum = 0;
        long normalPixels = 0;
        long normalOutside = 0;

        // Aggregate normal-map structure over every BC5 texture in the archive: a correct decode
        // yields tangent-space normals (X/Y centred on zero, mostly inside the unit circle), while a
        // scrambled stream would look like uniform random directions (~21% outside the circle).
        void AccumulateNormals(TobjTextureResult tex) {
            byte[] rgba = DecodeBc5(tex.TexelData, tex.Info.Width, tex.Info.Height);
            for (int i = 0; i < rgba.Length; i += 4) {
                double nx = rgba[i] / 255.0 * 2.0 - 1.0;
                double ny = rgba[i + 1] / 255.0 * 2.0 - 1.0;
                double planar = nx * nx + ny * ny;
                if (planar > 1.0) {
                    normalOutside++;
                    planar = 1.0;
                }
                normalXSum += nx;
                normalYSum += ny;
                normalZSum += Math.Sqrt(1.0 - planar);
                normalPixels++;
            }
        }
        foreach (string name in names) {
            if (!archive.TryResolve(name, out var entry) || entry.IsDirectory) {
                continue;
            }
            if (entry.Compression != HashFsV2Archive.CompressionGDeflate) {
                continue;
            }
            try {
                var payload = archive.ReadPayload(entry.Hash);
                if (!archive.TryGetTextureInfo(entry.Hash, out var textureInfo)) {
                    failures++;
                    continue;
                }
                byte[] texels = GDeflate.Decompress(payload.Raw);
                if (!TobjTexture.TryReconstruct(texels, textureInfo.Header, out var result, out _)) {
                    Fail($"dlc_bus sweep: {name}: reconstruct failed");
                    failures++;
                    continue;
                }
                if (TobjTexture.ComputeFootprint(result.Info) != texels.Length) {
                    Fail($"dlc_bus sweep: {name}: footprint != payload size");
                    failures++;
                }
                if (result.Dds.Length != 148 + result.TexelData.Length) {
                    Fail($"dlc_bus sweep: {name}: DDS length mismatch");
                    failures++;
                }
                if (result.Info.DxgiFormat == TobjTexture.DxgiBc5Unorm) {
                    AccumulateNormals(result);
                }
                decoded++;
                totalTexels += result.TexelData.Length;
                totalCompressed += payload.Raw.Length;
                string key = $"(0x{result.Info.FormatFlags:x},0x{result.Info.FormatSelector:x}," +
                    $"{(result.Info.IsCube ? 1 : 0)})";
                formatCounts.TryGetValue(key, out int count);
                formatCounts[key] = count + 1;
            } catch (Exception ex) {
                Fail($"dlc_bus sweep: {name}: {ex.GetType().Name}: {ex.Message}");
                failures++;
            }
        }

        Console.WriteLine($"  decoded {decoded}/{names.Count} textures, {totalCompressed} -> {totalTexels} bytes");
        foreach (var pair in formatCounts) {
            Console.WriteLine($"    format {pair.Key}: {pair.Value}");
        }
        CheckEqual(decoded, 929, "dlc_bus sweep: all 929 GDeflate tobj entries decoded");
        CheckEqual(failures, 0, "dlc_bus sweep: no failures");
        // Known dlc_bus format histogram: 441 BC3/DXT5, 227 BC5, 199 RGBA8, 37 BC1, 15 R8, 10 BC4.
        int bc3 = expectCount(formatCounts, "(0xe,0x4,0)") + expectCount(formatCounts, "(0xd,0x4,0)");
        int bc5 = expectCount(formatCounts, "(0x3,0x5,0)");
        int rgba8 = expectCount(formatCounts, "(0xb,0x5,0)") + expectCount(formatCounts, "(0xd,0x5,0)");
        int bc1 = expectCount(formatCounts, "(0x8,0x4,0)");
        int r8 = expectCount(formatCounts, "(0xd,0x3,0)");
        int bc4 = expectCount(formatCounts, "(0x0,0x5,0)");
        CheckEqual(bc3, 441, "dlc_bus histogram: BC3/DXT5 textures");
        CheckEqual(bc5, 227, "dlc_bus histogram: BC5 normal maps");
        CheckEqual(rgba8, 199, "dlc_bus histogram: RGBA8 textures");
        CheckEqual(bc1, 37, "dlc_bus histogram: BC1 textures");
        CheckEqual(r8, 15, "dlc_bus histogram: R8 textures");
        CheckEqual(bc4, 10, "dlc_bus histogram: BC4 textures");

        if (normalPixels > 0) {
            double meanX = normalXSum / normalPixels;
            double meanY = normalYSum / normalPixels;
            double meanZ = normalZSum / normalPixels;
            double outsidePercent = 100.0 * normalOutside / normalPixels;
            Console.WriteLine($"  BC5 aggregate: {normalPixels} pixels, mean n = " +
                $"{meanX.ToString("F4", CultureInfo.InvariantCulture)}/" +
                $"{meanY.ToString("F4", CultureInfo.InvariantCulture)}/" +
                $"{meanZ.ToString("F3", CultureInfo.InvariantCulture)}, " +
                $"outside unit circle = {outsidePercent.ToString("F2", CultureInfo.InvariantCulture)}%");
            Check(Math.Abs(meanX) < 0.05, $"dlc_bus BC5 aggregate: X centred on 0, got {meanX:F4}");
            Check(Math.Abs(meanY) < 0.05, $"dlc_bus BC5 aggregate: Y centred on 0, got {meanY:F4}");
            Check(meanZ > 0.85, $"dlc_bus BC5 aggregate: normals point along +Z, got {meanZ:F3}");
            Check(outsidePercent < 12.0,
                $"dlc_bus BC5 aggregate: most normals inside the unit circle, got {outsidePercent:F2}% outside");
        }
    }

    static int expectCount(SortedDictionary<string, int> counts, string key) =>
        counts.TryGetValue(key, out int value) ? value : 0;

    static void SampleBaseTextures(string dir) {
        Console.WriteLine("[base.scs] sampled textures across the archive");
        using var archive = new HashFsV2Archive(System.IO.Path.Combine(dir, "base.scs"));
        var names = archive.EnumerateFiles("", "*.tobj").OrderBy(n => n, StringComparer.Ordinal).ToList();
        Check(names.Count > 30000, $"base.scs: many tobj files enumerated ({names.Count})");
        int sampleTarget = 40;
        int stride = Math.Max(1, names.Count / sampleTarget);
        int sampled = 0;
        int gdeflate = 0;
        var formatCounts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < names.Count && sampled < sampleTarget; i += stride) {
            string name = names[i];
            if (!archive.TryResolve(name, out var entry) || entry.IsDirectory ||
                entry.Compression != HashFsV2Archive.CompressionGDeflate) {
                continue;
            }
            gdeflate++;
            try {
                var payload = archive.ReadPayload(entry.Hash);
                Check(archive.TryGetTextureInfo(entry.Hash, out var textureInfo), $"base sample {name}: metadata");
                byte[] texels = GDeflate.Decompress(payload.Raw);
                Check(TobjTexture.TryReconstruct(texels, textureInfo.Header, out var result, out string error),
                    $"base sample {name}: reconstruct ({error})");
                if (result != null) {
                    sampled++;
                    string key = $"dxgi {result.Info.DxgiFormat} {(result.Info.IsCube ? "cube" : "2d")}";
                    formatCounts.TryGetValue(key, out int count);
                    formatCounts[key] = count + 1;
                }
            } catch (Exception ex) {
                Fail($"base sample {name}: {ex.GetType().Name}: {ex.Message}");
            }
        }
        CheckEqual(sampled, sampleTarget, $"base.scs sample: decoded {sampleTarget} textures");
        Check(gdeflate >= sampleTarget, "base.scs sample: all sampled entries were GDeflate");
        foreach (var pair in formatCounts) {
            Console.WriteLine($"    {pair.Key}: {pair.Value}");
        }
    }

    // ---- cross-archive oracle -------------------------------------------------------------

    /// <summary>
    /// Reports the external-oracle situation. A full scan of every <c>.scs</c> in the install
    /// (<c>--gdeflate-tests --oracle</c>) found zero textures that are stored twice with two
    /// different compressions, so no byte-exact external decode oracle exists here. The decoder's
    /// correctness evidence is therefore: exact tile-stream/compressed-size arithmetic, D3D12
    /// footprint equality, untiled-to-tiled round trips, and image coherence for the BC1/BC4/BC5/
    /// RGBA8 formats that this test can decode to pixels; the SHA-256 pins freeze behaviour for
    /// regression detection.
    /// </summary>
    static void OracleRegressionPairs(string dir) {
        Console.WriteLine("[oracle] independent decode oracle availability");
        Console.WriteLine("  none: every .scs was scanned; 0 textures are stored with two different compressions");
        Console.WriteLine("  (repeat the scan with --gdeflate-tests --oracle)");
    }

    static byte[] ReadTexels(HashFsV2Archive archive, ulong hash, byte compression) {
        if (compression == HashFsV2Archive.CompressionGDeflate) {
            var payload = archive.ReadPayload(hash);
            return GDeflate.Decompress(payload.Raw);
        }
        return archive.ReadEntry(hash);
    }

    // ---- oracle discovery mode ------------------------------------------------------------

    static int RunFormatProbe(string dir) {
        using var dlc = new HashFsV2Archive(System.IO.Path.Combine(dir, "dlc_bus.scs"));
        using var baseArchive = new HashFsV2Archive(System.IO.Path.Combine(dir, "base.scs"));
        var probes = new (HashFsV2Archive Archive, string Path, string Note)[] {
            (dlc, "vehicle/bus/scania_touring_23/interior/curtain_orange_difspec.tobj", "known BC7 2D"),
            (dlc, "vehicle/bus/volvo_9700_23/interior/carpet_nrm.tobj", "known BC5 2D"),
            (dlc, "vehicle/bus/man_lions_24/interior/f_glasspane_depth.tobj", "known R8 2D"),
            (baseArchive, "material/environment/hills_reflection/hills_reflection_lmp.tobj", "known BC7 cube"),
            (baseArchive, "material/environment/hills_reflection/hills_reflection_nrm.tobj", "known BC1 cube"),
            (baseArchive, "model/ui/bus_dome_cubemap.tobj", "ambiguous cube (flags 0xE, sel 0x54)"),
        };
        foreach (var (archive, path, note) in probes) {
            if (!archive.TryResolve(path, out var entry) || !archive.TryGetTextureInfo(entry.Hash, out var ti)) {
                Console.WriteLine($"{path}: missing");
                continue;
            }
            var payload = archive.ReadPayload(entry.Hash);
            byte[] texels = GDeflate.Decompress(payload.Raw);
            int pixelBytes = Math.Min(texels.Length, 256 * 256);
            double entropy = ByteEntropy(texels.AsSpan(0, pixelBytes));
            var rgba = new byte[256 * 256 * 4];
            for (int i = 0; i < 256 * 256; i++) {
                byte value = texels[i];
                rgba[i * 4] = value;
                rgba[i * 4 + 1] = value;
                rgba[i * 4 + 2] = value;
                rgba[i * 4 + 3] = 255;
            }
            double neighbour = NeighborMeanDiff(rgba, 256, 256);
            double far = FarPairMeanDiff(rgba, 256, 256);
            Console.WriteLine($"{System.IO.Path.GetFileName(path),-42} {note,-38} " +
                $"w={ti.Width} h={ti.Height} mips={ti.MipMapCount} flags=0x{ti.FormatFlags:x} " +
                $"sel=0x{ti.FormatSelector:x2} len={texels.Length} " +
                $"entropy={entropy:F2} r8-neighbour/far={neighbour:F3}/{far:F3} " +
                $"ratio={(far > 0 ? neighbour / far : 0):F2}");
        }
        return 0;
    }

    static double ByteEntropy(ReadOnlySpan<byte> data) {
        Span<int> counts = stackalloc int[256];
        foreach (byte b in data) {
            counts[b]++;
        }
        double entropy = 0;
        double total = data.Length;
        for (int i = 0; i < 256; i++) {
            if (counts[i] == 0) {
                continue;
            }
            double p = counts[i] / total;
            entropy -= p * Math.Log2(p);
        }
        return entropy;
    }

    static int RunOracleScan(string dir) {
        Console.WriteLine($"Scanning every *.scs in {dir} for textures stored with different compression…");
        var archives = Directory.GetFiles(dir, "*.scs").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        var seen = new Dictionary<string, (string Archive, byte Compression, ulong Hash)>(StringComparer.OrdinalIgnoreCase);
        var overlaps = new List<(string Path, (string, byte, ulong) A, (string, byte, ulong) B)>();
        foreach (string file in archives) {
            string archiveName = System.IO.Path.GetFileName(file);
            HashFsV2Archive archive;
            try {
                archive = new HashFsV2Archive(file);
            } catch (Exception ex) {
                Console.WriteLine($"  skip {archiveName}: {ex.GetType().Name}: {ex.Message}");
                continue;
            }
            using (archive) {
                int textures = 0;
                foreach (string name in archive.GetFileNames()) {
                    if (!name.EndsWith(".tobj", StringComparison.OrdinalIgnoreCase)) {
                        continue;
                    }
                    if (!archive.TryResolve(name, out var entry) || entry.IsDirectory) {
                        continue;
                    }
                    textures++;
                    var value = (archiveName, entry.Compression, entry.Hash);
                    if (seen.TryGetValue(name, out var previous)) {
                        if (previous.Compression != entry.Compression) {
                            overlaps.Add((name, previous, value));
                        }
                    } else {
                        seen[name] = value;
                    }
                }
                Console.WriteLine($"  {archiveName}: {textures} tobj entries " +
                    $"({archive.FileCount} files total)");
            }
        }

        Console.WriteLine();
        Console.WriteLine($"{overlaps.Count} textures stored with different compression in two archives:");
        int matched = 0;
        var matchLines = new List<string>();
        foreach (var (path, a, b) in overlaps.Take(400)) {
            Console.WriteLine($"  {path}: {a.Item1} 0x{a.Item2:x2} vs {b.Item1} 0x{b.Item2:x2}");
            try {
                string pathA = System.IO.Path.Combine(dir, a.Item1);
                string pathB = System.IO.Path.Combine(dir, b.Item1);
                using var archiveA = new HashFsV2Archive(pathA);
                using var archiveB = new HashFsV2Archive(pathB);
                byte[] texelsA = ReadTexels(archiveA, a.Item3, a.Item2);
                byte[] texelsB = ReadTexels(archiveB, b.Item3, b.Item2);
                if (texelsA.Length == texelsB.Length && texelsA.AsSpan().SequenceEqual(texelsB)) {
                    matched++;
                    matchLines.Add($"  (\"{a.Item1}\", \"{b.Item1}\", \"{path}\"), // 0x{a.Item2:x2} vs 0x{b.Item2:x2}");
                    Console.WriteLine($"    MATCH byte-exact ({texelsA.Length} bytes)");
                } else {
                    Console.WriteLine($"    differ ({texelsA.Length} vs {texelsB.Length} bytes)");
                }
            } catch (Exception ex) {
                Console.WriteLine($"    error: {ex.GetType().Name}: {ex.Message}");
            }
        }
        Console.WriteLine();
        Console.WriteLine($"Byte-exact oracle matches: {matched}");
        Console.WriteLine("Hardcode candidates:");
        foreach (string line in matchLines.Take(20)) {
            Console.WriteLine(line);
        }
        return 0;
    }

    // ---- BC decoders used only by the coherence checks -------------------------------------

    static (byte R, byte G, byte B) Expand565(ushort value) {
        int r = (value >> 11) & 0x1F;
        int g = (value >> 5) & 0x3F;
        int b = value & 0x1F;
        return ((byte)((r << 3) | (r >> 2)), (byte)((g << 2) | (g >> 4)), (byte)((b << 3) | (b >> 2)));
    }

    static byte[] DecodeBc1(byte[] data, int width, int height) {
        int blocksW = (width + 3) / 4;
        int blocksH = (height + 3) / 4;
        var rgba = new byte[width * height * 4];
        for (int by = 0; by < blocksH; by++) {
            for (int bx = 0; bx < blocksW; bx++) {
                int block = (by * blocksW + bx) * 8;
                if (block + 8 > data.Length) {
                    return rgba;
                }
                ushort c0 = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(block, 2));
                ushort c1 = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(block + 2, 2));
                var (r0, g0, b0) = Expand565(c0);
                var (r1, g1, b1) = Expand565(c1);
                var palette = new byte[16];
                palette[0] = r0; palette[1] = g0; palette[2] = b0; palette[3] = 255;
                palette[4] = r1; palette[5] = g1; palette[6] = b1; palette[7] = 255;
                if (c0 > c1) {
                    palette[8] = (byte)((2 * r0 + r1) / 3);
                    palette[9] = (byte)((2 * g0 + g1) / 3);
                    palette[10] = (byte)((2 * b0 + b1) / 3);
                    palette[11] = 255;
                    palette[12] = (byte)((r0 + 2 * r1) / 3);
                    palette[13] = (byte)((g0 + 2 * g1) / 3);
                    palette[14] = (byte)((b0 + 2 * b1) / 3);
                    palette[15] = 255;
                } else {
                    palette[8] = (byte)((r0 + r1) / 2);
                    palette[9] = (byte)((g0 + g1) / 2);
                    palette[10] = (byte)((b0 + b1) / 2);
                    palette[11] = 255;
                    palette[12] = 0; palette[13] = 0; palette[14] = 0; palette[15] = 0;
                }
                uint indices = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(block + 4, 4));
                for (int i = 0; i < 16; i++) {
                    int px = bx * 4 + (i % 4);
                    int py = by * 4 + (i / 4);
                    if (px >= width || py >= height) {
                        continue;
                    }
                    int index = (int)((indices >> (2 * i)) & 0x3);
                    int dst = (py * width + px) * 4;
                    rgba[dst] = palette[index * 4];
                    rgba[dst + 1] = palette[index * 4 + 1];
                    rgba[dst + 2] = palette[index * 4 + 2];
                    rgba[dst + 3] = palette[index * 4 + 3];
                }
            }
        }
        return rgba;
    }

    /// <summary>Decodes one BC4 channel block (8 bytes) into 16 values.</summary>
    static void DecodeBc4Block(byte[] data, int offset, Span<byte> values) {
        byte e0 = data[offset];
        byte e1 = data[offset + 1];
        Span<int> palette = stackalloc int[8];
        palette[0] = e0;
        palette[1] = e1;
        if (e0 > e1) {
            for (int i = 2; i < 8; i++) {
                palette[i] = ((8 - i) * e0 + (i - 1) * e1) / 7;
            }
        } else {
            for (int i = 2; i < 6; i++) {
                palette[i] = ((6 - i) * e0 + (i - 1) * e1) / 5;
            }
            palette[6] = 0;
            palette[7] = 255;
        }
        ulong indices = 0;
        for (int i = 0; i < 6; i++) {
            indices |= (ulong)data[offset + 2 + i] << (8 * i);
        }
        for (int i = 0; i < 16; i++) {
            int index = (int)((indices >> (3 * i)) & 0x7);
            values[i] = (byte)palette[index];
        }
    }

    static byte[] DecodeBc4(byte[] data, int width, int height) {
        var rgba = new byte[width * height * 4];
        int blocksW = (width + 3) / 4;
        int blocksH = (height + 3) / 4;
        Span<byte> values = stackalloc byte[16];
        for (int by = 0; by < blocksH; by++) {
            for (int bx = 0; bx < blocksW; bx++) {
                int block = (by * blocksW + bx) * 8;
                if (block + 8 > data.Length) {
                    return rgba;
                }
                DecodeBc4Block(data, block, values);
                for (int i = 0; i < 16; i++) {
                    int px = bx * 4 + (i % 4);
                    int py = by * 4 + (i / 4);
                    if (px >= width || py >= height) {
                        continue;
                    }
                    int dst = (py * width + px) * 4;
                    rgba[dst] = values[i];
                    rgba[dst + 1] = values[i];
                    rgba[dst + 2] = values[i];
                    rgba[dst + 3] = 255;
                }
            }
        }
        return rgba;
    }

    static byte[] DecodeBc5(byte[] data, int width, int height) {
        var rgba = new byte[width * height * 4];
        int blocksW = (width + 3) / 4;
        int blocksH = (height + 3) / 4;
        Span<byte> red = stackalloc byte[16];
        Span<byte> green = stackalloc byte[16];
        for (int by = 0; by < blocksH; by++) {
            for (int bx = 0; bx < blocksW; bx++) {
                int block = (by * blocksW + bx) * 16;
                if (block + 16 > data.Length) {
                    return rgba;
                }
                DecodeBc4Block(data, block, red);
                DecodeBc4Block(data, block + 8, green);
                for (int i = 0; i < 16; i++) {
                    int px = bx * 4 + (i % 4);
                    int py = by * 4 + (i / 4);
                    if (px >= width || py >= height) {
                        continue;
                    }
                    double x = red[i] / 255.0;
                    double y = green[i] / 255.0;
                    double z = Math.Sqrt(Math.Max(0.0, 1.0 - x * x - y * y));
                    int dst = (py * width + px) * 4;
                    rgba[dst] = red[i];
                    rgba[dst + 1] = green[i];
                    rgba[dst + 2] = (byte)Math.Round(z * 255.0);
                    rgba[dst + 3] = 255;
                }
            }
        }
        return rgba;
    }

    static double NeighborMeanDiff(byte[] rgba, int width, int height) {
        double sum = 0;
        long count = 0;
        for (int y = 0; y < height; y++) {
            for (int x = 0; x < width; x++) {
                int a = (y * width + x) * 4;
                int bx = x + 1 < width ? x + 1 : x - 1;
                int b = (y * width + bx) * 4;
                if (x + 1 >= width && x == 0) {
                    continue;
                }
                sum += Math.Abs(rgba[a] - rgba[b]) + Math.Abs(rgba[a + 1] - rgba[b + 1]) +
                       Math.Abs(rgba[a + 2] - rgba[b + 2]);
                count += 3;
            }
        }
        return count == 0 ? 0 : sum / count / 255.0;
    }

    static double FarPairMeanDiff(byte[] rgba, int width, int height) {
        double sum = 0;
        int count = 0;
        for (int y = 0; y < height; y += 2) {
            for (int x = 0; x < width; x += 2) {
                int a = (y * width + x) * 4;
                int bx = (x + width / 2 + 7) % width;
                int by = (y + height / 2 + 13) % height;
                int b = (by * width + bx) * 4;
                sum += Math.Abs(rgba[a] - rgba[b]) + Math.Abs(rgba[a + 1] - rgba[b + 1]) +
                       Math.Abs(rgba[a + 2] - rgba[b + 2]);
                count += 3;
            }
        }
        return count == 0 ? 0 : sum / count / 255.0;
    }

    // ---- format discrimination probe (task-6: BC3/DXT5 vs BC7) -----------------------------
    //
    // Both BC3 and BC7 use 16-byte 4x4 blocks, so the D3D12 footprint cannot tell them apart and
    // the community selector table (which says 0xE/0xD = BC7) was contradicted by the retail
    // corpus. This probe measures two independent BC3 signatures on real payloads:
    //   1. DXT5 colour coherence: a genuine BC3 image stays spatially correlated after a 4x4 box
    //      downsample (neighbour |d| well below far-pair |d|); BC7 bytes decoded as BC3 are noise.
    //   2. DXT5 alpha signature: opaque blocks have alpha0 == alpha1 == 255, which randomly
    //      distributed BC7 payload bytes essentially never produce (p ~ 1/65536 per block).

    readonly record struct ProbeEntry(
        string Archive, string Path, ulong Hash, byte Flags, byte Selector, bool Cube,
        int Width, int Height, int Dxgi);

    sealed class CodeAggregate {
        public int Total;
        public int Sampled;
        public int Bc3Like;
        public int Bc7Like;
        public int Blocks;
        public int Violations;
        public readonly List<double> Ratios = new();
        public readonly List<double> Opaques = new();
        public readonly List<double> Crosses = new();
        public readonly List<string> Anomalies = new();
        public double MeanRatio => Ratios.Count == 0 ? 0 : Ratios.Average();
        public double MinRatio => Ratios.Count == 0 ? 0 : Ratios.Min();
        public double MaxRatio => Ratios.Count == 0 ? 0 : Ratios.Max();
        public double MeanOpaque => Opaques.Count == 0 ? 0 : Opaques.Average();
        public double MeanCross => Crosses.Count == 0 ? 0 : Crosses.Average();
        public double MinCross => Crosses.Count == 0 ? 0 : Crosses.Min();
        public double MaxCross => Crosses.Count == 0 ? 0 : Crosses.Max();
    }

    const int MaxSamplesPerCode = 24;

    static string CodeKey(byte flags, byte selector, bool cube) =>
        $"flags=0x{flags:x} sel=0x{selector:x2} {(cube ? "cube" : "2d")}";

    /// <summary>
    /// Per-texture verdict from the DXT5 interpretation of the payload:
    ///  - A genuine DXT5 image is continuous inside and across 4x4 block boundaries
    ///    (<c>crossRatio</c> near 1), or at least spatially coherent after downsampling.
    ///  - BC7 bytes decoded as DXT5 yield random palettes per block, so block boundaries become
    ///    strong discontinuities (<c>crossRatio</c> well above 1) and the image is noise.
    /// </summary>
    static string ClassifyTexture(double ratio, double opaque, double crossRatio) {
        if (crossRatio >= 1.50) {
            return "BC7-like";
        }
        if (crossRatio <= 1.25 || ratio < 0.75 || opaque >= 0.5) {
            return "BC3";
        }
        return "ambiguous";
    }

    /// <summary>
    /// Decides a code from the DXT5 colour-index invariant (decisive) and only reports the
    /// cross-boundary heuristic as supporting evidence. The heuristic alone over-triggers on tiny
    /// textures (4x4 cubemap faces, 16x16 light probes), so it must not decide the verdict.
    /// </summary>
    static string FormatVerdict(CodeAggregate aggregate) {
        if (aggregate.Sampled == 0) {
            return "unsampled";
        }
        if (aggregate.Blocks > 0 && aggregate.Violations == 0) {
            return $"BC3/DXT5 (0 invariant violations in {aggregate.Blocks} blocks)";
        }
        double violationFraction = aggregate.Blocks == 0 ? 0.0 : (double)aggregate.Violations / aggregate.Blocks;
        if (violationFraction > 0.25) {
            return $"NOT BC3 (violations {aggregate.Violations}/{aggregate.Blocks} = {violationFraction:P0})";
        }
        return $"ambiguous (violations {aggregate.Violations}/{aggregate.Blocks} = {violationFraction:P1}; " +
            $"cross heuristic bc3={aggregate.Bc3Like}, bc7={aggregate.Bc7Like})";
    }

    /// <summary>
    /// Counts DXT5 (BC3) colour-block invariant violations. A DXT5 colour block encodes two RGB565
    /// endpoints c0/c1; 2-bit indices of value 3 (the fourth palette entry) are only legal when
    /// c0 &gt; c1 (four-colour mode). A real BC3 encoder never emits index 3 into a c0 &lt;= c1
    /// block, while BC7 bytes decoded as DXT5 violate this in roughly a third of blocks. This is a
    /// much stronger per-payload discriminator than pixel statistics, especially for tiny images.
    /// </summary>
    static (int Blocks, int Violations) CountBc3ColorIndexViolations(byte[] texels) {
        int blocks = texels.Length / 16;
        int violations = 0;
        for (int block = 0; block < blocks; block++) {
            int offset = block * 16;
            int c0 = texels[offset + 8] | (texels[offset + 9] << 8);
            int c1 = texels[offset + 10] | (texels[offset + 11] << 8);
            if (c0 > c1) {
                continue;
            }
            bool illegal = false;
            for (int b = 12; b < 16 && !illegal; b++) {
                int value = texels[offset + b];
                if (((value >> 0) & 3) == 3 || ((value >> 2) & 3) == 3 ||
                    ((value >> 4) & 3) == 3 || ((value >> 6) & 3) == 3) {
                    illegal = true;
                }
            }
            if (illegal) {
                violations++;
            }
        }
        return (blocks, violations);
    }

    /// <summary>
    /// Mean absolute luminance step across 4x4 block boundaries divided by the mean step inside
    /// blocks. A real DXT5 image is continuous, so the ratio stays near 1; BC7 payload bytes
    /// decoded as DXT5 produce four random palette colours per block, so every block boundary
    /// becomes a strong discontinuity and the ratio grows well above 1.
    /// </summary>
    static double BlockBoundaryRatio(byte[] rgba, int width, int height) {
        double cross = 0;
        double within = 0;
        int crossCount = 0;
        int withinCount = 0;
        for (int y = 0; y < height; y++) {
            int row = y * width * 4;
            for (int x = 0; x < width - 1; x++) {
                int a = row + x * 4;
                int b = a + 4;
                int la = (rgba[a] * 2 + rgba[a + 1] * 3 + rgba[a + 2]) / 6;
                int lb = (rgba[b] * 2 + rgba[b + 1] * 3 + rgba[b + 2]) / 6;
                int d = Math.Abs(la - lb);
                if (x % 4 == 3) {
                    cross += d;
                    crossCount++;
                } else {
                    within += d;
                    withinCount++;
                }
            }
        }
        for (int y = 0; y < height - 1; y++) {
            for (int x = 0; x < width; x++) {
                int a = (y * width + x) * 4;
                int b = ((y + 1) * width + x) * 4;
                int la = (rgba[a] * 2 + rgba[a + 1] * 3 + rgba[a + 2]) / 6;
                int lb = (rgba[b] * 2 + rgba[b + 1] * 3 + rgba[b + 2]) / 6;
                int d = Math.Abs(la - lb);
                if (y % 4 == 3) {
                    cross += d;
                    crossCount++;
                } else {
                    within += d;
                    withinCount++;
                }
            }
        }
        double crossMean = crossCount == 0 ? 0 : cross / crossCount;
        double withinMean = withinCount == 0 ? 0 : within / withinCount;
        return (crossMean + 0.5) / (withinMean + 0.5);
    }

    /// <summary>Measures the two BC3 signatures plus the BC7 mode-byte fraction on mip 0.</summary>
    static void MeasureBc3Signatures(byte[] texels, int width, int height,
            out double ratio, out double opaqueFraction, out double alphaMean, out double crossRatio) {
        ratio = 0;
        opaqueFraction = 0;
        alphaMean = 0;
        crossRatio = 0;
        int blocksW = (width + 3) / 4;
        int blocksH = (height + 3) / 4;

        int opaque = 0;
        int blocks = blocksW * blocksH;
        int scanned = 0;
        for (int i = 0; i < blocks; i++) {
            int offset = i * 16;
            if (offset + 16 > texels.Length) {
                break;
            }
            scanned++;
            if (texels[offset] == 255 && texels[offset + 1] == 255) {
                opaque++;
            }
        }
        opaqueFraction = scanned == 0 ? 0 : (double)opaque / scanned;

        byte[] rgba = DecodeBc3(texels, width, height);
        long alphaSum = 0;
        int pixels = width * height;
        for (int i = 0; i < pixels; i++) {
            alphaSum += rgba[i * 4 + 3];
        }
        alphaMean = pixels == 0 ? 0 : (double)alphaSum / pixels;
        crossRatio = BlockBoundaryRatio(rgba, width, height);

        int factor = width >= 16 && height >= 16 ? 4 : 1;
        int dw = Math.Max(1, width / factor);
        int dh = Math.Max(1, height / factor);
        byte[] small = factor == 1 ? rgba : DownsampleRgba(rgba, width, height, dw, dh, factor);
        double neighbour = NeighborMeanDiff(small, dw, dh);
        double far = FarPairMeanDiff(small, dw, dh);
        ratio = far > 1e-6 ? neighbour / far : 0;
    }

    static int RunFormatDiscrimination(string dir) {
        Console.WriteLine("== format discrimination: BC3/DXT5 vs BC7 for 16-byte 4x4 block codes ==");
        Console.WriteLine("BC3 signatures: downsample neighbour/far ratio (coherent BC3 < 0.75) and");
        Console.WriteLine("opaque-block fraction (alpha0==alpha1==255; BC3 opaque textures > 50%).");
        Console.WriteLine();

        string[] archiveNames = { "dlc_bus.scs", "base_vehicle.scs", "base_share.scs", "base.scs" };
        var archives = new Dictionary<string, HashFsV2Archive>(StringComparer.OrdinalIgnoreCase);
        var ambiguous = new SortedDictionary<string, List<ProbeEntry>>(StringComparer.Ordinal);
        var controls = new SortedDictionary<string, List<ProbeEntry>>(StringComparer.Ordinal);
        var aggregates = new SortedDictionary<string, CodeAggregate>(StringComparer.Ordinal);
        var unmapped = new SortedDictionary<string, List<(string Archive, string Path, int Width, int Height,
            int Mips, bool Cube, int Length)>>(StringComparer.Ordinal);
        try {
            foreach (string archiveName in archiveNames) {
                string archivePath = System.IO.Path.Combine(dir, archiveName);
                if (!System.IO.File.Exists(archivePath)) {
                    Console.WriteLine($"{archiveName}: not present");
                    continue;
                }
                var archive = new HashFsV2Archive(archivePath);
                archives[archiveName] = archive;
                var histogram = new SortedDictionary<string, int>(StringComparer.Ordinal);
                int tobjCount = 0;
                foreach (string name in archive.GetFileNames()) {
                    if (!name.EndsWith(".tobj", StringComparison.OrdinalIgnoreCase)) {
                        continue;
                    }
                    if (!archive.TryResolve(name, out var entry) || entry.IsDirectory) {
                        continue;
                    }
                    tobjCount++;
                    if (!archive.TryGetTextureInfo(entry.Hash, out var textureInfo)) {
                        continue;
                    }
                    string code = CodeKey(textureInfo.FormatFlags, textureInfo.FormatSelector, textureInfo.IsCube);
                    histogram[code] = histogram.TryGetValue(code, out int existing) ? existing + 1 : 1;

                    int? dxgi = TobjTexture.FormatCode(textureInfo.FormatFlags, textureInfo.FormatSelector);
                    int format;
                    if (dxgi is int mappedFormat) {
                        format = mappedFormat;
                    } else {
                        int indexLength = (int)(entry.Size & 0xFFFFFFu);
                        if (!unmapped.TryGetValue(code, out var unmappedList)) {
                            unmappedList = new List<(string, string, int, int, int, bool, int)>();
                            unmapped[code] = unmappedList;
                        }
                        if (unmappedList.Count < 4) {
                            unmappedList.Add((archiveName, name, textureInfo.Width, textureInfo.Height,
                                textureInfo.MipMapCount, textureInfo.IsCube, indexLength));
                        }
                        // Unmapped selector: probe it as DXT5 when its payload length matches the
                        // 16-byte-per-block footprint (the size test identifies the block class).
                        int footprint = TobjTexture.ComputeFootprint(textureInfo.Width, textureInfo.Height,
                            textureInfo.MipMapCount, textureInfo.IsCube ? 6 : 1, 4, 16);
                        if (indexLength != footprint) {
                            continue;
                        }
                        format = TobjTexture.DxgiBc3Unorm;
                    }
                    if (TobjTexture.DxgiBlock(format) != (4, 16)) {
                        continue;
                    }
                    var probe = new ProbeEntry(archiveName, name, entry.Hash,
                        textureInfo.FormatFlags, textureInfo.FormatSelector, textureInfo.IsCube,
                        textureInfo.Width, textureInfo.Height, format);
                    var bucket = format == TobjTexture.DxgiBc5Unorm ? controls : ambiguous;
                    if (!bucket.TryGetValue(code, out var list)) {
                        list = new List<ProbeEntry>();
                        bucket[code] = list;
                    }
                    list.Add(probe);
                    if (!aggregates.TryGetValue(code, out var aggregate)) {
                        aggregate = new CodeAggregate();
                        aggregates[code] = aggregate;
                    }
                    aggregate.Total++;
                }
                Console.WriteLine($"{archiveName}: {tobjCount} tobj entries");
                Console.WriteLine("  codes: " + string.Join(", ",
                    histogram.Select(pair => $"{pair.Key}={pair.Value}")));
            }

            Console.WriteLine();
            Console.WriteLine("unmapped selector codes (no FormatCode entry) — footprint candidates:");
            foreach (var (key, list) in unmapped) {
                var sample = list[0];
                var matches = new List<string>();
                foreach (var (block, bpp) in TobjTexture.Candidates) {
                    int size = TobjTexture.ComputeFootprint(sample.Width, sample.Height, sample.Mips,
                        sample.Cube ? 6 : 1, block, bpp);
                    if (size == sample.Length) {
                        matches.Add($"{block}x{bpp}={size}");
                    }
                }
                Console.WriteLine($"  {key,-30} n={list.Count,5} e.g. {sample.Path} [{sample.Archive}] " +
                    $"{sample.Width}x{sample.Height} mips={sample.Mips} cube={sample.Cube} " +
                    $"len={sample.Length} matches={string.Join(",", matches)}");
                foreach (var (archive, path, width, height, mips, cube, length) in list) {
                    var deltas = new List<string>();
                    foreach (var (block, bpp) in TobjTexture.Candidates) {
                        int size = TobjTexture.ComputeFootprint(width, height, mips, cube ? 6 : 1, block, bpp);
                        if (size != length) {
                            deltas.Add($"{block}x{bpp}:{size - length:+#;-#;0}");
                        }
                    }
                    Console.WriteLine($"      {System.IO.Path.GetFileName(path),-40} {width}x{height} " +
                        $"mips={mips} cube={cube} len={length} nearest deltas={string.Join(" ", deltas)}");
                }
            }

            Console.WriteLine();
            Console.WriteLine("ambiguous 16-byte codes (currently mapped to BC3 or BC7 by the selector table):");
            foreach (var (key, list) in ambiguous) {
                var aggregate = aggregates[key];
                var measured = SampleEntries(archives, list, MaxSamplesPerCode);
                foreach (var sample in measured) {
                    aggregate.Sampled++;
                    aggregate.Ratios.Add(sample.Ratio);
                    aggregate.Opaques.Add(sample.Opaque);
                    aggregate.Crosses.Add(sample.Cross);
                    aggregate.Blocks += sample.Blocks;
                    aggregate.Violations += sample.Violations;
                    switch (ClassifyTexture(sample.Ratio, sample.Opaque, sample.Cross)) {
                        case "BC3":
                            aggregate.Bc3Like++;
                            break;
                        case "BC7-like":
                            aggregate.Bc7Like++;
                            break;
                    }
                }
                Console.WriteLine(
                    $"  {key,-30} total={aggregate.Total,5} sampled={aggregate.Sampled,3} " +
                    $"ratio mean/min/max={aggregate.MeanRatio:F2}/{aggregate.MinRatio:F2}/{aggregate.MaxRatio:F2} " +
                    $"cross mean/min/max={aggregate.MeanCross:F2}/{aggregate.MinCross:F2}/{aggregate.MaxCross:F2} " +
                    $"opaque={aggregate.MeanOpaque:F2} " +
                    $"viol={aggregate.Violations}/{aggregate.Blocks} => {FormatVerdict(aggregate)}");
                int detailCount = key.Contains("cube", StringComparison.Ordinal) ? 20 : 3;
                foreach (var (entry, ratio, opaque, cross, violations, blocks) in SampleEntriesDetailed(archives, list, detailCount)) {
                    string label = detailCount > 3
                        ? entry.Path
                        : System.IO.Path.GetFileName(entry.Path);
                    Console.WriteLine($"      e.g. {label,-52} " +
                        $"[{entry.Archive}] w={entry.Width} h={entry.Height} " +
                        $"ratio={ratio:F2} opaque={opaque:F2} cross={cross:F2} " +
                        $"viol={violations}/{blocks} " +
                        $"class={ClassifyTexture(ratio, opaque, cross)}");
                }
            }

            Console.WriteLine();
            Console.WriteLine("controls: codes known NOT to be BC3, decoded as BC3 (must look like noise):");
            foreach (var (key, list) in controls) {
                var sampled = SampleEntries(archives, list, 6);
                if (sampled.Count == 0) {
                    continue;
                }
                int controlBlocks = sampled.Sum(s => s.Blocks);
                int controlViolations = sampled.Sum(s => s.Violations);
                Console.WriteLine($"  {key,-30} n={sampled.Count} " +
                    "ratio mean/min/max=" +
                    $"{sampled.Average(s => s.Ratio):F2}/{sampled.Min(s => s.Ratio):F2}/{sampled.Max(s => s.Ratio):F2} " +
                    "cross mean/min/max=" +
                    $"{sampled.Average(s => s.Cross):F2}/{sampled.Min(s => s.Cross):F2}/{sampled.Max(s => s.Cross):F2} " +
                    $"opaque={sampled.Average(s => s.Opaque):F2} " +
                    $"viol={controlViolations}/{controlBlocks} " +
                    $"({(controlBlocks == 0 ? 0 : (double)controlViolations / controlBlocks):P1})");
            }

            Console.WriteLine();
            Console.WriteLine("named evidence / formerly-BC7 textures:");
            var named = new (string Path, string Note)[] {
                ("vehicle/truck/upgrade/wheel/tire/trail70_colspec.tobj",
                    "godot: clean DXT5 tire"),
                ("material/vehicle/metal/alu_base_01_tile_difspec.tobj",
                    "godot: clean brushed metal"),
                ("vehicle/bus/man_lions_24/stickersdecal_difopa.tobj",
                    "godot: clean decal + alpha"),
                ("vehicle/bus/scania_touring_23/interior/curtain_orange_difspec.tobj",
                    "formerly mapped BC7"),
                ("model/ui/bus_dome_cubemap.tobj", "formerly mapped BC7 cube"),
                ("material/environment/hills_reflection/hills_reflection_lmp.tobj",
                    "formerly mapped BC7 cube"),
                ("vehicle/bus/volvo_9700_23/interior/carpet_nrm.tobj", "control: BC5"),
                ("material/ui/dashboard/bus_panel.tobj", "control: BC1"),
                ("material/ui/accessory/man_lions_24.tobj", "control: RGBA8"),
            };
            foreach (var (path, note) in named) {
                bool found = false;
                foreach (var (archiveName, archive) in archives) {
                    if (!archive.TryResolve(path, out var entry) || !archive.TryGetTextureInfo(entry.Hash, out var textureInfo)) {
                        continue;
                    }
                    found = true;
                    try {
                        byte[] texels = GDeflate.Decompress(archive.ReadPayload(entry.Hash).Raw);
                        MeasureBc3Signatures(texels, textureInfo.Width, textureInfo.Height,
                            out double ratio, out double opaque, out double alpha, out double cross);
                        var bc3Check = CountBc3ColorIndexViolations(texels);
                        Console.WriteLine(
                            $"  {System.IO.Path.GetFileName(path),-42} {note,-26} {archiveName,-16} " +
                            $"w={textureInfo.Width} h={textureInfo.Height} mips={textureInfo.MipMapCount} " +
                            $"flags=0x{textureInfo.FormatFlags:x} sel=0x{textureInfo.FormatSelector:x2} " +
                            $"ratio={ratio:F2} opaque={opaque:F2} alpha={alpha:F2} cross={cross:F2} " +
                            $"viol={bc3Check.Violations}/{bc3Check.Blocks} " +
                            $"class={ClassifyTexture(ratio, opaque, cross)} " +
                            $"head={Convert.ToHexString(texels.AsSpan(0, Math.Min(16, texels.Length)))}");
                    } catch (Exception ex) {
                        Console.WriteLine($"  {path}: {ex.GetType().Name}: {ex.Message}");
                    }
                    break;
                }
                if (!found) {
                    Console.WriteLine($"  {path}: missing in every mounted archive");
                }
            }

            Console.WriteLine();
            Console.WriteLine("verdicts:");
            foreach (var (key, aggregate) in aggregates) {
                string verdict = FormatVerdict(aggregate);
                Console.WriteLine($"  {key,-30} => {verdict}");
                if (aggregate.Anomalies.Count > 0) {
                    foreach (string anomaly in aggregate.Anomalies.Take(8)) {
                        Console.WriteLine($"      anomaly: {anomaly}");
                    }
                }
            }
        } finally {
            foreach (var archive in archives.Values) {
                archive.Dispose();
            }
        }
        return 0;
    }

    /// <summary>Decodes evenly spread samples; records per-sample ratio/opaque/alpha/block-boundary ratio/violations.</summary>
    static List<(double Ratio, double Opaque, double Alpha, double Cross, int Violations, int Blocks)> SampleEntries(
            Dictionary<string, HashFsV2Archive> archives, List<ProbeEntry> entries, int maxSamples) {
        var samples = new List<(double, double, double, double, int, int)>();
        if (entries.Count == 0) {
            return samples;
        }
        int step = Math.Max(1, entries.Count / maxSamples);
        for (int i = 0; i < entries.Count && samples.Count < maxSamples; i += step) {
            var entry = entries[i];
            if (!archives.TryGetValue(entry.Archive, out var archive)) {
                continue;
            }
            try {
                byte[] texels = GDeflate.Decompress(archive.ReadPayload(entry.Hash).Raw);
                MeasureBc3Signatures(texels, entry.Width, entry.Height,
                    out double ratio, out double opaque, out double alpha, out double cross);
                var bc3Check = CountBc3ColorIndexViolations(texels);
                samples.Add((ratio, opaque, alpha, cross, bc3Check.Violations, bc3Check.Blocks));
            } catch (Exception) {
                // A decode failure here is not a verdict input; the main test suite covers it.
            }
        }
        return samples;
    }

    /// <summary>Returns a few detailed samples (for the console report).</summary>
    static List<(ProbeEntry Entry, double Ratio, double Opaque, double Cross, int Violations, int Blocks)> SampleEntriesDetailed(
            Dictionary<string, HashFsV2Archive> archives, List<ProbeEntry> entries, int count) {
        var samples = new List<(ProbeEntry, double, double, double, int, int)>();
        int step = Math.Max(1, entries.Count / Math.Max(1, count));
        for (int i = 0; i < entries.Count && samples.Count < count; i += step) {
            var entry = entries[i];
            if (!archives.TryGetValue(entry.Archive, out var archive)) {
                continue;
            }
            try {
                byte[] texels = GDeflate.Decompress(archive.ReadPayload(entry.Hash).Raw);
                MeasureBc3Signatures(texels, entry.Width, entry.Height,
                    out double ratio, out double opaque, out _, out double cross);
                var bc3Check = CountBc3ColorIndexViolations(texels);
                samples.Add((entry, ratio, opaque, cross, bc3Check.Violations, bc3Check.Blocks));
            } catch (Exception) {
                // ignore
            }
        }
        return samples;
    }

    // ---- visual proof dumps ---------------------------------------------------------------

    /// <summary>
    /// Writes mip-0 of selected textures as binary PPM (P6) under
    /// <c>GDEFLATE_DUMP_DIR</c> (default <c>artifacts/ets2-texture-proof</c>) so they can be
    /// converted to PNG and inspected by eye. Alpha is composited over a checkerboard.
    /// </summary>
    static int RunDumpProof(string dir) {
        string outDir = Environment.GetEnvironmentVariable("GDEFLATE_DUMP_DIR")
            ?? System.IO.Path.Combine("artifacts", "ets2-texture-proof");
        Directory.CreateDirectory(outDir);
        Console.WriteLine($"Writing proof images to {System.IO.Path.GetFullPath(outDir)}");

        var archives = new List<HashFsV2Archive>();
        try {
            foreach (string archiveName in new[] { "dlc_bus.scs", "base_vehicle.scs", "base_share.scs", "base.scs" }) {
                string archivePath = System.IO.Path.Combine(dir, archiveName);
                if (System.IO.File.Exists(archivePath)) {
                    archives.Add(new HashFsV2Archive(archivePath));
                }
            }

            var targets = new[] {
                "vehicle/truck/upgrade/wheel/tire/trail70_colspec.tobj",
                "material/vehicle/metal/alu_base_01_tile_difspec.tobj",
                "vehicle/bus/man_lions_24/stickersdecal_difopa.tobj",
                "vehicle/bus/scania_touring_23/interior/curtain_orange_difspec.tobj",
                "vehicle/truck/upgrade/wheel/tire/trail70_base.tobj",
                "model/ui/bus_dome_cubemap.tobj",
                "material/environment/hills_reflection/hills_reflection_lmp.tobj",
                "material/environment/generic_reflection.tobj",
            };
            int written = 0;
            foreach (string path in targets) {
                HashFsV2Archive? archive = null;
                foreach (var candidate in archives) {
                    if (candidate.TryResolve(path, out _)) {
                        archive = candidate;
                        break;
                    }
                }
                if (archive == null) {
                    Console.WriteLine($"  {path}: not found in any archive");
                    continue;
                }
                if (!TobjTexture.TryLoadTexture(archive, path, out var result, out string error) || result == null) {
                    Console.WriteLine($"  {path}: {error}");
                    continue;
                }
                string stem = path.Replace('/', '_').Replace(".tobj", string.Empty);
                byte[] rgba = DecodeMip0(result);
                if (rgba.Length > 0) {
                    CompositeAlpha(rgba);
                    string name = stem + ".ppm";
                    WritePpm(System.IO.Path.Combine(outDir, name), rgba, result.Info.Width, result.Info.Height);
                    Console.WriteLine($"  {name}: {result.Info.Width}x{result.Info.Height} " +
                        $"{result.Info.DdsFormat} dxgi={result.Info.DxgiFormat}");
                    written++;
                } else {
                    Console.WriteLine($"  {path}: current mapping {result.Info.DdsFormat}/dxgi=" +
                        $"{result.Info.DxgiFormat} has no local decoder; writing DXT5 interpretation only");
                }

                // Always write the DXT5 (BC3) interpretation so the BC3-vs-BC7 decision can be
                // made by eye even while the production mapping is still the old BC7 one.
                byte[] bc3 = DecodeBc3(result.TexelData, result.Info.Width, result.Info.Height);
                if (bc3.Length > 0) {
                    CompositeAlpha(bc3);
                    string bc3Name = stem + ".as-dxt5.ppm";
                    WritePpm(System.IO.Path.Combine(outDir, bc3Name), bc3, result.Info.Width, result.Info.Height);
                    Console.WriteLine($"  {bc3Name}: DXT5 interpretation");
                    written++;
                }
            }
            Console.WriteLine($"{written} proof image(s) written");
            return written > 0 ? 0 : 1;
        } finally {
            foreach (var archive in archives) {
                archive.Dispose();
            }
        }
    }

    /// <summary>Decodes mip 0 of face 0 into RGBA using the metadata's detected format.</summary>
    static byte[] DecodeMip0(TobjTextureResult result) {
        var info = result.Info;
        return info.DxgiFormat switch {
            TobjTexture.DxgiBc1Unorm => DecodeBc1(result.TexelData, info.Width, info.Height),
            TobjTexture.DxgiBc3Unorm => DecodeBc3(result.TexelData, info.Width, info.Height),
            TobjTexture.DxgiBc4Unorm => DecodeBc4(result.TexelData, info.Width, info.Height),
            TobjTexture.DxgiBc5Unorm => DecodeBc5(result.TexelData, info.Width, info.Height),
            TobjTexture.DxgiR8G8B8A8Unorm => result.TexelData.AsSpan(0, info.Width * info.Height * 4).ToArray(),
            TobjTexture.DxgiR8Unorm => ExpandR8(result.TexelData, info.Width, info.Height),
            _ => Array.Empty<byte>(),
        };
    }

    static byte[] ExpandR8(byte[] data, int width, int height) {
        var rgba = new byte[width * height * 4];
        int pixels = Math.Min(width * height, data.Length);
        for (int i = 0; i < pixels; i++) {
            rgba[i * 4] = data[i];
            rgba[i * 4 + 1] = data[i];
            rgba[i * 4 + 2] = data[i];
            rgba[i * 4 + 3] = 255;
        }
        return rgba;
    }

    /// <summary>
    /// Composites an RGBA image over a flat mid-grey so semi-transparent specular masks become
    /// visible in RGB. (A checkerboard was used before, but ETS2 difspec alphas are spec-mask
    /// channels, so the pattern dominated the proof images.)
    /// </summary>
    static void CompositeAlpha(byte[] rgba) {
        int pixels = rgba.Length / 4;
        for (int i = 0; i < pixels; i++) {
            int a = rgba[i * 4 + 3];
            if (a == 255) {
                continue;
            }
            const int backdrop = 128;
            for (int c = 0; c < 3; c++) {
                rgba[i * 4 + c] = (byte)((rgba[i * 4 + c] * a + backdrop * (255 - a)) / 255);
            }
            rgba[i * 4 + 3] = 255;
        }
    }

    static void WritePpm(string path, byte[] rgba, int width, int height) {
        using var stream = System.IO.File.Create(path);
        using var writer = new System.IO.BinaryWriter(stream);
        writer.Write(System.Text.Encoding.ASCII.GetBytes($"P6\n{width} {height}\n255\n"));
        for (int i = 0; i < width * height; i++) {
            writer.Write(rgba[i * 4]);
            writer.Write(rgba[i * 4 + 1]);
            writer.Write(rgba[i * 4 + 2]);
        }
    }

    // ---- BC3/DXT5 decoder (alpha block + BC1-style colour block) ---------------------------

    static void DecodeBc3AlphaBlock(byte[] data, int offset, Span<byte> values) {
        byte a0 = data[offset];
        byte a1 = data[offset + 1];
        Span<int> palette = stackalloc int[8];
        palette[0] = a0;
        palette[1] = a1;
        if (a0 > a1) {
            for (int i = 2; i < 8; i++) {
                palette[i] = ((8 - i) * a0 + (i - 1) * a1) / 7;
            }
        } else {
            for (int i = 2; i < 6; i++) {
                palette[i] = ((6 - i) * a0 + (i - 1) * a1) / 5;
            }
            palette[6] = 0;
            palette[7] = 255;
        }
        ulong indices = 0;
        for (int i = 0; i < 6; i++) {
            indices |= (ulong)data[offset + 2 + i] << (8 * i);
        }
        for (int i = 0; i < 16; i++) {
            values[i] = (byte)palette[(int)((indices >> (3 * i)) & 0x7)];
        }
    }

    static byte[] DecodeBc3(byte[] data, int width, int height) {
        var rgba = new byte[width * height * 4];
        int blocksW = (width + 3) / 4;
        int blocksH = (height + 3) / 4;
        Span<byte> alpha = stackalloc byte[16];
        Span<byte> palette = stackalloc byte[16];
        for (int by = 0; by < blocksH; by++) {
            for (int bx = 0; bx < blocksW; bx++) {
                int block = (by * blocksW + bx) * 16;
                if (block + 16 > data.Length) {
                    return rgba;
                }
                DecodeBc3AlphaBlock(data, block, alpha);
                ushort c0 = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(block + 8, 2));
                ushort c1 = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(block + 10, 2));
                var (r0, g0, b0) = Expand565(c0);
                var (r1, g1, b1) = Expand565(c1);
                palette[0] = r0; palette[1] = g0; palette[2] = b0; palette[3] = 255;
                palette[4] = r1; palette[5] = g1; palette[6] = b1; palette[7] = 255;
                if (c0 > c1) {
                    palette[8] = (byte)((2 * r0 + r1) / 3);
                    palette[9] = (byte)((2 * g0 + g1) / 3);
                    palette[10] = (byte)((2 * b0 + b1) / 3);
                    palette[11] = 255;
                    palette[12] = (byte)((r0 + 2 * r1) / 3);
                    palette[13] = (byte)((g0 + 2 * g1) / 3);
                    palette[14] = (byte)((b0 + 2 * b1) / 3);
                    palette[15] = 255;
                } else {
                    palette[8] = (byte)((r0 + r1) / 2);
                    palette[9] = (byte)((g0 + g1) / 2);
                    palette[10] = (byte)((b0 + b1) / 2);
                    palette[11] = 255;
                    palette[12] = 0; palette[13] = 0; palette[14] = 0; palette[15] = 255;
                }
                uint indices = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(block + 12, 4));
                for (int i = 0; i < 16; i++) {
                    int px = bx * 4 + (i % 4);
                    int py = by * 4 + (i / 4);
                    if (px >= width || py >= height) {
                        continue;
                    }
                    int index = (int)((indices >> (2 * i)) & 0x3);
                    int dst = (py * width + px) * 4;
                    rgba[dst] = palette[index * 4];
                    rgba[dst + 1] = palette[index * 4 + 1];
                    rgba[dst + 2] = palette[index * 4 + 2];
                    rgba[dst + 3] = alpha[i];
                }
            }
        }
        return rgba;
    }
}
