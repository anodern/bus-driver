using System;
using System.Collections.Generic;

namespace BusDriver.Core.fs;

/// <summary>
/// Engine-agnostic motion state for an MBD <c>Mover</c> origin: the model travels along the polyline of
/// its MBD nodes at the record's <c>speed</c>, optionally as a cubic Hermite spline built from the
/// record's per-node control <c>tangents</c>, and stops for <c>delay</c> at each end.
///
/// <para>Deliberately free of Godot types so the motion (and the shipped map's mover set) can be
/// asserted headlessly from the smoke runner; the Godot handler
/// (<c>src/world/handlers/MoverOriginHandler.cs</c>) only converts the produced <see cref="Vec3"/> to a
/// node transform.</para>
///
/// <para><b>Flag semantics implemented</b> (<see cref="MbdFile.Mover.Flag"/>):
/// <c>UseCurve</c> → Hermite sampling with the tangent lengths (otherwise linear segments);
/// <c>BounceAtEnd</c> → reverse at an end instead of wrapping; <c>FollowDir</c> is a rendering concern
/// handled by the caller; <c>ActiveDay</c>/<c>ActiveNight</c> gate spawning, not motion.</para>
/// </summary>
public sealed class MoverPath {
    /// <summary>Multiplier applied to the stored control lengths before they become Hermite derivatives.</summary>
    public const float TangentScale = 1f;

    /// <summary>Hermite sampling resolution per segment used when measuring the arc length.</summary>
    const int LengthSamplesPerSegment = 16;

    readonly Vec3[] _points;
    readonly float[] _tangents;

    public MoverPath(
        int moverNumber,
        Vec3[] points,
        float[]? tangents,
        float speed,
        float delay,
        bool useCurve,
        bool bounceAtEnd) {
        MoverNumber = moverNumber;
        _points = points ?? Array.Empty<Vec3>();
        _tangents = tangents ?? Array.Empty<float>();
        Speed = speed > 0f ? speed : 1f;
        Delay = delay;
        UseCurve = useCurve;
        BounceAtEnd = bounceAtEnd;
        PathLength = MeasureLength();
    }

    /// <summary>Table slot the mover was built from.</summary>
    public int MoverNumber { get; }

    /// <summary>Path nodes in order (world coordinates).</summary>
    public IReadOnlyList<Vec3> Points => _points;

    /// <summary>Units per second from the MBD record.</summary>
    public float Speed { get; }

    /// <summary>Pause at each end, seconds.</summary>
    public float Delay { get; }

    /// <summary>True: cubic Hermite with the control tangents; false: straight segments.</summary>
    public bool UseCurve { get; }

    /// <summary>True: reverse at the ends; false: wrap around.</summary>
    public bool BounceAtEnd { get; }

    /// <summary>Arc length of the path.</summary>
    public float PathLength { get; }

    /// <summary>Distance travelled from the start, always in <c>[0, PathLength]</c>.</summary>
    public float Distance { get; private set; }

    /// <summary>+1 travelling forward, -1 after bouncing.</summary>
    public int Direction { get; private set; } = 1;

    /// <summary>Remaining pause time at an end.</summary>
    public float PauseRemaining { get; private set; }

    /// <summary>Number of completed traversals (diagnostics: proves the mover really advances).</summary>
    public int Legs { get; private set; }

    /// <summary>
    /// Advances the mover by <paramref name="deltaSeconds"/> and returns the new position. Safe for any
    /// delta (a delta longer than the path simply wraps/bounces once per step).
    /// </summary>
    public Vec3 Advance(float deltaSeconds) {
        if (_points.Length < 2 || deltaSeconds <= 0f) {
            return Position;
        }

        if (PauseRemaining > 0f) {
            PauseRemaining -= deltaSeconds;
            if (PauseRemaining > 0f) {
                return Position;
            }
            deltaSeconds = -PauseRemaining;
            PauseRemaining = 0f;
        }

        float travel = Speed * deltaSeconds * Direction;
        Distance += travel;

        if (Distance >= PathLength) {
            Legs++;
            if (BounceAtEnd) {
                Distance = PathLength;
                Direction = -1;
            } else {
                Distance -= PathLength;
            }
            PauseRemaining = Delay;
        } else if (Distance <= 0f) {
            Legs++;
            if (BounceAtEnd) {
                Distance = 0f;
                Direction = 1;
            } else {
                Distance += PathLength;
            }
            PauseRemaining = Delay;
        }

        return Position;
    }

