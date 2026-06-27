using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.World;

/// <summary>Procedural building placement along MBD building spline nodes.</summary>
public static class BuildingSpawner {
    const float MinSpacing = 1.0f;
    const float MaxSpacing = 18f;
    const float FallbackSpacing = 8f;
    const float MinCenterFillRatio = 0.95f;
    const float MinLegacyTailFillRatio = 0.35f;
    const int CurveProbeSamples = 96;

    static readonly HashSet<string> FailedPaths = new();

    public static void ClearCache() {
        BuildingSpawnerCache.Clear();
        FailedPaths.Clear();
    }

    public static Node3D? Spawn(MbdFile mbd, MbdFile.Building building, uint originIndex) {
        if (!BuildingDefLoader.HasCatalog) {
            return null;
        }

        if (building.index0 >= mbd.nodes.Length || building.index1 >= mbd.nodes.Length) {
            return null;
        }

        if (building.models.Length == 0) {
            return null;
        }

        var chain = ResolveBuildingChain(mbd, originIndex, building);
        uint chainHead = chain[0].OriginIndex;
        if (chain.Count > 1 && originIndex != chainHead) {
            return null;
        }

        var curveSamples = BuildChainCurveSamples(mbd, chain);
        if (curveSamples.Count == 0) {
            return null;
        }

        var originRanges = BuildOriginRanges(mbd, chain, curveSamples);
        if (originRanges.Count == 0) {
            return null;
        }

        var visualAcc = new MeshAccumulator();
        var collAcc = new MeshAccumulator();
        string? matPath = null;

        for (int i = 0; i < originRanges.Count; i++) {
            var (segmentBuilding, rangeStart, rangeEnd) = originRanges[i];
            bool includeStart = i == 0;
            bool includeEnd = i == originRanges.Count - 1;
            bool flipX = ShouldFlipBuildingX(mbd, segmentBuilding);

            if (!AppendBuildingForOriginRange(
                    visualAcc, collAcc, segmentBuilding, curveSamples,
                    rangeStart, rangeEnd, flipX, includeStart, includeEnd, ref matPath)) {
                continue;
            }
        }

        if (visualAcc.VertexCount < 3 || visualAcc.IndexCount < 3) {
            return null;
        }

        string name = chain.Count > 1
            ? $"building_chain_{chainHead}_{chain[^1].OriginIndex}_{chain[0].Building.buildingNum}"
            : $"building_{originIndex}_{chain[0].Building.buildingNum}";
        var root = new Node3D { Name = name };
        root.AddChild(CreateSurface("building_mesh", visualAcc, collAcc, matPath));
        return root;
    }

    static bool AppendBuildingForOriginRange(
        MeshAccumulator visualAcc,
        MeshAccumulator collAcc,
        MbdFile.Building building,
        List<SegmentSample> curveSamples,
        float rangeStart,
        float rangeEnd,
        bool flipX,
        bool includeStart,
        bool includeEnd,
        ref string? matPath) {
        if (building.models.Length == 0) {
            return false;
        }

        var firstTemplates = GetOrLoadTemplates(building.models[0].modelNum, SelectLook(building.models[0]));
        if (firstTemplates == null) {
            return false;
        }

        bool added = false;
        if (firstTemplates.HasSegmentedLayout) {
            added = AppendSegmentedLayout(
                visualAcc, collAcc, building, curveSamples,
                rangeStart, rangeEnd, flipX, includeStart, includeEnd);
            matPath ??= firstTemplates.MatPath;
        } else if (firstTemplates.HasCenterOnlyLayout) {
            TileCenterSegment(visualAcc, collAcc, firstTemplates, curveSamples, rangeStart, rangeEnd, flipX);
            matPath ??= firstTemplates.MatPath;
            added = true;
        } else {
            int styleIndex = 0;
            float currentDistance = rangeStart;
            while (currentDistance < rangeEnd - 1e-4f) {
                var modelData = building.models[styleIndex % building.models.Length];
                bool useFirstBuilding = includeStart
                    && styleIndex == 0
                    && building.firstBuilding != 0xFFFFFFFF
                    && building.firstBuilding <= byte.MaxValue;
                byte modelNum = useFirstBuilding ? (byte)building.firstBuilding : modelData.modelNum;
                int materialLook = useFirstBuilding && building.fbLook != 0xFFFFFFFF
                    ? (int)building.fbLook
                    : 0;
                styleIndex++;

                bool includeAcc = !GameFlags.GetFlag(building.flag, 1u);
                var templates = GetOrLoadCompositeTemplates(modelNum, materialLook, modelData, includeAcc)
                    ?? GetOrLoadTemplates(modelNum, materialLook);
                if (templates?.LegacyVisual == null) {
                    currentDistance += FallbackSpacing;
                    continue;
                }

                float spacing = GetSpacingForModel(templates.LegacyVisual, building.length);
                float endDistance = Mathf.Min(currentDistance + spacing, rangeEnd);
                float pieceLength = endDistance - currentDistance;
                if (pieceLength <= MinSpacing
                    || (added && pieceLength < spacing * MinLegacyTailFillRatio)) {
                    break;
                }

                AppendRigidBuildingSegment(visualAcc, templates.LegacyVisual, curveSamples, currentDistance, endDistance, flipX);
                if (templates.LegacyCollider != null) {
                    AppendRigidBuildingSegment(collAcc, templates.LegacyCollider, curveSamples, currentDistance, endDistance, flipX);
                }
                matPath ??= templates.LegacyVisual.MatPath;
                added = true;
                currentDistance = endDistance;
            }
        }

        return added;
    }

