using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.terrain;
using Godot;

namespace BusDriver.World;

/// <summary>
/// Generates procedural terrain shoulder strips from PDD junction edge polylines.
/// Strip layout matches <see cref="RoadMeshGenerator"/> terrain strips.
/// </summary>
public static class PrefabTerrainMeshBuilder {
    public const string TerrainRootName = "terrain";

    public static void Build(Node3D meshParent, MbdFile mbd, MbdFile.Prefab prefab, PddFile pdd) {
        var existing = meshParent.GetNodeOrNull(TerrainRootName);
        existing?.QueueFree();

        var surfaces = new Dictionary<byte, MeshAccumulator>();
        for (int pddNodeIndex = 0; pddNodeIndex < pdd.node.Length; pddNodeIndex++) {
            int prefabSlot = JunctionTerrainAligner.MapPddNodeToPrefabSlot(prefab, pddNodeIndex);
            if (prefabSlot < 0 || prefabSlot >= prefab.terrain.Length) {
                continue;
            }

            var terrain = prefab.terrain[prefabSlot];
            var edgePoints = pdd.GetNodeTerrainPoints(pddNodeIndex);
            if (edgePoints.Length < 2) {
                continue;
            }

            var junctionBlend = JunctionTerrainAligner.ResolveEndpointBlend(
                mbd, prefab, pdd, pddNodeIndex, edgePoints);
            int rowCount = TerrainStripMeshBuilder.ResolvePrefabRowCount(terrain);
            if (rowCount == 0) {
                continue;
            }

            var edge = ToGodotEdge(edgePoints);
            if (edge.Count < 2) {
                continue;
            }

            if (!surfaces.TryGetValue(terrain.terrMatNum, out var acc)) {
                acc = new MeshAccumulator();
                surfaces[terrain.terrMatNum] = acc;
            }

            var nodeDir = FsVec.ToGodot(pdd.node[pddNodeIndex].dir);
            var profile = TerrainDefLoader.GetProfile(terrain.terrType);

            AppendTerrainStrip(
                acc,
                edge,
                nodeDir,
                rowCount,
                terrain.terCoef,
                terrain.terrQuad,
                profile,
                junctionBlend);
        }

        if (surfaces.Count == 0) {
            return;
        }

        var root = new Node3D { Name = TerrainRootName };
        meshParent.AddChild(root);

        foreach (var pair in surfaces) {
            if (pair.Value is not { VertexCount: >= 4, IndexCount: >= 6 }) {
                continue;
            }

            AddTerrainSurface(root, pair.Value, pair.Key);
        }
    }

    static List<Vector3> ToGodotEdge(ReadOnlySpan<PddFile.TerrainPoint> edgePoints) {
        var samples = new List<Vector3>(edgePoints.Length);
        for (int i = 0; i < edgePoints.Length; i++) {
            samples.Add(FsVec.ToGodot(edgePoints[i].pos));
        }

        return samples;
    }

    static void AppendTerrainStrip(
        MeshAccumulator meshTer,
        IReadOnlyList<Vector3> edge,
        Vector3 nodeDir,
        int rowCount,
        float terCoef,
        int currentTerrQuad,
        TerrainProfile profile,
        JunctionTerrainAligner.EndpointBlend junctionBlend) {
        var nodeRight = ComputeRight(nodeDir);
        Vector3 rightOld = ComputeOutward(edge[1] - edge[0], nodeRight);
        int baseVertex = meshTer.VertexCount;

        for (int i = 0; i < edge.Count; i++) {
            var edgePos = edge[i];
            var fwd = ComputeForward(edge, i);
            var right = ComputeOutward(fwd, nodeRight);
            if (right.LengthSquared() < 1e-6f) {
                right = rightOld;
            }

            var rows = SamplePrefabRows(
                profile, terCoef, currentTerrQuad, rowCount, i, edge.Count - 1, junctionBlend);
            TerrainStripMeshBuilder.AppendCrossSection(meshTer, edgePos, right, lateralPositive: true, rows);

            rightOld = right;
        }

        for (int index = 1; index < edge.Count; index++) {
            TerrainStripMeshBuilder.ConnectStripColumnsMirrored(meshTer, rowCount, index, baseVertex);
        }
    }

