using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.World;

/// <summary>Debug overlay for PDD lane curves and connection nodes on prefab junctions.</summary>
public static class PrefabLaneDebugBuilder {
    public const string DebugRootName = "lane_debug";
    public const string MeshChildName = "mesh";

    const float GroundLift = 0.05f;
    const float CurveHalfWidth = 0.04f;
    /// <summary>Transparent lead-in at the start of each curve segment.</summary>
    const float SegmentGapRatio = 0.12f;
    const float DirLineHalfWidth = 0.02f;
    const float DirLineLength = 1.5f;
    static readonly Vector3 NodeBoxSize = new(0.25f, 0.08f, 0.25f);

    static readonly Color LaneGreen = new(0.12f, 1f, 0.18f);
    static readonly Color InNodeColor = new(1f, 0.2f, 0.2f);
    static readonly Color OutNodeColor = new(0.2f, 1f, 0.2f);
    static readonly Color JunctionNodeColor = new(1f, 0.9f, 0.1f);
    static readonly Color OrphanNodeColor = new(0.6f, 0.6f, 0.6f);
    static readonly Color DirLineColor = new(0.35f, 0.45f, 1f);

    public static void Build(Node3D meshParent, PddFile pdd) {
        var existing = meshParent.GetNodeOrNull(DebugRootName);
        existing?.QueueFree();

        var root = new Node3D { Name = DebugRootName };
        meshParent.AddChild(root);

        BuildCurves(root, pdd);
        BuildNodes(root, pdd);
    }

    static void BuildCurves(Node3D root, PddFile pdd) {
        var acc = new MeshAccumulator();
        for (int i = 0; i < pdd.curve.Length; i++) {
            var samples = PddCurveSampler.SampleCurve(pdd.curve[i]);
            if (samples == null || samples.Count < 2) {
                continue;
            }

            AppendPolylineStrip(acc, samples, CurveHalfWidth);
        }

        BuildNodeConnectors(acc, pdd);

        if (acc.VertexCount == 0) {
            return;
        }

        var meshInstance = new MeshInstance3D {
            Name = "lane_curves",
            Mesh = acc.BuildArrayMesh(),
            MaterialOverride = CreateVertexColorUnlitMaterial(),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            GIMode = GeometryInstance3D.GIModeEnum.Disabled,
        };
        root.AddChild(meshInstance);
    }

    static void BuildNodeConnectors(MeshAccumulator acc, PddFile pdd) {
        for (int nodeIndex = 0; nodeIndex < pdd.node.Length; nodeIndex++) {
            var node = pdd.node[nodeIndex];
            for (int slot = 0; slot < 8; slot++) {
                int inIdx = node.inLane[slot];
                int outIdx = node.outLane[slot];
                if (inIdx < 0 || inIdx >= pdd.curveCount || outIdx < 0 || outIdx >= pdd.curveCount) {
                    continue;
                }

                if (inIdx == outIdx) {
                    continue;
                }

                var samples = PddCurveSampler.SampleNodeConnector(node, pdd.curve[inIdx], pdd.curve[outIdx]);
                if (samples == null || samples.Count < 2) {
                    continue;
                }

                AppendPolylineStrip(acc, samples, CurveHalfWidth);
            }
        }
    }

    static void BuildNodes(Node3D root, PddFile pdd) {
        for (int i = 0; i < pdd.node.Length; i++) {
            var node = pdd.node[i];
            var pos = Lift(FsVec.ToGodot(node.pos));
            bool hasIn = HasValidLane(node.inLane, pdd.curveCount);
            bool hasOut = HasValidLane(node.outLane, pdd.curveCount);

            var color = hasIn && hasOut
                ? JunctionNodeColor
                : hasOut
                    ? OutNodeColor
                    : hasIn
                        ? InNodeColor
                        : OrphanNodeColor;

            var marker = new MeshInstance3D {
                Name = $"lane_node_{i}",
                Position = pos,
                Mesh = new BoxMesh { Size = NodeBoxSize },
                MaterialOverride = CreateUnlitMaterial(color),
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                GIMode = GeometryInstance3D.GIModeEnum.Disabled,
            };
            root.AddChild(marker);

            var dir = FsVec.ToGodot(node.dir);
            if (dir.LengthSquared() < 1e-8f) {
                continue;
            }

            var dirEnd = Lift(pos + dir.Normalized() * DirLineLength);
            var acc = new MeshAccumulator();
            AppendSegmentStrip(acc, pos, dirEnd, DirLineHalfWidth);
            if (acc.VertexCount == 0) {
                continue;
            }

            var dirLine = new MeshInstance3D {
                Name = $"lane_node_dir_{i}",
                Mesh = acc.BuildArrayMesh(),
                MaterialOverride = CreateUnlitMaterial(DirLineColor),
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                GIMode = GeometryInstance3D.GIModeEnum.Disabled,
            };
            root.AddChild(dirLine);
        }
    }

