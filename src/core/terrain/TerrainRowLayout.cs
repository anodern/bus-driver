using BusDriver.Core.fs;

namespace BusDriver.Core.terrain;

/// <summary>
/// Non-uniform lateral row widths for terrain shoulder strips (TruckLib EdgeTerrain).
/// </summary>
public static class TerrainRowLayout {
    public static readonly int[] RowWidthSequence = [
        1, 1, 1, 2, 6, 6, 10, 10, 10, 20, 40, 50, 50, 50, 100,
    ];

    public const float MaxTerrainSize = 6500f;
    public const float FarRowWidth = 100f;

    public static int GetRowWidthAt(int index) {
        return index < RowWidthSequence.Length
            ? RowWidthSequence[index]
            : RowWidthSequence[^1];
    }

    /// <summary>
    /// Lateral distance for terrain row (1-based). The implicit road-edge vertex uses
    /// profile.height[0], while profile.step[0] advances to the first generated row.
    /// RowWidthSequence is only used when profile.step is absent.
    /// </summary>
    public static float GetLateralOffset(TerrainProfile profile, int rowOneBased) {
        if (rowOneBased <= 0) {
            return 0f;
        }

        if (profile.step.Length > 0) {
            float sum = 0f;
            for (int i = 0; i < rowOneBased; i++) {
                sum += profile.step[Math.Min(i, profile.step.Length - 1)];
            }

            return sum;
        }

        return GetCumulativeOffset(rowOneBased);
    }

    /// <summary>Cumulative lateral distance from RowWidthSequence only (ETS/TruckLib style).</summary>
    public static float GetCumulativeOffset(int rowIndex) {
        if (rowIndex <= 0) {
            return 0f;
        }

        float sum = 0f;
        for (int i = 0; i < rowIndex; i++) {
            sum += GetRowWidthAt(i);
        }

        return sum;
    }

    /// <summary>Row count from terrain size in meters.</summary>
    public static int CalculateQuadRows(float terrainSize) {
        if (terrainSize <= 0f) {
            return 0;
        }

        float clamped = Math.Clamp(terrainSize, 0f, MaxTerrainSize);
        int rowIdx = 0;
        float remainder = clamped;
        while (remainder > 0f) {
            remainder -= GetRowWidthAt(rowIdx);
            rowIdx++;
        }

        return rowIdx;
    }

    /// <summary>Equivalent terrain size for a given row count.</summary>
    public static float InferSizeFromRowCount(int rowCount) {
        if (rowCount <= 0) {
            return 0f;
        }

        return GetCumulativeOffset(rowCount);
    }

    public static float GetProfileHeight(TerrainProfile profile, int rowIndex) {
        if (rowIndex <= 0 || profile.height.Length == 0) {
            return 0f;
        }

        // height[0] belongs to the implicit terrain anchor at the road edge. The
        // first explicit row is one step away and therefore uses height[1].
        if (rowIndex > profile.height.Length) {
            return 0f;
        }

        return profile.height[Math.Min(rowIndex, profile.height.Length - 1)];
    }

    /// <summary>Resolve row count from the serialized terrain quad count.</summary>
    public static int ResolveRowCount(ushort terrQuad) => terrQuad;
}

/// <summary>Maps PDD node order to the cyclic terrain slots stored on an MBD prefab origin.</summary>
public static class PrefabTerrainNodeMapping {
    public static int MapPddNodeToPrefabSlot(int anchorPddNodeIndex, int nodeCount, int pddNodeIndex) {
        if (nodeCount <= 0) {
            return -1;
        }

        int slot = (pddNodeIndex - anchorPddNodeIndex) % nodeCount;
        return slot < 0 ? slot + nodeCount : slot;
    }

    public static int GetTerrainEdgeEndNode(int edgeOwnerPddNodeIndex, int nodeCount) {
        if (nodeCount <= 0) {
            return -1;
        }

        int node = (edgeOwnerPddNodeIndex - 1) % nodeCount;
        return node < 0 ? node + nodeCount : node;
    }
}
