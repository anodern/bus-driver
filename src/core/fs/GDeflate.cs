using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace BusDriver.Core.fs;

/// <summary>
/// Header of an SCS <b>GDeflate</b> tile stream, as stored in HashFS v2 texture payloads
/// (compression id <c>0x30</c>).
/// </summary>
/// <remarks>
/// Layout (little-endian):
/// <code>
/// u8  id         = 0x04
/// u8  magic      = 0xFB   (= id ^ 0xFF)
/// u16 numTiles
/// u32 bitfield:  tileSizeIdx:2 (=1), lastTileSize:18, reserved:12
/// u32 tileOffsets[numTiles]   byte offset of each tile relative to the end of this table;
///                             entry [0] is repurposed as the *size* of the last tile, and
///                             tile 0 implicitly starts at 0
/// u8  tileData[...]           numTiles pages, each decompressing to 64 KiB except the last
/// </code>
/// The last tile decompresses to <see cref="LastTileSize"/> bytes, or to a full 64 KiB tile
/// when that field is 0.
/// </remarks>
public sealed record GDeflateTileStreamInfo {
    /// <summary>Number of 64 KiB pages in the stream.</summary>
    public int NumTiles { get; init; }

    /// <summary>Uncompressed size of the last page; 0 means a full 64 KiB page.</summary>
    public int LastTileSize { get; init; }

    /// <summary>Total uncompressed size of the stream.</summary>
    public int UncompressedSize { get; init; }

    /// <summary>Size in bytes of the fixed header plus the tile offset table (<c>8 + 4 * NumTiles</c>).</summary>
    public int HeaderSize { get; init; }

    /// <summary>
    /// Total compressed size of the stream, recovered from the tile offset table. Only known
    /// after the whole offset table has been read; -1 when derived from the 8-byte header alone.
    /// </summary>
    public int CompressedSize { get; init; } = -1;
}

/// <summary>
/// Decoder for NVIDIA / Microsoft <b>GDeflate</b> (DirectStorage) tile streams, as used by SCS
/// HashFS v2 texture payloads (ETS2 1.50+, <c>dlc_bus.scs</c>).
/// </summary>
/// <remarks>
/// <para>
/// GDeflate is DEFLATE with two twists:
/// </para>
/// <list type="bullet">
/// <item>the bitstream is split across 32 parallel "lanes" (one 32-bit packet each, primed up
/// front, then refilled round-robin) so a GPU can decode 32 symbols at once; and</item>
/// <item>matches are deferred: a match's <i>length</i> is decoded on one visit to a lane and its
/// <i>offset</i> on that lane's next visit, 32 symbols later.</item>
/// </list>
/// <para>
/// The symbol tables are <b>DEFLATE64</b>, not plain DEFLATE: length symbol 285 is base 3 with
/// 16 extra bits (matches up to 65538 bytes), and offset symbols 30/31 allow back-references up
/// to 64 KiB. The SCS container adds an 8-byte tile-stream header plus a u32 offset table and
/// splits the output into 64 KiB pages that decode independently.
/// </para>
/// <para>
/// Ported from NVIDIA's libdeflate (gdeflate branch, <c>lib/gdeflate_decompress_template.h</c>,
/// <c>lib/deflate_constants.h</c>) via the MIT-licensed Rust reference in
/// <c>recon/ets2/scs_tools_ref/src/gdeflate.rs</c> (scs_tools). Keep this file engine-independent:
/// it lives in <c>src/core/</c> and must not reference Godot.
/// </para>
/// </remarks>
public static class GDeflate {
    /// <summary>Number of parallel decode lanes in a GDeflate page.</summary>
    public const int NumLanes = 32;

    /// <summary>Bits per lane packet.</summary>
    public const int BitsPerPacket = 32;

    /// <summary>Uncompressed size of one GDeflate page / tile.</summary>
    public const int TileSize = 65536;

    /// <summary>Tile stream id byte (must be followed by <see cref="StreamMagic"/>).</summary>
    public const byte StreamId = 0x04;

    /// <summary>Tile stream magic byte, always <c>id ^ 0xFF</c>.</summary>
    public const byte StreamMagic = 0xFB;

