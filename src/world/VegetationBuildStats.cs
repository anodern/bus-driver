using System.Collections.Generic;

namespace BusDriver.World;

/// <summary>
/// Lightweight counters for the vegetation build pipeline, used by the whole-map audit scene and by
/// debugging sessions. Counts are recorded when a road side / prefab slot is planned (before rendering),
/// so <see cref="TotalInstances"/> can be compared with both the rendered MultiMesh total and the data-side
/// expectation (≈16.4k for <c>bus1</c>).
/// </summary>
public static class VegetationBuildStats {
    static readonly Dictionary<int, int> SchemeInstances = new();
    static readonly Dictionary<int, int> SchemeSides = new();

    public static long TotalInstances { get; private set; }

    public static long TotalShadowQuads { get; private set; }

    public static long RoadSides { get; private set; }

    public static long PrefabSlots { get; private set; }

    public static void Reset() {
        SchemeInstances.Clear();
        SchemeSides.Clear();
        TotalInstances = 0;
        TotalShadowQuads = 0;
        RoadSides = 0;
        PrefabSlots = 0;
    }

    public static void RecordSide(ushort scheme, int instances, int shadowQuads, bool roadSide) {
        TotalInstances += instances;
        TotalShadowQuads += shadowQuads;
        if (roadSide) {
            RoadSides++;
        } else {
            PrefabSlots++;
        }

        if (scheme == 0xFFFF) {
            return;
        }

        SchemeInstances.TryGetValue(scheme, out int count);
        SchemeInstances[scheme] = count + instances;
        SchemeSides.TryGetValue(scheme, out int sides);
        SchemeSides[scheme] = sides + 1;
    }

    public static IReadOnlyDictionary<int, int> GetSchemeInstances() => SchemeInstances;

    public static IReadOnlyDictionary<int, int> GetSchemeSides() => SchemeSides;
}
