using System;
using System.Collections.Generic;
using BusDriver.Core;

namespace BusDriver.Core.world;

/// <summary>
/// Engine-free port of the original road/prefab vegetation placement loop.
///
/// For every terrain band quad (column i/i+1 x row j/j+1) the band is clipped to the scheme's
/// [road_off_min, road_off_max] lateral band using 3D row distances, the world-anchored pattern is
/// queried against the clipped quad, and every hit becomes one billboard instance. The only random
/// quantity is the model index (one MT19937 draw per instance); position, normal and tint are
/// deterministic functions of the geometry / world position.
/// </summary>
public static class VegetationPlanner {
    const int PointBufferCapacity = 32;

    /// <summary>
    /// Fills <paramref name="instances"/> and <paramref name="shadowQuads"/> for one terrain strip side.
    /// </summary>
    /// <param name="scheme">Vegetation scheme (from <see cref="VegetationDefLoader.GetScheme"/>).</param>
    /// <param name="columns">
    /// Terrain vertices per longitudinal column: <c>columns[i][r]</c> is column i, profile row r
    /// (r = 0 is the strip's inner-edge anchor, r = 1..rowCount are the profile rows).
    /// </param>
    /// <param name="rowCount">Number of row bands (the serialized <c>terrQuad</c>).</param>
    /// <param name="pattern">Pattern instance, normally <see cref="VegetationPattern.Shared"/>.</param>
    /// <param name="rng">Seeded MT19937; the original seeds one stream per road origin with 221778.</param>
    public static void Plan(
        VegetationScheme scheme,
        IReadOnlyList<Vec3[]> columns,
        int rowCount,
        VegetationPattern pattern,
        Mt19937 rng,
        List<VegetationInstance> instances,
        List<VegetationShadowQuad> shadowQuads) {
        if (scheme == null || columns == null || pattern == null || rng == null
            || instances == null || shadowQuads == null || rowCount <= 0 || columns.Count < 2) {
            return;
        }

        float offMin = scheme.RoadOffMin;
        float offMax = scheme.RoadOffMax;
        float wrapSize = scheme.WrapSize;
        int modelCount = scheme.ModelIndices.Length;

        List<Vec3> points = new(PointBufferCapacity);

        for (int i = 0; i < columns.Count - 1; i++) {
            Vec3[] column = columns[i];
            Vec3[] nextColumn = columns[i + 1];
            if (column == null || nextColumn == null || column.Length <= rowCount || nextColumn.Length <= rowCount) {
                continue;
            }

            Vec3 v0 = column[0];
            Vec3 v1 = nextColumn[0];

            for (int j = 0; j < rowCount; j++) {
                Vec3 p0 = column[j];
                Vec3 p1 = nextColumn[j];
                Vec3 p2 = column[j + 1];
                Vec3 p3 = nextColumn[j + 1];

                // Row distance to the strip's inner edge (3D Euclidean, height included).
                float d0 = Distance(p0, v0);
                float d1 = Distance(p1, v1);
                float d2 = Distance(p2, v0);
                float d3 = Distance(p3, v1);

                if (d0 > offMax || d1 > offMax) {
                    continue;
                }

                if (d2 < offMin || d3 < offMin) {
                    continue;
                }

                // Slide the inner boundary out to road_off_min and the outer boundary in to
                // road_off_max (outer interpolation uses the pre-clip d0/d1 and post-clip P0/P1,
                // matching the original instruction order).
                if (d0 < offMin) {
                    p0 = Lerp(p0, p2, (offMin - d0) / (d2 - d0));
                }

                if (d1 < offMin) {
                    p1 = Lerp(p1, p3, (offMin - d1) / (d3 - d1));
                }

                if (d2 > offMax) {
                    p2 = Lerp(p0, p2, (offMax - d0) / (d2 - d0));
                }

                if (d3 > offMax) {
                    p3 = Lerp(p1, p3, (offMax - d1) / (d3 - d1));
                }

                points.Clear();
                pattern.QueryQuad(p0, p1, p2, p3, wrapSize, points);
                if (points.Count == 0) {
                    continue;
                }

                if (scheme.Shadows) {
                    shadowQuads.Add(new VegetationShadowQuad { P0 = p0, P1 = p1, P2 = p2, P3 = p3 });
                }

                // Average of the four (unclipped) corner terrain normals, normalised; the original
                // uses the raw band corner normals even when the quad was clipped.
                Vec3 normal = AverageBandNormal(columns, i, j);

                for (int k = 0; k < points.Count; k++) {
                    Vec3 position = points[k];
                    int modelIndex = 0;
                    if (modelCount > 0) {
                        modelIndex = scheme.ModelIndices[rng.NextBelow((uint)modelCount)];
                    }

                    instances.Add(new VegetationInstance {
                        Position = position,
                        Normal = normal,
                        ModelIndex = modelIndex,
                        Tint = VegetationNoise.Tint(position),
                    });
                }
            }
        }
    }

