using System;
using System.Buffers.Binary;
using System.Text;

namespace BusDriver.Core.fs;

/// <summary>
/// CityHash64 in exactly the variant used by SCS <c>HashFS</c> archives: the implementation
/// bundled with <c>String::CityHash</c> 0.10 (Google CityHash, 2011). CityHash 0.11 and later
/// changed the algorithm and produce different hashes, so a generic CityHash library is NOT a
/// substitute here.
/// </summary>
/// <remarks>
/// HashFS stores entries keyed by the hash of their asset path (e.g. <c>def/city.sii</c>):
/// no leading slash, forward slashes, and the archive root is the empty string. The reference
/// implementation is <c>src/cityhash.rs</c> from <c>github.com/Wilps93/scs_tools</c> (MIT),
/// itself a port of <c>city.cc</c> (Copyright 2011 Google). Verified against HashFS v1 archives
/// shipped with Scania Truck Driving Simulator (see <c>docs/vfs.md</c>).
/// </remarks>
public static class CityHash64 {
    const ulong K0 = 0xc3a5c85c97cb3127UL;
    const ulong K1 = 0xb492b66fbe98f273UL;
    const ulong K2 = 0x9ae16a3b2f90404fUL;
    const ulong K3 = 0xc949d7c7509e6557UL;
    const ulong KMul = 0x9ddfea08eb382d69UL;

    /// <summary>Hashes a virtual path encoded as UTF-8 (the encoding SCS hashes).</summary>
    public static ulong Hash(string path) {
        if (string.IsNullOrEmpty(path)) {
            return K2;
        }

        Span<byte> buffer = stackalloc byte[256];
        if (path.Length <= buffer.Length / 3) {
            int written = Encoding.UTF8.GetBytes(path, buffer);
            return Hash(buffer[..written]);
        }

        return Hash(Encoding.UTF8.GetBytes(path));
    }

    /// <summary>Hashes raw path bytes.</summary>
    public static ulong Hash(ReadOnlySpan<byte> s) {
        unchecked {
            int len = s.Length;
            if (len <= 32) {
                return len <= 16 ? HashLen0To16(s) : HashLen17To32(s);
            }
            if (len <= 64) {
                return HashLen33To64(s);
            }

            ulong x = Fetch64(s, len - 40);
            ulong y = Fetch64(s, len - 16) + Fetch64(s, len - 56);
            ulong z = HashLen16(Fetch64(s, len - 48) + (ulong)len, Fetch64(s, len - 24));
            (ulong, ulong) v = WeakHash(s, len - 64, (ulong)len, z);
            (ulong, ulong) w = WeakHash(s, len - 32, y + K1, x);
            x = x * K1 + Fetch64(s, 0);

            int off = 0;
            int remaining = (len - 1) & ~63;
            while (true) {
                x = Rot(x + y + v.Item1 + Fetch64(s, off + 8), 37) * K1;
                y = Rot(y + v.Item2 + Fetch64(s, off + 48), 42) * K1;
                x ^= w.Item2;
                y = y + v.Item1 + Fetch64(s, off + 40);
                z = Rot(z + w.Item1, 33) * K1;
                v = WeakHash(s, off, v.Item2 * K1, x + w.Item1);
                w = WeakHash(s, off + 32, z + w.Item2, y + Fetch64(s, off + 16));
                (z, x) = (x, z);
                off += 64;
                remaining -= 64;
                if (remaining == 0) {
                    break;
                }
            }

            return HashLen16(
                HashLen16(v.Item1, w.Item1) + ShiftMix(y) * K1 + z,
                HashLen16(v.Item2, w.Item2) + x);
        }
    }

    static ulong Fetch64(ReadOnlySpan<byte> s, int i) =>
        BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(i, 8));

    static ulong Fetch32(ReadOnlySpan<byte> s, int i) =>
        BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(i, 4));

    /// <summary>Rotate right; a zero shift passes the value through (as the reference does).</summary>
    static ulong Rot(ulong v, int shift) => shift == 0 ? v : (v >> shift) | (v << (64 - shift));

    static ulong ShiftMix(ulong v) => v ^ (v >> 47);

    static ulong HashLen16(ulong u, ulong v) {
        unchecked {
            ulong a = (u ^ v) * KMul;
            a ^= a >> 47;
            ulong b = (v ^ a) * KMul;
            b ^= b >> 47;
            return b * KMul;
        }
    }

    static ulong HashLen0To16(ReadOnlySpan<byte> s) {
        unchecked {
            int len = s.Length;
            if (len > 8) {
                ulong a = Fetch64(s, 0);
                ulong b = Fetch64(s, len - 8);
                return HashLen16(a, Rot(b + (ulong)len, len)) ^ b;
            }
            if (len >= 4) {
                ulong a = Fetch32(s, 0);
                return HashLen16((ulong)len + (a << 3), Fetch32(s, len - 4));
            }
            if (len > 0) {
                ulong a = s[0];
                ulong b = s[len >> 1];
                ulong c = s[len - 1];
                ulong y = a + (b << 8);
                ulong z = (ulong)len + (c << 2);
                return ShiftMix(y * K2 ^ z * K3) * K2;
            }
            return K2;
        }
    }

    static ulong HashLen17To32(ReadOnlySpan<byte> s) {
        unchecked {
            int len = s.Length;
            ulong a = Fetch64(s, 0) * K1;
            ulong b = Fetch64(s, 8);
            ulong c = Fetch64(s, len - 8) * K2;
            ulong d = Fetch64(s, len - 16) * K0;
            return HashLen16(
                Rot(a - b, 43) + Rot(c, 30) + d,
                a + Rot(b ^ K3, 20) - c + (ulong)len);
        }
    }

    static (ulong, ulong) WeakHashRaw(ulong w, ulong x, ulong y, ulong z, ulong a, ulong b) {
        unchecked {
            a += w;
            b = Rot(b + a + z, 21);
            ulong c = a;
            a += x;
            a += y;
            b += Rot(a, 44);
            return (a + z, b + c);
        }
    }

    static (ulong, ulong) WeakHash(ReadOnlySpan<byte> s, int off, ulong a, ulong b) =>
        WeakHashRaw(Fetch64(s, off), Fetch64(s, off + 8), Fetch64(s, off + 16), Fetch64(s, off + 24), a, b);

    static ulong HashLen33To64(ReadOnlySpan<byte> s) {
        unchecked {
            int len = s.Length;
            ulong z = Fetch64(s, 24);
            ulong a = Fetch64(s, 0) + ((ulong)len + Fetch64(s, len - 16)) * K0;
            ulong b = Rot(a + z, 52);
            ulong c = Rot(a, 37);
            a += Fetch64(s, 8);
            c += Rot(a, 7);
            a += Fetch64(s, 16);
            ulong vf = a + z;
            ulong vs = b + Rot(a, 31) + c;

            a = Fetch64(s, 16) + Fetch64(s, len - 32);
            z = Fetch64(s, len - 8);
            b = Rot(a + z, 52);
            c = Rot(a, 37);
            a += Fetch64(s, len - 24);
            c += Rot(a, 7);
            a += Fetch64(s, len - 16);
            ulong wf = a + z;
            ulong ws = b + Rot(a, 31) + c;

            ulong r = ShiftMix((vf + ws) * K2 + (wf + vs) * K0);
            return ShiftMix(r * K0 + vs) * K2;
        }
    }
}
