using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver.Core.terrain;

public enum TerrainRoadResolution {
    Normal,
    HighPoly,
    Superfine,
}

public static class TerrainColumnLayout {
    /// <summary>Normal 段长 15 m / HighPoly（HalfRoadStep）段长 5 m。</summary>
    public const float NormalSegmentLength = 15f;
    public const float HighPolySegmentLength = 5f;

    public static TerrainRoadResolution ResolveResolution(MbdFile.Road road) {
        if (GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.HalfRoadStep)) {
            return TerrainRoadResolution.HighPoly;
        }

        return TerrainRoadResolution.Normal;
    }

    /// <summary>
    /// 原版纵向采样段数：<c>N = ceil(曲线长度 / 段长)</c>，曲线长度即 MBD 道路记录的 tangent 字段；
    /// 曲线长度低于半个段长时 N = 0，不生成网格。网格列号为 0..N（共 N+1 列）。
    ///
    /// <para>段长：普通道路 15 m（HalfRoadStep 时 5 m）；terrain-only 道路（flag 0x010000）使用
    /// 编辑器里的 Quad size：默认 4 m、flag 0x800 → 12 m、flag 0x400 → 16 m（与 CityRoad 的
    /// 人行道宽位复用同一组位）。</para>
    /// </summary>
    public static int ComputeSegmentCount(MbdFile.Road road) {
        float step = ResolveSegmentLength(road);
        if (road.tangent < step * 0.5f) {
            return 0;
        }

        return (int)MathF.Ceiling(road.tangent / step);
    }

    /// <summary>
    /// 纵向段长。terrain-only（flag 0x010000）道路的 0x400/0x800 位表示 Quad size
    /// （0x400 = 16 m、0x800 = 12 m、皆未置位 = 4 m）；普通道路是人行道宽位，段长只看 HalfRoadStep。
    /// </summary>
    public static float ResolveSegmentLength(MbdFile.Road road) {
        bool terrainOnly = GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.Terrain);
        if (terrainOnly) {
            if (GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.RightSidewalk02)) {
                return 12f;
            }

            if (GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.RightSidewalk12)) {
                return 16f;
            }

            return 4f;
        }

        return GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.HalfRoadStep)
            ? HighPolySegmentLength
            : NormalSegmentLength;
    }

    public static int CalculateQuadCols(TerrainRoadResolution resolution, float segmentLength) {
        return resolution switch {
            TerrainRoadResolution.Superfine => Math.Max((int)MathF.Ceiling(segmentLength), 1),
            TerrainRoadResolution.HighPoly => Math.Max((int)MathF.Ceiling(segmentLength / HighPolySegmentLength), 1),
            _ => Math.Max((int)MathF.Ceiling(segmentLength / NormalSegmentLength), 1),
        };
    }

    /// <summary>Terrain longitudinal columns; may differ from pavement segment count.</summary>
    public static int CalculateTerrainColumns(MbdFile.Road road) {
        return ComputeSegmentCount(road);
    }
}
