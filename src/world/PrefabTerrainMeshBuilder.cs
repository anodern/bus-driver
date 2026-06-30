using System;
using System.Collections.Generic;
using BusDriver;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.World;

/// <summary>
/// Generates procedural terrain shoulder strips from PDD junction edge polylines.
/// Strip layout matches <see cref="RoadMeshGenerator"/> terrainR strips.
/// </summary>
public static class PrefabTerrainMeshBuilder {
    public const string TerrainRootName = "terrain";

    public static void Build(Node3D meshParent, MbdFile mbd, MbdFile.Prefab prefab, PddFile pdd) {
        var existing = meshParent.GetNodeOrNull(TerrainRootName);
        existing?.QueueFree();

        var surfaces = new Dictionary<byte, MeshAccumulator>();
        for (int nodeIndex = 0; nodeIndex < pdd.node.Length; nodeIndex++) {
            if (nodeIndex >= prefab.terrain.Length) {
                continue;
            }

            var terrain = prefab.terrain[nodeIndex];
            if (terrain.terrQuad == 0) {
                continue;
            }

            var edgePoints = pdd.GetNodeTerrainPoints(nodeIndex);
            if (edgePoints.Length < 2) {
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

            var nodeDir = FsVec.ToGodot(pdd.node[nodeIndex].dir);
            AppendTerrainStrip(
                acc,
                edge,
                nodeDir,
                terrain.terrQuad,
                terrain.terCoef,
                TerrainDefLoader.GetProfile(terrain.terrType));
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

    /// <summary>
    /// Mirrors <c>RoadMeshGenerator</c> terrainR: edge row on the PDD polyline, then profile steps along lateral right.
    /// </summary>
    static void AppendTerrainStrip(
        MeshAccumulator meshTer,
        IReadOnlyList<Vector3> edge,
        Vector3 nodeDir,
        byte quadCount,
        float terCoef,
        TerrainProfile profile) {
        if (quadCount == 0) {
            return;
        }

        int baseVertex = meshTer.VertexCount;
        var nodeRight = ComputeRight(nodeDir);
        Vector3 rightOld = ComputeOutward(edge[1] - edge[0], nodeRight);

        for (int i = 0; i < edge.Count; i++) {
            var edgePos = edge[i];
            var fwd = ComputeForward(edge, i);
            var right = ComputeOutward(fwd, nodeRight);
            if (right.LengthSquared() < 1e-6f) {
                right = rightOld;
            }

            meshTer.Add(edgePos);
            meshTer.AddUv(new Vector2(edgePos.X * 0.5f, edgePos.Z * 0.5f));

            float step = 0f;
            for (int j = 1; j <= quadCount; j++) {
                step += profile.step[Math.Min(j - 1, profile.step.Length - 1)];
                float height = j > profile.height.Length
                    ? 0f
                    : profile.height[Math.Min(j, profile.height.Length - 1)];
                var pos = edgePos + step * right + terCoef * height * Vector3.Up;
                meshTer.Add(pos);
                meshTer.AddUv(new Vector2(pos.X * 0.5f, pos.Z * 0.5f));
            }

            rightOld = right;
        }

        for (int index = 1; index < edge.Count; index++) {
            for (int j = 1; j <= quadCount; j++) {
                int terIndex = baseVertex + j + index * (quadCount + 1);
                meshTer.AddTriangle(terIndex, terIndex - quadCount - 2, terIndex - 1);
                meshTer.AddTriangle(terIndex, terIndex - quadCount - 1, terIndex - quadCount - 2);
            }
        }
    }

    static void AddTerrainSurface(Node3D root, MeshAccumulator acc, byte matNum) {
        var mesh = acc.BuildArrayMesh();
        var meshInstance = new MeshInstance3D {
            Name = $"terrain_{matNum}",
            Mesh = mesh,
            GIMode = GeometryInstance3D.GIModeEnum.Static,
        };

        var matPath = TerrainDefLoader.GetMaterialPath(matNum);
        if (!string.IsNullOrEmpty(matPath)) {
            try {
                meshInstance.MaterialOverride = MatMaterialFactory.Create(Cache.LoadMat(matPath));
            } catch (Exception e) {
                CoreLog.Warn($"Prefab terrain material failed path={matPath}: {e.Message}");
            }
        }

        if (meshInstance.MaterialOverride == null) {
            meshInstance.MaterialOverride = new StandardMaterial3D {
                AlbedoColor = new Color(0.5f, 0.5f, 0.5f),
            };
        }

        root.AddChild(meshInstance);
        root.AddChild(RoadCollisionBuilder.CreateStaticBody(mesh, WorldPhysicsLayers.Terrain, $"terrain_{matNum}_col"));
    }

    static Vector3 ComputeForward(IReadOnlyList<Vector3> points, int index) {
        if (points.Count < 2) {
            return Vector3.Forward;
        }

        if (index == 0) {
            var delta = points[1] - points[0];
            return delta.LengthSquared() > 1e-8f ? delta.Normalized() : Vector3.Forward;
        }

        if (index == points.Count - 1) {
            var delta = points[index] - points[index - 1];
            return delta.LengthSquared() > 1e-8f ? delta.Normalized() : Vector3.Forward;
        }

        var prev = points[index] - points[index - 1];
        var next = points[index + 1] - points[index];
        var blended = prev + next;
        return blended.LengthSquared() > 1e-8f ? blended.Normalized() : Vector3.Forward;
    }

    static Vector3 ComputeRight(Vector3 fwd) {
        var flat = new Vector3(fwd.X, 0f, fwd.Z);
        if (flat.LengthSquared() < 1e-8f) {
            return Vector3.Right;
        }

        flat = flat.Normalized();
        return new Vector3(-flat.Z, 0f, flat.X);
    }

    static Vector3 ComputeOutward(Vector3 tangent, Vector3 nodeRight) {
        var outward = ComputeRight(tangent);
        if (outward.Dot(nodeRight) < 0f) {
            outward = -outward;
        }

        return outward;
    }
}
