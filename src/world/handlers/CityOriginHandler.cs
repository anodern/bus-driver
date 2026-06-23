using BusDriver.Core.fs;

namespace BusDriver.World;

public sealed class CityOriginHandler : IOriginHandler {
    public OriginType OriginType => OriginType.City;

    public Godot.Node3D? Spawn(OriginSpawnContext ctx, Origin origin) {
        if (origin is not MbdFile.City city) {
            return null;
        }

        WorldRegistry.Cities.Add(new WorldCityEntry {
            CityName = city.cityName,
            Width = city.width,
            Height = city.height,
            NodeIndex = city.nodeIndex,
        });
        return null;
    }
}