    /// <summary>Current world position (arc-length parameterised).</summary>
    public Vec3 Position => Sample(Distance);

    /// <summary>Unit forward direction of travel at the current distance (zero at a degenerate path).</summary>
    public Vec3 Forward {
        get {
            if (_points.Length < 2) {
                return new Vec3(0, 0, 1);
            }

            float step = Math.Max(0.25f, Speed * 0.05f) * Direction;
            Vec3 behind = Sample(Distance - step);
            Vec3 ahead = Sample(Distance + step);
            float dx = ahead.x - behind.x;
            float dy = ahead.y - behind.y;
            float dz = ahead.z - behind.z;
            float length = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
            return length > 1e-6f ? new Vec3(dx / length, dy / length, dz / length) : new Vec3(0, 0, 1);
        }
    }

    /// <summary>Position at an arc-length distance (clamped to the path).</summary>
    public Vec3 Sample(float distance) {
        int count = _points.Length;
        if (count == 0) {
            return new Vec3(0, 0, 0);
        }
        if (count == 1) {
            return _points[0];
        }

        float clamped = Math.Clamp(distance, 0f, PathLength);
        float segmentLength = PathLength / (count - 1);
        int index = segmentLength > 0f ? Math.Min((int)(clamped / segmentLength), count - 2) : 0;
        float t = segmentLength > 0f ? (clamped - index * segmentLength) / segmentLength : 0f;
        return Evaluate(index, Math.Clamp(t, 0f, 1f));
    }

    /// <summary>Cubic Hermite (with tangents) or linear evaluation of one segment.</summary>
    public Vec3 Evaluate(int segment, float t) {
        if (segment < 0 || segment + 1 >= _points.Length) {
            return _points.Length > 0 ? _points[0] : new Vec3(0, 0, 0);
        }

        Vec3 p0 = _points[segment];
        Vec3 p1 = _points[segment + 1];
        if (!UseCurve) {
            return new Vec3(
                p0.x + (p1.x - p0.x) * t,
                p0.y + (p1.y - p0.y) * t,
                p0.z + (p1.z - p0.z) * t);
        }

        Vec3 previous = _points[Math.Max(0, segment - 1)];
        Vec3 next = _points[Math.Min(_points.Length - 1, segment + 2)];

        float m0 = Tangent(segment);
        float m1 = Tangent(segment + 1);
        float t2 = t * t;
        float t3 = t2 * t;
        float h00 = 2f * t3 - 3f * t2 + 1f;
        float h10 = t3 - 2f * t2 + t;
        float h01 = -2f * t3 + 3f * t2;
        float h11 = t3 - t2;

        return new Vec3(
            h00 * p0.x + h10 * m0 * (p1.x - previous.x) + h01 * p1.x + h11 * m1 * (next.x - p0.x),
            h00 * p0.y + h10 * m0 * (p1.y - previous.y) + h01 * p1.y + h11 * m1 * (next.y - p0.y),
            h00 * p0.z + h10 * m0 * (p1.z - previous.z) + h01 * p1.z + h11 * m1 * (next.z - p0.z));
    }

    float Tangent(int segment) {
        if (_tangents.Length == 0) {
            return 2f;
        }
        return _tangents[Math.Min(segment, _tangents.Length - 1)] * TangentScale;
    }

    float MeasureLength() {
        if (_points.Length < 2) {
            return 0f;
        }

        float length = 0f;
        Vec3 previous = Evaluate(0, 0f);
        for (int segment = 0; segment < _points.Length - 1; segment++) {
            for (int s = 1; s <= LengthSamplesPerSegment; s++) {
                Vec3 point = Evaluate(segment, s / (float)LengthSamplesPerSegment);
                length += Length(previous, point);
                previous = point;
            }
        }
        return length;
    }

    static float Length(Vec3 a, Vec3 b) {
        float dx = a.x - b.x, dy = a.y - b.y, dz = a.z - b.z;
        return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
    }
}