    static bool AppendSegmentedLayout(
        MeshAccumulator visualAcc,
        MeshAccumulator collAcc,
        MbdFile.Building building,
        List<SegmentSample> curveSamples,
        float rangeStart,
        float rangeEnd,
        bool flipX,
        bool includeStart,
        bool includeEnd) {
        int modelCount = building.models.Length;
        if (modelCount == 0) {
            return false;
        }

        float totalLength = rangeEnd - rangeStart;
        if (totalLength <= 1e-4f) {
            return false;
        }

        var startModel = building.models[0];
        var startTemplates = GetOrLoadTemplates(startModel.modelNum, SelectLook(startModel));
        if (startTemplates?.Start?.Visual == null) {
            return false;
        }

        if (!includeStart && !includeEnd) {
            TileCenterSegment(visualAcc, collAcc, startTemplates, curveSamples, rangeStart, rangeEnd, flipX);
            return visualAcc.VertexCount >= 3;
        }

        if (modelCount == 1) {
            if (includeStart && includeEnd) {
                TileCenterSegment(visualAcc, collAcc, startTemplates, curveSamples, rangeStart, rangeEnd, flipX);
            } else if (includeStart) {
                float onlyStartLen = startTemplates.Start.Visual.LengthZ;
                float singlePieceEnd = Mathf.Min(rangeStart + onlyStartLen, rangeEnd);
                AppendSegmentPair(
                    visualAcc, collAcc, startTemplates.Start,
                    curveSamples, rangeStart, singlePieceEnd, flipX);
                if (singlePieceEnd < rangeEnd - 1e-4f) {
                    TileCenterSegment(visualAcc, collAcc, startTemplates, curveSamples, singlePieceEnd, rangeEnd, flipX);
                }
            } else if (includeEnd) {
                float onlyEndLen = startTemplates.End?.Visual?.LengthZ ?? 0f;
                float singlePieceBegin = Mathf.Max(rangeStart, rangeEnd - onlyEndLen);
                if (singlePieceBegin > rangeStart + 1e-4f) {
                    TileCenterSegment(visualAcc, collAcc, startTemplates, curveSamples, rangeStart, singlePieceBegin, flipX);
                }
                if (onlyEndLen > 1e-4f && startTemplates.End?.Visual != null) {
                    AppendSegmentPair(
                        visualAcc, collAcc, startTemplates.End,
                        curveSamples, singlePieceBegin, rangeEnd, flipX);
                }
            }
            return visualAcc.VertexCount >= 3;
        }

        float startLen = startTemplates.Start.Visual.LengthZ;
        float endLen = 0f;
        BuildingModelTemplates? endTemplates = startTemplates;
        if (modelCount >= 2) {
            var endModel = building.models[modelCount - 1];
            endTemplates = GetOrLoadTemplates(endModel.modelNum, SelectLook(endModel)) ?? startTemplates;
            endLen = includeEnd ? endTemplates.End?.Visual?.LengthZ ?? 0f : 0f;
        }

        if (!includeStart) {
            startLen = 0f;
        }
        if (!includeEnd) {
            endLen = 0f;
        }

        float pieceStartEnd = rangeStart + Mathf.Min(startLen, totalLength);
        float pieceEndBegin = rangeEnd - Mathf.Min(endLen, totalLength);
        if (pieceEndBegin < pieceStartEnd) {
            pieceEndBegin = pieceStartEnd;
        }

        var centerLen = Mathf.Max(startTemplates.Center?.Visual?.LengthZ ?? FallbackSpacing, MinSpacing);

        var middlePieces = new List<(BuildingSegmentTemplates segment, float d0, float d1)>();
        float centerDistance = pieceStartEnd;
        bool useExplicitCenterModels = includeStart && includeEnd;
        int centerCount = useExplicitCenterModels ? Math.Max(0, modelCount - 2) : 0;
        for (int i = 0; i < centerCount; i++) {
            var centerModel = building.models[1 + i];
            var centerTemplates = GetOrLoadTemplates(centerModel.modelNum, SelectLook(centerModel)) ?? startTemplates;
            var centerSegment = centerTemplates.Center;
            if (centerSegment?.Visual == null) {
                continue;
            }

            float segmentLen = centerSegment.Visual.LengthZ;
            float centerEnd = i == centerCount - 1
                ? pieceEndBegin
                : Mathf.Min(centerDistance + segmentLen, pieceEndBegin);
            if (centerEnd <= centerDistance + 1e-4f) {
                break;
            }

            middlePieces.Add((centerSegment, centerDistance, centerEnd));
            centerDistance = centerEnd;
        }

        float gap = pieceEndBegin - centerDistance;
        bool tileCenterFill = false;
        if (gap > 1e-3f && startTemplates.Center?.Visual != null) {
            if (gap >= centerLen * MinCenterFillRatio) {
                tileCenterFill = true;
            } else {
                AbsorbGapIntoNeighbors(ref pieceStartEnd, ref pieceEndBegin, ref middlePieces, gap);
                centerDistance = middlePieces.Count > 0 ? middlePieces[^1].d1 : pieceStartEnd;
            }
        }

        if (includeStart) {
            AppendSegmentPair(
                visualAcc, collAcc,
                startTemplates.Start,
                curveSamples, rangeStart, pieceStartEnd, flipX);
        }

        foreach (var (segment, d0, d1) in middlePieces) {
            AppendSegmentPair(visualAcc, collAcc, segment, curveSamples, d0, d1, flipX);
        }

        if (tileCenterFill) {
            TileCenterSegment(
                visualAcc, collAcc, startTemplates, curveSamples, centerDistance, pieceEndBegin, flipX,
                stretchTailToEnd: true);
        } else if ((!includeStart || !includeEnd) && centerDistance < pieceEndBegin - 1e-4f) {
            // 链式 origin 分段：中间段不 absorb 小缝隙，连续 center 铺满至拼接点
            TileCenterSegment(
                visualAcc, collAcc, startTemplates, curveSamples, centerDistance, pieceEndBegin, flipX);
        }

        if (includeEnd && endTemplates?.End?.Visual != null && endLen > 1e-4f) {
            AppendSegmentPair(
                visualAcc, collAcc,
                endTemplates.End,
                curveSamples, pieceEndBegin, rangeEnd, flipX);
        }

        return visualAcc.VertexCount >= 3;
    }

