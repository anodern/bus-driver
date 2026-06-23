using System;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.World;

public sealed class BuildingOriginHandler : IOriginHandler {
    public OriginType OriginType => OriginType.Building;

    public Node3D? Spawn(OriginSpawnContext ctx, Origin origin) {
        if (origin is not MbdFile.Building building) {
            return null;
        }

        try {
            return BuildingSpawner.Spawn(ctx.Mbd, building, ctx.OriginIndex);
        } catch (Exception e) {
            GD.PushWarning($"Building {ctx.OriginIndex} spawn failed: {e.Message}");
            return null;
        }
    }
}
