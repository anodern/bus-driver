using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using BusDriver.Core.Vfs;

namespace BusDriver.Core.fs;

/// <summary>
/// Geometry and format of an SCS HashFS v2 "texel object" (<c>*.tobj</c>) image.
/// </summary>
/// <remarks>
/// In HashFS v2 a texture entry carries an 8-byte image metadata part instead of a real
/// <c>.tobj</c> file body:
/// <code>
/// u16 width  - 1
/// u16 height - 1
/// u8  byte4  : low nibble = mipCount - 1, high nibble = format flags
/// u8  byte5  : pixel-format selector
/// u8  byte6  : 0x80 2D, 0x81 cubemap (bit 0 = cube)
/// u8  byte7  : 0x09
/// </code>
/// <see cref="BlockWidth"/>/<see cref="BytesPerBlock"/> are only filled in after
/// <see cref="TobjTexture.DetectFormat"/> has measured the texel payload.
/// </remarks>
public sealed class TobjImageInfo {
    public int Width { get; init; }
    public int Height { get; init; }
    public int MipMapCount { get; init; }
    public int FaceCount { get; init; } = 1;
    public bool IsCube { get; init; }
    public byte FormatFlags { get; init; }
    public byte FormatSelector { get; init; }
    public byte Dimensions { get; init; }
    public byte Unused { get; init; }

    /// <summary>1 for uncompressed formats, 4 for block-compressed ones.</summary>
    public int BlockWidth { get; internal set; }

    /// <summary>Bytes per block (block formats) or per pixel (uncompressed formats).</summary>
    public int BytesPerBlock { get; internal set; }

    /// <summary>DXGI_FORMAT value written into the DDS DX10 header.</summary>
    public int DxgiFormat { get; internal set; }

    /// <summary>Engine-side pixel format, or <c>null</c> for a DXGI variant this project does not map.</summary>
    public DdsPixelFormat? DdsFormat { get; internal set; }

    public bool IsBlockCompressed => BlockWidth > 1;
}

/// <summary>Result of turning one HashFS v2 texture payload into engine-ready images.</summary>
public sealed class TobjTextureResult {
    public TobjImageInfo Info { get; init; } = null!;

    /// <summary>Tightly packed texels: all mips of face 0, then all mips of face 1, ...</summary>
    public byte[] TexelData { get; init; } = Array.Empty<byte>();

    /// <summary>
    /// One <see cref="DdsImageData"/> per face (1 for 2D textures, 6 for cubemaps in
    /// +X, -X, +Y, -Y, +Z, -Z order). Empty when the DXGI format has no engine mapping.
    /// </summary>
    public DdsImageData[] Faces { get; init; } = Array.Empty<DdsImageData>();

    /// <summary>Complete <c>.dds</c> file bytes (header + tight texels).</summary>
    public byte[] Dds { get; init; } = Array.Empty<byte>();
}

/// <summary>
/// Reconstructs standard DDS textures from SCS HashFS v2 <c>*.tobj</c> payloads
/// (ETS2 1.50+, including the <c>dlc_bus.scs</c> coach/bus DLC).
/// </summary>
/// <remarks>
/// <para>
/// HashFS v2 stores texels in <b>D3D12 upload layout</b>: each mip's rows are padded to a
/// 256-byte pitch and every subresource is aligned to 512 bytes, except the very last one.
/// Cubemaps store six full mip chains in +X, -X, +Y, -Y, +Z, -Z order. Turning that into a
/// normal <c>.dds</c> means un-padding rows/mips and writing a <c>DDS_HEADER</c> plus a
/// <c>DDS_HEADER_DXT10</c> with the right DXGI format.
/// </para>
/// <para>
/// The block size (and therefore the DXGI family) is <i>measured</i> from the payload length via
/// D3D12 <c>GetCopyableFootprints</c> arithmetic; the image part's format selector only refines
/// the choice within a family. This mirrors the MIT-licensed scs_tools reference
/// (<c>recon/ets2/scs_tools_ref/src/tobj.rs</c>).
/// </para>
/// <para>Lives in <c>src/core/</c>: engine-independent, no Godot references.</para>
/// </remarks>
public static class TobjTexture {
    /// <summary>Size of the image metadata part (<c>kind == 1</c>).</summary>
    public const int ImageMetaSize = 8;

