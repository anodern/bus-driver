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

    public static void Build(Node3D meshParent, MbdFile mbd, MbdFile.Prefab prefab, PddFile pdd, Transform3D rootTransform) {
        var existing = meshParent.GetNodeOrNull(TerrainRootName);
        existing?.QueueFree();

        int count = Math.Min(prefab.indexs.Length, prefab.terrain.Length);
        if (count <= 0 || pdd.node.Length < 2) {
            return;
        }

        // 原版：Prefab 地形条带按“循环序号 k=0..count-1”组织，沿边方向 = indexs[k] → indexs[k-1]；
        // **PDD 节点 / terrain 记录 = (prefab.nodeIndex + k) mod nodeCount**（不是 k！）。
        // nodeIndex≠0 的 Prefab 若按 k 取 terrain 会把地形剖面挂到错误的边上（Node #0 缺失）。
        var toWorld = rootTransform * meshParent.Transform;

        var surfaces = new Dictionary<ushort, MeshAccumulator>();
        for (int slot = 0; slot < count; slot++) {
            int pddNodeIndex = PositiveModulo(prefab.nodeIndex + slot, pdd.node.Length);
            if (pddNodeIndex >= prefab.terrain.Length) {
                continue;
            }

            var terrain = prefab.terrain[pddNodeIndex];
            var edgePoints = pdd.GetNodeTerrainPoints(pddNodeIndex);
            if (edgePoints.Length < 2) {
                continue;
            }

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

            var profile = TerrainDefLoader.GetProfile(terrain.terrType);
            if (!TryResolveRowDirections(
                    mbd, prefab, edge, toWorld, slot, count,
                    out var dirA, out var dirB)) {
                continue;
            }

            ResolveEdgeNoiseLevels(mbd, prefab, edge, toWorld, slot, count,
                out var noiseFirst, out var noiseRest);

            AppendTerrainStrip(
                acc,
                edge,
                dirA,
                dirB,
                rowCount,
                terrain.terCoef,
                terrain.terrQuad,
                profile,
                toWorld,
                noiseFirst,
                noiseRest);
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


    static int PositiveModulo(int value, int modulus) {
        int result = value % modulus;
        return result < 0 ? result + modulus : result;
    }

    /// <summary>
    /// 原版行方向不是逐点折线法线，而是两端节点方向的四元数 slerp：
    /// dA = normalize_xz(world(首 PDD 点) − node[indexs[k]]),
    /// dB = normalize_xz(world(末 PDD 点) − node[indexs[k−1]]).
    /// 这里先在世界空间求出 dA/dB，再转回 meshParent 局部空间。
    /// </summary>
    static bool TryResolveRowDirections(
        MbdFile mbd,
        MbdFile.Prefab prefab,
        IReadOnlyList<Vector3> edge,
        Transform3D toWorld,
        int slot,
        int count,
        out Vector3 dirA,
        out Vector3 dirB) {
        dirA = Vector3.Zero;
        dirB = Vector3.Zero;

        int nodeAIndex = (int)prefab.indexs[slot];
        int nodeBIndex = (int)prefab.indexs[(slot - 1 + count) % count];
        if (nodeAIndex >= mbd.nodes.Length || nodeBIndex >= mbd.nodes.Length) {
            return false;
        }

        var nodeA = FsVec.ToGodot(mbd.nodes[nodeAIndex].position);
        var nodeB = FsVec.ToGodot(mbd.nodes[nodeBIndex].position);

        var firstWorld = toWorld * edge[0];
        var lastWorld = toWorld * edge[edge.Count - 1];

        var aWorld = FlattenXz(firstWorld - nodeA);
        var bWorld = FlattenXz(lastWorld - nodeB);
        if (aWorld.LengthSquared() < 1e-8f || bWorld.LengthSquared() < 1e-8f) {
            return false;
        }

        var invBasis = toWorld.Basis.Inverse();
        dirA = FlattenXz(invBasis * aWorld).Normalized();
        dirB = FlattenXz(invBasis * bWorld).Normalized();
        return dirA.LengthSquared() > 0.5f && dirB.LengthSquared() > 0.5f;
    }

    static Vector3 FlattenXz(Vector3 v) => new(v.X, 0f, v.Z);

    static Vector3 SlerpDirection(Vector3 a, Vector3 b, float t) {
        a = FlattenXz(a).Normalized();
        b = FlattenXz(b).Normalized();
        float dot = Mathf.Clamp(a.Dot(b), -1f, 1f);
        if (dot > 0.9995f) {
            return FlattenXz(a.Lerp(b, t)).Normalized();
        }

        if (dot < -0.9995f) {
            // 相反方向：原版四元数 slerp 的路径等价于绕竖直轴旋转 π。
            var axis = Vector3.Up.Cross(a);
            if (axis.LengthSquared() < 1e-8f) {
                axis = Vector3.Right;
            }

            axis = axis.Normalized();
            float angle = Mathf.Pi * t;
            return (a * Mathf.Cos(angle) + axis * Mathf.Sin(angle)).Normalized();
        }

        float theta = Mathf.Acos(dot);
        float sinTheta = Mathf.Sin(theta);
        return ((a * Mathf.Sin((1f - t) * theta) + b * Mathf.Sin(t * theta)) / sinTheta).Normalized();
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
        Vector3 dirA,
        Vector3 dirB,
        int rowCount,
        float terCoef,
        int currentTerrQuad,
        TerrainProfile profile,
        Transform3D toWorld,
        TerrainNoiseLevel noiseFirst,
        TerrainNoiseLevel noiseRest) {
        int baseVertex = meshTer.VertexCount;
        int last = edge.Count - 1;

        for (int i = 0; i < edge.Count; i++) {
            float t = last > 0 ? i / (float)last : 0f;
            var dir = i == 0 ? dirA : i == last ? dirB : SlerpDirection(dirA, dirB, t);
            if (dir.LengthSquared() < 1e-8f) {
                dir = i == 0 ? dirB : dirA;
            }

            var worldAnchor = toWorld * edge[i];
            var worldDir = FlattenXz(toWorld.Basis * dir);
            var noiseFrame = new TerrainCrossSectionFrame {
                Anchor = new Vec3(worldAnchor.X, 0f, worldAnchor.Z),
                LateralDir = new Vec3(worldDir.X, 0f, worldDir.Z),
                LateralSign = 1f,
            };

            var level = i == 0 ? noiseFirst : noiseRest;
            var rows = SamplePrefabRows(profile, terCoef, currentTerrQuad, rowCount, level, noiseFrame);
            TerrainStripMeshBuilder.AppendCrossSection(meshTer, edge[i], dir, lateralPositive: true, rows);
        }

        for (int index = 1; index < edge.Count; index++) {
            TerrainStripMeshBuilder.ConnectStripColumnsMirrored(meshTer, rowCount, index, baseVertex);
        }
    }

    /// <summary>
    /// 原版 Prefab 地形噪声倍率来自该 PDD 边两端节点相邻道路的该侧 flags：
    /// 首行（r=0）用 node[indexs[k]]、其余行用 node[indexs[k-1]]；无相邻道路则 0。
    /// 侧别由「道路行进方向右侧向量」与「指向 Prefab 边中点」的点积决定。
    /// </summary>
    static void ResolveEdgeNoiseLevels(
        MbdFile mbd,
        MbdFile.Prefab prefab,
        IReadOnlyList<Vector3> edge,
        Transform3D toWorld,
        int slot,
        int count,
        out TerrainNoiseLevel first,
        out TerrainNoiseLevel rest) {
        first = TerrainNoiseLevel.Percent0;
        rest = TerrainNoiseLevel.Percent0;
        int nodeAIndex = (int)prefab.indexs[slot];
        int nodeBIndex = (int)prefab.indexs[(slot - 1 + count) % count];
        var edgeMid = toWorld * edge[edge.Count / 2];
        first = ResolveNodeNoiseLevel(mbd, nodeAIndex, edgeMid);
        rest = ResolveNodeNoiseLevel(mbd, nodeBIndex, edgeMid);
    }

    static TerrainNoiseLevel ResolveNodeNoiseLevel(MbdFile mbd, int nodeIndex, Vector3 edgeMidWorld) {
        if (nodeIndex < 0 || nodeIndex >= mbd.nodes.Length) {
            return TerrainNoiseLevel.Percent0;
        }

        var node = mbd.nodes[nodeIndex];
        foreach (uint candidate in new[] { node.thisOrigin, node.backOrigin }) {
            if (candidate >= mbd.originCount || mbd.origins[candidate] is not MbdFile.Road road) {
                continue;
            }

            if (road.startIndex != nodeIndex && road.endIndex != nodeIndex) {
                continue;
            }

            if (road.startIndex >= mbd.nodes.Length || road.endIndex >= mbd.nodes.Length) {
                continue;
            }

            var a = FsVec.ToGodot(mbd.nodes[road.startIndex].position);
            var b = FsVec.ToGodot(mbd.nodes[road.endIndex].position);
            var travel = FlattenXz(b - a);
            if (travel.LengthSquared() < 1e-8f) {
                continue;
            }

            travel = travel.Normalized();
            var right = new Vector3(-travel.Z, 0f, travel.X);
            var nodePos = FsVec.ToGodot(node.position);
            var towardPrefab = FlattenXz(edgeMidWorld - nodePos);
            bool isLeft = towardPrefab.Dot(right) < 0f;
            return TerrainNoiseSampler.Resolve(road.flag, isLeft);
        }

        return TerrainNoiseLevel.Percent0;
    }

    /// <summary>
    /// Prefab 地形条带只使用该 PDD 节点自己的 terrType/terCoef/terrQuad，
    /// 不与相邻道路剖面混合（原版行为；道路一侧由道路前向/后向过渡负责）。
    /// </summary>
    static TerrainCrossSectionRow[] SamplePrefabRows(
        TerrainProfile profile,
        float terCoef,
        int currentTerrQuad,
        int rowCount,
        TerrainNoiseLevel noise,
        TerrainCrossSectionFrame noiseFrame) {
        return TerrainStripSampler.SampleCrossSection(
            profile,
            terCoef,
            rowCount,
            sideHeightOffsetMeters: 0f,
            noise,
            noiseFrame,
            currentTerrQuad: currentTerrQuad);
    }

    static void AddTerrainSurface(Node3D root, MeshAccumulator acc, ushort matNum) {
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
