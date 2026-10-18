using System;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.terrain;

namespace BusDriver.Smoke;

/// <summary>
/// Read-only audit probe for road/terrain loading rules: curve length vs stored tangent,
/// segment-count formula, and per-side terrain data distribution.
/// </summary>
static class TerrainLoadingAuditProbe {
    public static int Run(MbdFile mbd) {
        int roads = 0;
        int lengthMatches = 0;
        float maxAbsDiff = 0f;
        string? worst = null;
        int nDiff = 0;
        int nZero = 0;
        int nZeroCurrent = 0;
        int maxNDiff = 0;
        var examples = new System.Collections.Generic.List<string>();

        int terrainOnlyRoads = 0;
        int terrainOnlyLeftRows = 0;
        int terrainOnlyRightRows = 0;
        int terrainOnlyBothZero = 0;
        int roadLeftZero = 0;
        int roadRightZero = 0;

        for (uint i = 0; i < mbd.originCount; i++) {
            if (mbd.origins[i] is not MbdFile.Road road) {
                continue;
            }

            roads++;
            float length = FixedPointLength(mbd, road);
            float diff = MathF.Abs(length - road.tangent);
            if (diff <= 0.02f) {
                lengthMatches++;
            } else if (diff > maxAbsDiff) {
                maxAbsDiff = diff;
                worst = $"origin={i} tangent={road.tangent:F4} computed={length:F4}";
            }

            int nOrig = OriginalSegmentCount(road.tangent, road.flag);
            int nCur = CurrentSegmentCount(road.tangent, road.flag);
            int d = nOrig - nCur;
            if (d != 0) {
                nDiff++;
                if (Math.Abs(d) > maxNDiff) {
                    maxNDiff = Math.Abs(d);
                }
                if (examples.Count < 12) {
                    examples.Add($"origin={i} tangent={road.tangent:F3} halfStep={HasHalfStep(road.flag)} " +
                                 $"N_orig={nOrig} N_cur={nCur}");
                }
            }
            if (nOrig == 0) {
                nZero++;
            }
            if (nCur == 0) {
                nZeroCurrent++;
            }

            bool terrainOnly = GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.Terrain);
            if (terrainOnly) {
                terrainOnlyRoads++;
                if (road.dataLeft.terrQuad > 0) {
                    terrainOnlyLeftRows++;
                }
                if (road.dataRight.terrQuad > 0) {
                    terrainOnlyRightRows++;
                }
                if (road.dataLeft.terrQuad == 0 && road.dataRight.terrQuad == 0) {
                    terrainOnlyBothZero++;
                }
            } else {
                if (road.dataLeft.terrQuad == 0) {
                    roadLeftZero++;
                }
                if (road.dataRight.terrQuad == 0) {
                    roadRightZero++;
                }
            }
        }

        Console.WriteLine($"TerrainLoadingAudit: roads={roads} tangentIsCurveLength={lengthMatches}/{roads} " +
                          $"maxDiff={maxAbsDiff:F4}" + (worst == null ? "" : $" worst[{worst}]"));
        Console.WriteLine($"TerrainLoadingAudit: segmentCountMismatch={nDiff} maxDiff={maxNDiff} " +
                          $"origN0={nZero} currentN0={nZeroCurrent}");
        foreach (var e in examples) {
            Console.WriteLine($"  {e}");
        }

        Console.WriteLine($"TerrainLoadingAudit: terrainOnly={terrainOnlyRoads} leftRows>0={terrainOnlyLeftRows} " +
                          $"rightRows>0={terrainOnlyRightRows} bothZero={terrainOnlyBothZero}");

        int prefabCount = 0;
        int prefabSlots = 0;
        int prefabSlotsWithRows = 0;
        int prefabSlotsLeftRightDiff = 0;
        int prefabTerrainRowsOver64 = 0;
        for (uint i = 0; i < mbd.originCount; i++) {
            if (mbd.origins[i] is not MbdFile.Prefab prefab) {
                continue;
            }

            prefabCount++;
            int withRows = 0;
            foreach (var t in prefab.terrain) {
                prefabSlots++;
                if (t.terrQuad > 0) {
                    prefabSlotsWithRows++;
                    withRows++;
                }
                if (t.terrQuad > 64) {
                    prefabTerrainRowsOver64++;
                }
            }
            if (withRows > 0 && withRows < prefab.terrain.Length) {
                prefabSlotsLeftRightDiff++;
            }
        }

        Console.WriteLine($"TerrainLoadingAudit: prefabs={prefabCount} slots={prefabSlots} " +
                          $"slotsWithRows={prefabSlotsWithRows} mixedSlots={prefabSlotsLeftRightDiff} " +
                          $"rowsOver64={prefabTerrainRowsOver64}");

        int forwardPrefab = 0;
        int backwardPrefab = 0;
        var prefabExamples = new System.Collections.Generic.List<string>();
        for (uint i = 0; i < mbd.originCount; i++) {
            if (mbd.origins[i] is not MbdFile.Road road) {
                continue;
            }

            foreach (bool isLeft in new[] { true, false }) {
                var fwd = RoadTerrainAdjacency.GetForwardSide(mbd, road, isLeft);
                if (fwd.IsPrefab) {
                    forwardPrefab++;
                    if (prefabExamples.Count < 8) {
                        prefabExamples.Add($"fwd origin={i} side={(isLeft ? "L" : "R")} prefab={fwd.OriginIndex} " +
                                           $"coef={fwd.Coef:F3} rows={fwd.RowCount} type={fwd.Profile.name}");
                    }
                }
                var back = RoadTerrainAdjacency.GetBackwardSide(mbd, road, isLeft);
                if (back.IsPrefab) {
                    backwardPrefab++;
                }
            }
        }

