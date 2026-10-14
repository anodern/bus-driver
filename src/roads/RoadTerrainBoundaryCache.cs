using System;
using System.Collections.Generic;
using System.Linq;
using BusDriver.Core.terrain;

namespace BusDriver;

/// <summary>Caches terrain shoulder edge heights at road nodes for cross-segment welding.</summary>
public static class RoadTerrainBoundaryCache {
    readonly struct Key {
        public uint NodeIndex { get; init; }
        public bool IsLeft { get; init; }
    }

    static readonly Dictionary<Key, float[]> HeightsByNode = new();

    public static void Clear() => HeightsByNode.Clear();

    public static void Store(uint nodeIndex, bool isLeft, IReadOnlyList<float> rowHeightsY) {
        HeightsByNode[new Key { NodeIndex = nodeIndex, IsLeft = isLeft }] = rowHeightsY.ToArray();
    }

    public static bool TryGet(uint nodeIndex, bool isLeft, out float[] rowHeightsY) {
        return HeightsByNode.TryGetValue(new Key { NodeIndex = nodeIndex, IsLeft = isLeft }, out rowHeightsY!);
    }

    public static void ApplyWeldedHeights(uint nodeIndex, bool isLeft, TerrainCrossSectionRow[] rows) {
        if (!TryGet(nodeIndex, isLeft, out var cached) || cached.Length == 0 || rows.Length == 0) {
            return;
        }

        int shared = Math.Min(cached.Length, rows.Length);
        for (int i = 0; i < shared; i++) {
            rows[i] = new TerrainCrossSectionRow {
                LateralDistance = rows[i].LateralDistance,
                HeightY = cached[i],
            };
        }

        float outerHeight = cached[shared - 1];
        for (int i = shared; i < rows.Length; i++) {
            rows[i] = new TerrainCrossSectionRow {
                LateralDistance = rows[i].LateralDistance,
                HeightY = outerHeight,
            };
        }
    }
}