    static void AbsorbGapIntoNeighbors(
        ref float pieceStartEnd,
        ref float pieceEndBegin,
        ref List<(BuildingSegmentTemplates segment, float d0, float d1)> middlePieces,
        float gap) {
        if (gap <= 1e-3f) {
            return;
        }

        float half = gap * 0.5f;
        if (middlePieces.Count == 0) {
            pieceStartEnd += half;
            pieceEndBegin -= half;
            return;
        }

        var last = middlePieces[^1];
        middlePieces[^1] = (last.segment, last.d0, last.d1 + half);
        pieceEndBegin -= half;
    }

    static void TileCenterSegment(
        MeshAccumulator visualAcc,
        MeshAccumulator collAcc,
        BuildingModelTemplates templates,
        List<SegmentSample> curveSamples,
        float startDistance,
        float endDistance,
        bool flipX,
        bool stretchTailToEnd = false) {
        var centerSegment = templates.Center;
        if (centerSegment?.Visual == null) {
            return;
        }

        float centerLen = Mathf.Max(centerSegment.Visual.LengthZ, MinSpacing);
        float currentDistance = startDistance;
        while (currentDistance < endDistance - 1e-4f) {
            float remaining = endDistance - currentDistance;
            float pieceEnd;
            if (stretchTailToEnd && (remaining <= centerLen
                    || remaining - centerLen < centerLen * MinCenterFillRatio)) {
                pieceEnd = endDistance;
            } else {
                pieceEnd = Mathf.Min(currentDistance + centerLen, endDistance);
            }

            AppendSegmentPair(visualAcc, collAcc, centerSegment, curveSamples, currentDistance, pieceEnd, flipX);
            if (pieceEnd <= currentDistance + 1e-4f) {
                break;
            }
            currentDistance = pieceEnd;
        }
    }