    public const int DxgiBc1Unorm = 71;
    public const int DxgiBc3Unorm = 77;
    public const int DxgiBc4Unorm = 80;
    public const int DxgiBc5Unorm = 83;
    public const int DxgiBc6hUf16 = 95;
    public const int DxgiBc7Unorm = 98;
    public const int DxgiR8Unorm = 61;
    public const int DxgiR8G8Unorm = 49;
    public const int DxgiR8G8B8A8Unorm = 28;
    public const int DxgiR16G16B16A16Unorm = 11;
    public const int DxgiR32G32B32A32Float = 2;

    /// <summary>Compression ids used by HashFS v2 payloads.</summary>
    public const byte CompressionNone = 0x00;
    public const byte CompressionZlib = 0x10;
    public const byte CompressionGDeflate = 0x30;

    // (block, bytes-per-block) candidates probed during format detection, in reference order.
    public static readonly (int Block, int Bpp)[] Candidates = {
        (1, 1), (1, 2), (1, 4), (1, 8), (1, 16), (4, 8), (4, 16),
    };

    /// <summary>Parses the 8-byte image metadata part. Format fields stay unset.</summary>
    public static bool TryParseImageInfo(ReadOnlySpan<byte> imageMeta, out TobjImageInfo info) {
        info = null!;
        if (imageMeta.Length < ImageMetaSize) {
            return false;
        }
        int width = BinaryPrimitives.ReadUInt16LittleEndian(imageMeta) + 1;
        int height = BinaryPrimitives.ReadUInt16LittleEndian(imageMeta.Slice(2, 2)) + 1;
        int mips = (imageMeta[4] & 0x0F) + 1;
        bool isCube = (imageMeta[6] & 0x01) != 0;
        info = new TobjImageInfo {
            Width = width,
            Height = height,
            MipMapCount = mips,
            IsCube = isCube,
            FaceCount = isCube ? 6 : 1,
            FormatFlags = (byte)(imageMeta[4] >> 4),
            FormatSelector = imageMeta[5],
            Dimensions = imageMeta[6],
            Unused = imageMeta[7],
        };
        return true;
    }

    /// <summary>
    /// SCS pixel-format selector to DXGI format, when the combination has been identified.
    /// Cubemap image parts use selector 0x54 (high nibble 0x50 = cube marker, low nibble 4 = the
    /// 4x4 block family), so for those the family has to come from the flags nibble; that was
    /// confirmed against base.scs cubemaps: flags 0x7/0x8 is BC1, flags 0xD/0xE is BC3 (DXT5).
    /// </summary>
    /// <remarks>
    /// The SCS community tables (scs_tools FORMAT.md, tobj.rs) list the 16-byte 4x4 block families
    /// (flags 0xD/0xE with selector 4, and their 0x54 cubemap variants) as BC7. That mapping is a
    /// misreading of the retail corpus: BC3 and BC7 both use 16 bytes per 4x4 block, so size alone
    /// cannot distinguish them, and the corpus itself proves these payloads are DXT5/BC3:
    ///   * decoded as DXT5 the images are continuous and readable (e.g. the "TR70 R22.5" tire
    ///     lettering, curtain fabric, coach interior cubemap) while BC7/BC1 bytes decode to noise;
    ///   * DXT5 colour blocks satisfy an invariant (2-bit index 3 is only legal when colour0 &gt;
    ///     colour1) in 100% of blocks, whereas BC5/RGBA8 payloads decoded as DXT5 violate it in
    ///     ~40-60% of blocks. Across every sampled 0xD/0xE payload (46k+ blocks) there are zero
    ///     violations.
    /// Verified 2026-11-14 with <c>--gdeflate-tests --format-probe</c> (see GDeflateTests).
    /// </remarks>
    public static int? FormatCode(byte formatFlags, byte formatSelector) {
        return (formatFlags, formatSelector) switch {
            (0x0, 5) => DxgiBc4Unorm,
            (0x7, 4) => DxgiBc1Unorm,
            (0x8, 4) => DxgiBc1Unorm,
            (0x3, 5) => DxgiBc5Unorm,
            (0xD, 4) => DxgiBc3Unorm,
            (0xE, 4) => DxgiBc3Unorm,
            (0xB, 4) => DxgiBc3Unorm,
            (0x3, 2) => DxgiR8G8B8A8Unorm,
            (0xB, 5) => DxgiR8G8B8A8Unorm,
            (0xD, 5) => DxgiR8G8B8A8Unorm,
            (0x8, 5) => DxgiR8G8B8A8Unorm,
            (0x7, 5) => DxgiR8G8B8A8Unorm,
            (0xD, 3) => DxgiR8Unorm,
            // Cubemap image parts.
            (0x7, 0x54) => DxgiBc1Unorm,
            (0x8, 0x54) => DxgiBc1Unorm,
            (0xD, 0x54) => DxgiBc3Unorm,
            (0xE, 0x54) => DxgiBc3Unorm,
            (0x8, 0x55) => DxgiR8G8B8A8Unorm,
            (0xD, 0x55) => DxgiR8G8B8A8Unorm,
            _ => null,
        };
    }

