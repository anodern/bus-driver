using System;

namespace BusDriver.Core.world;

/// <summary>
/// Deterministic spatial tint for vegetation sprites. The original computes
/// <c>round(255 * min(1, light * (0.5 + 0.35 * fbm3(round(x) &amp; 0xFF, round(z) &amp; 0xFF))))</c>
/// from a baked 256x256 fbm table; the lightmap term lives outside the engine-free core, so this
/// port keeps the grey-value law and a stable value-noise fbm3 hash of the world position.
/// </summary>
public static class VegetationNoise {
    /// <summary>Grey tint byte (0..255) for a world position. Same position always yields the same value.</summary>
    public static byte Tint(Vec3 worldPosition) {
        float fbm = Fbm3(worldPosition.x, worldPosition.z);
        float value = Math.Clamp(0.5f + 0.35f * fbm, 0f, 1f);
        return (byte)MathF.Round(value * 255f);
    }

    /// <summary>3-octave value noise: n(x,z) + 0.25*n(2x,2z) + 0.0625*n(4x,4z).</summary>
    static float Fbm3(float x, float z) {
        return ValueNoise(x, z)
            + 0.25f * ValueNoise(x * 2f, z * 2f)
            + 0.0625f * ValueNoise(x * 4f, z * 4f);
    }

    /// <summary>Bilinear value noise over a hashed integer lattice, result in [0, 1).</summary>
    static float ValueNoise(float x, float z) {
        float cellX = MathF.Floor(x);
        float cellZ = MathF.Floor(z);
        int x0 = (int)cellX;
        int z0 = (int)cellZ;
        float fx = x - cellX;
        float fz = z - cellZ;

        float v00 = Hash01(x0, z0);
        float v10 = Hash01(x0 + 1, z0);
        float v01 = Hash01(x0, z0 + 1);
        float v11 = Hash01(x0 + 1, z0 + 1);

        float a = v00 + (v10 - v00) * fx;
        float b = v01 + (v11 - v01) * fx;
        return a + (b - a) * fz;
    }

    static float Hash01(int x, int z) {
        unchecked {
            uint h = (uint)x * 0x8DA6B343u ^ (uint)z * 0xD8163841u ^ 0x9E3779B9u;
            h ^= h >> 15;
            h *= 0x2C1B3C6Du;
            h ^= h >> 12;
            h *= 0x297A2D39u;
            h ^= h >> 15;
            return (h & 0xFFFFFFu) * (1f / 16777216f);
        }
    }
}