    static void AppendSegmentPair(
        MeshAccumulator visualAcc,
        MeshAccumulator collAcc,
        BuildingSegmentTemplates segment,
        List<SegmentSample> curveSamples,
        float startDistance,
        float endDistance,
        bool flipX) {
        if (segment.Visual != null) {
            AppendBuildingSegment(visualAcc, segment.Visual, curveSamples, startDistance, endDistance, flipX);
        }
        if (segment.Collider != null) {
            AppendBuildingSegment(collAcc, segment.Collider, curveSamples, startDistance, endDistance, flipX);
        }
    }

    sealed class SegmentSample {
        public Vector3 Position;
        public Vector3 Forward;
        public float Distance;
    }

    static List<SegmentSample> BuildChainCurveSamples(
        MbdFile mbd,
        IReadOnlyList<(uint OriginIndex, MbdFile.Building Building)> chain) {
        var merged = new List<SegmentSample>();
        foreach (var (_, segmentBuilding) in chain) {
            AppendCurveSegment(merged, BuildCurveSamples(mbd, segmentBuilding));
        }
        RecomputeCurveDistances(merged);
        return merged;
    }

    static void AppendCurveSegment(List<SegmentSample> merged, List<SegmentSample> segment) {
        if (segment.Count == 0) {
            return;
        }

        int start = 0;
        if (merged.Count > 0) {
            var last = merged[^1];
            if (last.Position.DistanceTo(segment[0].Position) < 0.05f) {
                start = 1;
            }
        }

        for (int i = start; i < segment.Count; i++) {
            merged.Add(new SegmentSample {
                Position = segment[i].Position,
                Forward = segment[i].Forward,
                Distance = 0f,
            });
        }
    }

    static void RecomputeCurveDistances(List<SegmentSample> samples) {
        if (samples.Count == 0) {
            return;
        }

        samples[0].Distance = 0f;
        for (int i = 1; i < samples.Count; i++) {
            samples[i].Distance = samples[i - 1].Distance + samples[i - 1].Position.DistanceTo(samples[i].Position);
        }
    }

