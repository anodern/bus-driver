using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver.Core.terrain;

/// <summary>Find adjacent road terrain data at segment endpoints for profile blending.</summary>
public static class RoadTerrainAdjacency {
    public const uint InvalidOrigin = uint.MaxValue;

    public readonly struct SideTerrain {
        public MbdFile.RoadData Data { get; init; }
        public uint OriginIndex { get; init; }
        public bool IsValid => OriginIndex != InvalidOrigin;
    }

    static SideTerrain Invalid => new() { OriginIndex = InvalidOrigin };

    public static SideTerrain GetBackwardSide(MbdFile mbd, MbdFile.Road road, bool isLeft) {
        if (road.startIndex >= mbd.nodes.Length) {
            return Invalid;
        }

        uint mapNodeIndex = road.startIndex;
        uint candidate = mbd.nodes[mapNodeIndex].backOrigin;
        var other = GetRoad(mbd, candidate);
        if (other != null && ConnectsAtStart(mbd, other, road)) {
            var data = PickMatchingSide(mbd, road, isLeft, other, otherEndsAtSharedNode: true);
            if (GameFlags.GetFlag(other.flag, (uint)MbdFile.Road.Flag.Terrain)
                && ReferenceEquals(data, other.dataLeft)) {
                return Invalid;
            }

            return new SideTerrain {
                Data = data,
                OriginIndex = candidate,
            };
        }

        return Invalid;
    }

    public static SideTerrain GetForwardSide(MbdFile mbd, MbdFile.Road road, bool isLeft) {
        if (road.endIndex >= mbd.nodes.Length) {
            return Invalid;
        }

        uint candidate = mbd.nodes[road.endIndex].thisOrigin;
        var other = GetRoad(mbd, candidate);
        if (other == null || !ConnectsAtEnd(mbd, road, other)) {
            return Invalid;
        }

        return new SideTerrain {
            Data = PickMatchingSide(mbd, road, isLeft, other, otherEndsAtSharedNode: false),
            OriginIndex = candidate,
        };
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

    public static bool IsLeftSide(MbdFile.Road road, MbdFile.RoadData data) =>
        ReferenceEquals(road.dataLeft, data);

    /// <summary>Picks the road side facing a prefab edge direction at a shared map node.</summary>
    public static MbdFile.RoadData PickRoadSideAtNode(
        MbdFile mbd,
        MbdFile.Road road,
        uint mapNodeIndex,
        Vec3 prefabEdgeDir) {
        if (mapNodeIndex >= mbd.nodes.Length) {
            return road.dataRight.terrQuad >= road.dataLeft.terrQuad ? road.dataRight : road.dataLeft;
        }

        Vec3 roadDir = road.startIndex == mapNodeIndex
            ? mbd.nodes[mapNodeIndex].direction
            : NegateFlat(mbd.nodes[mapNodeIndex].direction);
        Vec3 roadRight = FlatRight(roadDir);
        Vec3 prefabOut = FlatRight(prefabEdgeDir);
        if (roadRight.x == 0f && roadRight.z == 0f) {
            return road.dataRight.terrQuad >= road.dataLeft.terrQuad ? road.dataRight : road.dataLeft;
        }

        float alignment = roadRight.x * prefabOut.x + roadRight.z * prefabOut.z;
        return alignment >= 0f ? road.dataRight : road.dataLeft;
    }

    static MbdFile.RoadData PickMatchingSide(
        MbdFile mbd,
        MbdFile.Road current,
        bool currentIsLeft,
        MbdFile.Road other,
        bool otherEndsAtSharedNode) {
        uint sharedNode = otherEndsAtSharedNode ? current.startIndex : current.endIndex;
        if (sharedNode >= mbd.nodes.Length) {
            return currentIsLeft ? other.dataLeft : other.dataRight;
        }

        Vec3 currentDir = otherEndsAtSharedNode
            ? mbd.nodes[current.startIndex].direction
            : mbd.nodes[current.endIndex].direction;
        Vec3 otherDir = otherEndsAtSharedNode
            ? mbd.nodes[other.endIndex].direction
            : mbd.nodes[other.startIndex].direction;

        bool sameTravel = DotFlat(currentDir, otherDir) > 0f;
        bool otherIsLeft = currentIsLeft == sameTravel;
        return otherIsLeft ? other.dataLeft : other.dataRight;
    }

    static float DotFlat(Vec3 a, Vec3 b) {
        return a.x * b.x + a.z * b.z;
    }

    static Vec3 NegateFlat(Vec3 v) => new(-v.x, -v.y, -v.z);

    static Vec3 FlatRight(Vec3 forward) {
        float x = forward.x;
        float z = forward.z;
        float lenSq = x * x + z * z;
        if (lenSq < 1e-8f) {
            return new Vec3(1f, 0f, 0f);
        }

        float inv = 1f / MathF.Sqrt(lenSq);
        x *= inv;
        z *= inv;
        return new Vec3(-z, 0f, x);
    }

    static MbdFile.Road? GetRoad(MbdFile mbd, uint originIndex) {
        if (originIndex >= mbd.originCount) {
            return null;
        }

        return mbd.origins[originIndex] as MbdFile.Road;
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
