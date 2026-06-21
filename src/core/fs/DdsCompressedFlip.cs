using System;

namespace BusDriver.Core.fs;

/// <summary>
/// 在不解压的情况下垂直翻转 DXT1/DXT3/DXT5 纹理（算法来自 nv_dds）。
/// </summary>
public static class DdsCompressedFlip {
    public static byte[] FlipVertical(DdsPixelFormat format, int width, int height, byte[] data, int mipMapCount) {
        if (format is not (DdsPixelFormat.Dxt1 or DdsPixelFormat.Dxt3 or DdsPixelFormat.Dxt5)) {
            return data;
        }

        var result = (byte[])data.Clone();
        int offset = 0;
        int w = width;
        int h = height;
        int mips = Math.Max(1, mipMapCount);

        for (int mip = 0; mip < mips; mip++) {
            int mipSize = MipLevelSize(w, h, format);
            if (offset + mipSize > result.Length) {
                break;
            }
            FlipMipLevel(format, w, h, result, offset);
            offset += mipSize;
            w = Math.Max(1, w / 2);
            h = Math.Max(1, h / 2);
        }

        return result;
    }

    static void FlipMipLevel(DdsPixelFormat format, int width, int height, byte[] data, int offset) {
        int xBlocks = Math.Max(1, (width + 3) / 4);
        int yBlocks = Math.Max(1, (height + 3) / 4);
        int blockSize = format == DdsPixelFormat.Dxt1 ? 8 : 16;
        int lineSize = xBlocks * blockSize;

        var lineBuffer = new byte[lineSize];
        for (int row = 0; row < yBlocks / 2; row++) {
            int topOffset = offset + row * lineSize;
            int bottomOffset = offset + (yBlocks - 1 - row) * lineSize;

            FlipBlockLine(format, data, topOffset, xBlocks);
            FlipBlockLine(format, data, bottomOffset, xBlocks);

            Array.Copy(data, bottomOffset, lineBuffer, 0, lineSize);
            Array.Copy(data, topOffset, data, bottomOffset, lineSize);
            Array.Copy(lineBuffer, 0, data, topOffset, lineSize);
        }

        if (yBlocks % 2 == 1) {
            int middleOffset = offset + (yBlocks / 2) * lineSize;
            FlipBlockLine(format, data, middleOffset, xBlocks);
        }
    }

    static void FlipBlockLine(DdsPixelFormat format, byte[] data, int offset, int blockCount) {
        if (format == DdsPixelFormat.Dxt1) {
            for (int i = 0; i < blockCount; i++) {
                FlipDxt1ColorBlock(data, offset + i * 8);
            }
            return;
        }

        for (int i = 0; i < blockCount; i++) {
            int blockOffset = offset + i * 16;
            if (format == DdsPixelFormat.Dxt3) {
                FlipDxt3AlphaBlock(data, blockOffset);
            } else {
                FlipDxt5AlphaBlock(data, blockOffset);
            }
            FlipDxt1ColorBlock(data, blockOffset + 8);
        }
    }

    static void FlipDxt1ColorBlock(byte[] data, int offset) {
        (data[offset + 4], data[offset + 7]) = (data[offset + 7], data[offset + 4]);
        (data[offset + 5], data[offset + 6]) = (data[offset + 6], data[offset + 5]);
    }

    /// <summary>DXT3 alpha: 8 bytes = four rows of two bytes (4 explicit 4-bit alphas each).</summary>
    static void FlipDxt3AlphaBlock(byte[] data, int offset) {
        (data[offset + 0], data[offset + 6]) = (data[offset + 6], data[offset + 0]);
        (data[offset + 1], data[offset + 7]) = (data[offset + 7], data[offset + 1]);
        (data[offset + 2], data[offset + 4]) = (data[offset + 4], data[offset + 2]);
        (data[offset + 3], data[offset + 5]) = (data[offset + 5], data[offset + 3]);
    }

    static void FlipDxt5AlphaBlock(byte[] data, int offset) {
        var gBits = new int[4, 4];
        const uint mask = 0x7;

        uint bits = ReadUInt24(data, offset + 2);
        for (int y = 0; y < 2; y++) {
            for (int x = 0; x < 4; x++) {
                gBits[y, x] = (int)(bits & mask);
                bits >>= 3;
            }
        }

        bits = ReadUInt24(data, offset + 5);
        for (int y = 2; y < 4; y++) {
            for (int x = 0; x < 4; x++) {
                gBits[y, x] = (int)(bits & mask);
                bits >>= 3;
            }
        }

        uint low = 0;
        for (int x = 0; x < 4; x++) {
            low |= (uint)(gBits[3, x] << (x * 3));
        }
        for (int x = 0; x < 4; x++) {
            low |= (uint)(gBits[2, x] << (12 + x * 3));
        }

        WriteUInt32(data, offset + 2, low);

        uint high = ReadUInt32(data, offset + 5);
        high &= 0xFF000000;
        for (int x = 0; x < 4; x++) {
            high |= (uint)(gBits[1, x] << (x * 3));
        }
        for (int x = 0; x < 4; x++) {
            high |= (uint)(gBits[0, x] << (12 + x * 3));
        }

        WriteUInt32(data, offset + 5, high);
    }

    static uint ReadUInt24(byte[] data, int offset) =>
        (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16));

    static uint ReadUInt32(byte[] data, int offset) =>
        (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24));

    static void WriteUInt32(byte[] data, int offset, uint value) {
        data[offset] = (byte)(value & 0xFF);
        data[offset + 1] = (byte)((value >> 8) & 0xFF);
        data[offset + 2] = (byte)((value >> 16) & 0xFF);
        data[offset + 3] = (byte)((value >> 24) & 0xFF);
    }

    static int MipLevelSize(int width, int height, DdsPixelFormat format) {
        int blockSize = format == DdsPixelFormat.Dxt1 ? 8 : 16;
        int blocksW = Math.Max(1, (width + 3) / 4);
        int blocksH = Math.Max(1, (height + 3) / 4);
        return blocksW * blocksH * blockSize;
    }
}
