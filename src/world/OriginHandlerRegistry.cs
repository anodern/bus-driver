using System.Collections.Generic;
using BusDriver.Core.fs;

namespace BusDriver.World;

public static class OriginHandlerRegistry {
    static readonly Dictionary<OriginType, IOriginHandler> Handlers = new();
    static bool _initialized;

    public static void EnsureInitialized() {
        if (_initialized) {
            return;
        }
        _initialized = true;

        Register(new RoadOriginHandler());
        Register(new ModelOriginHandler());
        Register(new PrefabOriginHandler());
        Register(new BuildingOriginHandler());
        Register(new BusStopOriginHandler());
        Register(new MissionModelOriginHandler());
        Register(new CityOriginHandler());
        Register(new QuestPointOriginHandler());
        Register(new MissionPointOriginHandler());
        Register(new CutPlaneOriginHandler());
        Register(new NoWeatherOriginHandler());
        Register(new MoverOriginHandler());
        Register(new AnimatedModelOriginHandler());
    }

    public static void Register(IOriginHandler handler) {
        Handlers[handler.OriginType] = handler;
    }

    public static IOriginHandler? Get(OriginType type) {
        EnsureInitialized();
        return Handlers.TryGetValue(type, out var handler) ? handler : null;
    }

    public static IReadOnlyDictionary<OriginType, IOriginHandler> All {
        get {
            EnsureInitialized();
            return Handlers;
        }
    }
}
