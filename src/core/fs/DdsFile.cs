using System;
using System.IO;
using BusDriver.Core;

namespace BusDriver.Core.fs;

public class DdsFile {
    public string DdsPath { get; }
    public DdsImageData? Image { get; private set; }

    public DdsFile(string path) {
        DdsPath = GamePaths.NormalizeRelativePath(path);
        try {
            Read(DdsPath);
        } catch (FileNotFoundException e) {
            CoreLog.Error($"[fs] Unable to open file for reading. ({DdsPath}) |{e}");
        } catch (Exception e) {
            CoreLog.Error($"[dds] Can not load '{DdsPath}' |{e.Message}");
        }
    }

    void Read(string gameRelativePath) {
        using var br = FsIO.OpenBinaryReader(gameRelativePath);
        if (br.ReadUInt32() != 0x20534444) {
            throw new Exception("Invalid DDS header.");
        }
        var header = new DDSHeader(br);
        if (header.dwSize != 0x7C) {
            throw new Exception("Invalid DDS header. Structure length is incorrect.");
        }

        DdsPixelFormat format;
        switch (header.ddspf.dwFourCC) {
            case 0x0:
                format = header.ddspf.dwABitMask != 0 ? DdsPixelFormat.Rgba8 : DdsPixelFormat.Rgba8;
                break;
            case 0x31545844: // 'DXT1'
                format = DdsPixelFormat.Dxt1;
                break;
            case 0x33545844: // 'DXT3'
                format = DdsPixelFormat.Dxt3;
                break;
            case 0x35545844: // 'DXT5'
                format = DdsPixelFormat.Dxt5;
                break;
            case 0x30315844: // 'DX10'
                format = ReadDx10Format(br);
                break;
            default:
                throw new Exception($"[dds] Unsupported pixel format ({header.ddspf.dwFourCC}).");
        }

        var length = (int)(br.BaseStream.Length - br.BaseStream.Position);
        var data = br.ReadBytes(length);

        int mipMapCount = header.dwMipMapCount > 0 ? (int)header.dwMipMapCount : 1;

        if (format is DdsPixelFormat.Dxt1 or DdsPixelFormat.Dxt3 or DdsPixelFormat.Dxt5 or DdsPixelFormat.Bc7) {
            (data, mipMapCount) = ExtractCompressedMipData(header, format, data, mipMapCount);
            data = DdsCompressedFlip.FlipVertical(format, (int)header.dwWidth, (int)header.dwHeight, data, mipMapCount);
        } else if (format == DdsPixelFormat.Rgba8) {
            int maxMipMapCount = CountMipLevels((int)header.dwWidth, (int)header.dwHeight);
            mipMapCount = Math.Clamp(mipMapCount, 1, maxMipMapCount);
            (data, mipMapCount) = DecodeUncompressedRgba(header, data, mipMapCount);
        }

        Image = new DdsImageData {
            Width = (int)header.dwWidth,
            Height = (int)header.dwHeight,
            Format = format,
            Data = data,
            FlipY = false,
            MipMapCount = mipMapCount,
        };
    }

    const uint DdsdLinearSize = 0x00080000;

    static DdsPixelFormat ReadDx10Format(BinaryReader br) {
        uint dxgiFormat = br.ReadUInt32();
        br.BaseStream.Seek(16, SeekOrigin.Current);
        return dxgiFormat switch {
            71 or 72 => DdsPixelFormat.Dxt1, // BC1
            74 or 75 => DdsPixelFormat.Dxt3, // BC2
            77 or 78 => DdsPixelFormat.Dxt5, // BC3
            98 or 99 => DdsPixelFormat.Bc7,
            _ => throw new Exception($"[dds] Unsupported DX10 pixel format ({dxgiFormat})."),
        };
    }

