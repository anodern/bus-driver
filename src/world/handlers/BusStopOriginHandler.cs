using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.World;

public sealed class BusStopOriginHandler : IOriginHandler {
    public OriginType OriginType => OriginType.BusStop;

    public Node3D? Spawn(OriginSpawnContext ctx, Origin origin) {
        if (origin is not MbdFile.BusStop stop) {
            return null;
        }

        if (stop.nodeIndex >= ctx.Mbd.nodes.Length) {
            return null;
        }

        var node = ctx.Mbd.nodes[stop.nodeIndex];
        var root = new Node3D {
            Name = $"bus_stop_{ctx.OriginIndex}_{stop.stopID}",
            Position = FsVec.ToGodot(node.position),
        };

        var zone = new BusStopZone {
            Name = "zone",
            StopNum = stop.stopNum,
            StopId = stop.stopID,
        };
        root.AddChild(zone);

        var shape = new CollisionShape3D {
            Shape = new BoxShape3D { Size = new Vector3(4f, 2f, 8f) },
            Position = new Vector3(0f, 1f, 0f),
        };
        zone.AddChild(shape);
        return root;
    }
}
