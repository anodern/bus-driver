using System;
using System.Collections.Generic;
using System.IO;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver;

public static class PmgMeshBuilder {

    public sealed class BuildReport {
        public string PmdPath = "";
        public string FullPmdPath = "";
        public bool PmdFileExists;
        public bool PmgFileExists;
        public int PmgGroupCount;
        public int PmgMeshCount;
        public int PmgLocatorCount;
        public int VisualMeshInstances;
        public int ColliderMeshes;
        public int LocatorNodes;
        public int MeshBuildErrors;
        public int MaterialsApplied;
        public int MaterialsMissing;
        public int MaterialErrors;
        public readonly List<string> Groups = new();
    }

    public static Node3D Build(
        string pmdPath,
        int lookIndex = 0,
        Node3D? parent = null,
        bool flipZ = false,
        bool includeCollision = true) {
        return BuildInternal(pmdPath, lookIndex, parent, flipZ, includeCollision, null);
    }

    public static Node3D BuildWithReport(
        string pmdPath,
        bool flipZ,
        out BuildReport report,
        int lookIndex = 0,
        bool includeCollision = true) {
        report = new BuildReport { PmdPath = pmdPath };
        return BuildInternal(pmdPath, lookIndex, null, flipZ, includeCollision, report);
    }

    static Node3D BuildInternal(
        string pmdPath,
        int lookIndex,
        Node3D? parent,
        bool flipZ,
        bool includeCollision,
        BuildReport? report) {
        report ??= new BuildReport { PmdPath = pmdPath };
        var normalized = GamePaths.NormalizeRelativePath(pmdPath);
        report.FullPmdPath = normalized;
        report.PmdFileExists = GamePaths.Vfs.Exists(normalized);
        report.PmgFileExists = GamePaths.Vfs.Exists(normalized.Replace(".pmd", ".pmg", StringComparison.OrdinalIgnoreCase));

        if (!report.PmdFileExists) {
            throw new FileNotFoundException($"PMD not found: {normalized}");
        }

        var pmd = Cache.LoadPmd(pmdPath);
        var pmg = pmd.pmgFile;
        report.PmgGroupCount = pmg.groupCount;
        report.PmgMeshCount = pmg.meshCount;
        report.PmgLocatorCount = pmg.locatorCount;

        var rootName = pmdPath.Substring(pmdPath.LastIndexOf('/') + 1).Replace(".pmd", "");
        var root = new Node3D { Name = rootName };
        parent?.AddChild(root);

        for (int groupIndex = 0; groupIndex < pmg.groupCount; groupIndex++) {
            var group = pmg.groups[groupIndex];
            string groupName = group.name.Text;
            bool isCollider = IsCollider(groupName);
            int groupVisual = 0;
            int groupColl = 0;
            int groupLoc = group.locatorCount;

            var groupNode = new Node3D { Name = groupName };
            root.AddChild(groupNode);

            for (int meshIndex = 0; meshIndex < group.meshCount; meshIndex++) {
                int meshId = group.meshID + meshIndex;
                var pmgMesh = pmg.meshes[meshId];
                var meshNode = group.meshCount > 1 || group.locatorCount > 1
                    ? new Node3D { Name = $"{groupName} {meshIndex}" }
                    : groupNode;

                if (meshNode != groupNode) {
                    groupNode.AddChild(meshNode);
                }

                ArrayMesh arrayMesh;
                try {
                    arrayMesh = BuildArrayMesh(pmgMesh, flipZ);
                } catch (Exception e) {
                    report.MeshBuildErrors++;
                    GD.PushWarning($"PmgMeshBuilder: mesh {meshId} group '{groupName}' in {pmdPath}: {e.Message}");
                    continue;
                }

                if (isCollider) {
                    if (includeCollision) {
                        var body = new StaticBody3D { Name = "mesh" };
                        body.AddChild(new CollisionShape3D {
                            Shape = arrayMesh.CreateTrimeshShape(),
                        });
                        meshNode.AddChild(body);
                        groupColl++;
                        report.ColliderMeshes++;
                    }
                } else {
                    var meshInstance = new MeshInstance3D {
                        Mesh = arrayMesh,
                        Name = "mesh",
                    };
                    meshNode.AddChild(meshInstance);
                    groupVisual++;
                    report.VisualMeshInstances++;

                    int materialId = pmgMesh.material;
                    string matPath = ResolveMatPath(pmd, lookIndex, materialId, pmdPath);
                    if (string.IsNullOrEmpty(matPath)) {
                        report.MaterialsMissing++;
                    } else {
                        try {
                            meshInstance.MaterialOverride = MatMaterialFactory.Create(Cache.LoadMat(matPath));
                            report.MaterialsApplied++;
                        } catch (Exception e) {
                            report.MaterialErrors++;
                            GD.PushWarning($"PmgMeshBuilder: material {matPath}: {e.Message}");
                        }
                    }
                }
            }

            for (int i = 0; i < group.locatorCount; i++) {
                var locator = pmg.locators[group.locatorID + i];
                var r = locator.rotation;
                var locNode = new Node3D {
                    Name = locator.name.Text,
                    Position = FsVec.ToGodot(locator.position),
                    Quaternion = new Quaternion(r.x, r.y, r.z, r.w),
                    Scale = Vector3.One * locator.scale,
                };
                groupNode.AddChild(locNode);
                report.LocatorNodes++;
            }

            report.Groups.Add(
                $"'{groupName}': meshes={group.meshCount} visual={groupVisual} coll={groupColl} locators={groupLoc}");
        }

        return root;
    }

