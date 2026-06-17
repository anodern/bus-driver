using System;
using System.IO;
using BusDriver.Core;

namespace BusDriver.Core.fs;

public class DDSFile {
    public string DdsPath { get; }
    public DdsImageData? Image { get; private set; }

    public DDSFile(string path) {
        DdsPath = path;
        try {
            Read(GamePaths.CombineBase(path));
        } catch (FileNotFoundException e) {
            CoreLog.Error($"[fs] Unable to open file for reading. ({path}) |{e}");
        } catch (Exception e) {
            CoreLog.Error($"[dds] Can not load '{path}' |{e.Message}");
        }
    }

    void Read(string fullPath) {
        using var br = new BinaryReader(new FileStream(fullPath, FileMode.Open));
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
            case 0x31545844:
                format = DdsPixelFormat.Dxt1;
                break;
            case 0x35545844:
                format = DdsPixelFormat.Dxt5;
                break;
            default:
                throw new Exception($"[dds] Unsupported pixel format ({header.ddspf.dwFourCC}).");
        }

        var length = (int)(br.BaseStream.Length - br.BaseStream.Position);
        var data = br.ReadBytes(length);

        if (format == DdsPixelFormat.Rgba8) {
            data = DecodeUncompressedRgba(header, data);
        }

        Image = new DdsImageData {
            Width = (int)header.dwWidth,
            Height = (int)header.dwHeight,
            Format = format,
            Data = data,
            FlipY = true,
        };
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