    /// <summary>按 origin 链分段：每段起止落在对应 building 的 index0/index1 节点弧长上。</summary>
    static List<(MbdFile.Building Building, float Start, float End)> BuildOriginRanges(
        MbdFile mbd,
        IReadOnlyList<(uint OriginIndex, MbdFile.Building Building)> chain,
        List<SegmentSample> curveSamples) {
        var ranges = new List<(MbdFile.Building, float, float)>();
        float curveEnd = curveSamples[^1].Distance;

        for (int i = 0; i < chain.Count; i++) {
            var building = chain[i].Building;
            if (building.index0 >= mbd.nodes.Length || building.index1 >= mbd.nodes.Length) {
                continue;
            }

            float rangeStart = i == 0
                ? 0f
                : FindDistanceAtPosition(curveSamples, FsVec.ToGodot(mbd.nodes[building.index0].position));
            float rangeEnd = i == chain.Count - 1
                ? curveEnd
                : FindDistanceAtPosition(curveSamples, FsVec.ToGodot(mbd.nodes[building.index1].position));

            rangeStart = Mathf.Clamp(rangeStart, 0f, curveEnd);
            rangeEnd = Mathf.Clamp(rangeEnd, rangeStart, curveEnd);
            if (rangeEnd <= rangeStart + 1e-4f) {
                continue;
            }

            ranges.Add((building, rangeStart, rangeEnd));
        }

        return ranges;
    }

    static float FindDistanceAtPosition(List<SegmentSample> samples, Vector3 position) {
        if (samples.Count == 0) {
            return 0f;
        }

        float bestDistance = samples[0].Distance;
        float bestError = samples[0].Position.DistanceTo(position);
        for (int i = 1; i < samples.Count; i++) {
            float error = samples[i].Position.DistanceTo(position);
            if (error < bestError) {
                bestError = error;
                bestDistance = samples[i].Distance;
            }
        }

        return bestDistance;
    }

    static List<(uint OriginIndex, MbdFile.Building Building)> ResolveBuildingChain(
        MbdFile mbd,
        uint originIndex,
        MbdFile.Building building) {
        uint head = originIndex;
        var headBuilding = building;
        while (true) {
            var previous = FindPreviousBuildingInChain(mbd, head, headBuilding);
            if (previous == null) {
                break;
            }

            head = previous.Value;
            headBuilding = (MbdFile.Building)mbd.origins[head];
        }

        var chain = new List<(uint OriginIndex, MbdFile.Building Building)> {
            (head, headBuilding),
        };

        uint tail = head;
        var tailBuilding = headBuilding;
        while (true) {
            var next = FindNextBuildingInChain(mbd, tail, tailBuilding);
            if (next == null) {
                break;
            }

            tail = next.Value;
            tailBuilding = (MbdFile.Building)mbd.origins[tail];
            chain.Add((tail, tailBuilding));
        }

        return chain;
    }

    static bool CanChainBuildings(MbdFile.Building left, MbdFile.Building right) {
        if (left.buildingNum != right.buildingNum) {
            return false;
        }

        if (left.models.Length == 0 || right.models.Length == 0) {
            return false;
        }

        if (left.models[0].modelNum != right.models[0].modelNum) {
            return false;
        }

        return GameFlags.GetFlag(left.flag, 1u) == GameFlags.GetFlag(right.flag, 1u);
    }

    static bool ShouldFlipBuildingX(MbdFile mbd, MbdFile.Building building) {
        if (building.index0 >= mbd.nodes.Length
            || building.index1 >= mbd.nodes.Length
            || building.index2 >= mbd.nodes.Length) {
            return false;
        }

        var p0 = FsVec.ToGodot(mbd.nodes[building.index0].position);
        var p1 = FsVec.ToGodot(mbd.nodes[building.index1].position);
        var p2 = FsVec.ToGodot(mbd.nodes[building.index2].position);
        var forward = p1 - p0;
        forward.Y = 0f;
        if (forward.LengthSquared() < 1e-8f) {
            forward = FsVec.ToGodot(mbd.nodes[building.index0].direction);
            forward.Y = 0f;
        }
        if (forward.LengthSquared() < 1e-8f) {
            return false;
        }

        var right = ComputeRight(forward.Normalized());
        var side = p2 - p0;
        side.Y = 0f;
        if (side.LengthSquared() < 1e-8f) {
            return false;
        }

        return side.Dot(right) < 0f;
    }

    static uint? FindPreviousBuildingInChain(MbdFile mbd, uint originIndex, MbdFile.Building building) {
        if (originIndex == 0) {
            return null;
        }

        uint candidate = originIndex - 1;
        if (candidate >= mbd.originCount) {
            return null;
        }

        if (mbd.origins[candidate] is not MbdFile.Building other) {
            return null;
        }

        if (other.index1 != building.index0 || !CanChainBuildings(other, building)) {
            return null;
        }

        return candidate;
    }

