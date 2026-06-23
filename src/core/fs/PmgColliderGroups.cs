using System;
using System.Collections.Generic;

namespace BusDriver.Core.fs;

/// <summary>PMG group names used for collision-only geometry in building/railing models.</summary>
public static class PmgColliderGroups {
    static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase) {
        "coll", "wcoll", "coll1",
        "centercol", "startcol", "endcol",
        "centercol5m", "centercol15m",
        "startcol5m", "startcol15m",
        "endcol5m", "endcol15m",
    };

    public static bool IsColliderGroup(string groupName) => Names.Contains(groupName);
}