        Console.WriteLine($"TerrainLoadingAudit: prefabNeighbors forwardSides={forwardPrefab} " +
                          $"backwardSides={backwardPrefab}");
        foreach (var e in prefabExamples) {
            Console.WriteLine($"  {e}");
        }

        // 极端剖面跳变：前向/后向 Prefab 邻居与道路自身剖面的第一行高度差。
        var jumps = new System.Collections.Generic.List<(float Delta, uint Origin, bool IsLeft, string Dir)>();
        for (uint i = 0; i < mbd.originCount; i++) {
            if (mbd.origins[i] is not MbdFile.Road road) {
                continue;
            }

            foreach (bool isLeft in new[] { true, false }) {
                var side = isLeft ? road.dataLeft : road.dataRight;
                if (side.terrQuad == 0) {
                    continue;
                }

                var ownProfile = TerrainDefLoader.GetProfile(side.terrType);
                float ownH = TerrainRowLayout.GetProfileHeight(ownProfile, 1) * side.terrCoef;
                var fwd = RoadTerrainAdjacency.GetForwardSide(mbd, road, isLeft);
                if (fwd.IsPrefab) {
                    float neighborH = TerrainRowLayout.GetProfileHeight(fwd.Profile, 1) * fwd.Coef;
                    jumps.Add((MathF.Abs(ownH - neighborH), i, isLeft, "fwd"));
                }
                var back = RoadTerrainAdjacency.GetBackwardSide(mbd, road, isLeft);
                if (back.IsPrefab) {
                    float neighborH = TerrainRowLayout.GetProfileHeight(back.Profile, 1) * back.Coef;
                    jumps.Add((MathF.Abs(ownH - neighborH), i, isLeft, "back"));
                }
            }
        }

        jumps.Sort((a, b) => b.Delta.CompareTo(a.Delta));
        int over10 = jumps.Count(j => j.Delta > 10f);
        int over30 = jumps.Count(j => j.Delta > 30f);
        Console.WriteLine($"TerrainLoadingAudit: prefabProfileJump sides={jumps.Count} over10m={over10} over30m={over30}");
        foreach (var j in jumps.GetRange(0, Math.Min(6, jumps.Count))) {
            Console.WriteLine($"  jump={j.Delta:F1}m origin={j.Origin} side={(j.IsLeft ? "L" : "R")} {j.Dir}");
        }
        return 0;
    }

    static bool HasHalfStep(uint flag) =>
        GameFlags.GetFlag(flag, (uint)MbdFile.Road.Flag.HalfRoadStep);

    static bool IsTerrainOnly(uint flag) =>
        GameFlags.GetFlag(flag, (uint)MbdFile.Road.Flag.Terrain);

    static float StepLength(uint flag) {
        if (IsTerrainOnly(flag)) {
            if (GameFlags.GetFlag(flag, (uint)MbdFile.Road.Flag.RightSidewalk02)) {
                return 12f;
            }

            if (GameFlags.GetFlag(flag, (uint)MbdFile.Road.Flag.RightSidewalk12)) {
                return 16f;
            }

            return 4f;
        }

        return HasHalfStep(flag) ? 5f : 15f;
    }

    static int OriginalSegmentCount(float length, uint flag) {
        float step = StepLength(flag);
        float minLength = step * 0.5f;
        return length < minLength ? 0 : (int)MathF.Ceiling(length / step);
    }

    static int CurrentSegmentCount(float tangent, uint flag) {
        float step = StepLength(flag);
        if (tangent < step * 0.5f) {
            return 0;
        }

        return (int)MathF.Ceiling(tangent / step);
    }

    /// <summary>Approximates the original curve length: control handles = length/3, fixed-point.
    /// Returns the stored tangent when it matches within tolerance.</summary>
    static float FixedPointLength(MbdFile mbd, MbdFile.Road road) {
        var p0 = road.startIndex < mbd.nodes.Length ? mbd.nodes[road.startIndex].position : Vec3.Zero;
        var p1 = road.endIndex < mbd.nodes.Length ? mbd.nodes[road.endIndex].position : Vec3.Zero;
        var d0 = road.startIndex < mbd.nodes.Length ? mbd.nodes[road.startIndex].direction : Vec3.Zero;
        var d1 = road.endIndex < mbd.nodes.Length ? mbd.nodes[road.endIndex].direction : Vec3.Zero;
        float length = 3f;
        for (int iteration = 0; iteration < 4; iteration++) {
            float handle = length / 3f;
            var c1 = new Vec3(p0.x + d0.x * handle, p0.y + d0.y * handle, p0.z + d0.z * handle);
            var c2 = new Vec3(p1.x - d1.x * handle, p1.y - d1.y * handle, p1.z - d1.z * handle);
            var prev = Bezier(p0, p1, c1, c2, 0f);
            float total = 0f;
            const int samples = 300;
            for (int k = 1; k <= samples; k++) {
                var q = Bezier(p0, p1, c1, c2, k / (float)samples);
                total += Distance(prev, q);
                prev = q;
            }
            length = total;
        }

        return length;
    }

    static Vec3 Bezier(Vec3 p0, Vec3 p1, Vec3 c1, Vec3 c2, float t) {
        float u = 1f - t;
        float a = u * u * u;
        float b = 3f * t * u * u;
        float c = 3f * t * t * u;
        float d = t * t * t;
        return new Vec3(
            a * p0.x + b * c1.x + c * c2.x + d * p1.x,
            a * p0.y + b * c1.y + c * c2.y + d * p1.y,
            a * p0.z + b * c1.z + c * c2.z + d * p1.z);
    }

    static float Distance(Vec3 a, Vec3 b) {
        float dx = a.x - b.x;
        float dy = a.y - b.y;
        float dz = a.z - b.z;
        return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
    }
}