    static uint? FindNextBuildingInChain(MbdFile mbd, uint originIndex, MbdFile.Building building) {
        uint candidate = originIndex + 1;
        if (candidate >= mbd.originCount) {
            return null;
        }

        if (mbd.origins[candidate] is not MbdFile.Building other) {
            return null;
        }

        if (other.index0 != building.index1 || !CanChainBuildings(building, other)) {
            return null;
        }

        return candidate;
    }

    static List<SegmentSample> BuildCurveSamples(MbdFile mbd, MbdFile.Building building) {
        var result = new List<SegmentSample>();

        if (building.index0 < mbd.nodes.Length && building.index1 < mbd.nodes.Length) {
            SampleBezierSegment(mbd.nodes[building.index0], mbd.nodes[building.index1], result);
        }

        if (result.Count == 0) {
            var node = mbd.nodes[building.index0];
            var dir = FsVec.ToGodot(node.direction);
            dir.Y = 0f;
            if (dir.LengthSquared() < 1e-8f) {
                dir = Vector3.Forward;
            } else {
                dir = dir.Normalized();
            }
            result.Add(new SegmentSample {
                Position = FsVec.ToGodot(node.position),
                Forward = dir,
                Distance = 0f,
            });
        }

        return result;
    }

    static void SampleBezierSegment(MbdNode start, MbdNode end, List<SegmentSample> result) {
        var p0 = FsVec.ToGodot(start.position);
        var p1 = FsVec.ToGodot(end.position);
        float chord = p0.DistanceTo(p1);
        if (chord < 0.01f) {
            return;
        }

        float tangentLen = Mathf.Max(chord / 3f, 2f);
        var startDir = FsVec.ToGodot(start.direction);
        var endDir = FsVec.ToGodot(end.direction);
        startDir.Y = 0f;
        endDir.Y = 0f;
        var c1 = p0 + startDir * tangentLen;
        var c2 = p1 - endDir * tangentLen;

        float running = 0f;
        Vector3 prev = p0;
        for (int i = 0; i <= CurveProbeSamples; i++) {
            float t = i / (float)CurveProbeSamples;
            var pos = CubicBezier(p0, p1, c1, c2, t);
            pos.Y = Mathf.Lerp(p0.Y, p1.Y, t);
            var tangent = CubicBezierTangent(p0, p1, c1, c2, t);
            tangent.Y = 0f;
            if (tangent.LengthSquared() < 1e-8f) {
                tangent = endDir.LengthSquared() > 1e-8f ? endDir : Vector3.Forward;
            }
            tangent = tangent.Normalized();

            if (i > 0) {
                running += prev.DistanceTo(pos);
            }

            result.Add(new SegmentSample {
                Position = pos,
                Forward = tangent,
                Distance = running,
            });
            prev = pos;
        }
    }

    static SegmentSample SampleAtDistance(List<SegmentSample> samples, float distance) {
        if (samples.Count == 0) {
            return new SegmentSample { Position = Vector3.Zero, Forward = Vector3.Forward, Distance = 0f };
        }
        if (distance <= 0f) {
            return samples[0];
        }
        if (distance >= samples[^1].Distance) {
            return samples[^1];
        }

        for (int i = 1; i < samples.Count; i++) {
            var a = samples[i - 1];
            var b = samples[i];
            if (distance > b.Distance) {
                continue;
            }

            float segmentLength = b.Distance - a.Distance;
            if (segmentLength < 1e-5f) {
                return b;
            }

            float t = (distance - a.Distance) / segmentLength;
            var forward = a.Forward.Lerp(b.Forward, t);
            if (forward.LengthSquared() < 1e-8f) {
                forward = b.Forward;
            } else {
                forward = forward.Normalized();
            }
            return new SegmentSample {
                Position = a.Position.Lerp(b.Position, t),
                Forward = forward,
                Distance = distance,
            };
        }

        return samples[^1];
    }

