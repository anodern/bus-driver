using System;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.terrain;
using BusDriver.World;
using Godot;

namespace BusDriver;

/// <summary>Shared terrain shoulder strip mesh generation for roads and prefab edges.</summary>
public static class TerrainStripMeshBuilder {
    public static int ResolveRowCount(
        MbdFile mbd,
        MbdFile.Road road,
        bool isLeft,
        MbdFile.RoadData sideData) {
        return RoadTerrainAdjacency.ResolveLinkedRowCount(mbd, road, isLeft, sideData);
    }

    public static int ResolveRowCount(MbdFile.RoadData sideData) {
        return TerrainRowLayout.ResolveRowCount(sideData.terrQuad);
    }

    public static int ResolvePrefabRowCount(MbdFile.PrefabTerrain terrain) {
        return terrain.terrQuad;
    }

    /// <summary>
    /// Moves the road terrain base toward the canonical boundary at connected roads/prefabs.
    /// The delta is expressed in world axes; road roots only translate, so it can be added to
    /// their local mesh positions directly.
    /// </summary>
    public static Vector3 ResolveBoundaryBaseAdjustment(
        MbdFile mbd,
        MbdFile.Road road,
        bool isLeft,
        int columnIndex,
        int segmentColumns) {
        bool hasStart = TryResolveStartBoundary(mbd, road, isLeft, out var startTarget);
        bool hasEnd = TryResolveEndPrefabBoundary(mbd, road, isLeft, out var endTarget);
        if (!hasStart && !hasEnd) {
            return Vector3.Zero;
        }

        int requested = TerrainTransitionResolver.GetTransitionColumns(road.flag, isLeft);
        int maxZone = hasStart && hasEnd ? segmentColumns / 2 : segmentColumns;
        int startColumns = hasStart
            ? TerrainTransitionResolver.ClampTransitionColumns(requested, maxZone)
            : 0;
        int endColumns = hasEnd
            ? TerrainTransitionResolver.ClampTransitionColumns(requested, maxZone)
            : 0;

        Vector3 delta = Vector3.Zero;
        if (hasStart) {
            float weight = columnIndex == 0
                ? 1f
                : startColumns > 0 && columnIndex < startColumns
                    ? 1f - columnIndex / (float)startColumns
                    : 0f;
            if (weight > 0f) {
                var currentStart = FsVec.ToGodot(
                    RoadTerrainBoundaryGeometry.ResolveAnchor(mbd, road, isLeft, atEnd: false));
                delta += (startTarget - currentStart) * weight;
            }
        }

        if (hasEnd) {
            int remaining = segmentColumns - columnIndex;
            float weight = remaining == 0
                ? 1f
                : endColumns > 0 && remaining < endColumns
                    ? 1f - remaining / (float)endColumns
                    : 0f;
            if (weight > 0f) {
                var currentEnd = FsVec.ToGodot(
                    RoadTerrainBoundaryGeometry.ResolveAnchor(mbd, road, isLeft, atEnd: true));
                delta += (endTarget - currentEnd) * weight;
            }
        }

        return delta;
    }

    static bool TryResolveStartBoundary(
        MbdFile mbd,
        MbdFile.Road road,
        bool isLeft,
        out Vector3 target) {
        target = Vector3.Zero;
        if (road.startIndex >= mbd.nodes.Length) {
            return false;
        }

        // Consecutive road/terrain items may intentionally have different inner
        // anchors (road width, sidewalk width, or a terrain-only centerline). The
        // original game lets those surfaces overlap; pulling the current anchor to
        // the previous one creates large triangular fans. Only a prefab supplies an
        // explicit geometric boundary which the road endpoint must follow.
        return TryResolvePrefabBoundaryAnchor(
            mbd, mbd.nodes[road.startIndex].backOrigin, road.startIndex, road, isLeft, out target);
    }

    static bool TryResolveEndPrefabBoundary(
        MbdFile mbd,
        MbdFile.Road road,
        bool isLeft,
        out Vector3 target) {
        target = Vector3.Zero;
        if (road.endIndex >= mbd.nodes.Length) {
            return false;
        }

        return TryResolvePrefabBoundaryAnchor(
            mbd, mbd.nodes[road.endIndex].thisOrigin, road.endIndex, road, isLeft, out target);
    }

