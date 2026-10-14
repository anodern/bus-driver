using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.terrain;
using Godot;

namespace BusDriver.World;

/// <summary>Aligns prefab terrain strip endpoints with adjacent road shoulder heights.</summary>
public static class JunctionTerrainAligner {
    public readonly struct EndpointBlend {
        public TerrainProfile? StartProfile { get; init; }
        public float StartCoef { get; init; }
        public float StartHeightOffset { get; init; }
        public ushort StartTerrQuad { get; init; }
        public int StartTransitionColumns { get; init; }
        public TerrainProfile? EndProfile { get; init; }
        public float EndCoef { get; init; }
        public float EndHeightOffset { get; init; }
        public ushort EndTerrQuad { get; init; }
        public int EndTransitionColumns { get; init; }
    }

    public static EndpointBlend ResolveEndpointBlend(
        MbdFile mbd,
        MbdFile.Prefab prefab,
        PddFile pdd,
        int edgeOwnerPddNode,
        ReadOnlySpan<PddFile.TerrainPoint> edgePoints) {
        if (edgePoints.Length < 2 || pdd.node.Length == 0
            || edgeOwnerPddNode < 0 || edgeOwnerPddNode >= pdd.node.Length) {
            return default;
        }

        // PDD terrain edges are stored clockwise: the owning node is the start,
        // and the preceding node in the cyclic node table is the end.
        int startPddNode = edgeOwnerPddNode;
        int endPddNode = PrefabTerrainNodeMapping.GetTerrainEdgeEndNode(
            edgeOwnerPddNode, pdd.node.Length);

        TryResolveEndpoint(
            mbd, prefab, pdd, startPddNode, edgePoints[0].pos,
            out var startRoad, out var startSide);
        TryResolveEndpoint(
            mbd, prefab, pdd, endPddNode, edgePoints[^1].pos,
            out var endRoad, out var endSide);

        return new EndpointBlend {
            // terrQuad == 0 is still a valid connected road side. The prefab builder
            // uses it to contract its own rows at this explicit PDD endpoint.
            StartProfile = startSide != null ? TerrainDefLoader.GetProfile(startSide.terrType) : null,
            StartCoef = startSide?.terrCoef ?? 0f,
            StartHeightOffset = startSide != null ? TerrainStripSampler.ResolveSideHeightOffset(startSide) : 0f,
            StartTerrQuad = startSide?.terrQuad ?? 0,
            StartTransitionColumns = startRoad != null && startSide != null
                ? TerrainTransitionResolver.GetTransitionColumns(startRoad.flag, ReferenceEquals(startSide, startRoad.dataLeft))
                : 0,
            EndProfile = endSide != null ? TerrainDefLoader.GetProfile(endSide.terrType) : null,
            EndCoef = endSide?.terrCoef ?? 0f,
            EndHeightOffset = endSide != null ? TerrainStripSampler.ResolveSideHeightOffset(endSide) : 0f,
            EndTerrQuad = endSide?.terrQuad ?? 0,
            EndTransitionColumns = endRoad != null && endSide != null
                ? TerrainTransitionResolver.GetTransitionColumns(endRoad.flag, ReferenceEquals(endSide, endRoad.dataLeft))
                : 0,
        };
    }

    public static int MapPddNodeToPrefabSlot(MbdFile.Prefab prefab, int pddNodeIndex) {
        int count = Math.Min(prefab.indexs.Length, prefab.terrain.Length);
        if (count <= 0 || pddNodeIndex < 0) {
            return -1;
        }

        return PrefabTerrainNodeMapping.MapPddNodeToPrefabSlot(
            prefab.nodeIndex, count, pddNodeIndex);
    }

    static bool TryResolveEndpoint(
        MbdFile mbd,
        MbdFile.Prefab prefab,
        PddFile pdd,
        int pddNodeIndex,
        Vec3 edgePoint,
        out MbdFile.Road? road,
        out MbdFile.RoadData? side) {
        road = null;
        side = null;

        int prefabSlot = MapPddNodeToPrefabSlot(prefab, pddNodeIndex);
        if (prefabSlot < 0 || prefabSlot >= prefab.indexs.Length || pddNodeIndex >= pdd.node.Length) {
            return false;
        }

        uint mapNodeIndex = prefab.indexs[prefabSlot];
        if (mapNodeIndex >= mbd.nodes.Length) {
            return false;
        }

        var mapNode = mbd.nodes[mapNodeIndex];
        road = GetRoadAtNode(mbd, mapNode.backOrigin, mapNodeIndex)
            ?? GetRoadAtNode(mbd, mapNode.thisOrigin, mapNodeIndex);
        if (road == null) {
            return false;
        }

        var localOut = FsVec.ToGodot(Subtract(edgePoint, pdd.node[pddNodeIndex].pos));
        var worldOut = WorldCoordinateFix.UnityPrefabRotationBasis(prefab.rotY, prefab.rotZ) * localOut;
        var roadForward = FsVec.ToGodot(mbd.nodes[mapNodeIndex].direction);
        var roadRight = FlatRight(roadForward);
        side = roadRight.Dot(worldOut) >= 0f ? road.dataRight : road.dataLeft;
        return true;
    }

    static MbdFile.Road? GetRoadAtNode(MbdFile mbd, uint originIndex, uint mapNodeIndex) {
        if (originIndex >= mbd.originCount || mbd.origins[originIndex] is not MbdFile.Road road) {
            return null;
        }

        return road.startIndex == mapNodeIndex || road.endIndex == mapNodeIndex ? road : null;
    }

    static Vector3 FlatRight(Vector3 forward) {
        var flat = new Vector3(forward.X, 0f, forward.Z);
        if (flat.LengthSquared() < 1e-8f) {
            return Vector3.Right;
        }

        flat = flat.Normalized();
        return new Vector3(-flat.Z, 0f, flat.X);
    }

    static Vec3 Subtract(Vec3 a, Vec3 b) => new(a.x - b.x, a.y - b.y, a.z - b.z);

}
