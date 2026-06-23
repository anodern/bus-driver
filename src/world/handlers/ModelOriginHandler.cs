using System;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.World;

public sealed class ModelOriginHandler : IOriginHandler {
    public OriginType OriginType => OriginType.Model;

    public Node3D? Spawn(OriginSpawnContext ctx, Origin origin) {
        if (origin is not MbdFile.Model model) {
            return null;
        }

        try {
            return MbdModelSpawner.Spawn(ctx.Mbd, model, ctx.OriginIndex);
        } catch (Exception e) {
            GD.PushWarning($"Model {ctx.OriginIndex} spawn failed: {e.Message}");
            return null;
        }
    }
}