    static bool TryResolvePrefabBoundaryAnchor(
        MbdFile mbd,
        uint prefabOriginIndex,
        uint mapNodeIndex,
        MbdFile.Road road,
        bool isLeft,
        out Vector3 target) {
        target = Vector3.Zero;
        if (prefabOriginIndex >= mbd.originCount
            || mbd.origins[prefabOriginIndex] is not MbdFile.Prefab prefab
            || prefab.prefabNum >= Cache.GetPddCount()) {
            return false;
        }

        var pdd = Cache.GetPdd(prefab.prefabNum);
        int count = Math.Min(pdd.node.Length, prefab.indexs.Length);
        if (count <= 0 || prefab.nodeIndex < 0 || prefab.nodeIndex >= pdd.node.Length
            || prefab.indexs.Length == 0 || prefab.indexs[0] >= mbd.nodes.Length) {
            return false;
        }

        int slot = Array.IndexOf(prefab.indexs, mapNodeIndex);
        if (slot < 0 || slot >= count) {
            return false;
        }

        int pddNodeIndex = PositiveModulo(prefab.nodeIndex + slot, count);
        int nextOwner = PositiveModulo(pddNodeIndex + 1, count);
        var candidates = new (Vec3 Point, bool Valid)[2];

        var startNode = pdd.node[pddNodeIndex];
        if (startNode.terrainPointCount > 0
            && startNode.terrainPointIndex >= 0
            && startNode.terrainPointIndex < pdd.terrainPoint.Length) {
            candidates[0] = (pdd.terrainPoint[startNode.terrainPointIndex].pos, true);
        }

        var endOwnerNode = pdd.node[nextOwner];
        int endIndex = endOwnerNode.terrainPointIndex + endOwnerNode.terrainPointCount - 1;
        if (endOwnerNode.terrainPointCount > 0
            && endIndex >= 0 && endIndex < pdd.terrainPoint.Length) {
            candidates[1] = (pdd.terrainPoint[endIndex].pos, true);
        }

        var anchorWorld = FsVec.ToGodot(mbd.nodes[prefab.indexs[0]].position);
        var anchorLocal = FsVec.ToGodot(pdd.node[prefab.nodeIndex].pos);
        var basis = WorldCoordinateFix.UnityPrefabRotationBasis(prefab.rotY, prefab.rotZ);
        var mapNodePos = FsVec.ToGodot(mbd.nodes[mapNodeIndex].position);
        var roadRight = ComputeRight(FsVec.ToGodot(mbd.nodes[mapNodeIndex].direction));
        var currentAnchor = FsVec.ToGodot(
            RoadTerrainBoundaryGeometry.ResolveAnchor(mbd, road, isLeft, road.endIndex == mapNodeIndex));

        bool found = false;
        float bestDistanceSq = float.MaxValue;
        for (int i = 0; i < candidates.Length; i++) {
            if (!candidates[i].Valid) {
                continue;
            }

            var world = anchorWorld + basis * (FsVec.ToGodot(candidates[i].Point) - anchorLocal);
            float lateral = roadRight.Dot(world - mapNodePos);
            bool sideMatches = isLeft ? lateral <= 0f : lateral >= 0f;
            float distanceSq = world.DistanceSquaredTo(currentAnchor);
            if ((!found || distanceSq < bestDistanceSq) && sideMatches) {
                target = world;
                bestDistanceSq = distanceSq;
                found = true;
            }
        }

        if (found) {
            return true;
        }

        for (int i = 0; i < candidates.Length; i++) {
            if (!candidates[i].Valid) {
                continue;
            }

            var world = anchorWorld + basis * (FsVec.ToGodot(candidates[i].Point) - anchorLocal);
            float distanceSq = world.DistanceSquaredTo(currentAnchor);
            if (distanceSq < bestDistanceSq) {
                target = world;
                bestDistanceSq = distanceSq;
                found = true;
            }
        }

        return found;
    }

    static Vector3 ComputeRight(Vector3 forward) {
        var flat = new Vector3(forward.X, 0f, forward.Z);
        return flat.LengthSquared() > 1e-8f
            ? new Vector3(-flat.Z, 0f, flat.X).Normalized()
            : Vector3.Right;
    }

    static int PositiveModulo(int value, int modulus) => (value % modulus + modulus) % modulus;

    public static void AppendCrossSection(
        MeshAccumulator mesh,
        Vector3 edgePos,
        Vector3 right,
        bool lateralPositive,
        TerrainCrossSectionRow[] rows) {
        mesh.Add(edgePos);
        mesh.AddUv(new Vector2(edgePos.X * 0.5f, edgePos.Z * 0.5f));

        float sign = lateralPositive ? 1f : -1f;
        for (int j = 0; j < rows.Length; j++) {
            var row = rows[j];
            var pos = edgePos + sign * row.LateralDistance * right + row.HeightY * Vector3.Up;
            mesh.Add(pos);
            mesh.AddUv(new Vector2(pos.X * 0.5f, pos.Z * 0.5f));
        }
    }

    /// <summary>
    /// Road strips keep an explicit inner connector row. The first vertex remains attached to
    /// the current road/sidewalk edge, while the second vertex follows the canonical shared
    /// boundary. When both anchors coincide this first quad is intentionally degenerate.
    /// </summary>
    public static void AppendRoadCrossSection(
        MeshAccumulator mesh,
        Vector3 roadEdgePos,
        Vector3 boundaryAdjustment,
        Vector3 right,
        bool lateralPositive,
        TerrainCrossSectionRow[] rows) {
        mesh.Add(roadEdgePos);
        mesh.AddUv(new Vector2(roadEdgePos.X * 0.5f, roadEdgePos.Z * 0.5f));

        Vector3 profileAnchor = roadEdgePos + boundaryAdjustment;
        mesh.Add(profileAnchor);
        mesh.AddUv(new Vector2(profileAnchor.X * 0.5f, profileAnchor.Z * 0.5f));

        float sign = lateralPositive ? 1f : -1f;
        for (int j = 0; j < rows.Length; j++) {
            var row = rows[j];
            var pos = profileAnchor + sign * row.LateralDistance * right + row.HeightY * Vector3.Up;
            mesh.Add(pos);
            mesh.AddUv(new Vector2(pos.X * 0.5f, pos.Z * 0.5f));
        }
    }