    static ArrayMesh BuildArrayMesh(PmgFile.Mesh pmgMesh, bool flipZ) {
        int vertCount = (int)pmgMesh.vertsCount;
        if (vertCount <= 0) {
            throw new InvalidDataException("zero vertices");
        }

        var vertices = new Vector3[vertCount];
        var normals = new Vector3[vertCount];
        var uvs = new Vector2[vertCount];

        for (int i = 0; i < vertCount; i++) {
            float z = pmgMesh.vertex[i].z;
            vertices[i] = new Vector3(
                pmgMesh.vertex[i].x,
                pmgMesh.vertex[i].y,
                flipZ ? -z : z);
            var n = pmgMesh.normal[i];
            normals[i] = new Vector3(n.x, n.y, flipZ ? -n.z : n.z);
            uvs[i] = new Vector2(pmgMesh.uv[i].x, -pmgMesh.uv[i].y);
        }

        var indices = new int[pmgMesh.triangleCount];
        for (int index = 0; index < indices.Length; index++) {
            indices[index] = pmgMesh.triangle[index];
        }

        if (flipZ) {
            // Reflection: flip winding so regenerated normals face outward.
            var st = new SurfaceTool();
            st.Begin(Mesh.PrimitiveType.Triangles);
            for (int i = 0; i < vertCount; i++) {
                st.SetUV(uvs[i]);
                st.AddVertex(vertices[i]);
            }
            for (int i = 0; i < indices.Length; i += 3) {
                st.AddIndex(indices[i]);
                st.AddIndex(indices[i + 2]);
                st.AddIndex(indices[i + 1]);
            }
            st.GenerateNormals();
            return st.Commit();
        }

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = vertices;
        arrays[(int)Mesh.ArrayType.Normal] = normals;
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
        if (matPath.IndexOf('/') < 0 && matPath.IndexOf('\\') < 0) {
            matPath = pmdPath.Substring(0, pmdPath.LastIndexOf('/') + 1) + matPath;
        }
        return GamePaths.NormalizeRelativePath(matPath);
    }

    static bool IsCollider(string groupName) => PmgColliderGroups.IsColliderGroup(groupName);
}
