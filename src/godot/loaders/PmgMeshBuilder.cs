using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.Godot;

public static class PmgMeshBuilder {
    static readonly HashSet<string> ColliderGroups = new(StringComparer.OrdinalIgnoreCase) {
        "coll", "wcoll", "coll1", "centercol5m", "centercol15m",
        "startcol5m", "startcol15m", "endcol5m", "endcol15m",
    };

    public static Node3D Build(string pmdPath, int lookIndex = 0, Node3D? parent = null) {
        var pmd = Cache.LoadPmd(pmdPath);
        var pmg = pmd.pmgFile;
        var rootName = pmdPath.Substring(pmdPath.LastIndexOf('/') + 1).Replace(".pmd", "");
        var root = new Node3D { Name = rootName };
        parent?.AddChild(root);

        for (int groupIndex = 0; groupIndex < pmg.groupCount; groupIndex++) {
            var group = pmg.groups[groupIndex];
            var groupNode = new Node3D { Name = group.name.Text };
            root.AddChild(groupNode);

            for (int meshIndex = 0; meshIndex < group.meshCount; meshIndex++) {
                int meshId = group.meshID + meshIndex;
                var pmgMesh = pmg.meshes[meshId];
                var meshNode = group.meshCount > 1 || group.locatorCount > 1
                    ? new Node3D { Name = $"{group.name.Text} {meshIndex}" }
                    : groupNode;

                if (meshNode != groupNode) {
                    groupNode.AddChild(meshNode);
                }

                var arrayMesh = BuildArrayMesh(pmgMesh);

                if (IsCollider(group.name.Text)) {
                    var body = new StaticBody3D { Name = "mesh" };
                    body.AddChild(new CollisionShape3D {
                        Shape = arrayMesh.CreateTrimeshShape(),
                    });
                    meshNode.AddChild(body);
                } else {
                    var meshInstance = new MeshInstance3D {
                        Mesh = arrayMesh,
                        Name = "mesh",
                    };
                    meshNode.AddChild(meshInstance);

                    int materialId = pmgMesh.material;
                    string matPath = ResolveMatPath(pmd, lookIndex, materialId, pmdPath);
                    if (!string.IsNullOrEmpty(matPath)) {
                        meshInstance.MaterialOverride = MatMaterialFactory.Create(Cache.LoadMat(matPath));
                    }
                }
            }

            for (int i = 0; i < group.locatorCount; i++) {
                var locator = pmg.locators[group.locatorID + i];
                var locNode = new Node3D {
                    Name = locator.name.Text,
                    Position = FsVec.ToGodot(locator.position),
                    Scale = Vector3.One * locator.scale,
                };
                groupNode.AddChild(locNode);
            }
        }

        return root;
    }

    static ArrayMesh BuildArrayMesh(PmgFile.Mesh pmgMesh) {
        int vertCount = (int)pmgMesh.vertsCount;
        var vertices = new Vector3[vertCount];
        var uvs = new Vector2[vertCount];

        for (int i = 0; i < vertCount; i++) {
            vertices[i] = new Vector3(
                pmgMesh.vertex[i].x,
                pmgMesh.vertex[i].y,
                pmgMesh.vertex[i].z);
            uvs[i] = new Vector2(pmgMesh.uv[i].x, -pmgMesh.uv[i].y);
        }

        var indices = new int[pmgMesh.triangleCount];
        for (int index = 0; index < indices.Length; index++) {
            indices[index] = pmgMesh.triangle[index];
        }

        var arrays = new global::Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = vertices;
        arrays[(int)Mesh.ArrayType.TexUV] = uvs;
        arrays[(int)Mesh.ArrayType.Index] = indices;

        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
    }

    static string ResolveMatPath(PmdFile pmd, int lookIndex, int materialSlot, string pmdPath) {
        int index = lookIndex * (int)pmd.materialCount + materialSlot;
        string matPath = index >= 0 && index < pmd.matPath.Length ? pmd.matPath[index] : "";
        if (string.IsNullOrEmpty(matPath) && materialSlot >= 0 && materialSlot < pmd.matPath.Length) {
            matPath = pmd.matPath[materialSlot];
        }
        if (string.IsNullOrEmpty(matPath)) {
            return "";
        }
        if (matPath.IndexOf('/') < 0) {
            matPath = pmdPath.Substring(0, pmdPath.LastIndexOf('/') + 1) + matPath;
        }
        return matPath;
    }

    static bool IsCollider(string groupName) => ColliderGroups.Contains(groupName);
}
