using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.World;

/// <summary>Samples PDD prefab lane curves as polyline points in Godot local space.</summary>
public static class PddCurveSampler {
    const float MinLength = 1e-4f;
    const float MinChordSq = 1e-6f;
    const float SampleSpacing = 0.25f;
    const float NodeAttachMaxDistance = 16f;
    const float ConnectorMinChord = 0.5f;
    const float ConnectorTangentAlignment = 0.35f;
    const int MinSegments = 4;
    const int MaxSegments = 64;

    public static bool IsValidCurve(PddFile.Curve curve) {
        if (curve.length <= MinLength) {
            return false;
        }

        var p0 = FsVec.ToGodot(curve.startPos);
        var p1 = FsVec.ToGodot(curve.endPos);
        return (p1 - p0).LengthSquared() >= MinChordSq;
    }

    public static IReadOnlyList<Vector3>? SampleCurve(PddFile.Curve curve) {
        if (!IsValidCurve(curve)) {
            return null;
        }

        GetBezierControls(curve, out var p0, out var p1, out var c1, out var c2);
        return SampleBezier(p0, p1, c1, c2, curve.length);
    }

    public static IReadOnlyList<Vector3>? SampleNodeConnector(
        PddFile.PNode node,
        PddFile.Curve incoming,
        PddFile.Curve outgoing) {
        if (!IsValidCurve(incoming) || !IsValidCurve(outgoing)) {
            return null;
        }

        var nodePos = FsVec.ToGodot(node.pos);
        if (!TryGetNodeAttachment(incoming, nodePos, out var p0, out var tan0)
            || !TryGetNodeAttachment(outgoing, nodePos, out var p1, out var tan1)) {
            return null;
        }

        var chord = p1 - p0;
        float chordLength = chord.Length();
        if (chordLength < ConnectorMinChord) {
            return null;
        }

        var chordDir = chord / chordLength;
        if (Mathf.Abs(tan0.Dot(chordDir)) < ConnectorTangentAlignment
            && Mathf.Abs(tan1.Dot(chordDir)) < ConnectorTangentAlignment) {
            return null;
        }

        float tangentLen0 = incoming.length / 3f;
        float tangentLen1 = outgoing.length / 3f;
        var c1 = p0 + tan0 * tangentLen0;
        var c2 = p1 - tan1 * tangentLen1;
        float connectorLength = chordLength + (incoming.length + outgoing.length) * 0.25f;
        return SampleBezier(p0, p1, c1, c2, connectorLength);
    }

    public static void GetBezierControls(
        PddFile.Curve curve,
        out Vector3 p0,
        out Vector3 p1,
        out Vector3 c1,
        out Vector3 c2) {
        p0 = FsVec.ToGodot(curve.startPos);
        p1 = FsVec.ToGodot(curve.endPos);
        float tangentLen = curve.length / 3f;
        var startDir = NormalizeOrDefault(FsVec.ToGodot(curve.startDir), p1 - p0);
        var endDir = NormalizeOrDefault(FsVec.ToGodot(curve.endDir), p1 - p0);
        c1 = p0 + startDir * tangentLen;
        c2 = p1 - endDir * tangentLen;
    }

    static bool TryGetNodeAttachment(
        PddFile.Curve curve,
        Vector3 nodePos,
        out Vector3 point,
        out Vector3 tangentAlongCurve) {
        var start = FsVec.ToGodot(curve.startPos);
        var end = FsVec.ToGodot(curve.endPos);
        float startDist = start.DistanceTo(nodePos);
        float endDist = end.DistanceTo(nodePos);
        if (Mathf.Min(startDist, endDist) > NodeAttachMaxDistance) {
            point = default;
            tangentAlongCurve = default;
            return false;
        }

        bool atStart = startDist <= endDist;
        point = atStart ? start : end;
        tangentAlongCurve = NormalizeOrDefault(
            FsVec.ToGodot(atStart ? curve.startDir : curve.endDir),
            atStart ? end - start : start - end);
        return true;
    }

    static IReadOnlyList<Vector3> SampleBezier(
        Vector3 p0,
        Vector3 p1,
        Vector3 c1,
        Vector3 c2,
        float referenceLength) {
        int segmentCount = Mathf.Clamp(Mathf.RoundToInt(referenceLength / SampleSpacing), MinSegments, MaxSegments);
        var points = new List<Vector3>(segmentCount + 1);
        for (int i = 0; i <= segmentCount; i++) {
            float t = i / (float)segmentCount;
            points.Add(CubicBezier(p0, p1, c1, c2, t));
        }

        return points;
    }

    static Vector3 NormalizeOrDefault(Vector3 value, Vector3 fallback) {
        if (value.LengthSquared() > 1e-8f) {
            return value.Normalized();
        }

        return fallback.LengthSquared() > 1e-8f ? fallback.Normalized() : Vector3.Forward;
    }

    static Vector3 CubicBezier(Vector3 p0, Vector3 p1, Vector3 c1, Vector3 c2, float t) {
        float u = 1f - t;
        return u * u * u * p0 + 3f * t * u * u * c1 + 3f * t * t * u * c2 + t * t * t * p1;
    }
}
