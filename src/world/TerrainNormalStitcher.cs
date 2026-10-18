using System;
using System.Collections.Generic;
using Godot;

namespace BusDriver.World;

/// <summary>
/// 世界地形由多个独立 MeshInstance（每条道路的左右条带、每个 Prefab 的地形面）组成。
/// 相邻条带在共享节点处顶点世界坐标相同，但法线各自按本网格三角面计算，导致接缝处
/// 高光/反射跳变。这里在一个区块加载完成后，把所有 terrain Mesh 中“世界坐标相同”的
/// 顶点法线取平均并回写，使跨网格的反射连续。
/// </summary>
public static class TerrainNormalStitcher {
    readonly struct SurfaceData {
        public readonly Godot.Collections.Array Arrays;
        public readonly Vector3[] Vertices;
        public readonly Vector3[] Normals;
        public SurfaceData(Godot.Collections.Array arrays, Vector3[] vertices, Vector3[] normals) {
            Arrays = arrays;
            Vertices = vertices;
            Normals = normals;
        }
    }

    sealed class MeshData {
        public MeshInstance3D Instance = null!;
        public ArrayMesh Mesh = null!;
        public readonly List<SurfaceData> Surfaces = [];
    }

    public static void Stitch(Node root) {
        var meshes = new List<MeshData>();
        Collect(root, meshes);
        if (meshes.Count == 0) {
            return;
        }

        var buckets = new Dictionary<(long, long, long), List<(int Mesh, int Surface, int Vertex, Vector3 WorldNormal)>>();
        for (int m = 0; m < meshes.Count; m++) {
            var data = meshes[m];
            var xf = data.Instance.GlobalTransform;
            var normalBasis = xf.Basis.Inverse().Transposed();
            for (int s = 0; s < data.Surfaces.Count; s++) {
                var surface = data.Surfaces[s];
                for (int v = 0; v < surface.Vertices.Length && v < surface.Normals.Length; v++) {
                    var world = xf * surface.Vertices[v];
                    var key = (
                        (long)MathF.Round(world.X * 100f),
                        (long)MathF.Round(world.Y * 100f),
                        (long)MathF.Round(world.Z * 100f));
                    var worldNormal = (normalBasis * surface.Normals[v]).Normalized();
                    if (!buckets.TryGetValue(key, out var list)) {
                        list = [];
                        buckets[key] = list;
                    }

                    list.Add((m, s, v, worldNormal));
                }
            }
        }

        var dirty = new HashSet<int>();
        foreach (var bucket in buckets.Values) {
            if (bucket.Count < 2) {
                continue;
            }

            var sum = Vector3.Zero;
            foreach (var entry in bucket) {
                sum += entry.WorldNormal;
            }

            if (sum.LengthSquared() < 1e-8f) {
                continue;
            }

            var average = sum.Normalized();
            foreach (var entry in bucket) {
                var data = meshes[entry.Mesh];
                var local = (data.Instance.GlobalTransform.Basis.Transposed() * average).Normalized();
                var normals = data.Surfaces[entry.Surface].Normals;
                if (local.Dot(normals[entry.Vertex]) > 0.99999f) {
                    continue;
                }

                normals[entry.Vertex] = local;
                dirty.Add(entry.Mesh);
            }
        }

        foreach (int m in dirty) {
            var data = meshes[m];
            data.Mesh.ClearSurfaces();
            foreach (var surface in data.Surfaces) {
                surface.Arrays[(int)Mesh.ArrayType.Normal] = surface.Normals;
                data.Mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, surface.Arrays);
            }
        }
    }

    static void Collect(Node node, List<MeshData> result) {
        if (node is MeshInstance3D instance
            && instance.Mesh is ArrayMesh arrayMesh
            && IsTerrainMesh(instance)) {
            var data = new MeshData { Instance = instance, Mesh = arrayMesh };
            for (int s = 0; s < arrayMesh.GetSurfaceCount(); s++) {
                var arrays = arrayMesh.SurfaceGetArrays(s);
                if (arrays[(int)Mesh.ArrayType.Vertex].VariantType != Variant.Type.PackedVector3Array) {
                    data.Surfaces.Clear();
                    break;
                }

                var vertices = (Vector3[])arrays[(int)Mesh.ArrayType.Vertex];
                var normals = (Vector3[])arrays[(int)Mesh.ArrayType.Normal];
                data.Surfaces.Add(new SurfaceData(arrays, vertices, normals));
            }

            if (data.Surfaces.Count > 0) {
                result.Add(data);
            }
        }

        foreach (Node child in node.GetChildren()) {
            Collect(child, result);
        }
    }

    static bool IsTerrainMesh(Node node) {
        var name = node.Name.ToString();
        if (name.StartsWith("terrain", StringComparison.Ordinal)) {
            return true;
        }

        var parent = node.GetParent();
        return parent != null
            && parent.Name.ToString().StartsWith("terrain", StringComparison.Ordinal);
    }
}
