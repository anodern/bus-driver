using BusDriver.Core.fs;

namespace BusDriver.Core.terrain;

/// <summary>
/// TruckLib-style terrain transition: each road segment blends from the backward road profile
/// to its own profile over <see cref="TerrainTransitionResolver"/> columns at the segment start only.
/// </summary>
public static class TerrainTransitionBlend {
    public readonly struct RowSample {
        public float Lateral { get; init; }
        public float Height { get; init; }
    }

    public static RowSample SampleProfileRow(
        TerrainProfile profile,
        float terrCoef,
        int rowOneBased,
        float heightOffsetMeters) {
        return new RowSample {
            Lateral = TerrainRowLayout.GetLateralOffset(profile, rowOneBased),
            Height = TerrainRowLayout.GetProfileHeight(profile, rowOneBased) * terrCoef + heightOffsetMeters,
        };
    }

    public static RowSample LerpRows(RowSample from, RowSample to, float towardTo) {
        return new RowSample {
            Lateral = from.Lateral + (to.Lateral - from.Lateral) * towardTo,
            Height = LerpHeight(from.Height, to.Height, towardTo),
        };
    }

    public static float LerpHeight(float fromHeight, float toHeight, float towardTo) {
        return fromHeight + (toHeight - fromHeight) * towardTo;
    }

    public static float LerpCoef(float fromCoef, float toCoef, float towardTo) {
        return fromCoef + (toCoef - fromCoef) * towardTo;
    }
}
