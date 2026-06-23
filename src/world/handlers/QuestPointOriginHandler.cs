using BusDriver.Core.fs;

namespace BusDriver.World;

public sealed class QuestPointOriginHandler : IOriginHandler {
    public OriginType OriginType => OriginType.QuestPoint;

    public Godot.Node3D? Spawn(OriginSpawnContext ctx, Origin origin) {
        if (origin is not MbdFile.QuestPoint quest) {
            return null;
        }

        WorldRegistry.QuestPoints.Add(new WorldQuestPointEntry {
            MissionName = quest.missionName,
            NodeIndexs = quest.nodeIndexs,
        });
        return null;
    }
}
