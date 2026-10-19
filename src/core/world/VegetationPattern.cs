using System;
using System.Collections.Generic;
using BusDriver.Core;

namespace BusDriver.Core.world;

/// <summary>
/// The world-anchored vegetation point pattern: 625 points inside the unit square, repeated every
/// <c>wrap_size</c> metres in world X and Z (both axes) and anchored at the world origin.
/// One point per 25x25 grid cell gives the original density of 625 / wrap_size^2 instances per m².
///
/// <para>By default the pattern is <b>recreated</b> with a fixed local PRNG (same distribution as the
/// original; the original table is exe-internal data and is not shipped in this repository). For
/// pixel/position parity work, a calibration file with the exact 625 points can be loaded at startup
/// (see <c>BUSDRIVER_VEG_PATTERN_FILE</c> / <c>VegetationPatternCalibration</c>), which installs a new
/// instance through <see cref="SetActive"/>.</para>
/// </summary>
public sealed class VegetationPattern {
    public const int CellsPerSide = 25;
    public const int PointCount = CellsPerSide * CellsPerSide;

    /// <summary>Fixed seed of the internal jitter PRNG so the recreated pattern is reproducible.</summary>
    const uint PatternSeed = 20251019u;

    readonly float[] _patternX;
    readonly float[] _patternZ;
    readonly List<int>[] _cellPoints = new List<int>[PointCount];

    /// <summary>Shared immutable (recreated) pattern instance.</summary>
    public static VegetationPattern Shared { get; } = new();

    /// <summary>
    /// Pattern used by the world builders. Defaults to <see cref="Shared"/>; a calibration loader may
    /// replace it with the exact original table via <see cref="SetActive"/>.
    /// </summary>
    public static VegetationPattern Active { get; private set; } = Shared;

    /// <summary>Installs a different pattern (page-level calibration; called once at startup).</summary>
    public static void SetActive(VegetationPattern pattern) {
        Active = pattern ?? Shared;
    }

    /// <summary>Recreated 25x25 stratified jittered pattern (default).</summary>
    VegetationPattern() {
        _patternX = new float[PointCount];
        _patternZ = new float[PointCount];

        var rng = new Mt19937(PatternSeed);
        for (int i = 0; i < CellsPerSide; i++) {
            for (int j = 0; j < CellsPerSide; j++) {
                double jitterX = rng.NextUInt() / 4294967296.0;
                double jitterZ = rng.NextUInt() / 4294967296.0;
                int k = i * CellsPerSide + j;
                _patternX[k] = ClampUnit((float)((i + jitterX) / CellsPerSide));
                _patternZ[k] = ClampUnit((float)((j + jitterZ) / CellsPerSide));
            }
        }

        BuildCells();
    }

    /// <summary>
    /// Creates a pattern from an explicit point list (used by the optional calibration loader with the
    /// exact original point table). Points are expected in the unit square; order is retained (it only
    /// affects the order candidates are appended, not the accepted set).
    /// </summary>
    public VegetationPattern(IReadOnlyList<Vec2> points) {
        if (points == null) {
            throw new ArgumentNullException(nameof(points));
        }

        _patternX = new float[points.Count];
        _patternZ = new float[points.Count];
        for (int i = 0; i < points.Count; i++) {
            _patternX[i] = ClampUnit(points[i].x);
            _patternZ[i] = ClampUnit(points[i].y);
        }

        BuildCells();
    }

    /// <summary>Number of pattern points (625 for both the recreated and the original table).</summary>
    public int Count => _patternX.Length;

    void BuildCells() {
        for (int i = 0; i < _cellPoints.Length; i++) {
            _cellPoints[i] = new List<int>(2);
        }

        for (int k = 0; k < _patternX.Length; k++) {
            int cell = CellIndex(_patternX[k], _patternZ[k]);
            _cellPoints[cell].Add(k);
        }
    }

    static int CellIndex(float x, float z) {
        int i = Math.Clamp((int)MathF.Floor(x * CellsPerSide), 0, CellsPerSide - 1);
        int j = Math.Clamp((int)MathF.Floor(z * CellsPerSide), 0, CellsPerSide - 1);
        return i * CellsPerSide + j;
    }

