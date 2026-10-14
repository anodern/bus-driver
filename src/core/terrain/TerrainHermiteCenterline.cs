using BusDriver.Core;

namespace BusDriver.Core.terrain;

/// <summary>Optional Hermite centerline sampling (P2). Bezier remains the runtime default.</summary>
public static class TerrainHermiteCenterline {
    public static Vec3 Sample(Vec3 p0, Vec3 p1, Vec3 m0, Vec3 m1, float t) {
        float u = 1f - t;
        float u2 = u * u;
        float t2 = t * t;
        float u3 = u2 * u;
        float t3 = t2 * t;

        return new Vec3(
            u3 * p0.x + 3f * u2 * t * (p0.x + m0.x) + 3f * u * t2 * (p1.x - m1.x) + t3 * p1.x,
            u3 * p0.y + 3f * u2 * t * (p0.y + m0.y) + 3f * u * t2 * (p1.y - m1.y) + t3 * p1.y,
            u3 * p0.z + 3f * u2 * t * (p0.z + m0.z) + 3f * u * t2 * (p1.z - m1.z) + t3 * p1.z);
    }
}
