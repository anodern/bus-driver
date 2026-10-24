using System;

namespace BusDriver.Core.traffic.simulation;

/// <summary>
/// SplitMix64-based per-entity randomness. Each entity owns a 64-bit state seeded from the world
/// seed plus its serial id, so results are independent of processing order (a hard requirement for
/// the P3 parallel executor matching the sequential run bit-for-bit).
/// </summary>
public static class TrafficRng {
    private const ulong Gamma = 0x9E3779B97F4A7C15UL;

    public static ulong Mix(ulong z) {
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    public static ulong Seed(int worldSeed, int id, int generation) {
        ulong v = (ulong)(uint)worldSeed * Gamma;
        v ^= (ulong)(uint)id << 32;
        v ^= (ulong)(uint)generation * 0xD1B54A32D192ED03UL;
        return Mix(v);
    }

    public static uint NextUInt(ref ulong state) {
        state += Gamma;
        return (uint)(Mix(state) >> 32);
    }

    public static ulong NextULong(ref ulong state) {
        state += Gamma;
        return Mix(state);
    }

    /// <summary>Uniform in [0,1).</summary>
    public static float NextFloat01(ref ulong state) => (NextUInt(ref state) >> 8) * (1f / 16777216f);

    public static float Range(ref ulong state, float lo, float hi) => lo + (hi - lo) * NextFloat01(ref state);

    public static int RangeInt(ref ulong state, int loInclusive, int hiExclusive) {
        if (hiExclusive <= loInclusive) {
            return loInclusive;
        }
        uint span = (uint)(hiExclusive - loInclusive);
        return loInclusive + (int)(NextUInt(ref state) % span);
    }
}
