using BusDriver.Core.fs;

namespace BusDriver.World;

/// <summary>
/// MBD 类型码 <c>0x05</c> = <c>mission_point_item</c>（"Generic Mission Point"）。
/// 与 <see cref="QuestPointOriginHandler"/> 同族：只登记数据、不生成几何（Phase 3 任务点逻辑取用）。
/// 注意：base 的 10 张地图实测均无该类型，因此这条路径目前没有真实样本。
/// </summary>
public sealed class MissionPointOriginHandler : IOriginHandler {
    public OriginType OriginType => OriginType.MissionPoint;

    public Godot.Node3D? Spawn(OriginSpawnContext ctx, Origin origin) {
        if (origin is not MbdFile.MissionPoint point) {
            return null;
        }

        WorldRegistry.MissionPoints.Add(new WorldMissionPointEntry {
            OriginIndex = ctx.OriginIndex,
            NodeIndexs = point.nodeIndexs,
        });
        return null;
    }
}
