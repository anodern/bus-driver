using System;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.World;

public sealed class AnimatedModelOriginHandler : IOriginHandler {
    public OriginType OriginType => OriginType.AnimatedModel;

    public Node3D? Spawn(OriginSpawnContext ctx, Origin origin) {
        if (origin is not MbdFile.AnimatedModel animated) {
            return null;
        }

        var pseudo = new MbdFile.Model {
            modelNum = animated.modelNum,
            matNum = animated.matNum,
            nodeIndex = animated.nodeIndex,
            rotation = animated.rotation,
            scale = animated.scale,
        };

        try {
            var node = MbdModelSpawner.Spawn(ctx.Mbd, pseudo, ctx.OriginIndex);
            if (node != null) {
                node.Name = $"animated_model_{ctx.OriginIndex}_{animated.modelNum}";
            }
            return node;
        } catch (Exception e) {
            GD.PushWarning($"AnimatedModel {ctx.OriginIndex} spawn failed: {e.Message}");
            return null;
        }
    }
}
