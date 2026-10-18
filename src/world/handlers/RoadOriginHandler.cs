using System;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.World;

public sealed class RoadOriginHandler : IOriginHandler {
    public OriginType OriginType => OriginType.Road;

    public Node3D? Spawn(OriginSpawnContext ctx, Origin origin) {
        if (origin is not MbdFile.Road road) {
            return null;
        }

        try {
            return RoadMeshGenerator.BuildRoadSegment(ctx.Mbd, road, ctx.OriginIndex);
        } catch (Exception e) {
            GD.PushWarning($"Road {ctx.OriginIndex} mesh failed: {e.Message}");
            return null;
        }
    }

}
