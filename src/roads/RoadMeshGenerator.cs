using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.terrain;
using BusDriver.World;
using Godot;

namespace BusDriver;

public static class RoadMeshGenerator {
    public static Node3D? BuildRoadSegment(MbdFile mbd, MbdFile.Road originRoad, uint originIndex) {
        var nodeStart = mbd.GetNode(originRoad.startIndex);
        var nodeEnd = mbd.GetNode(originRoad.endIndex);

        if (nodeStart.thisOrigin >= mbd.origins.Length) {
            return null;
        }

        var road = mbd.origins[nodeStart.thisOrigin] is MbdFile.Road resolved
            ? resolved
            : originRoad;

        uint chainOriginIndex = nodeStart.thisOrigin < mbd.originCount
            && mbd.origins[nodeStart.thisOrigin] is MbdFile.Road
            ? nodeStart.thisOrigin
            : originIndex;

        nodeStart = mbd.GetNode(road.startIndex);
        nodeEnd = mbd.GetNode(road.endIndex);

        int quadL = TerrainStripMeshBuilder.ResolveRowCount(mbd, road, isLeft: true, road.dataLeft);
        int quadR = TerrainStripMeshBuilder.ResolveRowCount(mbd, road, isLeft: false, road.dataRight);
        // Terrain 标志：仅地形道路，编辑器左侧不可编辑，只生成右侧 railing/地形等
        bool terrainOnly = GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.Terrain);
        bool hasRoad = !terrainOnly;
        bool terL = hasRoad && quadL > 0;
        bool terR = quadR > 0;
        bool hasRailL = hasRoad && road.dataLeft.railNum != 0xFFFF;
        bool hasRailR = road.dataRight.railNum != 0xFFFF;

        if (!hasRoad && !terL && !terR && !hasRailL && !hasRailR) {
            return null;
        }

