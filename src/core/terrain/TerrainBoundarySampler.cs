using BusDriver.Core.fs;

namespace BusDriver.Core.terrain;

/// <summary>Shared cross-section heights at road segment junctions.</summary>
public static class TerrainBoundarySampler {
    /// <summary>
    /// Cross-section at the backward node: 100% previous road profile/coef when a predecessor exists.
    /// </summary>
    public static TerrainCrossSectionRow[] SampleBackwardAnchor(
        RoadTerrainAdjacency.SideTerrain prev,
        TerrainProfile currentProfile,
        float currentCoef,
        int rowCount,
        float currentHeightOffset,
        int currentTerrQuad) {
        if (!prev.IsValid) {
            return TerrainStripSampler.SampleCrossSection(
                currentProfile,
                currentCoef,
                rowCount,
                currentHeightOffset,
                currentTerrQuad: currentTerrQuad);
        }

        var prevProfile = TerrainDefLoader.GetProfile(prev.Data.terrType);
        return TerrainStripSampler.SampleCrossSection(
            currentProfile,
            currentCoef,
            rowCount,
            currentHeightOffset,
            TerrainNoiseLevel.Percent0,
            noiseSeed: 0,
            columnIndex: 0,
            prevProfile,
            prev.Data.terrCoef,
            blendTowardCurrent: 0f,
            TerrainStripSampler.ResolveSideHeightOffset(prev.Data),
            prev.Data.terrQuad,
            currentTerrQuad);
    }

    /// <summary>
    /// Cross-section at the forward node: 100% current road profile/coef (no forward blend).
    /// </summary>
    public static TerrainCrossSectionRow[] SampleForwardAnchor(
        TerrainProfile profile,
        float terrCoef,
        int rowCount,
        float heightOffset,
        int currentTerrQuad) {
        return TerrainStripSampler.SampleCrossSection(
            profile,
            terrCoef,
            rowCount,
            heightOffset,
            currentTerrQuad: currentTerrQuad);
    }
}
