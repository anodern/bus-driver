using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.terrain;

namespace BusDriver.Smoke;

/// <summary>Validates terrain strip index math matches vertex layout (no Godot).</summary>
static class RoadTerrainIndexProbe {
    public static int Run(MbdFile mbd) {
        int failures = 0;
        int checkedRoads = 0;

        for (uint i = 0; i < mbd.originCount; i++) {
            if (mbd.origins[i] is not MbdFile.Road road) {
                continue;
            }

            if (GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.Terrain)) {
                continue;
            }

            int quadL = TerrainRowLayout.ResolveRowCount(road.dataLeft.terrQuad);
            int quadR = TerrainRowLayout.ResolveRowCount(road.dataRight.terrQuad);
            if (quadL == 0 && quadR == 0) {
                continue;
            }

            uint segmentNum = GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.HalfRoadStep)
                ? (uint)Math.Max((int)(road.tangent / 5f), 1)
                : (uint)Math.Max((int)(road.tangent / 15f), 1);

            checkedRoads++;
            failures += ValidateSide(mbd, road, i, quadL, (int)segmentNum, isLeft: true);
            failures += ValidateSide(mbd, road, i, quadR, (int)segmentNum, isLeft: false);
        }

        Console.WriteLine($"RoadTerrainIndexProbe: roads={checkedRoads} indexFailures={failures}");
        return failures;
    }

    static int ValidateSide(MbdFile mbd, MbdFile.Road road, uint originIndex, int rowCount, int segmentNum, bool isLeft) {
        if (rowCount <= 0) {
            return 0;
        }

        int columns = segmentNum + 1;
        // Road terrain columns contain the fixed road-edge vertex, one canonical
        // boundary anchor, and then the sampled terrain rows.
        int meshRowCount = rowCount + 1;
        int vertexCount = columns * (meshRowCount + 1);
        int failures = 0;
        var profile = TerrainDefLoader.GetProfile(isLeft ? road.dataLeft.terrType : road.dataRight.terrType);
        float coef = isLeft ? road.dataLeft.terrCoef : road.dataRight.terrCoef;
        var side = isLeft ? road.dataLeft : road.dataRight;

        for (int index = 1; index <= segmentNum; index++) {
            for (int j = 1; j <= meshRowCount; j++) {
                int terIndex = j + index * (meshRowCount + 1);
                int a = terIndex;
                int b = terIndex - 1;
                int c = terIndex - meshRowCount - 2;
                int d = terIndex - meshRowCount - 1;
                if (a >= vertexCount || b >= vertexCount || c < 0 || d < 0) {
                    failures++;
                    if (failures <= 5) {
                        Console.WriteLine(
                            $"  origin={originIndex} side={(isLeft ? "L" : "R")} seg={segmentNum} row={rowCount} " +
                            $"index={index} j={j} vtx={vertexCount} bad=({a},{b},{c},{d})");
                    }
                }
            }
        }

        // Exercise transition path (should not throw)
        try {
            var prev = RoadTerrainAdjacency.GetBackwardSide(mbd, road, isLeft);
            // 列 0..segmentNum 共 segmentNum+1 列；过渡终点列 k = 列数 − 宽度（夹 ≥ 1）。
            int transitionEnd = TerrainTransitionResolver.GetTransitionEndColumn(
                segmentNum + 1,
                TerrainTransitionResolver.GetTransitionColumns(road.flag, isLeft));
            for (int col = 0; col <= segmentNum; col++) {
                float towardCurrent = 1f;
                TerrainProfile? blendProfile = null;
                float blendCoef = coef;
                if (col <= transitionEnd && prev.IsValid) {
                    towardCurrent = TerrainTransitionResolver.GetEndBlendFactor(col, transitionEnd);
                    blendProfile = TerrainDefLoader.GetProfile(prev.Data.terrType);
                    blendCoef = prev.Data.terrCoef;
                }

                _ = TerrainStripSampler.SampleCrossSection(
                    profile,
                    coef,
                    rowCount,
                    TerrainStripSampler.ResolveSideHeightOffset(side),
                    TerrainNoiseSampler.Resolve(road.flag, isLeft),
                    ResolveNoiseFrame(mbd, road, isLeft),
                    blendProfile,
                    blendCoef,
                    towardCurrent);
            }
        } catch (Exception e) {
            failures++;
            Console.WriteLine($"  origin={originIndex} sample threw: {e.Message}");
        }

        return failures;
    }

    /// <summary>
    /// 噪声按顶点世界坐标查表：本探针只需一个真实的世界锚点，
    /// 用路段起点节点位置的 XZ + 世界 X 方向横向即可（仅用于走通采样路径，不校验几何）。
    /// </summary>
    static TerrainCrossSectionFrame ResolveNoiseFrame(MbdFile mbd, MbdFile.Road road, bool isLeft) {
        if (road.startIndex >= mbd.nodes.Length) {
            return TerrainCrossSectionFrame.None;
        }

        var position = mbd.nodes[road.startIndex].position;
        return new TerrainCrossSectionFrame {
            Anchor = position,
            LateralDir = new Vec3(1f, 0f, 0f),
            LateralSign = isLeft ? -1f : 1f,
        };
    }
}