    /// <summary>
    /// Appends the world-space pattern points that fall inside one vegetation band quad.
    /// <paramref name="p0"/>..<paramref name="p3"/> are the band corners in world space
    /// (p0 = column i / row j, p1 = column i+1 / row j, p2 = column i / row j+1,
    /// p3 = column i+1 / row j+1). Returned points carry the terrain height interpolated on the
    /// band's triangle plane (same as the original's point-in-quad helper).
    /// </summary>
    public void QueryQuad(Vec3 p0, Vec3 p1, Vec3 p2, Vec3 p3, float wrapSize, List<Vec3> outPoints) {
        if (outPoints == null || !(wrapSize > 0f) || !float.IsFinite(wrapSize) || _patternX.Length == 0) {
            return;
        }

        float u0 = p0.x / wrapSize;
        float u1 = p1.x / wrapSize;
        float u2 = p2.x / wrapSize;
        float u3 = p3.x / wrapSize;
        float v0 = p0.z / wrapSize;
        float v1 = p1.z / wrapSize;
        float v2 = p2.z / wrapSize;
        float v3 = p3.z / wrapSize;

        float minU = MathF.Floor(MathF.Min(MathF.Min(u0, u1), MathF.Min(u2, u3)));
        float minV = MathF.Floor(MathF.Min(MathF.Min(v0, v1), MathF.Min(v2, v3)));

        // Tile-local bounds of the quad (the original's 5-DOP box, axis-aligned part).
        float minLocalU = MathF.Min(MathF.Min(u0, u1), MathF.Min(u2, u3)) - minU;
        float maxLocalU = MathF.Max(MathF.Max(u0, u1), MathF.Max(u2, u3)) - minU;
        float minLocalV = MathF.Min(MathF.Min(v0, v1), MathF.Min(v2, v3)) - minV;
        float maxLocalV = MathF.Max(MathF.Max(v0, v1), MathF.Max(v2, v3)) - minV;

        // The four unit-cell shifts from the original TABLE_A (corner + point). The pattern is
        // world-anchored, so a band crossing a wrap-cell border picks up the adjacent tile copy.
        for (int shiftU = 0; shiftU <= 1; shiftU++) {
            float loU = minLocalU - shiftU;
            float hiU = maxLocalU - shiftU;
            if (hiU < 0f || loU >= 1f) {
                continue;
            }

            int iLo = CellLow(loU);
            int iHi = CellHigh(hiU);

            for (int shiftV = 0; shiftV <= 1; shiftV++) {
                float loV = minLocalV - shiftV;
                float hiV = maxLocalV - shiftV;
                if (hiV < 0f || loV >= 1f) {
                    continue;
                }

                int jLo = CellLow(loV);
                int jHi = CellHigh(hiV);

                for (int i = iLo; i <= iHi; i++) {
                    int rowBase = i * CellsPerSide;
                    for (int j = jLo; j <= jHi; j++) {
                        foreach (int k in _cellPoints[rowBase + j]) {
                            float cellX = shiftU + _patternX[k];
                            float cellZ = shiftV + _patternZ[k];
                            if (cellX < minLocalU || cellX > maxLocalU || cellZ < minLocalV || cellZ > maxLocalV) {
                                continue;
                            }

                            float worldX = (minU + cellX) * wrapSize;
                            float worldZ = (minV + cellZ) * wrapSize;

                            // Convex quad split along the P1-P2 diagonal, exactly like the original
                            // point-in-band helper: triangle (P0,P1,P2) or (P3,P1,P2).
                            if (TryTriangleHeight(worldX, worldZ, p0, p1, p2, out float y)
                                || TryTriangleHeight(worldX, worldZ, p3, p1, p2, out y)) {
                                outPoints.Add(new Vec3(worldX, y, worldZ));
                            }
                        }
                    }
                }
            }
        }
    }

    static float ClampUnit(float value) {
        if (value >= 1f) {
            return MathF.BitDecrement(1f);
        }
        return value < 0f ? 0f : value;
    }

    static int CellLow(float patternCoordinate) =>
        Math.Clamp((int)MathF.Floor(patternCoordinate * CellsPerSide), 0, CellsPerSide - 1);

    static int CellHigh(float patternCoordinate) =>
        Math.Clamp((int)MathF.Floor(patternCoordinate * CellsPerSide), 0, CellsPerSide - 1);

    /// <summary>
    /// Barycentric point-in-triangle test in the XZ plane plus the terrain height on the triangle
    /// plane. Triangle = (a, b, c); weights are for a, b, c in that order.
    /// </summary>
    static bool TryTriangleHeight(float x, float z, Vec3 a, Vec3 b, Vec3 c, out float y) {
        y = 0f;
        float det = (b.z - c.z) * (a.x - c.x) + (c.x - b.x) * (a.z - c.z);
        if (det == 0f || !float.IsFinite(det)) {
            return false;
        }

        float wa = ((b.z - c.z) * (x - c.x) + (c.x - b.x) * (z - c.z)) / det;
        float wb = ((c.z - a.z) * (x - c.x) + (a.x - c.x) * (z - c.z)) / det;
        float wc = 1f - wa - wb;
        if (wa < 0f || wb < 0f || wc < 0f) {
            return false;
        }

        y = wa * a.y + wb * b.y + wc * c.y;
        return true;
    }
}
