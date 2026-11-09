using System;
using System.IO;

namespace BusDriver.Core.fs;

/// <summary>
/// Decoder for SCS <c>3nK</c>-obfuscated text payloads (SII/def/config files in newer SCS games).
/// The payload starts with the 4-byte magic <c>'3' 'n' 'K' 0x01</c>, then one unknown byte and a
/// seed byte; the remainder is XOR-encoded with a fixed 256-byte key advanced by the seed:
/// <c>out[j] = in[j] ^ KEY[(seed + j) &amp; 0xFF]</c>.
/// </summary>
/// <remarks>
/// Found in Scania Truck Driving Simulator as <c>base_cfg.scs</c> (a single raw 105-byte entry that
/// decodes to a <c>SiiNunit</c> block with <c>project_name: "SCANIA Truck Driving Simulator"</c>),
/// and used for some newer SCS text files. Only the fixed key is implemented; the two header bytes
/// after the magic are preserved as-is because their meaning is unconfirmed.
/// </remarks>
public static class ThreeNk {
    public const int HeaderSize = 6;

    static readonly byte[] Magic = { (byte)'3', (byte)'n', (byte)'K', 0x01 };
    static readonly byte[] Key = BuildKey();

    /// <summary>True when the payload starts with the <c>3nK</c> magic and has a complete header.</summary>
    public static bool IsThreeNk(ReadOnlySpan<byte> data) =>
        data.Length >= HeaderSize && data[..4].SequenceEqual(Magic);

    /// <summary>Decodes a <c>3nK</c> payload into its plain bytes.</summary>
    /// <exception cref="InvalidDataException">The payload does not start with the 3nK magic.</exception>
    public static byte[] Decode(ReadOnlySpan<byte> data) {
        if (!IsThreeNk(data)) {
            throw new InvalidDataException("Not a 3nK payload: missing \"3nK\\x01\" magic.");
        }

        byte seed = data[5];
        var output = new byte[data.Length - HeaderSize];
        for (int i = 0; i < output.Length; i++) {
            output[i] = (byte)(data[HeaderSize + i] ^ Key[(seed + i) & 0xFF]);
        }
        return output;
    }

    static byte[] BuildKey() {
        var key = new byte[256];
        for (int i = 0; i < key.Length; i++) {
            int value = (i << 2) ^ (~i & 0xFF);
            key[i] = (byte)(((value << 3) ^ i) & 0xFF);
        }
        return key;
    }
}
