using BusDriver.Core.fs;

namespace BusDriver.Core.terrain;

/// <summary>
/// Terrain profile blending shared by road-road and road-prefab cross-sections.
/// Height and lateral distance are blended with independent factors because the
/// original strip builder eases height with smoothstep but moves lateral rows linearly
/// (forward/prefab transitions use smoothstep for both).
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

    public static RowSample LerpRows(
        RowSample from,
        RowSample to,
        float heightFactor,
        float lateralFactor) {
        return new RowSample {
            Lateral = from.Lateral + (to.Lateral - from.Lateral) * lateralFactor,
            Height = LerpHeight(from.Height, to.Height, heightFactor),
        };
    }

    public static float LerpHeight(float fromHeight, float toHeight, float towardTo) {
        return fromHeight + (toHeight - fromHeight) * towardTo;
    }

    public static float LerpCoef(float fromCoef, float toCoef, float towardTo) {
        return fromCoef + (toCoef - fromCoef) * towardTo;
    }
}
