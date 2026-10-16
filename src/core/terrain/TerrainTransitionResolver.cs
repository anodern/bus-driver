using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver.Core.terrain;

public enum TerrainTransitionQuads {
    Quads4 = 4,
    Quads8 = 8,
    Quads16 = 16,
}

public static class TerrainTransitionResolver {
    /// <summary>
    /// 该侧过渡列数（原版条带构建器 0x514df0 解码 flag 0x30/0xC0，docs/terrain-exe-recon.md §5.2）：
    /// 8 列位（左 0x10 / 右 0x40）置位 → 8；仅 4 列位（左 0x20 / 右 0x80）置位 → 4；未置位 → 16。
    /// 两位都置位时按 8 处理（与编辑器对话框一致：0x30 与 0x10 都映射到控件 0x449，§1.5）。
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
    /// Blend factor toward the current segment (0 = full backward/previous, 1 = full current).
    /// <paramref name="transitionColumns"/> is the number of longitudinal terrain quads in the blend zone:
    /// columns 0..N inclusive span N quad segments (e.g. 8 quads at 5 m ≈ 40 m with HalfRoadStep).
    /// TODO(§5.2 末条): 原版道路—道路衔接的过渡起点 = 列数 − (16|8|4)（夹到 ≥ 1），而这里从列 0 起算；
    /// 为不影响现有路口对齐，本次不改变 blend 起点语义，该差异待后续单独处理。
    /// </summary>
    public static float GetStartBlendFactor(int columnIndex, int transitionColumns) {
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

    public static bool IsInStartTransition(int columnIndex, int transitionColumns) {
        return transitionColumns > 0 && columnIndex <= transitionColumns;
    }
}
