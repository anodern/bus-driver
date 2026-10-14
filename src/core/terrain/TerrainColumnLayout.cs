using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver.Core.terrain;

public enum TerrainRoadResolution {
    Normal,
    HighPoly,
    Superfine,
}

public static class TerrainColumnLayout {
    public static TerrainRoadResolution ResolveResolution(MbdFile.Road road) {
        if (GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.HalfRoadStep)) {
            return TerrainRoadResolution.HighPoly;
        }

        return TerrainRoadResolution.Normal;
    }

    public static int CalculateQuadCols(TerrainRoadResolution resolution, float segmentLength) {
        return resolution switch {
            TerrainRoadResolution.Superfine => Math.Max((int)MathF.Round(segmentLength), 1),
            TerrainRoadResolution.HighPoly => Math.Max((int)MathF.Round(segmentLength / 5f), 1),
            _ => Math.Max((int)MathF.Round(segmentLength / 15f), 1),
        };
    }

    /// <summary>Terrain longitudinal columns; may differ from pavement segment count.</summary>
    public static int CalculateTerrainColumns(MbdFile.Road road) {
        var resolution = ResolveResolution(road);
        return CalculateQuadCols(resolution, road.tangent);
    }
}