    static (byte[] data, int mipMapCount) ExtractCompressedMipData(
        DDSHeader header, DdsPixelFormat format, byte[] data, int mipMapCount) {
        int w = (int)header.dwWidth;
        int h = (int)header.dwHeight;
        int topMip = CompressedTopMipSize(w, h, format);
        if ((header.dwFlags & DdsdLinearSize) != 0 && header.dwPitchOrLinearSize > 0) {
            topMip = (int)Math.Min(header.dwPitchOrLinearSize, topMip);
        }

        int maxMipMapCount = CountMipLevels(w, h);
        int validMipMapCount = Math.Clamp(mipMapCount, 1, maxMipMapCount);
        int chainSize = CompressedMipChainSize(w, h, format, validMipMapCount);
        if (validMipMapCount > 1 && data.Length >= chainSize) {
            if (data.Length != chainSize) {
                var chain = new byte[chainSize];
                Array.Copy(data, 0, chain, 0, chainSize);
                data = chain;
            }
            return (data, validMipMapCount);
        }

        if (data.Length > topMip) {
            var slice = new byte[topMip];
            Array.Copy(data, 0, slice, 0, topMip);
            return (slice, 1);
        }

        return (data, 1);
    }

    static int CompressedBlockSize(DdsPixelFormat format) => format switch {
        DdsPixelFormat.Dxt1 => 8,
        DdsPixelFormat.Dxt3 => 16,
        DdsPixelFormat.Dxt5 => 16,
        DdsPixelFormat.Bc7 => 16,
        _ => 0,
    };

    static int CompressedTopMipSize(int width, int height, DdsPixelFormat format) {
        int blockSize = CompressedBlockSize(format);
        int blocksW = Math.Max(1, (width + 3) / 4);
        int blocksH = Math.Max(1, (height + 3) / 4);
        return blocksW * blocksH * blockSize;
    }

    static int CountMipLevels(int width, int height) {
        int levels = 1;
        int w = width;
        int h = height;
        while (w > 1 || h > 1) {
            w = Math.Max(1, w / 2);
            h = Math.Max(1, h / 2);
            levels++;
        }
        return levels;
    }

    static int CompressedMipChainSize(int width, int height, DdsPixelFormat format, int mipMapCount) {
        int blockSize = CompressedBlockSize(format);
        int total = 0;
        int w = width;
        int h = height;
        for (int i = 0; i < mipMapCount; i++) {
            int blocksW = Math.Max(1, (w + 3) / 4);
            int blocksH = Math.Max(1, (h + 3) / 4);
            total += blocksW * blocksH * blockSize;
            w = Math.Max(1, w / 2);
            h = Math.Max(1, h / 2);
        }
        return total;
    }

    static (byte[] data, int mipMapCount) DecodeUncompressedRgba(DDSHeader header, byte[] src, int mipMapCount) {
        int bytesPerPixel = Math.Max(1, (int)header.ddspf.dwRGBBitCount / 8);
        int sourceChainSize = UncompressedMipChainSize((int)header.dwWidth, (int)header.dwHeight, bytesPerPixel, mipMapCount);
        while (mipMapCount > 1 && src.Length < sourceChainSize) {
            mipMapCount--;
            sourceChainSize = UncompressedMipChainSize((int)header.dwWidth, (int)header.dwHeight, bytesPerPixel, mipMapCount);
        }

        var dst = new byte[UncompressedMipChainSize((int)header.dwWidth, (int)header.dwHeight, 4, mipMapCount)];
        int srcOffset = 0;
        int dstOffset = 0;
        int w = (int)header.dwWidth;
        int h = (int)header.dwHeight;

        for (int mip = 0; mip < mipMapCount; mip++) {
            int srcLevelSize = w * h * bytesPerPixel;
            int dstLevelSize = w * h * 4;
            DecodeUncompressedRgbaLevel(header, src, srcOffset, dst, dstOffset, w, h, bytesPerPixel);
            srcOffset += srcLevelSize;
            dstOffset += dstLevelSize;
            w = Math.Max(1, w / 2);
            h = Math.Max(1, h / 2);
        }

        return (dst, mipMapCount);
    }