    static TerrainCrossSectionRow[] SamplePrefabRows(
        TerrainProfile profile,
        float terCoef,
        int currentTerrQuad,
        int rowCount,
        int columnIndex,
        int totalColumns,
        JunctionTerrainAligner.EndpointBlend junctionBlend) {
        bool hasStart = junctionBlend.StartProfile != null;
        bool hasEnd = junctionBlend.EndProfile != null;
        int maxZone = hasStart && hasEnd ? totalColumns / 2 : totalColumns;
        int startColumns = TerrainTransitionResolver.ClampTransitionColumns(
            junctionBlend.StartTransitionColumns, maxZone);
        int endColumns = TerrainTransitionResolver.ClampTransitionColumns(
            junctionBlend.EndTransitionColumns, maxZone);

        TerrainProfile? blendProfile = null;
        float blendCoef = terCoef;
        float blendHeightOffset = 0f;
        int blendTerrQuad = 0;
        float towardCurrent = 1f;

        // Endpoints must match their roads even when the PDD edge has too few columns
        // to fit a normal transition zone.
        if (hasStart && columnIndex == 0) {
            blendProfile = junctionBlend.StartProfile;
            blendCoef = junctionBlend.StartCoef;
            blendHeightOffset = junctionBlend.StartHeightOffset;
            blendTerrQuad = junctionBlend.StartTerrQuad;
            towardCurrent = 0f;
        } else if (hasEnd && columnIndex == totalColumns) {
            blendProfile = junctionBlend.EndProfile;
            blendCoef = junctionBlend.EndCoef;
            blendHeightOffset = junctionBlend.EndHeightOffset;
            blendTerrQuad = junctionBlend.EndTerrQuad;
            towardCurrent = 0f;
        } else if (hasStart && columnIndex <= startColumns) {
            blendProfile = junctionBlend.StartProfile;
            blendCoef = junctionBlend.StartCoef;
            blendHeightOffset = junctionBlend.StartHeightOffset;
            blendTerrQuad = junctionBlend.StartTerrQuad;
            towardCurrent = TerrainTransitionResolver.GetStartBlendFactor(columnIndex, startColumns);
        } else if (hasEnd && totalColumns - columnIndex <= endColumns) {
            int remaining = totalColumns - columnIndex;
            blendProfile = junctionBlend.EndProfile;
            blendCoef = junctionBlend.EndCoef;
            blendHeightOffset = junctionBlend.EndHeightOffset;
            blendTerrQuad = junctionBlend.EndTerrQuad;
            towardCurrent = endColumns > 0 ? remaining / (float)endColumns : 0f;
        }

        var rows = TerrainStripSampler.SampleCrossSection(
            profile,
            terCoef,
            rowCount,
            sideHeightOffsetMeters: 0f,
            TerrainNoiseLevel.Percent0,
            noiseSeed: 0,
            columnIndex,
            blendProfile,
            blendCoef,
            towardCurrent,
            blendHeightOffset,
            blendTerrQuad,
            currentTerrQuad);

        // A connected road with no terrain rows terminates at the PDD boundary.
        // Collapse the prefab rows only for that explicit zero-row endpoint and
        // unfold them through its transition zone. Non-zero row-count differences
        // keep the prefab's own topology and are allowed to overlap.
        bool collapseFromStart = hasStart && junctionBlend.StartTerrQuad == 0
            && columnIndex <= startColumns;
        bool collapseFromEnd = hasEnd && junctionBlend.EndTerrQuad == 0
            && totalColumns - columnIndex <= endColumns;
        float topologyWeight = 1f;
        if (collapseFromStart) {
            topologyWeight = Math.Min(topologyWeight, towardCurrent);
        }
        if (collapseFromEnd) {
            int remaining = totalColumns - columnIndex;
            float fromEnd = endColumns > 0 ? remaining / (float)endColumns : 0f;
            topologyWeight = Math.Min(topologyWeight, fromEnd);
        }

        if (topologyWeight < 1f) {
            for (int row = 0; row < rows.Length; row++) {
                rows[row] = new TerrainCrossSectionRow {
                    LateralDistance = rows[row].LateralDistance * topologyWeight,
                    HeightY = rows[row].HeightY * topologyWeight,
                };
            }
        }

        return rows;
    }

    static Vector3 ComputeForward(IReadOnlyList<Vector3> edge, int index) {
        if (edge.Count < 2) {
            return Vector3.Forward;
        }

        if (index == 0) {
            return edge[1] - edge[0];
        }

        if (index == edge.Count - 1) {
            return edge[index] - edge[index - 1];
        }

        return edge[index + 1] - edge[index - 1];
    }

    static Vector3 ComputeOutward(Vector3 forward, Vector3 nodeRight) {
        if (forward.LengthSquared() < 1e-8f) {
            return nodeRight;
        }

        var flat = new Vector3(forward.X, 0f, forward.Z);
        if (flat.LengthSquared() < 1e-8f) {
            return nodeRight;
        }

        flat = flat.Normalized();
        var right = new Vector3(-flat.Z, 0f, flat.X);
        return right.Dot(nodeRight) >= 0f ? right : -right;
    }

    static Vector3 ComputeRight(Vector3 dir) {
        var flat = new Vector3(dir.X, 0f, dir.Z);
        if (flat.LengthSquared() < 1e-8f) {
            return Vector3.Right;
        }

        flat = flat.Normalized();
        return new Vector3(-flat.Z, 0f, flat.X);
    }

    static void AddTerrainSurface(Node3D root, MeshAccumulator acc, byte matNum) {
        var mesh = acc.BuildArrayMesh();
        var body = new StaticBody3D {
            Name = $"terrain_{matNum}",
            CollisionLayer = WorldPhysicsLayers.Terrain,
            CollisionMask = 0,
        };
        var shape = RoadCollisionBuilder.CreateConcaveShape(mesh);
        if (shape != null) {
            body.AddChild(new CollisionShape3D { Shape = shape });
        }

        var meshInstance = new MeshInstance3D {
            Mesh = mesh,
            GIMode = GeometryInstance3D.GIModeEnum.Static,
        };

        var matPath = TerrainDefLoader.GetMaterialPath(matNum);
        if (!string.IsNullOrEmpty(matPath)) {
            try {
                meshInstance.MaterialOverride = MatMaterialFactory.Create(Cache.LoadMat(matPath));
            } catch (Exception e) {
                CoreLog.Warn($"Prefab terrain material failed mat={matNum}: {e.Message}");
            }
        }

        body.AddChild(meshInstance);
        root.AddChild(body);
    }
}
