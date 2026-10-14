using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.terrain;

namespace BusDriver.Smoke;

/// <summary>Reports prefab nodes where adjacent road terrain coef/type may cause height mismatch.</summary>
static class JunctionHeightValidator {
    const float MaxHeightDelta = 0.5f;

    public static int Run(MbdFile mbd) {
        int issues = 0;
        int prefabs = 0;

        for (uint i = 0; i < mbd.originCount; i++) {
            if (mbd.origins[i] is not MbdFile.Prefab prefab) {
                continue;
            }

            prefabs++;
            for (int n = 0; n < prefab.terrain.Length; n++) {
                if (prefab.terrain[n].terrQuad == 0 || n >= prefab.indexs.Length) {
                    continue;
                }

                uint nodeIdx = prefab.indexs[n];
                if (nodeIdx >= mbd.nodes.Length) {
                    continue;
                }

                var mapNode = mbd.nodes[nodeIdx];
                issues += CheckRoad(mbd, i, n, mapNode.backOrigin, prefab.terrain[n], "back");
                issues += CheckRoad(mbd, i, n, mapNode.thisOrigin, prefab.terrain[n], "fwd");
            }
        }

        Console.WriteLine(
            $"JunctionHeightValidator: prefabs={prefabs} rawProfileMismatches={issues} " +
            $"(aligned by generated endpoint blend; threshold={MaxHeightDelta}m)");
        return issues > 0 ? 1 : 0;
    }

    static int CheckRoad(MbdFile mbd, uint prefabOrigin, int nodeSlot, uint roadOrigin, MbdFile.PrefabTerrain prefabTer, string label) {
        if (roadOrigin >= mbd.originCount || mbd.origins[roadOrigin] is not MbdFile.Road road) {
            return 0;
        }

        var side = road.dataRight.terrQuad >= road.dataLeft.terrQuad ? road.dataRight : road.dataLeft;
        var roadProfile = TerrainDefLoader.GetProfile(side.terrType);
        var prefabProfile = TerrainDefLoader.GetProfile(prefabTer.terrType);

        float roadEdgeH = TerrainRowLayout.GetProfileHeight(roadProfile, 1) * side.terrCoef;
        float prefabEdgeH = TerrainRowLayout.GetProfileHeight(prefabProfile, 1) * prefabTer.terCoef;
        float delta = MathF.Abs(roadEdgeH - prefabEdgeH);

        if (delta <= MaxHeightDelta) {
            return 0;
        }

        Console.WriteLine(
            $"  origin={prefabOrigin} node={nodeSlot} {label} road={roadOrigin} " +
            $"deltaY={delta:F2} roadType={side.terrType} prefabType={prefabTer.terrType}");
        return 1;
    }
}
