using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver.Core.terrain;

public enum TerrainNoiseLevel {
    Percent100 = 100,
    Percent50 = 50,
    Percent0 = 0,
}

public static class TerrainNoiseSampler {
    const float MaxAmplitude = 0.35f;

    public static TerrainNoiseLevel Resolve(uint roadFlag, bool isLeft) {
        bool noise00 = GameFlags.GetFlag(roadFlag, isLeft
            ? (uint)MbdFile.Road.Flag.LeftNoise00
            : (uint)MbdFile.Road.Flag.RightNoise00);
        bool noise50 = GameFlags.GetFlag(roadFlag, isLeft
            ? (uint)MbdFile.Road.Flag.LeftNoise50
            : (uint)MbdFile.Road.Flag.RightNoise50);

        if (noise00) {
            return TerrainNoiseLevel.Percent0;
        }

        if (noise50) {
            return TerrainNoiseLevel.Percent50;
        }

        return TerrainNoiseLevel.Percent100;
    }

    public static float Sample(
        TerrainNoiseLevel level,
        int seed,
        int columnIndex,
        int rowIndex) {
        if (level == TerrainNoiseLevel.Percent0) {
            return 0f;
        }

        float amplitude = level == TerrainNoiseLevel.Percent50 ? 0.5f : 1f;
        float noise = HashToUnit(seed, columnIndex, rowIndex) * 2f - 1f;
        return noise * MaxAmplitude * amplitude;
    }

    static float HashToUnit(int seed, int columnIndex, int rowIndex) {
        uint hash = (uint)seed;
        hash ^= (uint)columnIndex * 0x9E3779B1u;
        hash ^= (uint)rowIndex * 0x85EBCA6Bu;
        hash ^= hash >> 16;
        hash *= 0x7FEB352Du;
        hash ^= hash >> 15;
        hash *= 0x846CA68Bu;
        hash ^= hash >> 16;
        return (hash & 0x00FFFFFFu) / (float)0x01000000u;
    }
}
