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

        ushort quadL = road.dataLeft.terrQuad;
        ushort quadR = road.dataRight.terrQuad;
        bool hasRoad = !GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.Terrain);
        bool terL = hasRoad && quadL > 0;
        bool terR = quadR > 0;
        bool hasRailL = hasRoad && road.dataLeft.railNum != 0xFFFF;
        bool hasRailR = hasRoad && road.dataRight.railNum != 0xFFFF;

        if (!hasRoad && !terL && !terR) {
            return null;
        }

        var look = RoadDefLoader.GetLook(road.roadNum);
        float roadSize = look.roadSize;
        float roadOffset = look.roadOffset;
        bool hasCenter = hasRoad && roadOffset > 0.1f;
        float totalWidth = (roadSize + roadOffset) * 2f;
        bool hasSide = hasRoad && GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.CityRoad);
        float widthL = hasSide ? road.SidewalkWidthL : 0f;
        float widthR = hasSide ? road.SidewalkWidthR : 0f;
        bool hasSideL = hasSide && widthL > 0f;
        bool hasSideR = hasSide && widthR > 0f;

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

        var meshRoad = hasRoad ? new MeshAccumulator() : null;
        var meshCenter = hasCenter ? new MeshAccumulator() : null;
        var meshSide = hasSide ? new MeshAccumulator() : null;
        var meshSideL = hasSideL ? new MeshAccumulator() : null;
        var meshSideR = hasSideR ? new MeshAccumulator() : null;
        var meshTerL = terL ? new MeshAccumulator() : null;
        var meshTerR = terR ? new MeshAccumulator() : null;
        var meshRailL = hasRailL ? new MeshAccumulator() : null;
        var meshRailR = hasRailR ? new MeshAccumulator() : null;

        var profileL = TerrainDefLoader.GetProfile(road.dataLeft.terrType);
        var profileR = TerrainDefLoader.GetProfile(road.dataRight.terrType);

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

            var offsetL = Vector3.Zero;
            var offsetR = Vector3.Zero;

            if (hasRoad) {
                float vCoord = i * segmentLength * 0.25f;

                if (hasCenter) {
                    var leftV = thisPos - roadOffset * right;
                    var rightV = thisPos + roadOffset * right;
                    meshCenter!.Add(leftV);
                    meshCenter.Add(rightV);
                    meshCenter.AddUv(new Vector2(leftV.X * 0.25f, leftV.Z * 0.25f));
                    meshCenter.AddUv(new Vector2(rightV.X * 0.25f, rightV.Z * 0.25f));

                    meshRoad!.Add(thisPos - roadOffset * right);
                    meshRoad.Add(thisPos - (roadOffset + roadSize) * right);
                    meshRoad.Add(thisPos + roadOffset * right);
                    meshRoad.Add(thisPos + (roadOffset + roadSize) * right);
                    // 与 Unity 一致：每侧车道 inner→textureLeft, outer→textureRight
                    meshRoad.AddUv(new Vector2(look.textureLeft, vCoord));
                    meshRoad.AddUv(new Vector2(look.textureRight, vCoord));
                    meshRoad.AddUv(new Vector2(look.textureLeft, vCoord));
                    meshRoad.AddUv(new Vector2(look.textureRight, vCoord));
                } else {
                    meshRoad!.Add(thisPos - (totalWidth * 0.5f) * right);
                    meshRoad.Add(thisPos + (totalWidth * 0.5f) * right);
                    meshRoad.AddUv(new Vector2(look.textureLeft, vCoord));
                    meshRoad.AddUv(new Vector2(look.textureRight, vCoord));
                }

                if (hasRailL) {
                    AppendRailingSegment(
                        meshRailL!, road.dataLeft.railNum, road.dataLeft.railOffset,
                        segmentLength, segmentNum, i, hasCenter, roadOffset,
                        p0, p1, c1, c2, startDir, endDir, flipX: false);
                }

                if (hasRailR) {
                    AppendRailingSegment(
                        meshRailR!, road.dataRight.railNum, road.dataRight.railOffset,
                        segmentLength, segmentNum, i, hasCenter, roadOffset,
                        p0, p1, c1, c2, startDir, endDir, flipX: true);
                }

                offsetL = -(totalWidth * 0.5f) * right;
                offsetR = (totalWidth * 0.5f) * right;

                if (hasSide) {
                    AppendKerbSlice(meshSide!, thisPos, ref offsetL, right, vCoord, isLeft: true);
                    AppendKerbSlice(meshSide, thisPos, ref offsetR, right, vCoord, isLeft: false);

                    if (hasSideL) {
                        meshSideL!.Add(thisPos + offsetL);
                        meshSideL.AddUv(new Vector2(0f, vCoord));
                        offsetL -= widthL * right;
                        meshSideL.Add(thisPos + offsetL);
                        meshSideL.AddUv(new Vector2(3f, vCoord));
                    }

                    if (hasSideR) {
                        meshSideR!.Add(thisPos + offsetR);
                        meshSideR.AddUv(new Vector2(3f, vCoord));
                        offsetR += widthR * right;
                        meshSideR.Add(thisPos + offsetR);
                        meshSideR.AddUv(new Vector2(0f, vCoord));
                    }
                }
            }

            if (terL) {
                var edge = thisPos + offsetL;
                meshTerL!.Add(edge);
                meshTerL.AddUv(new Vector2(edge.X * 0.5f, edge.Z * 0.5f));

                float step = 0f;
                for (int j = 1; j <= quadL; j++) {
                    step += profileL.step[Math.Min(j - 1, profileL.step.Length - 1)];
                    float height = j > profileL.height.Length
                        ? 0f
                        : profileL.height[Math.Min(j, profileL.height.Length - 1)];
                    var pos = thisPos + offsetL - step * right + road.dataLeft.terrCoef * height * Vector3.Up;
                    meshTerL.Add(pos);
                    meshTerL.AddUv(new Vector2(pos.X * 0.5f, pos.Z * 0.5f));
                }
            }

            if (terR) {
                var edge = thisPos + offsetR;
                meshTerR!.Add(edge);
                meshTerR.AddUv(new Vector2(edge.X * 0.5f, edge.Z * 0.5f));

                float step = 0f;
                for (int j = 1; j <= quadR; j++) {
                    step += profileR.step[Math.Min(j - 1, profileR.step.Length - 1)];
                    float height = j > profileR.height.Length
                        ? 0f
                        : profileR.height[Math.Min(j, profileR.height.Length - 1)];
                    var pos = thisPos + offsetR + step * right + road.dataRight.terrCoef * height * Vector3.Up;
                    meshTerR.Add(pos);
                    meshTerR.AddUv(new Vector2(pos.X * 0.5f, pos.Z * 0.5f));
                }
            }

            rightOld = right;
        }

        for (int index = 1; index <= segmentNum; index++) {
            if (hasRoad) {
                if (hasCenter) {
                    ConnectCenterStrip(meshCenter!, index);
                    ConnectLeftLane(meshRoad!, index);
                    ConnectRightLane(meshRoad!, index);
                } else {
                    ConnectRoadStrip(meshRoad!, index);
                }

                if (hasSide) {
                    ConnectKerbStrip(meshSide!, index);

                    if (hasSideL) {
                        ConnectSidewalkLeft(meshSideL!, index);
                    }

                    if (hasSideR) {
                        ConnectSidewalkRight(meshSideR!, index);
                    }
                }
            }

            if (terL) {
                for (int j = 1; j <= quadL; j++) {
                    int terIndex = j + index * (quadL + 1);
                    AddTriangleCw(meshTerL!, terIndex, terIndex - 1, terIndex - quadL - 2);
                    AddTriangleCw(meshTerL, terIndex, terIndex - quadL - 2, terIndex - quadL - 1);
                }
            }

            if (terR) {
                for (int j = 1; j <= quadR; j++) {
                    int terIndex = j + index * (quadR + 1);
                    AddTriangleCw(meshTerR!, terIndex, terIndex - quadR - 2, terIndex - 1);
                    AddTriangleCw(meshTerR, terIndex, terIndex - quadR - 1, terIndex - quadR - 2);
                }
            }
        }

        var root = new Node3D {
            Name = $"road_{nodeStart.thisOrigin}",
            Position = startPos,
        };

        if (hasRoad && meshRoad is { VertexCount: >= 4, IndexCount: >= 6 }) {
            root.AddChild(CreateMeshInstance("road_mesh", meshRoad, RoadDefLoader.GetRoadMaterialPath(road.matNum)));
        }

        if (hasCenter && meshCenter is { VertexCount: >= 4, IndexCount: >= 6 }) {
            root.AddChild(CreateMeshInstance("center", meshCenter, TerrainDefLoader.GetMaterialPath(road.centerNum)));
        }

        if (hasSide && meshSide is { VertexCount: >= 8, IndexCount: >= 6 }) {
            root.AddChild(CreateMeshInstance("side", meshSide, RoadDefLoader.GetRoadSideMaterialPath(road.matNum)));
        }

        if (hasSideL && meshSideL is { VertexCount: >= 4, IndexCount: >= 6 }) {
            root.AddChild(CreateMeshInstance("sidewalkL", meshSideL, RoadDefLoader.GetSidewalkMaterialPath(road.dataLeft.sidewalk)));
        }

        if (hasSideR && meshSideR is { VertexCount: >= 4, IndexCount: >= 6 }) {
            root.AddChild(CreateMeshInstance("sidewalkR", meshSideR, RoadDefLoader.GetSidewalkMaterialPath(road.dataRight.sidewalk)));
        }

        if (terL && meshTerL is { VertexCount: >= 4, IndexCount: >= 6 }) {
            root.AddChild(CreateMeshInstance("terrainL", meshTerL, TerrainDefLoader.GetMaterialPath(road.dataLeft.terrMatNum)));
        }

        if (terR && meshTerR is { VertexCount: >= 4, IndexCount: >= 6 }) {
            root.AddChild(CreateMeshInstance("terrainR", meshTerR, TerrainDefLoader.GetMaterialPath(road.dataRight.terrMatNum)));
        }

        if (hasRailL && meshRailL is { VertexCount: >= 3, IndexCount: >= 3 }) {
            var railTemplate = RailingDefLoader.GetTemplate(road.dataLeft.railNum);
            var matPath = railTemplate?.Center5?.MatPath ?? railTemplate?.Center15?.MatPath;
            root.AddChild(CreateMeshInstance("railLeft", meshRailL, matPath));
        }

        if (hasRailR && meshRailR is { VertexCount: >= 3, IndexCount: >= 3 }) {
            var railTemplate = RailingDefLoader.GetTemplate(road.dataRight.railNum);
            var matPath = railTemplate?.Center5?.MatPath ?? railTemplate?.Center15?.MatPath;
            root.AddChild(CreateMeshInstance("railRight", meshRailR, matPath));
        }

        return root.GetChildCount() > 0 ? root : null;
    }

    static void AppendKerbSlice(
        MeshAccumulator acc,
        Vector3 thisPos,
        ref Vector3 offset,
        Vector3 right,
        float vCoord,
        bool isLeft) {
        acc.Add(thisPos + offset);
        acc.AddUv(new Vector2(1f, vCoord));

        if (isLeft) {
            offset -= 0.5f * right;
            acc.Add(thisPos + offset);
            acc.AddUv(new Vector2(0.66f, vCoord));
            offset += 0.2f * Vector3.Up;
            acc.Add(thisPos + offset);
            acc.AddUv(new Vector2(0.33f, vCoord));
            offset -= 0.5f * right;
            acc.Add(thisPos + offset);
            acc.AddUv(new Vector2(0f, vCoord));
        } else {
            offset += 0.5f * right;
            acc.Add(thisPos + offset);
            acc.AddUv(new Vector2(0.66f, vCoord));
            offset += 0.2f * Vector3.Up;
            acc.Add(thisPos + offset);
            acc.AddUv(new Vector2(0.33f, vCoord));
            offset += 0.5f * right;
            acc.Add(thisPos + offset);
            acc.AddUv(new Vector2(0f, vCoord));
        }
    }

    static void AppendRailingSegment(
        MeshAccumulator acc,
        ushort railNum,
        short railOffsetRaw,
        float segmentLength,
        uint segmentNum,
        int segmentIndex,
        bool hasCenter,
        float centerOffset,
        Vector3 p0,
        Vector3 p1,
        Vector3 c1,
        Vector3 c2,
        Vector3 startDir,
        Vector3 endDir,
        bool flipX) {
        var template = RailingDefLoader.GetTemplate(railNum);
        if (template == null) {
            return;
        }

        bool use5m = segmentLength <= 7.5f;
        var meshTemplate = use5m ? template.Center5 ?? template.Center15 : template.Center15 ?? template.Center5;
        if (meshTemplate == null) {
            return;
        }

        float railOffset = railOffsetRaw / 100f;
        float templateLength = meshTemplate.LengthZ;
        int vertBase = acc.VertexCount;

        for (int j = 0; j < meshTemplate.Vertices.Length; j++) {
            var templateVert = meshTemplate.Vertices[j];
            float vertexProgress = (templateVert.z - meshTemplate.MinZ) / templateLength;

            float segmentStartT = segmentIndex / (float)segmentNum;
            float segmentEndT = Math.Clamp((segmentIndex + 1) / (float)segmentNum, 0f, 1f);
            float curveT = Mathf.Lerp(segmentStartT, segmentEndT, vertexProgress);

            Vector3 curvePos;
            Vector3 curveFwd;
            if (curveT <= 0f) {
                curvePos = p0;
                curveFwd = startDir;
            } else if (curveT >= 1f) {
                curvePos = p1;
                curveFwd = endDir;
            } else {
                curvePos = CubicBezier(p0, p1, c1, c2, curveT);
                curveFwd = CubicBezierTangent(p0, p1, c1, c2, curveT);
            }

            var curveRight = ComputeRight(curveFwd);
            var curveUp = curveFwd.Cross(curveRight);
            var axisX = flipX ? -curveRight : curveRight;

            // 源模型 Y 与 Godot 右手系 up 方向相反，取反以保持高度且维持右手基底（法线正确）
            var localVert = new Vector3(templateVert.x, -templateVert.y, 0f);
            var worldVert = axisX * localVert.X + curveUp * localVert.Y + curveFwd * localVert.Z;
            if (hasCenter) {
                worldVert += curvePos + (flipX ? -centerOffset : centerOffset) * curveRight;
                worldVert += (flipX ? -railOffset : railOffset) * curveRight;
            } else {
                worldVert += curvePos + (flipX ? -railOffset : railOffset) * curveRight;
            }

            acc.Add(worldVert);
            acc.AddUv(new Vector2(meshTemplate.Uvs[j].x, -meshTemplate.Uvs[j].y));
        }

        for (int j = 0; j < meshTemplate.Triangles.Length; j += 3) {
            int v0 = meshTemplate.Triangles[j] + vertBase;
            int v1 = meshTemplate.Triangles[j + 1] + vertBase;
            int v2 = meshTemplate.Triangles[j + 2] + vertBase;
            if (flipX) {
                AddTriangleCw(acc, v0, v2, v1);
            } else {
                AddTriangleCw(acc, v0, v1, v2);
            }
        }
    }

    static MeshInstance3D CreateMeshInstance(string name, MeshAccumulator acc, string? matPath) {
        var meshInstance = new MeshInstance3D {
            Name = name,
            Mesh = acc.BuildArrayMesh(),
        };
        ApplyMaterial(meshInstance, matPath);
        return meshInstance;
    }

    static void ApplyMaterial(MeshInstance3D meshInstance, string? matPath) {
        if (!string.IsNullOrEmpty(matPath)) {
            try {
                meshInstance.MaterialOverride = MatMaterialFactory.Create(Cache.LoadMat(matPath));
                return;
            } catch (Exception e) {
                CoreLog.Warn($"材质加载失败 path={matPath}: {e.Message}");
            }
        }
        meshInstance.MaterialOverride = new StandardMaterial3D {
            AlbedoColor = new Color(0.5f, 0.5f, 0.5f),
        };
    }

    /// <summary>横跨型条带（单向路面、中央隔离带、人行道）：prev(a,b) → cur(c,d)。</summary>
    static void ConnectRoadStrip(MeshAccumulator acc, int index) {
        int cur = index * 2;
        int prev = cur - 2;
        AddQuadStrip(acc, prev, prev + 1, cur, cur + 1);
    }

    static void ConnectSidewalkLeft(MeshAccumulator acc, int index) {
        int cur = index * 2;
        int prev = cur - 2;
        acc.AddTriangle(cur, prev, cur + 1);
        acc.AddTriangle(cur + 1, prev, prev + 1);
    }

    static void ConnectSidewalkRight(MeshAccumulator acc, int index) {
        int cur = index * 2;
        int prev = cur - 2;
        acc.AddTriangle(cur, cur + 1, prev);
        acc.AddTriangle(cur + 1, prev + 1, prev);
    }

    static void ConnectKerbStrip(MeshAccumulator acc, int index) {
        int i8 = index * 8;
        acc.AddTriangle(i8, i8 - 8, i8 - 7);
        acc.AddTriangle(i8, i8 - 7, i8 + 1);
        acc.AddTriangle(i8 + 1, i8 - 7, i8 - 6);
        acc.AddTriangle(i8 + 1, i8 - 6, i8 + 2);
        acc.AddTriangle(i8 + 2, i8 - 6, i8 - 5);
        acc.AddTriangle(i8 + 2, i8 - 5, i8 + 3);
        acc.AddTriangle(i8 + 5, i8 - 3, i8 - 4);
        acc.AddTriangle(i8 + 5, i8 - 4, i8 + 4);
        acc.AddTriangle(i8 + 6, i8 - 2, i8 - 3);
        acc.AddTriangle(i8 + 6, i8 - 3, i8 + 5);
        acc.AddTriangle(i8 + 7, i8 - 1, i8 - 2);
        acc.AddTriangle(i8 + 7, i8 - 2, i8 + 6);
    }

    static void ConnectCenterStrip(MeshAccumulator acc, int index) => ConnectRoadStrip(acc, index);

    static void ConnectLeftLane(MeshAccumulator acc, int index) {
        int cur = index * 4;
        int prev = cur - 4;
        // Unity Bezier.cs 左车道索引，与横跨型 AddQuadStrip 不同
        acc.AddTriangle(cur, prev, prev + 1);
        acc.AddTriangle(cur, prev + 1, cur + 1);
    }

    static void ConnectRightLane(MeshAccumulator acc, int index) {
        int cur = index * 4;
        int prev = cur - 4;
        acc.AddTriangle(cur + 3, prev + 3, prev + 2);
        acc.AddTriangle(cur + 3, prev + 2, cur + 2);
    }

    /// <summary>横跨型条带（中心/单向）：a,b 为上一截面，c,d 为当前截面。</summary>
    static void AddQuadStrip(MeshAccumulator acc, int a, int b, int c, int d) {
        acc.AddTriangle(a, c, d);
        acc.AddTriangle(a, d, b);
    }

    /// <summary>沿道路两侧的纵向条带（左右车道），绕序与横跨型相反。</summary>
    static void AddQuadStripMirrored(MeshAccumulator acc, int a, int b, int c, int d) {
        acc.AddTriangle(a, d, c);
        acc.AddTriangle(a, b, d);
    }

    static void AddQuad(MeshAccumulator acc, int a, int b, int c, int d) {
        AddQuadStrip(acc, a, b, c, d);
    }

    /// <summary>Unity 三角形索引 → Godot CCW 正面。</summary>
    static void AddTriangleCw(MeshAccumulator acc, int a, int b, int c) {
        acc.AddTriangle(a, c, b);
    }

    static ArrayMesh CreateArrayMesh(List<Vector3> vertices, List<Vector2> uvs, List<int> indices) {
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

    sealed class MeshAccumulator {
        readonly List<Vector3> _vertices = [];
        readonly List<Vector2> _uvs = [];
        readonly List<int> _indices = [];

        public int VertexCount => _vertices.Count;
        public int IndexCount => _indices.Count;

        public void Add(Vector3 vertex) => _vertices.Add(vertex);

        public void AddUv(Vector2 uv) => _uvs.Add(uv);

        public void AddTriangle(int a, int b, int c) {
            _indices.Add(a);
            _indices.Add(b);
            _indices.Add(c);
        }

        public ArrayMesh BuildArrayMesh() {
            while (_uvs.Count < _vertices.Count) {
                _uvs.Add(Vector2.Zero);
            }
            return CreateArrayMesh(_vertices, _uvs, _indices);
        }
    }
}