    static bool HasValidLane(int[] lanes, int curveCount) {
        for (int i = 0; i < lanes.Length; i++) {
            int lane = lanes[i];
            if (lane >= 0 && lane < curveCount) {
                return true;
            }
        }

        return false;
    }

    static void AppendPolylineStrip(MeshAccumulator acc, IReadOnlyList<Vector3> points, float halfWidth) {
        int baseVertex = acc.VertexCount;
        int lastIndex = points.Count - 1;
        for (int i = 0; i < points.Count; i++) {
            float segmentT = lastIndex > 0 ? i / (float)lastIndex : 0f;
            var color = SampleSegmentGradient(segmentT);
            var lifted = Lift(points[i]);
            var forward = ComputeForward(points, i);
            var right = ComputeRight(forward);
            acc.Add(lifted - right * halfWidth);
            acc.AddColor(color);
            acc.Add(lifted + right * halfWidth);
            acc.AddColor(color);

            if (i == 0) {
                continue;
            }

            int cur = baseVertex + i * 2;
            int prev = cur - 2;
            AddQuadStrip(acc, prev, prev + 1, cur, cur + 1);
        }
    }

    /// <summary>
    /// One gradient per curve: transparent tail at startPos, bright head at endPos.
    /// </summary>
    static Color SampleSegmentGradient(float segmentT) {
        if (segmentT < SegmentGapRatio) {
            return Colors.Transparent;
        }

        float streakT = (segmentT - SegmentGapRatio) / (1f - SegmentGapRatio);
        float alpha = Mathf.SmoothStep(0f, 1f, streakT);
        float brightness = Mathf.Lerp(0.15f, 1f, streakT * streakT);
        return new Color(
            LaneGreen.R * brightness,
            LaneGreen.G * brightness,
            LaneGreen.B * brightness,
            alpha);
    }

    static void AppendSegmentStrip(MeshAccumulator acc, Vector3 start, Vector3 end, float halfWidth) {
        var forward = end - start;
        if (forward.LengthSquared() < 1e-8f) {
            return;
        }

        forward = forward.Normalized();
        var right = ComputeRight(forward);
        int baseVertex = acc.VertexCount;
        acc.Add(start - right * halfWidth);
        acc.Add(start + right * halfWidth);
        acc.Add(end - right * halfWidth);
        acc.Add(end + right * halfWidth);
        AddQuadStrip(acc, baseVertex, baseVertex + 1, baseVertex + 2, baseVertex + 3);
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

    static Vector3 ComputeRight(Vector3 forward) {
        var flat = new Vector3(forward.X, 0f, forward.Z);
        if (flat.LengthSquared() < 1e-8f) {
            return Vector3.Right;
        }

        flat = flat.Normalized();
        return new Vector3(-flat.Z, 0f, flat.X);
    }

    static Vector3 Lift(Vector3 point) => new(point.X, point.Y + GroundLift, point.Z);

    static void AddQuadStrip(MeshAccumulator acc, int a, int b, int c, int d) {
        acc.AddTriangle(a, d, b);
        acc.AddTriangle(a, c, d);
    }

    static StandardMaterial3D CreateUnlitMaterial(Color color) {
        return new StandardMaterial3D {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoColor = color,
        };
    }

    static StandardMaterial3D CreateVertexColorUnlitMaterial() {
        return new StandardMaterial3D {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            AlbedoColor = Colors.White,
            VertexColorUseAsAlbedo = true,
        };
    }
}
