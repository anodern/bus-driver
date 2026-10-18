using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver.Core.terrain;

/// <summary>Find adjacent road/prefab terrain data at segment endpoints for profile blending.</summary>
public static class RoadTerrainAdjacency {
    public const uint InvalidOrigin = uint.MaxValue;

    /// <summary>
    /// Resolved neighbor profile for one side. The original strip builder fixes the side pairing by
    /// storage order (right side of the current road belongs to the first RoadData / first prefab
    /// terrain block); it never swaps sides by travel direction.
    /// </summary>
    public readonly struct SideTerrain {
        public TerrainProfile Profile { get; init; }
        public float Coef { get; init; }
        public int RowCount { get; init; }
        /// <summary>噪声倍率：道路邻居用邻居该侧档位；Prefab 邻居用本段档位（原版 prefab 分支不覆盖邻段倍率）。</summary>
        public TerrainNoiseLevel Noise { get; init; }
        public uint OriginIndex { get; init; }
        public bool IsPrefab { get; init; }
        public bool IsValid => OriginIndex != InvalidOrigin;
    }

    static SideTerrain Invalid => new() { OriginIndex = InvalidOrigin };

    public static SideTerrain GetBackwardSide(MbdFile mbd, MbdFile.Road road, bool isLeft) {
        if (road.startIndex >= mbd.nodes.Length) {
            return Invalid;
        }

        uint mapNodeIndex = road.startIndex;
        uint candidate = mbd.nodes[mapNodeIndex].backOrigin;
        if (candidate >= mbd.originCount) {
            return Invalid;
        }

        var origin = mbd.origins[candidate];
        if (origin is MbdFile.Road other && ConnectsAtStart(mbd, other, road)) {
            var side = isLeft ? other.dataLeft : other.dataRight;
            return CreateRoadSide(side, other.flag, isLeft, candidate);
        }

        if (origin is MbdFile.Prefab prefab) {
            return CreatePrefabSide(prefab, mapNodeIndex, isLeft, TerrainNoiseSampler.Resolve(road.flag, isLeft), candidate, forward: false);
        }

        return Invalid;
    }

    public static SideTerrain GetForwardSide(MbdFile mbd, MbdFile.Road road, bool isLeft) {
        if (road.endIndex >= mbd.nodes.Length) {
            return Invalid;
        }

        uint candidate = mbd.nodes[road.endIndex].thisOrigin;
        if (candidate >= mbd.originCount) {
            return Invalid;
        }

        var origin = mbd.origins[candidate];
        if (origin is MbdFile.Road other && ConnectsAtEnd(mbd, road, other)) {
            var side = isLeft ? other.dataLeft : other.dataRight;
            return CreateRoadSide(side, other.flag, isLeft, candidate);
        }

        if (origin is MbdFile.Prefab prefab) {
            return CreatePrefabSide(prefab, road.endIndex, isLeft, TerrainNoiseSampler.Resolve(road.flag, isLeft), candidate, forward: true);
        }

        return Invalid;
    }

    static SideTerrain CreateRoadSide(MbdFile.RoadData data, uint flag, bool isLeft, uint originIndex) {
        return new SideTerrain {
            Profile = TerrainDefLoader.GetProfile(data.terrType),
            Coef = data.terrCoef,
            RowCount = data.terrQuad,
            Noise = TerrainNoiseSampler.Resolve(flag, isLeft),
            OriginIndex = originIndex,
        };
    }

    /// <summary>
    /// Prefab neighbor profile. The prefab terrain block for the map node the road connects to is
    /// selected by the node's index within <c>prefab.indexs</c>; the right side uses the next block
    /// (clockwise PDD edge order), matching the original strip builder's phase+1 rule.
    /// </summary>
    static SideTerrain CreatePrefabSide(
        MbdFile.Prefab prefab,
        uint sharedMapNode,
        bool isLeft,
        TerrainNoiseLevel noise,
        uint originIndex,
        bool forward) {
        if (prefab.terrain.Length == 0 || prefab.indexs.Length == 0) {
            return Invalid;
        }

        int nodeCount = Math.Min(prefab.indexs.Length, prefab.terrain.Length);
        int slot = -1;
        for (int i = 0; i < nodeCount; i++) {
            if (prefab.indexs[i] == sharedMapNode) {
                slot = i;
                break;
            }
        }

        if (slot < 0) {
            return Invalid;
        }

        // 原版 Prefab 地形记录按 Node # 槽位索引：s = (nodeIndex + MBD 子节点下标) mod count。
        // 旧的按 MBD 子节点下标取块，在 nodeIndex ≠ 0 的 Prefab 上会选到错误的边（如 4524 nodeIndex=2），
        // 道路向 Prefab 的剖面过渡因此对不上，表现为路口两侧地形接不上。
        int baseSlot = ((prefab.nodeIndex + slot) % nodeCount + nodeCount) % nodeCount;
        int blockIndex = ResolvePrefabTerrainBlockIndex(baseSlot, nodeCount, isLeft, forward);
        var block = prefab.terrain[blockIndex];
        return new SideTerrain {
            Profile = TerrainDefLoader.GetProfile(block.terrType),
            Coef = block.terCoef,
            RowCount = block.terrQuad,
            Noise = noise,
            OriginIndex = originIndex,
            IsPrefab = true,
        };
    }

