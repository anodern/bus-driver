using System;

namespace BusDriver.Core.fs;

/// <summary>CRC-32 (IEEE 802.3, the zlib polynomial) as stored in HashFS entry tables.</summary>
public static class Crc32 {
    static readonly uint[] Table = BuildTable();

    public static uint Compute(ReadOnlySpan<byte> data) {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data) {
            crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }
        return ~crc;
    }

    static uint[] BuildTable() {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++) {
            uint v = i;
            for (int bit = 0; bit < 8; bit++) {
                v = (v & 1) != 0 ? 0xEDB88320u ^ (v >> 1) : v >> 1;
            }
            table[i] = v;
        }
        return table;
    }
}
