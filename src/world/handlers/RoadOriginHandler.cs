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

        Node3D? node;
        try {
            node = RoadMeshGenerator.BuildRoadSegment(ctx.Mbd, road, ctx.OriginIndex);
        } catch (Exception e) {
            GD.PushWarning($"Road {ctx.OriginIndex} mesh failed: {e.Message}");
            return null;
        }

        if (node == null || !ctx.SpawnSigns) {
            return node;
        }

        // Signs hang off the road node so they stream in/out with their road chunk. The road node is
        // offset to the segment start and builds its vertices relative to that, so sign transforms are
        // made local to the road node here.
        try {
            Node3D? signs = SignSpawner.SpawnForRoad(ctx.Mbd, road, ctx.OriginIndex, node.Transform);
            if (signs != null) {
                node.AddChild(signs);
            }
        } catch (Exception e) {
            GD.PushWarning($"Road {ctx.OriginIndex} signs failed: {e.Message}");
        }
        return node;
    }
}
