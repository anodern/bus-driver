using BusDriver.Core.fs;

namespace BusDriver.Core.terrain;

public readonly struct TerrainCrossSectionRow {
    public float LateralDistance { get; init; }
    public float HeightY { get; init; }
}

public static class TerrainStripSampler {
    public static TerrainCrossSectionRow[] SampleCrossSection(
        TerrainProfile profile,
        float terrCoef,
        int rowCount,
        float sideHeightOffsetMeters = 0f,
        TerrainNoiseLevel noise = TerrainNoiseLevel.Percent0,
        int noiseSeed = 0,
        int columnIndex = 0,
        TerrainProfile? blendProfile = null,
        float blendCoef = 0f,
        float blendTowardCurrent = 1f,
        float blendHeightOffsetMeters = 0f,
        int blendTerrQuad = -1,
        int currentTerrQuad = -1) {
        bool inTransition = blendProfile != null && blendTowardCurrent < 1f;
        var rows = new TerrainCrossSectionRow[rowCount];
        for (int j = 0; j < rowCount; j++) {
            int rowOneBased = j + 1;
            var current = TerrainTransitionBlend.SampleProfileRow(
                profile, terrCoef, rowOneBased, sideHeightOffsetMeters);

            float lateral = current.Lateral;
            float height = current.Height;

            if (inTransition) {
                var blend = TerrainTransitionBlend.SampleProfileRow(
                    blendProfile!, blendCoef, rowOneBased, blendHeightOffsetMeters);
                var interpolated = TerrainTransitionBlend.LerpRows(
                    blend, current, blendTowardCurrent);
                lateral = interpolated.Lateral;
                height = interpolated.Height;
            }

            if (!inTransition) {
                height += TerrainNoiseSampler.Sample(noise, noiseSeed, columnIndex, j);
            }

            rows[j] = new TerrainCrossSectionRow {
                LateralDistance = lateral,
                HeightY = height,
            };
        }

        return rows;
    }

    /// <summary>
    /// Bus Driver 2007 road shoulder mesh matches legacy RoadMeshGenerator: profile height × coef only.
    /// RoadData.height is not applied to the terrain strip (field may serve other editor systems).
    /// </summary>
    public static float ResolveSideHeightOffset(MbdFile.RoadData sideData) {
        _ = sideData;
        return 0f;
    }
}