    // DEFLATE64 length codes: symbol 285 (li = 28) is base 3 with 16 extra bits, which is how a
    // match can span almost a whole 64 KiB page.
    static readonly int[] LengthBase = {
        3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115,
        131, 163, 195, 227, 3,
    };
    static readonly int[] LengthExtra = {
        0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 16,
    };
    // DEFLATE64 offset codes: 32 codes allow a 64 KiB window.
    static readonly int[] OffsetBase = {
        1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193, 257, 385, 513, 769, 1025, 1537,
        2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577, 32769, 49153,
    };
    static readonly int[] OffsetExtra = {
        0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12,
        13, 13, 14, 14,
    };
    static readonly int[] PrecodePerm = { 16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15 };

    static readonly HuffmanTable FixedLitlen = BuildFixedLitlen();
    static readonly HuffmanTable FixedOffset = BuildFixedOffset();

    static HuffmanTable BuildFixedOffset() {
        var lens = new byte[32];
        lens.AsSpan().Fill(5);
        return BuildTable(lens);
    }

    static HuffmanTable BuildFixedLitlen() {
        var lens = new byte[288];
        lens.AsSpan(0, 144).Fill(8);
        lens.AsSpan(144, 112).Fill(9);
        lens.AsSpan(256, 24).Fill(7);
        lens.AsSpan(280, 8).Fill(8);
        return BuildTable(lens);
    }