        var look = RoadDefLoader.GetLook(road.roadNum);
        float roadSize = look.roadSize;
        float roadOffset = look.roadOffset;
        bool hasCenter = hasRoad && roadOffset > 0.1f;
        bool hasLines = hasRoad && RoadLineUvMapper.ShouldGenerateLines(look);
        // 护栏横向基准与 Unity 一致：roadOffset>0 即计入隔离带宽度，与是否绘制路面无关
        bool useCenterOffset = roadOffset > 0.1f;
        float totalWidth = (roadSize + roadOffset) * 2f;
        bool hasSide = hasRoad && GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.CityRoad);
        float widthL = hasSide ? road.SidewalkWidthL : 0f;
        float widthR = hasSide ? road.SidewalkWidthR : 0f;
        bool hasSideL = hasSide && widthL > 0f;
        bool hasSideR = hasSide && widthR > 0f;
        // 普通 Road（非 CityRoad）：路面外缘与 CityRoad 无路牙平面时的总宽度一致（含路牙 1m）
        float roadEdgeHalf = totalWidth * 0.5f;
        float pavementExtra = hasRoad && !hasSide ? KerbHorizontalReach : 0f;
        float outerHalf = roadEdgeHalf + pavementExtra;

        float tangentLen = road.tangent / 3f;
        uint segmentNum = RoadRailingChain.ComputeSegmentNum(road);

        float segmentLength = road.tangent / segmentNum;

        RoadRailingSpan railSpanL = default;
        RoadRailingSpan railSpanR = default;
        if (hasRailL) {
            railSpanL = RoadRailingChain.ResolveSpan(mbd, chainOriginIndex, road, isLeft: true);
        }
        if (hasRailR) {
            railSpanR = RoadRailingChain.ResolveSpan(mbd, chainOriginIndex, road, isLeft: false);
        }

        var startPos = FsVec.ToGodot(nodeStart.position);
        var endPos = FsVec.ToGodot(nodeEnd.position);
        var startDir = FsVec.ToGodot(nodeStart.direction);
        var endDir = FsVec.ToGodot(nodeEnd.direction);

        var p0 = Vector3.Zero;
        var p1 = endPos - startPos;
        var c1 = startDir * tangentLen;
        var c2 = p1 - endDir * tangentLen;

        var meshRoad = hasRoad ? new MeshAccumulator() : null;
        var meshLines = hasLines ? new MeshAccumulator() : null;
        var lineStrips = hasLines ? RoadLineUvMapper.CollectStrips(look) : null;
        int lineStripCount = lineStrips?.Count ?? 0;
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
                float lineVCoord = i * segmentLength * RoadLineUvMapper.LineVCoordFactor;

                if (hasCenter) {
                    float outerLane = roadOffset + roadSize + pavementExtra;
                    var leftV = thisPos - roadOffset * right;
                    var rightV = thisPos + roadOffset * right;
                    meshCenter!.Add(leftV);
                    meshCenter.Add(rightV);
                    meshCenter.AddUv(new Vector2(leftV.X * 0.25f, leftV.Z * 0.25f));
                    meshCenter.AddUv(new Vector2(rightV.X * 0.25f, rightV.Z * 0.25f));

                    meshRoad!.Add(thisPos - roadOffset * right);
                    meshRoad.Add(thisPos - outerLane * right);
                    meshRoad.Add(thisPos + roadOffset * right);
                    meshRoad.Add(thisPos + outerLane * right);
                    // 与 Unity 一致：每侧车道 inner→textureLeft, outer→textureRight
                    meshRoad.AddUv(new Vector2(look.textureLeft, vCoord));
                    meshRoad.AddUv(new Vector2(look.textureRight, vCoord));
                    meshRoad.AddUv(new Vector2(look.textureLeft, vCoord));
                    meshRoad.AddUv(new Vector2(look.textureRight, vCoord));

                    if (hasLines && lineStripCount > 0) {
                        AppendLineSlice(meshLines!, thisPos, right, lineVCoord, lineStrips!, look);
                    }
                } else {
                    meshRoad!.Add(thisPos - outerHalf * right);
                    meshRoad.Add(thisPos + outerHalf * right);
                    meshRoad.AddUv(new Vector2(look.textureLeft, vCoord));
                    meshRoad.AddUv(new Vector2(look.textureRight, vCoord));

                    if (hasLines && lineStripCount > 0) {
                        AppendLineSlice(meshLines!, thisPos, right, lineVCoord, lineStrips!, look);
                    }
                }

                offsetL = -outerHalf * right;
                offsetR = outerHalf * right;

                if (hasSide) {
                    offsetL = -roadEdgeHalf * right;
                    offsetR = roadEdgeHalf * right;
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
                var boundaryAdjustment = TerrainStripMeshBuilder.ResolveBoundaryBaseAdjustment(
                    mbd, road, isLeft: true, i, (int)segmentNum);
                TryAppendTerrainColumn(
                    meshTerL!, mbd, road, chainOriginIndex, isLeft: true, i, (int)segmentNum, quadL,
                    profileL, road.dataLeft.terrCoef, road.dataLeft,
                    thisPos + offsetL, boundaryAdjustment, right, startPos);
            }

            if (terR) {
                var boundaryAdjustment = TerrainStripMeshBuilder.ResolveBoundaryBaseAdjustment(
                    mbd, road, isLeft: false, i, (int)segmentNum);
                TryAppendTerrainColumn(
                    meshTerR!, mbd, road, chainOriginIndex, isLeft: false, i, (int)segmentNum, quadR,
                    profileR, road.dataRight.terrCoef, road.dataRight,
                    thisPos + offsetR, boundaryAdjustment, right, startPos);
            }

            if (hasRailL && i < segmentNum) {
                uint globalIndex = railSpanL.SegmentStartIndex + (uint)i;
                var role = RailingDefLoader.GetChainSegmentRole(globalIndex, railSpanL.TotalSegments);
                AppendRailingSegment(
                    meshRailL!, road.dataLeft.railNum, road.dataLeft.railOffset,
                    segmentLength, segmentNum, i, role, useCenterOffset, roadOffset,
                    p0, p1, c1, c2, startDir, endDir, flipX: false, mirrorTemplateX: hasRoad);
            }

            if (hasRailR && i < segmentNum) {
                uint globalIndex = railSpanR.SegmentStartIndex + (uint)i;
                var role = RailingDefLoader.GetChainSegmentRole(globalIndex, railSpanR.TotalSegments);
                AppendRailingSegment(
                    meshRailR!, road.dataRight.railNum, road.dataRight.railOffset,
                    segmentLength, segmentNum, i, role, useCenterOffset, roadOffset,
                    p0, p1, c1, c2, startDir, endDir, flipX: true, mirrorTemplateX: hasRoad);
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

                if (hasLines && lineStripCount > 0) {
                    for (int s = 0; s < lineStripCount; s++) {
                        ConnectLineStrip(meshLines!, index, lineStripCount, s);
                    }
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
                TerrainStripMeshBuilder.ConnectStripColumns(meshTerL!, quadL + 1, index, baseVertex: 0);
            }

            if (terR) {
                TerrainStripMeshBuilder.ConnectStripColumnsMirrored(meshTerR!, quadR + 1, index, baseVertex: 0);
            }
        }

        var root = new Node3D {
            Name = $"road_{nodeStart.thisOrigin}",
            Position = startPos,
        };

        if (hasRoad && meshRoad is { VertexCount: >= 4, IndexCount: >= 6 }) {
            TryAddSurfaceWithCollision(root,
                "road_mesh", meshRoad, RoadDefLoader.GetRoadMaterialPath(road.matNum), WorldPhysicsLayers.Road);
        }

        if (hasLines && meshLines is { VertexCount: >= 4, IndexCount: >= 6 }) {
            TryAddSurfaceOnly(root, "road_lines", meshLines, RoadDefLoader.GetLineMaterialPath());
        }

        if (hasCenter && meshCenter is { VertexCount: >= 4, IndexCount: >= 6 }) {
            TryAddSurfaceWithCollision(root,
                "center", meshCenter, TerrainDefLoader.GetMaterialPath(road.centerNum), WorldPhysicsLayers.Road);
        }

        if (hasSide && meshSide is { VertexCount: >= 8, IndexCount: >= 6 }) {
            TryAddSurfaceWithCollision(root,
                "side", meshSide, RoadDefLoader.GetRoadSideMaterialPath(road.matNum), WorldPhysicsLayers.Road);
        }

        // 与 Unity 一致：hasSideL 即创建人行道网格，不额外做索引阈值过滤
        if (hasSideL && meshSideL != null) {
            if (meshSideL.IndexCount < 6) {
                CoreLog.Warn(
                    $"road {nodeStart.thisOrigin}: sidewalkL 无三角形 vtx={meshSideL.VertexCount} idx={meshSideL.IndexCount} seg={segmentNum}");
            }
            TryAddSurfaceWithCollision(root,
                "sidewalkL", meshSideL, RoadDefLoader.GetSidewalkMaterialPath(road.dataLeft.sidewalk), WorldPhysicsLayers.Road);
        }

        if (hasSideR && meshSideR != null) {
            if (meshSideR.IndexCount < 6) {
                CoreLog.Warn(
                    $"road {nodeStart.thisOrigin}: sidewalkR 无三角形 vtx={meshSideR.VertexCount} idx={meshSideR.IndexCount} seg={segmentNum}");
            }
            TryAddSurfaceWithCollision(root,
                "sidewalkR", meshSideR, RoadDefLoader.GetSidewalkMaterialPath(road.dataRight.sidewalk), WorldPhysicsLayers.Road);
        }

        if (terL && meshTerL is { VertexCount: >= 4, IndexCount: >= 6 }) {
            TryAddSurfaceWithCollision(root,
                "terrainL", meshTerL, TerrainDefLoader.GetMaterialPath(road.dataLeft.terrMatNum), WorldPhysicsLayers.Terrain);
        }

        if (terR && meshTerR is { VertexCount: >= 4, IndexCount: >= 6 }) {
            TryAddSurfaceWithCollision(root,
                "terrainR", meshTerR, TerrainDefLoader.GetMaterialPath(road.dataRight.terrMatNum), WorldPhysicsLayers.Terrain);
        }

        if (hasRailL && meshRailL is { VertexCount: >= 3, IndexCount: >= 3 }) {
            var railTemplate = RailingDefLoader.GetTemplate(road.dataLeft.railNum);
            TryAddSurfaceWithCollision(root, "railLeft", meshRailL, railTemplate?.MatPath, WorldPhysicsLayers.Road);
        }

        if (hasRailR && meshRailR is { VertexCount: >= 3, IndexCount: >= 3 }) {
            var railTemplate = RailingDefLoader.GetTemplate(road.dataRight.railNum);
            TryAddSurfaceWithCollision(root, "railRight", meshRailR, railTemplate?.MatPath, WorldPhysicsLayers.Road);
        }

        return root.GetChildCount() > 0 ? root : null;
    }

    static void TryAppendTerrainColumn(
        MeshAccumulator meshTer,
        MbdFile mbd,
        MbdFile.Road road,
        uint chainOriginIndex,
        bool isLeft,
        int columnIndex,
        int segmentColumns,
        int rowCount,
        TerrainProfile profile,
        float terrCoef,
        MbdFile.RoadData sideData,
        Vector3 edgePos,
        Vector3 boundaryAdjustment,
        Vector3 right,
        Vector3 rootWorldPos) {
        try {
            // 原版按顶点世界坐标取整查噪声表（docs/terrain-exe-recon.md §5.1）。道路根节点只有平移，
            // 因此世界 XZ = 根节点世界坐标 + 网格局部坐标（路缘点 + 边界修正）。
            var profileAnchor = rootWorldPos + edgePos + boundaryAdjustment;
            var noiseFrame = new TerrainCrossSectionFrame {
                Anchor = new Vec3(profileAnchor.X, 0f, profileAnchor.Z),
                LateralDir = new Vec3(right.X, 0f, right.Z),
                LateralSign = isLeft ? -1f : 1f,
            };

            var rows = TerrainStripMeshBuilder.BuildCrossSection(
                mbd, road, chainOriginIndex, isLeft, columnIndex, segmentColumns, rowCount,
                profile, terrCoef, sideData, noiseFrame);

            TerrainStripMeshBuilder.AppendRoadCrossSection(
                meshTer, edgePos, boundaryAdjustment, right, lateralPositive: !isLeft, rows);
        } catch (Exception e) {
            CoreLog.Warn(
                $"road {chainOriginIndex} terrain{(isLeft ? "L" : "R")} col={columnIndex} failed: {e.Message}");
        }
    }

    static void TryAddSurfaceOnly(Node3D root, string name, MeshAccumulator acc, string? matPath) {
        try {
            AddSurfaceOnly(root, name, acc, matPath);
        } catch (Exception e) {
            CoreLog.Warn($"road surface {name} failed: {e.Message}");
        }
    }

    static void TryAddSurfaceWithCollision(Node3D root, string name, MeshAccumulator acc, string? matPath, uint collisionLayer) {
        try {
            AddSurfaceWithCollision(root, name, acc, matPath, collisionLayer);
        } catch (Exception e) {
            CoreLog.Warn($"road surface {name} failed: {e.Message}");
        }
    }

    /// <summary>CityRoad 路牙在路面外侧水平延伸量（AppendKerbSlice 两段各 0.5m）。</summary>
    const float KerbHorizontalReach = 1.0f;

    static void AppendLineSlice(
        MeshAccumulator acc,
        Vector3 thisPos,
        Vector3 right,
        float vCoord,
        IReadOnlyList<RoadLineStrip> strips,
        RoadLookData look) {
        float halfW = RoadLineUvMapper.StripHalfWidth;
        for (int s = 0; s < strips.Count; s++) {
            var strip = strips[s];
            float u = RoadLineUvMapper.GetAtlasU(strip.Kind, look);
            float lateral = strip.LateralOffset;
            acc.Add(thisPos + (lateral - halfW) * right);
            acc.Add(thisPos + (lateral + halfW) * right);
            acc.AddUv(new Vector2(u, vCoord));
            acc.AddUv(new Vector2(u, vCoord));
        }
    }

    static void ConnectLineStrip(MeshAccumulator acc, int index, int stripCount, int stripIndex) {
        int cur = index * stripCount * 2 + stripIndex * 2;
        int prev = cur - stripCount * 2;
        AddQuadStrip(acc, prev, prev + 1, cur, cur + 1);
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
        RailingSegmentRole role,
        bool useCenterOffset,
        float centerOffset,
        Vector3 p0,
        Vector3 p1,
        Vector3 c1,
        Vector3 c2,
        Vector3 startDir,
        Vector3 endDir,
        bool flipX,
        bool mirrorTemplateX) {
        var template = RailingDefLoader.GetTemplate(railNum);
        if (template == null) {
            return;
        }

        bool use5mScale = segmentLength <= 7.5f;
        var meshTemplate = RailingDefLoader.ResolveVisualMesh(template, use5mScale, role);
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

            // 有路面与仅地形使用的模板朝向不同：有路面需 X 镜像，仅地形保持原始 X
            float templateX = mirrorTemplateX ? -templateVert.x : templateVert.x;
            var localVert = new Vector3(templateX, -templateVert.y, 0f);
            var worldVert = axisX * localVert.X + curveUp * localVert.Y + curveFwd * localVert.Z;
            // Godot ComputeRight 与 Unity curveRight 反向：左侧用负偏移，右侧用正偏移
            float sideSign = flipX ? 1f : -1f;
            float lateralOffset = useCenterOffset ? centerOffset + railOffset : railOffset;
            worldVert += curvePos + sideSign * lateralOffset * curveRight;

            acc.Add(worldVert);
            acc.AddUv(new Vector2(meshTemplate.Uvs[j].x, -meshTemplate.Uvs[j].y));
        }

        for (int j = 0; j < meshTemplate.Triangles.Length; j += 3) {
            int v0 = meshTemplate.Triangles[j] + vertBase;
            int v1 = meshTemplate.Triangles[j + 1] + vertBase;
            int v2 = meshTemplate.Triangles[j + 2] + vertBase;
            bool flipWinding = flipX ^ mirrorTemplateX;
            if (flipWinding) {
                AddTriangleCw(acc, v0, v2, v1);
            } else {
                AddTriangleCw(acc, v0, v1, v2);
            }
        }
    }

    /// <summary>Decal overlay surface without collision (e.g. road line markings).</summary>
    static void AddSurfaceOnly(Node3D root, string name, MeshAccumulator acc, string? matPath) {
        var mesh = acc.BuildArrayMesh();
        var meshInstance = new MeshInstance3D {
            Name = name,
            Mesh = mesh,
            GIMode = GeometryInstance3D.GIModeEnum.Static,
        };
        ApplyMaterial(meshInstance, matPath);
        root.AddChild(meshInstance);
    }

    /// <summary>在道路根下直接挂 MeshInstance3D（与旧版 CreateMeshInstance 命名一致）+ 碰撞体兄弟节点。</summary>
    static void AddSurfaceWithCollision(Node3D root, string name, MeshAccumulator acc, string? matPath, uint collisionLayer) {
        var mesh = acc.BuildArrayMesh();
        var meshInstance = new MeshInstance3D {
            Name = name,
            Mesh = mesh,
            GIMode = GeometryInstance3D.GIModeEnum.Static,
        };
        ApplyMaterial(meshInstance, matPath);
        root.AddChild(meshInstance);
        root.AddChild(RoadCollisionBuilder.CreateStaticBody(mesh, collisionLayer, name + "_col"));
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

    /// <summary>横跨型条带（单向路面、中央隔离带）：prev(a,b) → cur(c,d)。</summary>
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

    static void ConnectCenterStrip(MeshAccumulator acc, int index) => ConnectRoadStrip(acc, index);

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