    /// <summary>Expected (block, bytes-per-block) for a DXGI format.</summary>
    public static (int Block, int Bpp)? DxgiBlock(int dxgi) {
        return dxgi switch {
            DxgiBc1Unorm or DxgiBc4Unorm => (4, 8),
            DxgiBc3Unorm or DxgiBc5Unorm or DxgiBc6hUf16 or DxgiBc7Unorm => (4, 16),
            DxgiR8Unorm => (1, 1),
            DxgiR8G8Unorm => (1, 2),
            DxgiR8G8B8A8Unorm => (1, 4),
            DxgiR16G16B16A16Unorm => (1, 8),
            DxgiR32G32B32A32Float => (1, 16),
            _ => null,
        };
    }

    static int DefaultDxgi(int block, int bpp) {
        return (block, bpp) switch {
            (1, 1) => DxgiR8Unorm,
            (1, 2) => DxgiR8G8Unorm,
            (1, 4) => DxgiR8G8B8A8Unorm,
            (1, 8) => DxgiR16G16B16A16Unorm,
            (1, 16) => DxgiR32G32B32A32Float,
            (4, 8) => DxgiBc1Unorm,
            (4, 16) => DxgiBc3Unorm,
            _ => DxgiR8G8B8A8Unorm,
        };
    }

    static DdsPixelFormat? DdsFormatFor(int dxgi) {
        return dxgi switch {
            DxgiBc1Unorm => DdsPixelFormat.Dxt1,
            // DXGI BC3 is DXT5 (BC2/DXT3 is DXGI 74/75).
            DxgiBc3Unorm => DdsPixelFormat.Dxt5,
            DxgiBc4Unorm => DdsPixelFormat.Bc4,
            DxgiBc5Unorm => DdsPixelFormat.Bc5,
            DxgiBc7Unorm => DdsPixelFormat.Bc7,
            DxgiR8Unorm => DdsPixelFormat.R8,
            DxgiR8G8B8A8Unorm => DdsPixelFormat.Rgba8,
            _ => null,
        };
    }

    static int Align(int value, int alignment) => (value + alignment - 1) / alignment * alignment;

    /// <summary>
    /// One mip level's D3D12 copyable footprint: (rowPitch, tightRow, rowCount, subresourceSize).
    /// </summary>
    public static (int Pitch, int TightRow, int Rows, int Size) GetSubresourceLayout(
            int mipWidth, int mipHeight, int block, int bpp) {
        int tightRow;
        int rows;
        if (block == 1) {
            tightRow = mipWidth * bpp;
            rows = mipHeight;
        } else {
            tightRow = ((mipWidth + 3) / 4) * bpp;
            rows = (mipHeight + 3) / 4;
        }
        int pitch = Align(tightRow, 256);
        int size = pitch * (rows - 1) + tightRow;
        return (pitch, tightRow, rows, size);
    }

    /// <summary>
    /// Total D3D12 upload-layout size for a whole texture: every subresource is padded to 512
    /// bytes except the very last one.
    /// </summary>
    public static int ComputeFootprint(int width, int height, int mips, int faces, int block, int bpp) {
        int count = faces * mips;
        if (count <= 0) {
            return 0;
        }
        long total = 0;
        int k = 0;
        for (int f = 0; f < faces; f++) {
            for (int i = 0; i < mips; i++) {
                int mw = Math.Max(1, width >> i);
                int mh = Math.Max(1, height >> i);
                int size = GetSubresourceLayout(mw, mh, block, bpp).Size;
                total += k == count - 1 ? size : Align(size, 512);
                k++;
            }
        }
        return checked((int)total);
    }

    /// <summary>Computes the footprint of an already-parsed texture description.</summary>
    public static int ComputeFootprint(TobjImageInfo info) {
        if (info.BlockWidth <= 0) {
            throw new InvalidOperationException("Format has not been detected yet.");
        }
        return ComputeFootprint(info.Width, info.Height, info.MipMapCount, info.FaceCount,
            info.BlockWidth, info.BytesPerBlock);
    }

