using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.World;

public sealed class MoverOriginHandler : IOriginHandler {
    public OriginType OriginType => OriginType.Mover;

    public Node3D? Spawn(OriginSpawnContext ctx, Origin origin) {
        if (!ctx.ShowDebugMarkers || origin is not MbdFile.Mover mover) {
            return null;
        }

        if (mover.nodeCount < 2) {
            return null;
        }

        var root = new Node3D { Name = $"mover_{ctx.OriginIndex}_{mover.moverNum}" };
        var curve = new Path3D { Name = "path" };
        var curve3D = new Curve3D();

        for (uint i = 0; i < mover.nodeCount; i++) {
            uint nodeIdx = mover.nodeIndexs[i];
            if (nodeIdx >= ctx.Mbd.nodes.Length) {
                continue;
            }

            var pos = FsVec.ToGodot(ctx.Mbd.nodes[nodeIdx].position);
            curve3D.AddPoint(pos);
        }

        curve.Curve = curve3D;
        root.AddChild(curve);
        return root;
    }
}
