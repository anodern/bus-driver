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

/// <summary>
/// MBD 类型码 <c>0x05</c>（<c>mission_point_item</c>，"Generic Mission Point"）的注册表条目。
/// 原版记录体只有 flag/distance/两个未知 dword + 3 个节点索引，不含字符串，因此这里只登记几何关联，
/// 供 Phase 3 任务点逻辑取用。
/// </summary>
public sealed class WorldMissionPointEntry {
    public uint OriginIndex;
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
    public static readonly List<WorldMissionPointEntry> MissionPoints = [];
    public static readonly List<WorldNoWeatherEntry> NoWeatherZones = [];

    public static void Clear() {
        Cities.Clear();
        QuestPoints.Clear();
        MissionPoints.Clear();
        NoWeatherZones.Clear();
    }
}