    /// <summary>Total tight (unpadded) size, for reference/debugging.</summary>
    public static int ComputeTightSize(int width, int height, int mips, int faces, int block, int bpp) {
        long total = 0;
        for (int f = 0; f < faces; f++) {
            for (int i = 0; i < mips; i++) {
                int mw = Math.Max(1, width >> i);
                int mh = Math.Max(1, height >> i);
                total += GetSubresourceLayout(mw, mh, block, bpp).TightRow * GetSubresourceLayout(mw, mh, block, bpp).Rows;
            }
        }
        return checked((int)total);
    }

    /// <summary>
    /// Selects the (block, bpp) whose D3D12 footprint equals the decompressed payload size, then
    /// picks the DXGI format. Preference order:
    /// 1. the per-selector format, when its own footprint also equals the payload size (the
    ///    selector is authoritative where footprint alone is ambiguous, e.g. a 256x256 1-mip
    ///    cubemap has the same padded size for R8 and BC7);
    /// 2. otherwise the reference footprint-candidate order, with the selector relabelling the
    ///    format only when it agrees with the measured block size.
    /// </summary>
    public static bool DetectFormat(TobjImageInfo info, int payloadLength) {
        int? code = FormatCode(info.FormatFlags, info.FormatSelector);
        if (code is int preferred) {
            var expected = DxgiBlock(preferred);
            if (expected.HasValue) {
                int pBlock = expected.Value.Block;
                int pBpp = expected.Value.Bpp;
                if (ComputeFootprint(info.Width, info.Height, info.MipMapCount, info.FaceCount,
                        pBlock, pBpp) == payloadLength) {
                    info.BlockWidth = pBlock;
                    info.BytesPerBlock = pBpp;
                    info.DxgiFormat = preferred;
                    info.DdsFormat = DdsFormatFor(preferred);
                    return true;
                }
            }
        }
        foreach (var (block, bpp) in Candidates) {
            if (ComputeFootprint(info.Width, info.Height, info.MipMapCount, info.FaceCount,
                    block, bpp) != payloadLength) {
                continue;
            }
            info.BlockWidth = block;
            info.BytesPerBlock = bpp;
            int? selectorCode = FormatCode(info.FormatFlags, info.FormatSelector);
            bool codeMatches = selectorCode is int d && DxgiBlock(d) == (block, bpp);
            info.DxgiFormat = codeMatches ? selectorCode!.Value : DefaultDxgi(block, bpp);
            info.DdsFormat = DdsFormatFor(info.DxgiFormat);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Un-pads the D3D12 upload layout into the tightly packed mip chains a standard DDS expects.
    /// </summary>
    public static byte[] Untile(ReadOnlySpan<byte> payload, TobjImageInfo info) {
        if (info.BlockWidth <= 0) {
            throw new InvalidOperationException("Format has not been detected yet.");
        }
        int subs = info.FaceCount * info.MipMapCount;
        var output = new byte[ComputeTightSize(info.Width, info.Height, info.MipMapCount, info.FaceCount,
            info.BlockWidth, info.BytesPerBlock)];
        int outPos = 0;
        int off = 0;
        int k = 0;
        for (int f = 0; f < info.FaceCount; f++) {
            for (int i = 0; i < info.MipMapCount; i++) {
                int mw = Math.Max(1, info.Width >> i);
                int mh = Math.Max(1, info.Height >> i);
                var (pitch, tightRow, rows, size) = GetSubresourceLayout(mw, mh, info.BlockWidth, info.BytesPerBlock);
                for (int r = 0; r < rows; r++) {
                    int start = off + r * pitch;
                    if (start >= payload.Length) {
                        throw new InvalidDataException(
                            $"Tobj texture payload is truncated at mip {i} row {r} ({payload.Length} bytes).");
                    }
                    int end = Math.Min(start + tightRow, payload.Length);
                    int len = end - start;
                    payload.Slice(start, len).CopyTo(output.AsSpan(outPos));
                    outPos += len;
                }
                off += size;
                k++;
                if (k != subs) {
                    off = Align(off, 512);
                }
            }
        }
        return output;
    }

    static void WriteU32(List<byte> list, int value) {
        Span<byte> tmp = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(tmp, (uint)value);
        list.Add(tmp[0]);
        list.Add(tmp[1]);
        list.Add(tmp[2]);
        list.Add(tmp[3]);
    }

    // DDS flags (DDS_HEADER.dwFlags).
    const int DdsdBase = 0x1 | 0x2 | 0x4 | 0x1000 | 0x20000; // CAPS|HEIGHT|WIDTH|PIXELFORMAT|MIPMAP
    const int DdsdPitch = 0x8;
    const int DdsdLinearSize = 0x80000;
    const int DdscapsComplex = 0x8;
    const int DdscapsTexture = 0x1000;
    const int DdscapsMipmap = 0x400000;
    const int Ddscaps2Cubemap = 0x200;
    const int Ddscaps2CubemapAllFaces = 0xFC00;

    /// <summary>Writes a standard <c>.dds</c> (DDS_HEADER + DDS_HEADER_DXT10) around tight texels.</summary>
    public static byte[] WriteDds(TobjImageInfo info, ReadOnlySpan<byte> tight) {
        int pitchOrLinear;
        int flags;
        if (!info.IsBlockCompressed) {
            pitchOrLinear = info.Width * info.BytesPerBlock;
            flags = DdsdBase | DdsdPitch;
        } else {
            pitchOrLinear = ((info.Width + 3) / 4) * ((info.Height + 3) / 4) * info.BytesPerBlock;
            flags = DdsdBase | DdsdLinearSize;
        }

        int caps = DdscapsTexture;
        if (info.MipMapCount > 1) {
            caps |= DdscapsMipmap | DdscapsComplex;
        }
        int caps2 = 0;
        if (info.IsCube) {
            caps |= DdscapsComplex;
            caps2 = Ddscaps2Cubemap | Ddscaps2CubemapAllFaces;
        }

        var output = new List<byte>(148 + tight.Length);
        output.AddRange("DDS "u8.ToArray());
        WriteU32(output, 124);              // dwSize
        WriteU32(output, flags);
        WriteU32(output, info.Height);
        WriteU32(output, info.Width);
        WriteU32(output, pitchOrLinear);
        WriteU32(output, 0);                // depth
        WriteU32(output, info.MipMapCount);
        for (int i = 0; i < 11; i++) {
            WriteU32(output, 0);            // dwReserved1
        }
        // DDS_PIXELFORMAT: 32 bytes, DX10 FourCC.
        WriteU32(output, 32);
        WriteU32(output, 0x4);              // DDPF_FOURCC
        output.AddRange("DX10"u8.ToArray());
        for (int i = 0; i < 5; i++) {
            WriteU32(output, 0);            // bit counts and masks, unused with DX10
        }
        WriteU32(output, caps);
        WriteU32(output, caps2);
        WriteU32(output, 0);                // caps3
        WriteU32(output, 0);                // caps4
        WriteU32(output, 0);                // reserved2
        // DDS_HEADER_DXT10: 20 bytes.
        WriteU32(output, info.DxgiFormat);
        WriteU32(output, 3);                // D3D12_RESOURCE_DIMENSION_TEXTURE2D / DDS_DIMENSION_TEXTURE2D
        WriteU32(output, info.IsCube ? 0x4 : 0); // DDS_RESOURCE_MISC_TEXTURECUBE
        WriteU32(output, info.IsCube ? 1 : info.FaceCount); // cube arrays count cubes, not faces
        WriteU32(output, 0);                // miscFlags2

        byte[] dds = new byte[output.Count + tight.Length];
        output.CopyTo(dds);
        tight.CopyTo(dds.AsSpan(output.Count));
        return dds;
    }

    /// <summary>
    /// Reconstructs a texture from <b>already decompressed</b> texel data (D3D12 upload layout)
    /// plus the 8-byte image metadata part.
    /// </summary>
    public static bool TryReconstruct(ReadOnlySpan<byte> texelData, ReadOnlySpan<byte> imageMeta,
            out TobjTextureResult result, out string error) {
        result = null!;
        if (!TryParseImageInfo(imageMeta, out var info)) {
            error = $"Texture image metadata part is truncated ({imageMeta.Length} bytes).";
            return false;
        }
        if (!DetectFormat(info, texelData.Length)) {
            error = $"Cannot identify texture layout: {info.Width}x{info.Height}, " +
                $"{info.MipMapCount} mips, {info.FaceCount} face(s), {texelData.Length} texel bytes, " +
                $"format selector (flags 0x{info.FormatFlags:x}, byte5 0x{info.FormatSelector:x}).";
            return false;
        }
        byte[] tight = Untile(texelData, info);
        result = BuildResult(info, tight);
        error = string.Empty;
        return true;
    }

    /// <summary>
    /// Reconstructs a texture from a HashFS v2 stored payload (raw, zlib- or GDeflate-compressed).
    /// </summary>
    /// <param name="payload">Stored payload bytes, exactly as they sit in the archive.</param>
    /// <param name="compression">HashFS v2 compression id (0x00 store, 0x10 zlib, 0x30 GDeflate).</param>
    /// <param name="imageMeta">The 8-byte <c>kind == 1</c> image metadata part.</param>
    /// <param name="result">Reconstructed texture.</param>
    /// <param name="error">Reason for failure.</param>
    /// <param name="expectedTexelBytes">
    /// Optional declared uncompressed size to validate against, or -1 to trust the stream. HashFS v2
    /// stores this in 24 bits, so it wraps above 16 MiB; pass -1 (or the true size) for such payloads.
    /// </param>
    public static bool TryReconstructFromPayload(byte[] payload, byte compression,
            ReadOnlySpan<byte> imageMeta, out TobjTextureResult result, out string error,
            int expectedTexelBytes = -1) {
        result = null!;
        error = string.Empty;
        try {
            byte[] texels = compression switch {
                CompressionNone => payload,
                CompressionZlib => Inflate(payload),
                CompressionGDeflate => GDeflate.Decompress(payload, expectedTexelBytes),
                _ => throw new NotSupportedException($"Unknown HashFS v2 compression 0x{compression:x2}."),
            };
            if (compression != CompressionGDeflate && expectedTexelBytes >= 0 &&
                texels.Length != expectedTexelBytes) {
                error = $"Texture payload decompressed to {texels.Length} bytes, expected {expectedTexelBytes}.";
                return false;
            }
            return TryReconstruct(texels, imageMeta, out result, out error);
        } catch (Exception ex) when (ex is InvalidDataException or NotSupportedException) {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Loads and reconstructs a single HashFS v2 texture entry straight from its archive, handling
    /// GDeflate, zlib and stored payloads alike.
    /// </summary>
    public static bool TryLoadTexture(HashFsV2Archive archive, ulong hash,
            out TobjTextureResult result, out string error) {
        result = null!;
        error = string.Empty;
        if (!archive.TryGetTextureInfo(hash, out var textureInfo)) {
            error = $"Entry 0x{hash:x16} carries no HashFS v2 texture image part.";
            return false;
        }
        HashFsV2Archive.Payload payload;
        try {
            payload = archive.ReadPayload(hash);
        } catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException) {
            error = ex.Message;
            return false;
        }
        return TryReconstructFromPayload(payload.Raw, payload.Compression, textureInfo.Header,
            out result, out error);
    }

    /// <summary>Convenience overload of <see cref="TryLoadTexture(HashFsV2Archive, ulong, out TobjTextureResult, out string)"/> that resolves a game-relative path first.</summary>
    public static bool TryLoadTexture(HashFsV2Archive archive, string gameRelativePath,
            out TobjTextureResult result, out string error) {
        result = null!;
        if (!archive.TryResolve(gameRelativePath, out var entry)) {
            error = $"Texture entry not found: {gameRelativePath}";
            return false;
        }
        return TryLoadTexture(archive, entry.Hash, out result, out error);
    }

    static byte[] Inflate(byte[] payload) {
        using var source = new MemoryStream(payload, writable: false);
        using var inflater = new ZLibStream(source, CompressionMode.Decompress);
        using var output = new MemoryStream();
        inflater.CopyTo(output);
        return output.ToArray();
    }

    static TobjTextureResult BuildResult(TobjImageInfo info, byte[] tight) {
        var faces = new List<DdsImageData>();
        if (info.DdsFormat is DdsPixelFormat ddsFormat) {
            int faceSize = tight.Length / info.FaceCount;
            if (tight.Length % info.FaceCount == 0) {
                for (int f = 0; f < info.FaceCount; f++) {
                    var faceData = new byte[faceSize];
                    Array.Copy(tight, f * faceSize, faceData, 0, faceSize);
                    faces.Add(new DdsImageData {
                        Width = info.Width,
                        Height = info.Height,
                        Format = ddsFormat,
                        MipMapCount = info.MipMapCount,
                        Data = faceData,
                        FlipY = false,
                    });
                }
            }
        }
        return new TobjTextureResult {
            Info = info,
            TexelData = tight,
            Faces = faces.ToArray(),
            Dds = WriteDds(info, tight),
        };
    }
}