    static void AppendBuildingSegment(
        MeshAccumulator acc,
        BuildingMeshTemplate template,
        List<SegmentSample> curveSamples,
        float startDistance,
        float endDistance,
        bool flipX) {
        float templateLength = template.LengthZ;
        int vertBase = acc.VertexCount;

        for (int j = 0; j < template.Vertices.Length; j++) {
            var templateVert = template.Vertices[j];
            float vertexProgress = templateLength > 1e-5f
                ? (templateVert.z - template.MinZ) / templateLength
                : 0f;
            float distance = Mathf.Lerp(startDistance, endDistance, vertexProgress);
            var sample = SampleAtDistance(curveSamples, distance);

            var curveFwd = sample.Forward.LengthSquared() > 1e-8f ? sample.Forward.Normalized() : Vector3.Forward;
            var curveRight = ComputeRight(curveFwd);
            var curveUp = curveFwd.Cross(curveRight);
            var axisX = flipX ? -curveRight : curveRight;

            var localVert = new Vector3(templateVert.x, -templateVert.y, 0f);
            var worldVert = axisX * localVert.X + curveUp * localVert.Y + curveFwd * localVert.Z + sample.Position;
            acc.Add(worldVert);
            acc.AddUv(new Vector2(template.Uvs[j].x, -template.Uvs[j].y));
        }

        for (int j = 0; j < template.Triangles.Length; j += 3) {
            int v0 = template.Triangles[j] + vertBase;
            int v1 = template.Triangles[j + 1] + vertBase;
            int v2 = template.Triangles[j + 2] + vertBase;
            if (flipX) {
                AddTriangleCw(acc, v0, v2, v1);
            } else {
                AddTriangleCw(acc, v0, v1, v2);
            }
        }
    }

    static void AppendRigidBuildingSegment(
        MeshAccumulator acc,
        BuildingMeshTemplate template,
        List<SegmentSample> curveSamples,
        float startDistance,
        float endDistance,
        bool flipX) {
        float templateLength = template.LengthZ;
        float targetLength = Mathf.Max(endDistance - startDistance, 0f);
        float scaleZ = templateLength > 1e-5f ? targetLength / templateLength : 1f;
        var sample = SampleAtDistance(curveSamples, startDistance);
        var curveFwd = sample.Forward.LengthSquared() > 1e-8f ? sample.Forward.Normalized() : Vector3.Forward;
        var curveRight = ComputeRight(curveFwd);
        var curveUp = curveFwd.Cross(curveRight);
        var axisX = flipX ? -curveRight : curveRight;
        int vertBase = acc.VertexCount;

        for (int j = 0; j < template.Vertices.Length; j++) {
            var templateVert = template.Vertices[j];
            var localVert = new Vector3(
                templateVert.x,
                -templateVert.y,
                (templateVert.z - template.MinZ) * scaleZ);
            var worldVert = axisX * localVert.X + curveUp * localVert.Y + curveFwd * localVert.Z + sample.Position;
            acc.Add(worldVert);
            acc.AddUv(new Vector2(template.Uvs[j].x, -template.Uvs[j].y));
        }

        for (int j = 0; j < template.Triangles.Length; j += 3) {
            int v0 = template.Triangles[j] + vertBase;
            int v1 = template.Triangles[j + 1] + vertBase;
            int v2 = template.Triangles[j + 2] + vertBase;
            if (flipX) {
                AddTriangleCw(acc, v0, v2, v1);
            } else {
                AddTriangleCw(acc, v0, v1, v2);
            }
        }
    }

    static Node3D CreateSurface(string name, MeshAccumulator visualAcc, MeshAccumulator collAcc, string? matPath) {
        var root = new Node3D { Name = name };
        var visualMesh = visualAcc.BuildArrayMesh();
        var meshInstance = new MeshInstance3D { Name = name + "_mesh", Mesh = visualMesh };
        ApplyMaterial(meshInstance, matPath);
        root.AddChild(meshInstance);

        if (collAcc.VertexCount >= 3 && collAcc.IndexCount >= 3) {
            var collMesh = collAcc.BuildArrayMesh();
            root.AddChild(RoadCollisionBuilder.CreateStaticBody(collMesh, WorldPhysicsLayers.Terrain, name + "_col"));
        }

        return root;
    }

