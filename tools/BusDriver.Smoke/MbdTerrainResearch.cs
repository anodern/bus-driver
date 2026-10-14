using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.terrain;

namespace BusDriver.Smoke;

static class MbdTerrainResearch {
    public static void Run(MbdFile mbd) {
        int roads = 0;
        int transAny = 0;
        int noiseAny = 0;
        int heightNonZero = 0;
        int terrQuadMismatch = 0;

        int terrainOnlyNoMesh = 0;
        int terrainOnlyRoads = 0;
        int terrQuadZeroBoth = 0;
        int terrQuadZeroLeft = 0;
        for (uint i = 0; i < mbd.originCount; i++) {
            if (mbd.origins[i] is not MbdFile.Road road) {
                continue;
            }

            roads++;
            if (GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.Terrain)) {
                terrainOnlyRoads++;
                if (road.dataRight.terrQuad == 0 && road.dataRight.railNum == 0xFFFF) {
                    terrainOnlyNoMesh++;
                }
            }

            if (road.dataLeft.terrQuad == 0 && road.dataRight.terrQuad == 0) {
                terrQuadZeroBoth++;
            }

            if (road.dataLeft.terrQuad == 0) {
                terrQuadZeroLeft++;
            }

            if (HasTrans(road.flag)) {
                transAny++;
            }

            if (HasNoise(road.flag)) {
                noiseAny++;
            }

            if (road.dataLeft.height != 0 || road.dataRight.height != 0) {
                heightNonZero++;
            }

            int rowsL = TerrainRowLayout.ResolveRowCount(road.dataLeft.terrQuad);
            if (rowsL != road.dataLeft.terrQuad && road.dataLeft.terrQuad > 0) {
                terrQuadMismatch++;
            }
        }

        Console.WriteLine($"MbdTerrainResearch: roads={roads} transFlags={transAny} noiseFlags={noiseAny} " +
                          $"heightOffset={heightNonZero} terrQuadSizeMismatch={terrQuadMismatch} " +
                          $"terrQuad0Both={terrQuadZeroBoth} terrQuad0Left={terrQuadZeroLeft} " +
                          $"terrainOnly={terrainOnlyRoads} terrainOnlyEmpty={terrainOnlyNoMesh}");

        int prefabRowExplosion = 0;
        for (uint i = 0; i < mbd.originCount; i++) {
            if (mbd.origins[i] is not MbdFile.Prefab prefab) {
                continue;
            }

            foreach (var t in prefab.terrain) {
                if (t.terrQuad > 64) {
                    prefabRowExplosion++;
                }
            }
        }

        Console.WriteLine($"PrefabTerrain: rowCount>64={prefabRowExplosion}");
    }

    static bool HasTrans(uint flag) =>
        GameFlags.GetFlag(flag, (uint)MbdFile.Road.Flag.LeftTrans4)
        || GameFlags.GetFlag(flag, (uint)MbdFile.Road.Flag.LeftTrans8)
        || GameFlags.GetFlag(flag, (uint)MbdFile.Road.Flag.RightTrans4)
        || GameFlags.GetFlag(flag, (uint)MbdFile.Road.Flag.RightTrans8);

    static bool HasNoise(uint flag) =>
        GameFlags.GetFlag(flag, (uint)MbdFile.Road.Flag.LeftNoise00)
        || GameFlags.GetFlag(flag, (uint)MbdFile.Road.Flag.LeftNoise50)
        || GameFlags.GetFlag(flag, (uint)MbdFile.Road.Flag.RightNoise00)
        || GameFlags.GetFlag(flag, (uint)MbdFile.Road.Flag.RightNoise50);
}
