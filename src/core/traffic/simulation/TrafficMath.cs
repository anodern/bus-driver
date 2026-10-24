using System;
using System.Runtime.CompilerServices;

namespace BusDriver.Core.traffic.simulation;

/// <summary>
/// Engine-independent vector helpers for the traffic core. <see cref="Vec3"/> deliberately has no
/// operators (it is a pure data carrier shared with the parsers), so all maths lives here.
/// </summary>
public static class TrafficVec {
    public static readonly Vec3 WorldUp = new(0f, 1f, 0f);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vec3 Add(in Vec3 a, in Vec3 b) => new(a.x + b.x, a.y + b.y, a.z + b.z);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vec3 Sub(in Vec3 a, in Vec3 b) => new(a.x - b.x, a.y - b.y, a.z - b.z);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vec3 Mul(in Vec3 a, float s) => new(a.x * s, a.y * s, a.z * s);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Dot(in Vec3 a, in Vec3 b) => a.x * b.x + a.y * b.y + a.z * b.z;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vec3 Cross(in Vec3 a, in Vec3 b) => new(
        a.y * b.z - a.z * b.y,
        a.z * b.x - a.x * b.z,
        a.x * b.y - a.y * b.x);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float LengthSq(in Vec3 a) => Dot(a, a);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Length(in Vec3 a) => MathF.Sqrt(LengthSq(a));

    /// <summary>Normalizes, falling back to +Z when the input is zero/degenerate.</summary>
    public static Vec3 Normalize(in Vec3 a) {
        float len = Length(a);
        if (!(len > 1e-8f) || !float.IsFinite(len)) {
            return new Vec3(0f, 0f, 1f);
        }
        float inv = 1f / len;
        return new Vec3(a.x * inv, a.y * inv, a.z * inv);
    }

    /// <summary>Right = normalize(cross(forward, worldUp)); matches SignPlacement.ComputeRight.</summary>
    public static Vec3 RightFromForward(in Vec3 forward, in Vec3 up) {
        Vec3 right = Cross(forward, up);
        float len = Length(right);
        if (!(len > 1e-6f) || !float.IsFinite(len)) {
            // Degenerate (lane near vertical): pick a stable fallback axis.
            return new Vec3(1f, 0f, 0f);
        }
        float inv = 1f / len;
        return new Vec3(right.x * inv, right.y * inv, right.z * inv);
    }

    public static Vec3 UpFromForwardRight(in Vec3 forward, in Vec3 right) => Normalize(Cross(right, forward));

    public static bool IsFinite(in Vec3 a) => float.IsFinite(a.x) && float.IsFinite(a.y) && float.IsFinite(a.z);
}

/// <summary>
/// Numerically defensive helpers shared by the traffic hot loops. Every sqrt/division in the
/// simulation goes through these so a single NaN can never poison the whole SoA.
/// </summary>
public static class TrafficMath {
    public const float Epsilon = 1e-4f;
    public const float TinyGap = 0.05f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Clamp(float v, float lo, float hi) => v < lo ? lo : (v > hi ? hi : v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Clamp(int v, int lo, int hi) => v < lo ? lo : (v > hi ? hi : v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Max(float a, float b) => a > b ? a : b;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Min(float a, float b) => a < b ? a : b;

    /// <summary>sqrt clamped at zero (negative curvature/speed inputs are treated as stationary).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float SafeSqrt(float v) => v <= 0f ? 0f : MathF.Sqrt(v);

    /// <summary>Guards a float that may have become NaN/Inf through an external snapshot.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float FiniteOr(float v, float fallback) => float.IsFinite(v) ? v : fallback;

    /// <summary>Sanitizes a speed: negative/NaN -> 0, absurd -> maxSpeed.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float SanitizeSpeed(float v, float maxSpeed) {
        if (!float.IsFinite(v) || v < 0f) {
            return 0f;
        }
        return v > maxSpeed ? maxSpeed : v;
    }

    /// <summary>
    /// Safety speed: the highest speed from which a stop in <paramref name="distance"/> metres is
    /// still possible at <paramref name="decel"/> (both must be positive). Returns 0 for no distance.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float SafeStopSpeed(float distance, float decel) {
        if (!(distance > 0f) || !(decel > 0f) || !float.IsFinite(distance)) {
            return 0f;
        }
        return MathF.Sqrt(2f * decel * distance);
    }

    /// <summary>
    /// Intelligent Driver Model acceleration (design doc §5.2). All divisions are guarded:
    /// desired speed is floored at 0.1 m/s, gaps at <see cref="TinyGap"/> and the interaction term
    /// is capped so a stale/overlapping leader yields a finite (very negative) acceleration instead
    /// of an infinity. The caller clamps the result to [−bEmergency, aMax].
    /// </summary>
    public static float IdmAcceleration(
        float v,
        float vDesired,
        float gap,
        float leaderSpeed,
        float aMax,
        float comfortDecel,
        float timeHeadway,
        float minGap) {
        if (!(aMax > 0f) || !float.IsFinite(aMax)) {
            return 0f;
        }
        float v0 = Max(vDesired, 0.1f);
        float g = Max(gap, TinyGap);
        float closing = v - leaderSpeed;
        float b = Max(comfortDecel, 0.05f);
        float sqrtAb = SafeSqrt(aMax * b);
        float sStar = minGap + Max(0f, v * timeHeadway + v * closing / (2f * Max(sqrtAb, Epsilon)));

        float ratio = v / v0;
        if (!float.IsFinite(ratio)) {
            ratio = 0f;
        }
        if (ratio > 10f) {
            ratio = 10f; // (10)^4 = 10000 still finite; keeps free-road term sane
        }
        float ratio2 = ratio * ratio;
        float freeTerm = ratio2 * ratio2;

        float interRatio = sStar / g;
        if (!float.IsFinite(interRatio) || interRatio > 100f) {
            interRatio = 100f;
        }
        float interTerm = interRatio * interRatio;

        float a = aMax * (1f - freeTerm - interTerm);
        return float.IsFinite(a) ? a : -b;
    }
}
