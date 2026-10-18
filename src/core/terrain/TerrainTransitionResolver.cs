using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver.Core.terrain;

public enum TerrainTransitionQuads {
    Quads4 = 4,
    Quads8 = 8,
    Quads16 = 16,
}

/// <summary>
/// 原版地形条带构建器的过渡语义（道路—道路、道路—Prefab 两端）。
///
/// <para><b>过渡宽度（列）</b>由**本路段自身** flag 的 <c>0x30</c>（左）/ <c>0xC0</c>（右）决定，
/// 8 列位（左 0x10 / 右 0x40）置位 → 8；仅 4 列位（左 0x20 / 右 0x80）置位 → 4；未置位 → 16。</para>
///
/// <para><b>后向过渡</b>（有前一段道路时）占据本段**前 `宽度` 列**：列 0 = 完全后向邻段剖面，
/// 列 ≥ 宽度 = 完全本段剖面。高度用 smoothstep（<c>t²(3−2t)</c>），横向距离用**线性**插值，
/// 两者因子不同。</para>
///
/// <para><b>前向过渡</b>只在**前向邻居是 Prefab** 时存在：起始列 = <c>max(1, N − 宽度)</c>
/// （N = 本段段数，列 0..N），列 N 为完全 Prefab 剖面；高度与横向距离都用 smoothstep。</para>
/// </summary>
public static class TerrainTransitionResolver {
    /// <summary>
    /// 该侧过渡宽度（列）。原版条带构建器解码 flag 0x30/0xC0：
    /// 8 列位（左 0x10 / 右 0x40）置位 → 8；仅 4 列位（左 0x20 / 右 0x80）
    /// 置位 → 4；未置位 → 16。两位都置位时按 8 处理。
    /// 原版不存在 32 列档位，故删除 Quads32。
    /// </summary>
    public static int GetTransitionColumns(uint roadFlag, bool isLeft) {
        bool trans8 = GameFlags.GetFlag(roadFlag, isLeft
            ? (uint)MbdFile.Road.Flag.LeftTrans8
            : (uint)MbdFile.Road.Flag.RightTrans8);
        bool trans4 = GameFlags.GetFlag(roadFlag, isLeft
            ? (uint)MbdFile.Road.Flag.LeftTrans4
            : (uint)MbdFile.Road.Flag.RightTrans4);

        if (trans8) {
            return (int)TerrainTransitionQuads.Quads8;
        }

        if (trans4) {
            return (int)TerrainTransitionQuads.Quads4;
        }

        return (int)TerrainTransitionQuads.Quads16;
    }

    public static int ClampTransitionColumns(int requestedColumns, int availableColumns) {
        if (requestedColumns <= 0 || availableColumns <= 0) {
            return 0;
        }

        return Math.Min(requestedColumns, availableColumns);
    }

    /// <summary>
    /// 前向过渡的起始列 = <c>max(1, N − 宽度)</c>（N = 本段段数）。原版该值夹到 ≥ 1。
    /// </summary>
    public static int GetForwardStartColumn(int segmentColumns, int transitionColumns) {
        if (segmentColumns <= 0) {
            return 0;
        }

        int start = segmentColumns - transitionColumns;
        return start < 1 ? 1 : start;
    }

    /// <summary>原版的 smoothstep 缓动：<c>t*t*3 - t*t*t*2</c>。</summary>
    public static float SmoothStep(float t) {
        if (t <= 0f) {
            return 0f;
        }

        if (t >= 1f) {
            return 1f;
        }

        return t * t * (3f - 2f * t);
    }

    /// <summary>
    /// 后向过渡的高度因子（0 = 完全后向邻段剖面，1 = 完全本段剖面）：
    /// <c>smoothstep(col / 宽度)</c>，列 ≥ 宽度 → 1。
    /// </summary>
    public static float GetBackwardHeightFactor(int columnIndex, int transitionColumns) {
        if (transitionColumns <= 0) {
            return 1f;
        }

        if (columnIndex <= 0) {
            return 0f;
        }

        if (columnIndex >= transitionColumns) {
            return 1f;
        }

        return SmoothStep(columnIndex / (float)transitionColumns);
    }

    /// <summary>
    /// 后向过渡的横向距离因子：原版横向位移用**线性**插值（与高度的 smoothstep 不同），
    /// <c>col / 宽度</c>，列 ≥ 宽度 → 1。
    /// </summary>
    public static float GetBackwardLateralFactor(int columnIndex, int transitionColumns) {
        if (transitionColumns <= 0) {
            return 1f;
        }

        if (columnIndex <= 0) {
            return 0f;
        }

        if (columnIndex >= transitionColumns) {
            return 1f;
        }

        return columnIndex / (float)transitionColumns;
    }

    /// <summary>
    /// 前向（Prefab）过渡的**高度**因子：<c>smoothstep((col − 起始列) / (N − 起始列))</c>。
    /// </summary>
    public static float GetForwardHeightFactor(int columnIndex, int startColumn, int endColumn) {
        return SmoothStep(GetForwardProgress(columnIndex, startColumn, endColumn));
    }

    /// <summary>
    /// 前向（Prefab）过渡的**横向距离**因子：原版对横向用**线性**插值（与高度 smoothstep 不同），
    /// 两者使用同一个进度 <c>(col − 起始列) / (N − 起始列)</c>。
    /// </summary>
    public static float GetForwardLateralFactor(int columnIndex, int startColumn, int endColumn) {
        return GetForwardProgress(columnIndex, startColumn, endColumn);
    }

    static float GetForwardProgress(int columnIndex, int startColumn, int endColumn) {
        if (endColumn <= startColumn) {
            return 1f;
        }

        if (columnIndex <= startColumn) {
            return 0f;
        }

        if (columnIndex >= endColumn) {
            return 1f;
        }

        return (columnIndex - startColumn) / (float)(endColumn - startColumn);
    }

    public static bool IsInBackwardTransition(int columnIndex, int transitionColumns) {
        return transitionColumns > 0 && columnIndex < transitionColumns;
    }

    public static bool IsInForwardTransition(int columnIndex, int startColumn) {
        return startColumn > 0 && columnIndex >= startColumn;
    }
}