    static int UncompressedMipChainSize(int width, int height, int bytesPerPixel, int mipMapCount) {
        int total = 0;
        int w = width;
        int h = height;
        for (int i = 0; i < mipMapCount; i++) {
            total += w * h * bytesPerPixel;
            w = Math.Max(1, w / 2);
            h = Math.Max(1, h / 2);
        }
        return total;
    }

    static void DecodeUncompressedRgbaLevel(
        DDSHeader header,
        byte[] src,
        int srcOffset,
        byte[] dst,
        int dstOffset,
        int width,
        int height,
        int bytesPerPixel) {
        bool alphaOnly = (header.ddspf.dwFlags & 0x2) != 0 && header.ddspf.dwRGBBitCount == 8;
        for (int y = 0; y < height; y++) {
            int flippedY = height - 1 - y;
            for (int x = 0; x < width; x++) {
                int si = srcOffset + (y * width + x) * bytesPerPixel;
                int di = dstOffset + (flippedY * width + x) * 4;
                if (si + bytesPerPixel > src.Length || di + 4 > dst.Length) {
                    continue;
                }

                if (alphaOnly) {
                    byte value = src[si];
                    dst[di] = value;
                    dst[di + 1] = value;
                    dst[di + 2] = value;
                    dst[di + 3] = value;
                    continue;
                }

                uint pixel = 0;
                for (int b = 0; b < bytesPerPixel; b++) {
                    pixel |= (uint)(src[si + b] << (8 * b));
                }

                dst[di] = ExtractMaskedByte(pixel, header.ddspf.dwRBitMask, 255);
                dst[di + 1] = ExtractMaskedByte(pixel, header.ddspf.dwGBitMask, 255);
                dst[di + 2] = ExtractMaskedByte(pixel, header.ddspf.dwBBitMask, 255);
                dst[di + 3] = ExtractMaskedByte(pixel, header.ddspf.dwABitMask, 255);
            }
        }
    }

    static byte ExtractMaskedByte(uint pixel, uint mask, byte fallback) {
        if (mask == 0) {
            return fallback;
        }

        int shift = 0;
        uint shiftedMask = mask;
        while ((shiftedMask & 1) == 0) {
            shiftedMask >>= 1;
            shift++;
        }

        uint value = (pixel & mask) >> shift;
        uint max = shiftedMask;
        return max == 0 ? fallback : (byte)((value * 255 + max / 2) / max);
    }

    public class DDSHeader {
        public uint dwSize;
        public uint dwFlags;
        public uint dwHeight;
        public uint dwWidth;
        public uint dwPitchOrLinearSize;
        public uint dwDepth;
        public uint dwMipMapCount;
        public DDSPixelformat ddspf;
        public uint dwCaps;
        public uint dwCaps2;

        public DDSHeader(BinaryReader br) {
            dwSize = br.ReadUInt32();
            dwFlags = br.ReadUInt32();
            dwHeight = br.ReadUInt32();
            dwWidth = br.ReadUInt32();
            dwPitchOrLinearSize = br.ReadUInt32();
            dwDepth = br.ReadUInt32();
            dwMipMapCount = br.ReadUInt32();
            br.BaseStream.Seek(44, SeekOrigin.Current);
            ddspf = new DDSPixelformat(br);
            dwCaps = br.ReadUInt32();
            dwCaps2 = br.ReadUInt32();
            br.BaseStream.Seek(12, SeekOrigin.Current);
        }

        public class DDSPixelformat {
            public uint dwSize;
            public uint dwFlags;
            public uint dwFourCC;
            public uint dwRGBBitCount;
            public uint dwRBitMask;
            public uint dwGBitMask;
            public uint dwBBitMask;
            public uint dwABitMask;

            public DDSPixelformat(BinaryReader br) {
                dwSize = br.ReadUInt32();
                dwFlags = br.ReadUInt32();
                dwFourCC = br.ReadUInt32();
                dwRGBBitCount = br.ReadUInt32();
                dwRBitMask = br.ReadUInt32();
                dwGBitMask = br.ReadUInt32();
                dwBBitMask = br.ReadUInt32();
                dwABitMask = br.ReadUInt32();
            }
        }
    }
}