    /// <summary>Reads the 8-byte tile stream header without touching the offset table.</summary>
    /// <param name="header">At least 8 bytes of the stream.</param>
    /// <param name="info">Parsed header; <see cref="GDeflateTileStreamInfo.CompressedSize"/> is -1.</param>
    /// <returns><c>true</c> when the header is a well-formed GDeflate tile stream header.</returns>
    public static bool TryParseHeader(ReadOnlySpan<byte> header, out GDeflateTileStreamInfo info) {
        info = null!;
        if (header.Length < 8) {
            return false;
        }
        byte id = header[0];
        byte magic = header[1];
        if (id != StreamId || magic != (byte)(id ^ 0xFF)) {
            return false;
        }
        int numTiles = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(2, 2));
        uint bitfield = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(4, 4));
        uint tileSizeIdx = bitfield & 0x3;
        int lastTileSize = (int)((bitfield >> 2) & 0x3FFFF);
        if (tileSizeIdx != 1) {
            return false;
        }
        // lastTileSize is an 18-bit field, so it can express sizes a 64 KiB tile cannot produce.
        if (lastTileSize > TileSize || (lastTileSize != 0 && numTiles == 0)) {
            return false;
        }
        int total = numTiles * TileSize;
        if (lastTileSize != 0) {
            total -= TileSize - lastTileSize;
        }
        info = new GDeflateTileStreamInfo {
            NumTiles = numTiles,
            LastTileSize = lastTileSize,
            UncompressedSize = total,
            HeaderSize = 8 + numTiles * 4,
            CompressedSize = -1,
        };
        return true;
    }

    /// <summary>
    /// Parses the tile stream header and offset table, recovering the true total compressed size.
    /// </summary>
    /// <param name="payload">At least <c>8 + 4 * numTiles</c> bytes of the stream.</param>
    /// <param name="info">Parsed stream info including <see cref="GDeflateTileStreamInfo.CompressedSize"/>.</param>
    /// <returns><c>false</c> when the header or offset table is truncated or malformed.</returns>
    public static bool TryReadTileStreamInfo(ReadOnlySpan<byte> payload, out GDeflateTileStreamInfo info) {
        if (!TryParseHeader(payload, out var header)) {
            info = null!;
            return false;
        }
        if (payload.Length < header.HeaderSize) {
            info = null!;
            return false;
        }
        info = header with { CompressedSize = ComputeCompressedSize(payload, header) };
        return true;
    }

    /// <summary>
    /// Recover the uncompressed size of a GDeflate tile stream from its 8-byte header.
    /// This is how HashFS v2 readers recover sizes for payloads above 16 MiB, whose 24-bit
    /// on-disk <c>usize</c> field wraps modulo 2^24.
    /// </summary>
    public static bool TryGetTrueSize(ReadOnlySpan<byte> header, out int uncompressedSize) {
        if (TryParseHeader(header, out var info)) {
            uncompressedSize = info.UncompressedSize;
            return true;
        }
        uncompressedSize = 0;
        return false;
    }

    /// <summary>
    /// Computes the true compressed size of a tile stream from its offset table.
    /// </summary>
    /// <remarks>
    /// <c>tileOffsets[0]</c> is the size of the last tile (not an offset); every other entry is
    /// the start offset of tile <c>t</c> relative to the end of the offset table. So the stream
    /// ends at <c>dataStart + tileOffsets[last] + tileOffsets[0]</c> (with the last-tile offset
    /// taken as 0 for a single-tile stream).
    /// </remarks>
    public static int ComputeCompressedSize(ReadOnlySpan<byte> payload, GDeflateTileStreamInfo info) {
        if (payload.Length < info.HeaderSize) {
            throw new InvalidDataException(
                $"GDeflate tile stream header needs {info.HeaderSize} bytes, got {payload.Length}.");
        }
        if (info.NumTiles == 0) {
            return info.HeaderSize;
        }
        int lastTileStart = info.NumTiles > 1
            ? (int)BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(8 + (info.NumTiles - 1) * 4, 4))
            : 0;
        int lastTileSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(8, 4));
        long size = (long)info.HeaderSize + lastTileStart + lastTileSize;
        if (size > int.MaxValue) {
            throw new InvalidDataException($"GDeflate tile stream compressed size {size} is out of range.");
        }
        return (int)size;
    }

    /// <summary>
    /// Decompresses a complete GDeflate tile stream.
    /// </summary>
    /// <param name="payload">The tile stream, starting with its 8-byte header.</param>
    /// <param name="expectedSize">
    /// Declared uncompressed size to validate against, or -1 to trust the stream header.
    /// Note: HashFS v2 stores a 24-bit <c>usize</c> that wraps for payloads above 16 MiB;
    /// callers should compare against <see cref="TryGetTrueSize"/> or pass -1.
    /// </param>
    /// <returns>The decompressed bytes.</returns>
    /// <exception cref="InvalidDataException">The stream is malformed or truncated.</exception>
    public static byte[] Decompress(byte[] payload, int expectedSize = -1) {
        ArgumentNullException.ThrowIfNull(payload);
        return Decompress(payload.AsSpan(), expectedSize);
    }

    /// <summary>Decompresses a complete GDeflate tile stream from a span (copies the input).</summary>
    public static byte[] Decompress(ReadOnlySpan<byte> payload, int expectedSize = -1) {
        if (!TryParseHeader(payload, out var info)) {
            throw new InvalidDataException(
                "Bad GDeflate tile stream header: expected id 0x04 / magic 0xFB / tileSizeIdx 1.");
        }
        if (payload.Length < info.HeaderSize) {
            throw new InvalidDataException(
                $"GDeflate tile stream offset table truncated: need {info.HeaderSize} bytes, got {payload.Length}.");
        }
        int compressedSize = ComputeCompressedSize(payload, info);
        if (payload.Length < compressedSize) {
            throw new InvalidDataException(
                $"GDeflate tile stream truncated: need {compressedSize} bytes, got {payload.Length}.");
        }
        if (expectedSize >= 0 && info.UncompressedSize != expectedSize) {
            throw new InvalidDataException(
                $"GDeflate stream size {info.UncompressedSize} != declared {expectedSize}.");
        }

        var data = payload.ToArray();
        var output = new byte[info.UncompressedSize];
        if (info.NumTiles == 0) {
            return output;
        }

        var offsets = new int[info.NumTiles];
        for (int t = 0; t < info.NumTiles; t++) {
            offsets[t] = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(8 + t * 4, 4));
        }

        var decoder = new PageDecoder(data, compressedSize);
        for (int t = 0; t < info.NumTiles; t++) {
            int pagePos = info.HeaderSize + (t > 0 ? offsets[t] : 0);
            if (pagePos > compressedSize) {
                throw new InvalidDataException(
                    $"GDeflate tile {t} starts at {pagePos}, beyond the compressed stream end {compressedSize}.");
            }
            int outStart = t * TileSize;
            int outLimit = Math.Min(outStart + TileSize, info.UncompressedSize);
            int produced = decoder.DecodePage(pagePos, output, outStart, outLimit);
            int expected = outLimit - outStart;
            if (produced != expected) {
                throw new InvalidDataException(
                    $"GDeflate tile {t} produced {produced} bytes, expected {expected}.");
            }
        }
        return output;
    }

    /// <summary>Non-throwing <see cref="Decompress(byte[], int)"/>.</summary>
    public static bool TryDecompress(byte[] payload, int expectedSize, out byte[] output, out string error) {
        try {
            output = Decompress(payload, expectedSize);
            error = string.Empty;
            return true;
        } catch (InvalidDataException ex) {
            output = Array.Empty<byte>();
            error = ex.Message;
            return false;
        }
    }

    // ---- Huffman tables -------------------------------------------------------------------

    struct TableEntry {
        public ushort Symbol;
        public byte Length;
    }

    sealed class HuffmanTable {
        public TableEntry[] Entries = Array.Empty<TableEntry>();
        public ulong Mask;
    }

    static HuffmanTable BuildTable(ReadOnlySpan<byte> lengths) {
        var table = new HuffmanTable();
        BuildTableInto(lengths, table);
        return table;
    }

    /// <summary>
    /// Builds a canonical Huffman decode table indexed by the low <c>maxLen</c> bits of a lane's
    /// bit buffer (first-read bit in the LSB), matching libdeflate's gdeflate tables.
    /// </summary>
    static void BuildTableInto(ReadOnlySpan<byte> lengths, HuffmanTable table) {
        int maxLen = 0;
        foreach (byte l in lengths) {
            if (l > maxLen) {
                maxLen = l;
            }
        }
        if (maxLen == 0) {
            table.Entries = new TableEntry[1];
            table.Mask = 0;
            return;
        }
        if (maxLen > 15) {
            throw new InvalidDataException($"GDeflate Huffman code length {maxLen} exceeds 15 bits.");
        }

        Span<int> blCount = stackalloc int[16];
        foreach (byte l in lengths) {
            if (l != 0) {
                blCount[l]++;
            }
        }
        Span<int> nextCode = stackalloc int[16];
        int code = 0;
        for (int bits = 1; bits <= maxLen; bits++) {
            code = (code + blCount[bits - 1]) << 1;
            nextCode[bits] = code;
        }

        int size = 1 << maxLen;
        if (table.Entries.Length != size) {
            table.Entries = new TableEntry[size];
        } else {
            Array.Clear(table.Entries, 0, size);
        }
        table.Mask = (ulong)(size - 1);
        var entries = table.Entries;
        for (int sym = 0; sym < lengths.Length; sym++) {
            int len = lengths[sym];
            if (len == 0) {
                continue;
            }
            int c = nextCode[len]++;
            int rev = ReverseBits(c, len);
            int step = 1 << len;
            var entry = new TableEntry { Symbol = (ushort)sym, Length = (byte)len };
            for (int idx = rev; idx < size; idx += step) {
                entries[idx] = entry;
            }
        }
    }

    static int ReverseBits(int value, int count) {
        int r = 0;
        for (int i = 0; i < count; i++) {
            r = (r << 1) | (value & 1);
            value >>= 1;
        }
        return r;
    }

    // ---- Page decoder ---------------------------------------------------------------------

    /// <summary>
    /// Decodes one 64 KiB page. Holds the 32 lane bit buffers plus the deferred-copy state, and
    /// reuses its Huffman tables across the blocks and pages of a single decompression.
    /// </summary>
    sealed class PageDecoder {
        readonly byte[] _data;
        readonly int _compressedSize;

        readonly ulong[] _bitbuf = new ulong[NumLanes];
        readonly int[] _bitsleft = new int[NumLanes];
        readonly bool[] _pending = new bool[NumLanes];
        readonly int[] _cpLen = new int[NumLanes];
        readonly int[] _cpDst = new int[NumLanes];
        int _idx;
        int _pos;

        byte[] _out = Array.Empty<byte>();
        int _outStart;
        int _outLimit;
        int _outPos;

        readonly HuffmanTable _dynLitlen = new();
        readonly HuffmanTable _dynOffset = new();
        readonly HuffmanTable _precode = new();
        readonly byte[] _lens = new byte[512];

        public PageDecoder(byte[] data, int compressedSize) {
            _data = data;
            _compressedSize = compressedSize;
        }

        public int DecodePage(int pos, byte[] output, int outStart, int outLimit) {
            _pos = pos;
            _out = output;
            _outStart = outStart;
            _outLimit = outLimit;
            _outPos = outStart;
            _idx = 0;
            for (int i = 0; i < NumLanes; i++) {
                _bitbuf[i] = 0;
                _bitsleft[i] = 0;
                _pending[i] = false;
                _cpLen[i] = 0;
                _cpDst[i] = 0;
            }

            // Prime all 32 lanes with one 32-bit packet each; idx returns to 0 afterwards.
            for (int i = 0; i < NumLanes; i++) {
                _bitbuf[i] = (ulong)Packet();
                _bitsleft[i] = BitsPerPacket;
            }

            while (true) {
                _idx = 0;
                // The block header (like the dynamic-table counts) comes from lane 0 with no
                // advance between the reads.
                ulong header = Take(3);
                bool isFinal = (header & 1) != 0;
                int blockType = (int)((header >> 1) & 3);
                Refill();

                bool dynamic;
                switch (blockType) {
                case 2:
                    ReadDynamicTables();
                    dynamic = true;
                    break;
                case 0: {
                    // Stored block: 16-bit length, then that many literal bytes, one per lane visit.
                    int length = (int)Take(16);
                    for (int i = 0; i < length; i++) {
                        if (_outPos >= _outLimit) {
                            throw new InvalidDataException("GDeflate output overflow (stored block).");
                        }
                        _out[_outPos++] = (byte)Take(8);
                        Advance();
                    }
                    if (isFinal) {
                        return _outPos - _outStart;
                    }
                    continue;
                }
                case 1:
                    dynamic = false;
                    break;
                default:
                    throw new InvalidDataException("GDeflate reserved block type 3.");
                }

                var litlen = dynamic ? _dynLitlen : FixedLitlen;
                var offsetTable = dynamic ? _dynOffset : FixedOffset;

                // Main interleaved decode loop: one symbol per lane visit.
                _idx = 0;
                while (true) {
                    if (_pending[_idx]) {
                        int lane = _idx;
                        int osym = Decode(offsetTable);
                        if (osym >= OffsetBase.Length) {
                            throw new InvalidDataException($"GDeflate reserved offset symbol {osym}.");
                        }
                        int offset = OffsetBase[osym] + (int)Take(OffsetExtra[osym]);
                        CopyMatch(_out, _cpDst[lane], offset, _cpLen[lane], _outStart, "match");
                        _pending[lane] = false;
                        Advance();
                    } else {
                        int sym = Decode(litlen);
                        if (sym < 256) {
                            if (_outPos >= _outLimit) {
                                throw new InvalidDataException("GDeflate output overflow (literal).");
                            }
                            _out[_outPos++] = (byte)sym;
                            Advance();
                            continue;
                        }
                        if (sym == 256) {
                            break;
                        }
                        // A match: the length is read now, its offset 32 lane visits later.
                        int li = sym - 257;
                        if (li >= LengthBase.Length) {
                            throw new InvalidDataException($"GDeflate reserved length symbol {sym}.");
                        }
                        int length = LengthBase[li] + (int)Take(LengthExtra[li]);
                        int lane = _idx;
                        _cpLen[lane] = length;
                        _cpDst[lane] = _outPos;
                        _pending[lane] = true;
                        _outPos += length;
                        if (_outPos > _outLimit) {
                            throw new InvalidDataException("GDeflate output overflow (match reserve).");
                        }
                        Advance();
                    }
                }

                // Drain deferred copies from the current lane onward (must NOT reset to lane 0:
                // the pending copies belong to the lanes exactly as they stand).
                for (int n = 0; n < NumLanes; n++) {
                    if (_pending[_idx]) {
                        int lane = _idx;
                        int osym = Decode(offsetTable);
                        if (osym >= OffsetBase.Length) {
                            throw new InvalidDataException($"GDeflate reserved offset symbol {osym}.");
                        }
                        int offset = OffsetBase[osym] + (int)Take(OffsetExtra[osym]);
                        CopyMatch(_out, _cpDst[lane], offset, _cpLen[lane], _outStart, "drain");
                        _pending[lane] = false;
                    }
                    Advance();
                }

                if (isFinal) {
                    break;
                }
            }

            return _outPos - _outStart;
        }

        void ReadDynamicTables() {
            ulong counts = Take(14);
            int numLitlen = (int)(counts & 31) + 257;
            int numOffset = (int)((counts >> 5) & 31) + 1;
            int numPrecode = (int)((counts >> 10) & 15) + 4;
            Refill();

            var precodeLens = new byte[19];
            for (int i = 0; i < numPrecode; i++) {
                precodeLens[PrecodePerm[i]] = (byte)Take(3);
                Advance();
            }
            BuildTableInto(precodeLens, _precode);

            _idx = 0;
            int total = numLitlen + numOffset;
            int count = 0;
            while (count < total) {
                int sym = Decode(_precode);
                int rep;
                byte value;
                switch (sym) {
                case <= 15:
                    if (count >= _lens.Length) {
                        throw new InvalidDataException("GDeflate code length list overruns its declared size.");
                    }
                    _lens[count++] = (byte)sym;
                    break;
                case 16:
                    rep = 3 + (int)Take(2);
                    if (count == 0) {
                        throw new InvalidDataException("GDeflate repeat code 16 with no previous code length.");
                    }
                    value = _lens[count - 1];
                    AppendRepeated(value, rep, ref count);
                    break;
                case 17:
                    rep = 3 + (int)Take(3);
                    AppendRepeated(0, rep, ref count);
                    break;
                default:
                    rep = 11 + (int)Take(7);
                    AppendRepeated(0, rep, ref count);
                    break;
                }
                Advance();
            }
            // A repeat may overshoot the declared total; the extra entries are discarded.
            if (count > total) {
                count = total;
            }

            BuildTableInto(_lens.AsSpan(0, numLitlen), _dynLitlen);
            BuildTableInto(_lens.AsSpan(numLitlen, numOffset), _dynOffset);
        }

        void AppendRepeated(byte value, int repeat, ref int count) {
            if (count + repeat > _lens.Length) {
                throw new InvalidDataException("GDeflate code length list overruns its declared size.");
            }
            _lens.AsSpan(count, repeat).Fill(value);
            count += repeat;
        }

        uint Packet() {
            if (_pos + 4 > _compressedSize) {
                throw new InvalidDataException($"GDeflate ran out of input at offset {_pos}.");
            }
            uint w = BinaryPrimitives.ReadUInt32LittleEndian(_data.AsSpan(_pos, 4));
            _pos += 4;
            return w;
        }

        /// <summary>Top the current lane up if it dropped below one packet's worth of bits.</summary>
        void Refill() {
            int i = _idx;
            if (_bitsleft[i] < BitsPerPacket) {
                _bitbuf[i] |= (ulong)Packet() << _bitsleft[i];
                _bitsleft[i] += BitsPerPacket;
            }
        }

        ulong Peek(int n) => _bitbuf[_idx] & ((1UL << n) - 1);

        void DropBits(int n) {
            int i = _idx;
            _bitbuf[i] >>= n;
            _bitsleft[i] -= n;
        }

        ulong Take(int n) {
            ulong v = Peek(n);
            DropBits(n);
            return v;
        }

        /// <summary>Refill the current lane, then move to the next one.</summary>
        void Advance() {
            Refill();
            _idx = (_idx + 1) % NumLanes;
        }

        int Decode(HuffmanTable table) {
            var entry = table.Entries[(int)(_bitbuf[_idx] & table.Mask)];
            DropBits(entry.Length);
            return entry.Symbol;
        }
    }

    /// <summary>Copy a match, propagating byte by byte when the source overlaps the target.</summary>
    static void CopyMatch(byte[] output, int dst, int offset, int len, int outStart, string what) {
        if (offset > dst || dst - offset < outStart) {
            throw new InvalidDataException($"GDeflate match offset before start ({what}).");
        }
        int src = dst - offset;
        if (dst + len > output.Length) {
            throw new InvalidDataException($"GDeflate output overflow ({what}).");
        }
        if (offset >= len) {
            Buffer.BlockCopy(output, src, output, dst, len);
        } else {
            for (int k = 0; k < len; k++) {
                output[dst + k] = output[src + k];
            }
        }
    }
}