    static Vec3 AverageBandNormal(IReadOnlyList<Vec3[]> columns, int columnIndex, int row) {
        Vec3 n00 = VertexNormal(columns, columnIndex, row);
        Vec3 n10 = VertexNormal(columns, columnIndex + 1, row);
        Vec3 n01 = VertexNormal(columns, columnIndex, row + 1);
        Vec3 n11 = VertexNormal(columns, columnIndex + 1, row + 1);
        return NormalizeOrUp(Add(Add(n00, n10), Add(n01, n11)));
    }

    /// <summary>
    /// Estimates the terrain normal at one strip vertex from its neighbouring row/column vertices
    /// (cross of the row tangent and the column tangent, flipped to +Y; falls back to up).
    /// </summary>
    static Vec3 VertexNormal(IReadOnlyList<Vec3[]> columns, int columnIndex, int row) {
        if (columnIndex < 0 || columnIndex >= columns.Count) {
            return new Vec3(0f, 1f, 0f);
        }

        Vec3[] column = columns[columnIndex];
        if (column == null || row < 0 || row >= column.Length) {
            return new Vec3(0f, 1f, 0f);
        }

        Vec3 rowDelta;
        if (row + 1 < column.Length) {
            rowDelta = Sub(column[row + 1], column[row]);
        } else if (row > 0) {
            rowDelta = Sub(column[row], column[row - 1]);
        } else {
            return new Vec3(0f, 1f, 0f);
        }

        Vec3 columnDelta;
        if (columnIndex + 1 < columns.Count && columns[columnIndex + 1].Length > row) {
            columnDelta = Sub(columns[columnIndex + 1][row], column[row]);
        } else if (columnIndex > 0 && columns[columnIndex - 1].Length > row) {
            columnDelta = Sub(column[row], columns[columnIndex - 1][row]);
        } else {
            return new Vec3(0f, 1f, 0f);
        }

        Vec3 normal = Cross(rowDelta, columnDelta);
        if (normal.y < 0f) {
            normal = new Vec3(-normal.x, -normal.y, -normal.z);
        }

        return NormalizeOrUp(normal);
    }

    static Vec3 Sub(Vec3 a, Vec3 b) => new(a.x - b.x, a.y - b.y, a.z - b.z);

    static Vec3 Add(Vec3 a, Vec3 b) => new(a.x + b.x, a.y + b.y, a.z + b.z);

    static Vec3 Lerp(Vec3 a, Vec3 b, float t) => new(
        a.x + (b.x - a.x) * t,
        a.y + (b.y - a.y) * t,
        a.z + (b.z - a.z) * t);

    static Vec3 Cross(Vec3 a, Vec3 b) => new(
        a.y * b.z - a.z * b.y,
        a.z * b.x - a.x * b.z,
        a.x * b.y - a.y * b.x);

    static float Distance(Vec3 a, Vec3 b) {
        float dx = a.x - b.x;
        float dy = a.y - b.y;
        float dz = a.z - b.z;
        return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    static Vec3 NormalizeOrUp(Vec3 v) {
        float lengthSquared = v.x * v.x + v.y * v.y + v.z * v.z;
        if (lengthSquared < 1e-12f || !float.IsFinite(lengthSquared)) {
            return new Vec3(0f, 1f, 0f);
        }

        float inverseLength = 1f / MathF.Sqrt(lengthSquared);
        return new Vec3(v.x * inverseLength, v.y * inverseLength, v.z * inverseLength);
    }
}