    /// <summary>
    /// Prefab 地形块下标：后向（道路起点接 Prefab）左 = 本节点块、右 = 下一节点块；
    /// 前向（道路终点接 Prefab）右 = 本节点块、左 = 下一节点块。下标基于 MBD 文件中的子节点序
    /// （原版内存数组按绝对 PDD 节点序，二者相差 prefab.nodeIndex，取模后相互抵消）。
    /// </summary>
    public static int ResolvePrefabTerrainBlockIndex(int slot, int nodeCount, bool isLeft, bool forward) {
        if (nodeCount <= 0) {
            return 0;
        }

        int index = forward
            ? (isLeft ? slot + 1 : slot)
            : (isLeft ? slot : slot + 1);
        return (index % nodeCount + nodeCount) % nodeCount;
    }

    /// <summary>
    /// Each road owns its serialized cross-section topology. Adjacent roads with different
    /// quad counts intentionally overlap; manufacturing extra rows at the shared node makes
    /// those rows expand from one point and produces large triangle fans.
    /// </summary>
    public static int ResolveLinkedRowCount(MbdFile mbd, MbdFile.Road road, bool isLeft, MbdFile.RoadData sideData) {
        _ = mbd;
        _ = road;
        _ = isLeft;
        return TerrainRowLayout.ResolveRowCount(sideData.terrQuad);
    }

    static bool ConnectsAtStart(MbdFile mbd, MbdFile.Road previous, MbdFile.Road current) {
        if (previous.endIndex == current.startIndex) {
            return true;
        }

        return NodesClose(mbd, previous.endIndex, current.startIndex);
    }

    static bool ConnectsAtEnd(MbdFile mbd, MbdFile.Road current, MbdFile.Road next) {
        if (current.endIndex == next.startIndex) {
            return true;
        }

        return NodesClose(mbd, current.endIndex, next.startIndex);
    }

    static bool NodesClose(MbdFile mbd, uint a, uint b) {
        if (a == b) {
            return true;
        }

        if (a >= mbd.nodes.Length || b >= mbd.nodes.Length) {
            return false;
        }

        var pa = mbd.nodes[a].position;
        var pb = mbd.nodes[b].position;
        float dx = pa.x - pb.x;
        float dy = pa.y - pb.y;
        float dz = pa.z - pb.z;
        return dx * dx + dy * dy + dz * dz < 0.01f;
    }
}

/// <summary>Final world-space base anchor of a road terrain strip, including kerb and sidewalk.</summary>
public static class RoadTerrainBoundaryGeometry {
    const float KerbHorizontalReach = 1f;
    const float KerbHeight = 0.2f;

    public static Vec3 ResolveAnchor(MbdFile mbd, MbdFile.Road road, bool isLeft, bool atEnd) {
        uint nodeIndex = atEnd ? road.endIndex : road.startIndex;
        if (nodeIndex >= mbd.nodes.Length) {
            return Vec3.Zero;
        }

        var node = mbd.nodes[nodeIndex];
        bool terrainOnly = GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.Terrain);
        float distance = 0f;
        float height = 0f;
        if (!terrainOnly) {
            var look = RoadDefLoader.GetLook(road.roadNum);
            distance = look.roadSize + look.roadOffset;
            bool cityRoad = GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.CityRoad);
            if (cityRoad) {
                distance += KerbHorizontalReach + (isLeft ? road.SidewalkWidthL : road.SidewalkWidthR);
                height = KerbHeight;
            } else {
                distance += KerbHorizontalReach;
            }
        }

        Vec3 right = FlatRight(node.direction);
        float sign = isLeft ? -1f : 1f;
        return new Vec3(
            node.position.x + sign * distance * right.x,
            node.position.y + height,
            node.position.z + sign * distance * right.z);
    }

    public static Vec3 ResolveOutward(MbdFile mbd, MbdFile.Road road, bool isLeft, bool atEnd) {
        uint nodeIndex = atEnd ? road.endIndex : road.startIndex;
        if (nodeIndex >= mbd.nodes.Length) {
            return new Vec3(isLeft ? -1f : 1f, 0f, 0f);
        }

        Vec3 right = FlatRight(mbd.nodes[nodeIndex].direction);
        float sign = isLeft ? -1f : 1f;
        return new Vec3(sign * right.x, 0f, sign * right.z);
    }

    static Vec3 FlatRight(Vec3 forward) {
        float len = MathF.Sqrt(forward.x * forward.x + forward.z * forward.z);
        return len > 1e-6f
            ? new Vec3(-forward.z / len, 0f, forward.x / len)
            : new Vec3(1f, 0f, 0f);
    }
}