    static void ApplyMaterial(MeshInstance3D meshInstance, string? matPath) {
        if (!string.IsNullOrEmpty(matPath)) {
            try {
                meshInstance.MaterialOverride = MatMaterialFactory.Create(Cache.LoadMat(matPath));
                return;
            } catch (Exception e) {
                CoreLog.Warn($"Building material load failed path={matPath}: {e.Message}");
            }
        }
        meshInstance.MaterialOverride = new StandardMaterial3D {
            AlbedoColor = new Color(0.5f, 0.5f, 0.5f),
        };
    }

    static int SelectLook(MbdFile.Building.ModelData modelData) {
        if (modelData.baseLook != 0) {
            return modelData.baseLook;
        }
        if (modelData.topLook != 0) {
            return modelData.topLook;
        }
        if (modelData.accLook != 0) {
            return modelData.accLook;
        }
        return 0;
    }

    static BuildingModelTemplates? GetOrLoadCompositeTemplates(
        byte modelNum,
        int materialLook,
        MbdFile.Building.ModelData modelData,
        bool includeAcc) {
        var entry = BuildingDefLoader.GetModel(modelNum);
        if (entry == null) {
            return null;
        }

        int lookIndex = materialLook != 0 ? materialLook : entry.LookIndex;
        string normalized = GamePaths.NormalizeRelativePath(entry.PmdPath);
        string cacheKey = $"{normalized}|{lookIndex}|base{modelData.baseLook}|top{modelData.topLook}|acc{modelData.accLook}|includeAcc{includeAcc}";

        if (BuildingSpawnerCache.TryGetTemplates(cacheKey, out var cached)) {
            return cached;
        }

        if (!BuildingMeshTemplateLoader.TryLoadComposite(
                entry.PmdPath,
                lookIndex,
                modelData.baseLook,
                modelData.topLook,
                modelData.accLook,
                includeAcc: includeAcc,
                out var templates)) {
            return null;
        }

        BuildingSpawnerCache.StoreTemplates(cacheKey, templates);
        return templates;
    }

    static BuildingModelTemplates? GetOrLoadTemplates(byte modelNum, int lookNum) {
        var entry = BuildingDefLoader.GetModel(modelNum);
        if (entry == null) {
            return null;
        }

        int lookIndex = lookNum != 0 ? lookNum : entry.LookIndex;
        string normalized = GamePaths.NormalizeRelativePath(entry.PmdPath);
        string cacheKey = $"{normalized}|{lookIndex}";

        if (BuildingSpawnerCache.TryGetTemplates(cacheKey, out var cached)) {
            return cached;
        }

        if (!BuildingMeshTemplateLoader.TryLoad(entry.PmdPath, lookIndex, out var templates)) {
            LogFailedPathOnce(modelNum, normalized);
            return null;
        }

        BuildingSpawnerCache.StoreTemplates(cacheKey, templates);
        return templates;
    }

    static float GetSpacingForModel(BuildingMeshTemplate template, float buildingLength) {
        float spacing = template.LengthZ;
        if (spacing <= 0f) {
            spacing = buildingLength > 0f ? buildingLength : FallbackSpacing;
        }
        return Mathf.Clamp(spacing, MinSpacing, MaxSpacing);
    }

    static void AddTriangleCw(MeshAccumulator acc, int a, int b, int c) {
        acc.AddTriangle(a, c, b);
    }

    static void LogFailedPathOnce(byte modelNum, string detail) {
        if (!FailedPaths.Add($"{modelNum}|{detail}")) {
            return;
        }
        CoreLog.Warn($"Building model {modelNum} skipped: {detail}");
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

static class BuildingSpawnerCache {
    static readonly Dictionary<string, BuildingModelTemplates> Templates = new();

    public static bool TryGetTemplates(string key, out BuildingModelTemplates templates) =>
        Templates.TryGetValue(key, out templates!);

    public static void StoreTemplates(string key, BuildingModelTemplates templates) => Templates[key] = templates;

    public static void Clear() => Templates.Clear();
}
