using BusDriver.Core.fs;

namespace BusDriver.Core.terrain;

/// <summary>Shared cross-section heights at road segment junctions.</summary>
public static class TerrainBoundarySampler {
    /// <summary>
    /// Cross-section at the backward node: 100% previous road profile/coef when a predecessor exists.
    /// The original strip builder also applies noise at this column, using the **predecessor's**
    /// noise scale (column 0 belongs to the previous road's profile).
    /// </summary>
    public static TerrainCrossSectionRow[] SampleBackwardAnchor(
        RoadTerrainAdjacency.SideTerrain prev,
        TerrainProfile currentProfile,
        float currentCoef,
        int rowCount,
        float currentHeightOffset,
        int currentTerrQuad,
        TerrainNoiseLevel noise,
        TerrainCrossSectionFrame noiseFrame) {
        if (!prev.IsValid) {
            return TerrainStripSampler.SampleCrossSection(
                currentProfile,
                currentCoef,
                rowCount,
                currentHeightOffset,
                noise,
                noiseFrame,
                currentTerrQuad: currentTerrQuad);
        }

        return TerrainStripSampler.SampleCrossSection(
            currentProfile,
            currentCoef,
            rowCount,
            currentHeightOffset,
            prev.Noise,
            noiseFrame,
            prev.Profile,
            prev.Coef,
            blendHeightFactor: 0f,
            blendLateralFactor: 0f,
            blendHeightOffsetMeters: 0f,
            prev.RowCount,
            currentTerrQuad);
    }

    /// <summary>
    /// Cross-section at the forward node: 100% current road profile/coef (no forward blend),
    /// plus the current side's noise (the original always applies noise at the last column).
    /// </summary>
    public static TerrainCrossSectionRow[] SampleForwardAnchor(
        TerrainProfile profile,
        float terrCoef,
        int rowCount,
        float heightOffset,
        int currentTerrQuad,
        TerrainNoiseLevel noise,
        TerrainCrossSectionFrame noiseFrame) {
        return TerrainStripSampler.SampleCrossSection(
            profile,
            terrCoef,
            rowCount,
            heightOffset,
            noise,
            noiseFrame,
            currentTerrQuad: currentTerrQuad);
    }
}
