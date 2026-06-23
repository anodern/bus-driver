using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver.World;

public sealed class WorldCityEntry {
    public Token CityName;
    public float Width;
    public float Height;
    public uint NodeIndex;
}

public sealed class WorldQuestPointEntry {
    public ulong MissionName;
    public uint[] NodeIndexs = [];
}

public sealed class WorldNoWeatherEntry {
    public float Width;
    public float Height;
    public uint NodeIndex;
}

public static class WorldRegistry {
    public static readonly List<WorldCityEntry> Cities = [];
    public static readonly List<WorldQuestPointEntry> QuestPoints = [];
    public static readonly List<WorldNoWeatherEntry> NoWeatherZones = [];

    public static void Clear() {
        Cities.Clear();
        QuestPoints.Clear();
        NoWeatherZones.Clear();
    }
}
