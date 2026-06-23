using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.World;

public sealed class NoWeatherOriginHandler : IOriginHandler {
    public OriginType OriginType => OriginType.NoWeather;

    public Node3D? Spawn(OriginSpawnContext ctx, Origin origin) {
        if (origin is not MbdFile.NoWeather zone) {
            return null;
        }

        WorldRegistry.NoWeatherZones.Add(new WorldNoWeatherEntry {
            Width = zone.width,
            Height = zone.height,
            NodeIndex = zone.nodeIndex,
        });
        return null;
    }
}