    public static void ConnectStripColumns(MeshAccumulator mesh, int rowCount, int columnIndex, int baseVertex) {
        if (rowCount <= 0 || columnIndex <= 0) {
            return;
        }

        int vertexCount = mesh.VertexCount;
        for (int j = 1; j <= rowCount; j++) {
            int terIndex = baseVertex + j + columnIndex * (rowCount + 1);
            int a = terIndex;
            int b = terIndex - 1;
            int c = terIndex - rowCount - 2;
            int d = terIndex - rowCount - 1;
            if (!IsValidQuad(vertexCount, a, b, c, d)) {
                continue;
            }

            mesh.AddTriangle(a, b, c);
            mesh.AddTriangle(a, c, d);
        }
    }

    public static void ConnectStripColumnsMirrored(MeshAccumulator mesh, int rowCount, int columnIndex, int baseVertex) {
        if (rowCount <= 0 || columnIndex <= 0) {
            return;
        }

        int vertexCount = mesh.VertexCount;
        for (int j = 1; j <= rowCount; j++) {
            int terIndex = baseVertex + j + columnIndex * (rowCount + 1);
            int a = terIndex;
            int b = terIndex - 1;
            int c = terIndex - rowCount - 2;
            int d = terIndex - rowCount - 1;
            if (!IsValidQuad(vertexCount, a, b, c, d)) {
                continue;
            }

            mesh.AddTriangle(a, c, b);
            mesh.AddTriangle(a, d, c);
        }
    }

    static bool IsValidQuad(int vertexCount, int a, int b, int c, int d) {
        return a >= 0 && b >= 0 && c >= 0 && d >= 0
            && a < vertexCount && b < vertexCount && c < vertexCount && d < vertexCount;
    }

    /// <summary>
    /// 采样一列地形横断面。<paramref name="noiseFrame"/> 是该顶点的世界坐标框架，
    /// 噪声档位由 <c>road.flag</c> 的该侧位决定（原版 §5.2：未置位 1.5f / 50% 0.85f / 00% 0f）。
    /// 反向锚点（列 0）与正向锚点（末列）保持无噪声，路口/相邻路段锚点因此严格重合（既有行为）。
    /// </summary>
    public static TerrainCrossSectionRow[] BuildCrossSection(
        MbdFile mbd,
        MbdFile.Road road,
        uint originIndex,
        bool isLeft,
        int columnIndex,
        int segmentColumns,
        int rowCount,
        TerrainProfile profile,
        float terrCoef,
        MbdFile.RoadData sideData,
        TerrainCrossSectionFrame noiseFrame) {
        var prev = RoadTerrainAdjacency.GetBackwardSide(mbd, road, isLeft);
        // 原版过渡终点列 k = 本段列数 − (16|8|4)，夹到 ≥ 1：
        // 列 0 完全用后向邻段剖面，列 ≥ k 回到本段剖面，中间按 smoothstep 缓动。
        int transitionEnd = TerrainTransitionResolver.GetTransitionEndColumn(
            segmentColumns,
            TerrainTransitionResolver.GetTransitionColumns(road.flag, isLeft));
        float heightOffset = TerrainStripSampler.ResolveSideHeightOffset(sideData);

        if (columnIndex == 0 && prev.IsValid) {
            return TerrainBoundarySampler.SampleBackwardAnchor(
                prev, profile, terrCoef, rowCount, heightOffset, sideData.terrQuad);
        }

        if (columnIndex == segmentColumns) {
            return TerrainBoundarySampler.SampleForwardAnchor(
                profile, terrCoef, rowCount, heightOffset, sideData.terrQuad);
        }

        float towardCurrent = 1f;
        TerrainProfile? blendProfile = null;
        float blendCoef = terrCoef;
        float blendHeightOffset = 0f;

        if (columnIndex <= transitionEnd && prev.IsValid) {
            towardCurrent = TerrainTransitionResolver.GetEndBlendFactor(columnIndex, transitionEnd);
            blendProfile = TerrainDefLoader.GetProfile(prev.Data.terrType);
            blendCoef = prev.Data.terrCoef;
            blendHeightOffset = TerrainStripSampler.ResolveSideHeightOffset(prev.Data);
        }

        return TerrainStripSampler.SampleCrossSection(
            profile,
            terrCoef,
            rowCount,
            heightOffset,
            TerrainNoiseSampler.Resolve(road.flag, isLeft),
            noiseFrame,
            blendProfile,
            blendCoef,
            towardCurrent,
            blendHeightOffset,
            blendTerrQuad: prev.IsValid ? prev.Data.terrQuad : (ushort)0,
            currentTerrQuad: sideData.terrQuad);
    }
}
