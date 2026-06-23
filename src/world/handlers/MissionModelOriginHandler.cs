using System;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.World;

public sealed class MissionModelOriginHandler : IOriginHandler {
    public OriginType OriginType => OriginType.MissionModel;

    public Node3D? Spawn(OriginSpawnContext ctx, Origin origin) {
        if (origin is not MbdFile.MissionModel missionModel) {
            return null;
        }

        var pseudo = new MbdFile.Model {
            modelNum = missionModel.modelNum,
            matNum = missionModel.matNum,
            nodeIndex = missionModel.nodeIndex,
            rotation = missionModel.rotation,
            scale = missionModel.scale,
        };

        try {
            var node = MbdModelSpawner.Spawn(ctx.Mbd, pseudo, ctx.OriginIndex);
            if (node != null) {
                node.Name = $"mission_model_{ctx.OriginIndex}_{missionModel.modelNum}";
            }
            return node;
        } catch (Exception e) {
            GD.PushWarning($"MissionModel {ctx.OriginIndex} spawn failed: {e.Message}");
            return null;
        }
    }
}
