using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.Godot;

public static class RoadMeshGenerator {
    public static Node3D? BuildRoadSegment(MbdFile mbd, MbdFile.Road originRoad) {
        var nodeStart = mbd.GetNode(originRoad.startIndex);
        var nodeEnd = mbd.GetNode(originRoad.endIndex);

        if (nodeStart.thisOrigin >= mbd.origins.Length) {
            return null;
        }

        var road = mbd.origins[nodeStart.thisOrigin] is MbdFile.Road resolved
            ? resolved
            : originRoad;

        nodeStart = mbd.GetNode(road.startIndex);
        nodeEnd = mbd.GetNode(road.endIndex);

        if (GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.Terrain)) {
            return null;
        }

        var look = RoadDefLoader.GetLook(road.roadNum);
        float roadSize = look.roadSize;
        float roadOffset = look.roadOffset;
        bool hasCenter = roadOffset > 0.1f;
        float totalWidth = (roadSize + roadOffset) * 2f;

        float tangentLen = road.tangent / 3f;
        uint segmentNum = GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.HalfRoadStep)
            ? Math.Max((uint)(road.tangent / 5f), 1u)
            : Math.Max((uint)(road.tangent / 15f), 1u);

        float segmentLength = road.tangent / segmentNum;

        var startPos = FsVec.ToGodot(nodeStart.position);
        var endPos = FsVec.ToGodot(nodeEnd.position);
        var startDir = FsVec.ToGodot(nodeStart.direction);
        var endDir = FsVec.ToGodot(nodeEnd.direction);

        var p0 = Vector3.Zero;
        var p1 = endPos - startPos;
        var c1 = startDir * tangentLen;
        var c2 = p1 - endDir * tangentLen;

        var vertices = new List<Vector3>();
        var uvs = new List<Vector2>();
        var indices = new List<int>();

        Vector3 rightOld = ComputeRight(startDir);

        for (int i = 0; i <= segmentNum; i++) {
            Vector3 thisPos;
            Vector3 fwd;
            if (i == 0) {
                thisPos = p0;
                fwd = startDir;
            } else if (i == segmentNum) {
                thisPos = p1;
                fwd = endDir;
            } else {
                float t = i / (float)segmentNum;
                thisPos = CubicBezier(p0, p1, c1, c2, t);
                fwd = CubicBezierTangent(p0, p1, c1, c2, t);
            }

            var right = ComputeRight(fwd);
            if (right.LengthSquared() < 1e-6f) {
                right = rightOld;
            }
            rightOld = right;

            int baseVert = vertices.Count;
            float vCoord = i * segmentLength * 0.25f;

            if (hasCenter) {
                vertices.Add(thisPos - (roadOffset + roadSize) * right);
                vertices.Add(thisPos - roadOffset * right);
                vertices.Add(thisPos + roadOffset * right);
                vertices.Add(thisPos + (roadOffset + roadSize) * right);

                uvs.Add(new Vector2(look.textureLeft, vCoord));
                uvs.Add(new Vector2(look.textureLeft, vCoord));
                uvs.Add(new Vector2(look.textureRight, vCoord));
                uvs.Add(new Vector2(look.textureRight, vCoord));

                if (i > 0) {
                    int prev = baseVert - 4;
                    AddQuad(indices, prev, prev + 1, baseVert, baseVert + 1);
                    AddQuad(indices, prev + 3, prev + 2, baseVert + 3, baseVert + 2);
                }
            } else {
                vertices.Add(thisPos - (totalWidth * 0.5f) * right);
                vertices.Add(thisPos + (totalWidth * 0.5f) * right);
                uvs.Add(new Vector2(look.textureLeft, vCoord));
                uvs.Add(new Vector2(look.textureRight, vCoord));

                if (i > 0) {
                    int prev = baseVert - 2;
                    AddQuad(indices, prev, prev + 1, baseVert, baseVert + 1);
                }
            }
        }

        if (vertices.Count < 4 || indices.Count < 6) {
            return null;
        }

        var meshInstance = new MeshInstance3D {
            Name = "road_mesh",
            Mesh = BuildArrayMesh(vertices, uvs, indices),
        };

        var matPath = RoadDefLoader.GetRoadMaterialPath(road.matNum);
        if (!string.IsNullOrEmpty(matPath)) {
            try {
                meshInstance.MaterialOverride = MatMaterialFactory.Create(Cache.LoadMat(matPath));
            } catch (Exception e) {
                CoreLog.Warn($"道路材质加载失败 mat={road.matNum} path={matPath}: {e.Message}");
            }
        } else {
            meshInstance.MaterialOverride = new StandardMaterial3D {
                AlbedoColor = new Color(0.25f, 0.25f, 0.25f),
            };
        }

        var root = new Node3D {
            Name = $"road_{nodeStart.thisOrigin}",
            Position = startPos,
        };
        root.AddChild(meshInstance);
        return root;
    }

    static void AddQuad(List<int> indices, int a, int b, int c, int d) {
        indices.Add(c);
        indices.Add(d);
        indices.Add(a);
        indices.Add(d);
        indices.Add(b);
        indices.Add(a);
    }

    static ArrayMesh BuildArrayMesh(List<Vector3> vertices, List<Vector2> uvs, List<int> indices) {
        var arrays = new global::Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = vertices.ToArray();
        arrays[(int)Mesh.ArrayType.TexUV] = uvs.ToArray();
        arrays[(int)Mesh.ArrayType.Index] = indices.ToArray();
        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
    }

    static Vector3 CubicBezier(Vector3 p0, Vector3 p1, Vector3 c1, Vector3 c2, float t) {
        float u = 1f - t;
        return u * u * u * p0 + 3f * t * u * u * c1 + 3f * t * t * u * c2 + t * t * t * p1;
    }

    static Vector3 CubicBezierTangent(Vector3 p0, Vector3 p1, Vector3 c1, Vector3 c2, float t) {
        float u = 1f - t;
        var tan = -3f * u * u * p0 + 3f * (u * u - 2f * t * u) * c1 + 3f * (2f * t * u - t * t) * c2 + 3f * t * t * p1;
        return tan.LengthSquared() > 1e-8f ? tan.Normalized() : Vector3.Forward;
    }

    static Vector3 ComputeRight(Vector3 fwd) {
        var flat = new Vector3(fwd.X, 0f, fwd.Z);
        if (flat.LengthSquared() < 1e-8f) {
            return Vector3.Right;
        }
        flat = flat.Normalized();
        return new Vector3(-flat.Z, 0f, flat.X);
    }
}
