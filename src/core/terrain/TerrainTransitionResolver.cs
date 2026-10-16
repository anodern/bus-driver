using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver.Core.terrain;

public enum TerrainTransitionQuads {
    Quads4 = 4,
    Quads8 = 8,
    Quads16 = 16,
}

/// <summary>
/// 原版地形条带构建器的过渡语义。
///
/// <para><b>过渡宽度（列）</b>由**本路段自身** flag 的 <c>0x30</c>（左）/ <c>0xC0</c>（右）决定，
/// 8 列位（左 0x10 / 右 0x40）置位 → 8；仅 4 列位（左 0x20 / 右 0x80）置位 → 4；未置位 → 16。</para>
///
/// <para><b>过渡占据本段的前 k 列</b>：原版以本段的**列数**（= MBD 路段记录 <c>+0x88</c> 的 tangent 段数 N）
/// 减去过渡宽度得到 k，并夹到 ≥ 1。
/// 原版把 k 作为邻居剖面的过渡**终点列**传入，邻居权值为
/// <c>1 - smoothstep(col/k)</c>（<c>t*t*3 - t*t*t*2</c>）：
/// 列 0 = 完全使用**后向邻段**剖面，列 ≥ k 回到本段剖面。k 是从列号字段派生的**分母/终点**，
/// **不是**过渡的起始列（方法名为 <c>GetTransitionEndColumn</c>：它返回的就是终点列 k）。</para>
///
/// <para><b>混合因子</b>是 smoothstep 缓动而非线性：<c>t = col / k</c>（k = 过渡终点列），
/// 邻居权重 <c>1 - (3t² - 2t³)</c>。</para>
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
    /// 过渡的终点列 k = 原版 <c>本段列数 − (16|8|4)</c>，夹到 ≥ 1。
    /// <paramref name="segmentColumns"/> 为本段总列数（= 段数 N + 1，与 <c>RoadMeshGenerator</c> 的
    /// <c>columnIndex ∈ [0, segmentNum]</c> 一致）；原版用的是 MBD 段数 N，
    /// 两者取自同一字段，相差 1 列。
    ///
    /// <para>语义：过渡占据**列 0 到 k−1**（列 0 = 完全后向邻段剖面，列 ≥ k = 完全本段剖面），
    /// 所以 k 是「混合因子的分母 / 终点列」，**不是**过渡的起始列（方法名为历史命名）。</para>
    /// </summary>
    public static int GetTransitionEndColumn(int segmentColumns, int transitionColumns) {
        if (segmentColumns <= 1 || transitionColumns <= 0) {
            return 0;
        }

        int start = segmentColumns - transitionColumns;
        return start < 1 ? 1 : start;
    }

    public static int GetTransitionEndColumn(int segmentColumns, uint roadFlag, bool isLeft) {
        return GetTransitionEndColumn(segmentColumns, GetTransitionColumns(roadFlag, isLeft));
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
    /// 剖面过渡的混合因子（0 = 完全后向邻段剖面，1 = 完全本段剖面），原版为
    /// <c>1 - smoothstep(col/k)</c>。
    /// <paramref name="transitionEndColumn"/> 即 <see cref="GetTransitionEndColumn"/> 返回的 k：
    /// 列 0 → 0；0 &lt; col &lt; k → <c>smoothstep(col/k)</c>；col ≥ k → 1（纯本段剖面）。
    /// </summary>
    public static float GetEndBlendFactor(int columnIndex, int transitionEndColumn) {
        if (transitionEndColumn <= 0) {
            return 1f;
        }

        if (columnIndex <= 0) {
            return 0f;
        }

        if (columnIndex >= transitionEndColumn) {
            return 1f;
        }

        return SmoothStep(columnIndex / (float)transitionEndColumn);
    }

    public static bool IsInEndTransition(int columnIndex, int transitionEndColumn) {
        return transitionEndColumn > 0 && columnIndex < transitionEndColumn;
    }
}
