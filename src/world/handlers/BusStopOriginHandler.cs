using BusDriver;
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

        var entry = BusStopDefLoader.GetModel(stop.stopNum);
        var node = ctx.Mbd.nodes[stop.nodeIndex];
        var root = new Node3D {
            Name = $"bus_stop_{ctx.OriginIndex}_{stop.stopID}",
            Position = FsVec.ToGodot(node.position),
            RotationDegrees = MbdModelSpawner.RotationFromNodeDirection(node.direction),
        };

        BusStopSpawner.AttachTo(root, stop.stopNum, ctx.OriginIndex);

        var zonePivot = new Node3D {
            Name = "zone_pivot",
            RotationDegrees = new Vector3(0f, MbdModelSpawner.BusStopPlateYawDegrees, 0f),
        };
        root.AddChild(zonePivot);

        var zone = new BusStopZone {
            Name = "zone",
            StopNum = stop.stopNum,
            StopId = stop.stopID,
        };
        zonePivot.AddChild(zone);
        zone.AddChild(BusStopSpawner.CreateTriggerShape(entry));

        return root;
    }
}
