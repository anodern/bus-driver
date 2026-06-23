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
            default:
                throw new Exception($"[dds] Unsupported pixel format ({header.ddspf.dwFourCC}).");
        }

        var length = (int)(br.BaseStream.Length - br.BaseStream.Position);
        var data = br.ReadBytes(length);

        int mipMapCount = header.dwMipMapCount > 0 ? (int)header.dwMipMapCount : 1;

        if (format is DdsPixelFormat.Dxt1 or DdsPixelFormat.Dxt3 or DdsPixelFormat.Dxt5) {
            (data, mipMapCount) = ExtractCompressedMipData(header, format, data, mipMapCount);
            data = DdsCompressedFlip.FlipVertical(format, (int)header.dwWidth, (int)header.dwHeight, data, mipMapCount);
        } else if (format == DdsPixelFormat.Rgba8) {
            data = DecodeUncompressedRgba(header, data);
            data = FlipRgbaVertical((int)header.dwWidth, (int)header.dwHeight, data);
            mipMapCount = 1;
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

    static (byte[] data, int mipMapCount) ExtractCompressedMipData(
        DDSHeader header, DdsPixelFormat format, byte[] data, int mipMapCount) {
        int w = (int)header.dwWidth;
        int h = (int)header.dwHeight;
        int topMip = CompressedTopMipSize(w, h, format);
        if ((header.dwFlags & DdsdLinearSize) != 0 && header.dwPitchOrLinearSize > 0) {
            topMip = (int)Math.Min(header.dwPitchOrLinearSize, topMip);
        }

        int chainSize = CompressedMipChainSize(w, h, format);
        if (mipMapCount > 1 && data.Length >= chainSize) {
            if (data.Length > chainSize) {
                var chain = new byte[chainSize];
                Array.Copy(data, 0, chain, 0, chainSize);
                data = chain;
            }
            return (data, mipMapCount);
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
        _ => 0,
    };

    static int CompressedTopMipSize(int width, int height, DdsPixelFormat format) {
        int blockSize = CompressedBlockSize(format);
        int blocksW = Math.Max(1, (width + 3) / 4);
        int blocksH = Math.Max(1, (height + 3) / 4);
        return blocksW * blocksH * blockSize;
    }

    static int CompressedMipChainSize(int width, int height, DdsPixelFormat format) {
        int blockSize = CompressedBlockSize(format);
        int total = 0;
        int w = width;
        int h = height;
        while (true) {
            int blocksW = Math.Max(1, (w + 3) / 4);
            int blocksH = Math.Max(1, (h + 3) / 4);
            total += blocksW * blocksH * blockSize;
            if (w == 1 && h == 1) {
                break;
            }
            w = Math.Max(1, w / 2);
            h = Math.Max(1, h / 2);
        }
        return total;
    }

    static byte[] FlipRgbaVertical(int width, int height, byte[] src) {
        int stride = width * 4;
        var dst = new byte[src.Length];
        for (int y = 0; y < height; y++) {
            Array.Copy(src, y * stride, dst, (height - 1 - y) * stride, stride);
        }
        return dst;
    }

    static byte[] DecodeUncompressedRgba(DDSHeader header, byte[] src) {
        int w = (int)header.dwWidth;
        int h = (int)header.dwHeight;
        var dst = new byte[w * h * 4];
        var bpp = (int)header.ddspf.dwRGBBitCount / 8;
        if (bpp <= 0) bpp = 4;
        for (int y = 0; y < h; y++) {
            for (int x = 0; x < w; x++) {
                int si = (y * w + x) * bpp;
                int di = (y * w + x) * 4;
                if (si + bpp > src.Length) break;
                byte r = 255, g = 255, b = 255, a = 255;
                if (bpp >= 3) {
                    b = src[si];
                    g = src[si + 1];
                    r = src[si + 2];
                    if (bpp >= 4) a = src[si + 3];
                }
                dst[di] = r;
                dst[di + 1] = g;
                dst[di + 2] = b;
                dst[di + 3] = a;
            }
        }
        return dst;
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
