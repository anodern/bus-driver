using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver.Core.terrain;

public enum TerrainTransitionQuads {
    Quads4 = 4,
    Quads8 = 8,
    Quads16 = 16,
    Quads32 = 32,
}

public static class TerrainTransitionResolver {
    public static int GetTransitionColumns(uint roadFlag, bool isLeft) {
        bool trans4 = GameFlags.GetFlag(roadFlag, isLeft
            ? (uint)MbdFile.Road.Flag.LeftTrans4
            : (uint)MbdFile.Road.Flag.RightTrans4);
        bool trans8 = GameFlags.GetFlag(roadFlag, isLeft
            ? (uint)MbdFile.Road.Flag.LeftTrans8
            : (uint)MbdFile.Road.Flag.RightTrans8);

        if (trans4 && trans8) {
            return (int)TerrainTransitionQuads.Quads32;
        }

        if (trans4) {
            return (int)TerrainTransitionQuads.Quads4;
        }

        if (trans8) {
            return (int)TerrainTransitionQuads.Quads8;
        }

        return (int)TerrainTransitionQuads.Quads16;
    }

    public static int ClampTransitionColumns(int requestedColumns, int availableColumns) {
        if (requestedColumns <= 0 || availableColumns <= 0) {
            return 0;
        }

        return Math.Min(requestedColumns, availableColumns);
    }

    /// <summary>
    /// Blend factor toward the current segment (0 = full backward/previous, 1 = full current).
    /// <paramref name="transitionColumns"/> is the number of longitudinal terrain quads in the blend zone:
    /// columns 0..N inclusive span N quad segments (e.g. 8 quads at 5 m ≈ 40 m with HalfRoadStep).
    /// </summary>
    public static float GetStartBlendFactor(int columnIndex, int transitionColumns) {
        if (transitionColumns <= 0) {
            return 1f;
        }

        if (columnIndex <= 0) {
            return 0f;
        }

        if (columnIndex >= transitionColumns) {
            return 1f;
        }

        return columnIndex / (float)transitionColumns;
    }

    public static bool IsInStartTransition(int columnIndex, int transitionColumns) {
        return transitionColumns > 0 && columnIndex <= transitionColumns;
    }
}
