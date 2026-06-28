using System;
using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver.Core;

/// <summary>Headless smoke test runnable via tools/BusDriver.Smoke or Godot scene.</summary>
public static class FsSmokeRunner {
    public static int Run(string[] args) {
        string? overridePath = args.Length > 0 && !string.IsNullOrWhiteSpace(args[0]) ? args[0] : null;
        GamePaths.MountGameData(overridePath);

        if (!GamePaths.ValidateBase(out var msg)) {
            global::System.Console.Error.WriteLine(msg);
            return 1;
        }
        global::System.Console.WriteLine(msg);

        try {
            var def = new DefReader("/def/world/prefab.def");
            global::System.Console.WriteLine($"DefReader: keys={def.keys.Count}");
        } catch (Exception e) {
            global::System.Console.Error.WriteLine($"DefReader failed: {e.Message}");
            return 2;
        }

        try {
            var mbd = new MbdFile("/map/bus1.mbd");
            global::System.Console.WriteLine($"MbdFile: nodes={mbd.nodeCount} origins={mbd.originCount}");

            var typeCounts = new System.Collections.Generic.Dictionary<OriginType, int>();
            for (uint i = 0; i < mbd.originCount; i++) {
                var type = mbd.origins[i]?.nodeType ?? 0;
                typeCounts.TryGetValue(type, out int count);
                typeCounts[type] = count + 1;
            }

            foreach (var pair in typeCounts) {
                global::System.Console.WriteLine($"  Origin {pair.Key}: {pair.Value}");
            }

            PrefabDefLoader.EnsureLoaded();
            global::System.Console.WriteLine($"PrefabDef count={PrefabDefLoader.Count}");

            for (uint i = 0; i < Math.Min(6, mbd.originCount); i++) {
                if (mbd.origins[i].nodeType == OriginType.Road) {
                    var road = (MbdFile.Road)mbd.origins[i];
                    global::System.Console.WriteLine($"Road{i}: offset_left={road.dataLeft.railOffset} offset_right={road.dataRight.railOffset}");
                }
            }

            int city = 0, cityTerrain = 0, sideL = 0, sideR = 0, width0BothFlags = 0, originMismatch = 0;
            for (uint i = 0; i < mbd.originCount; i++) {
                if (mbd.origins[i] is not MbdFile.Road road) {
                    continue;
                }
                if (!GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.CityRoad)) {
                    continue;
                }
                city++;
                bool terrainOnly = GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.Terrain);
                if (terrainOnly) {
                    cityTerrain++;
                }
                var node = mbd.GetNode(road.startIndex);
                if (node.thisOrigin != i) {
                    originMismatch++;
                }
                bool l02 = GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.LeftSidewalk02);
                bool l12 = GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.LeftSidewalk12);
                if (l02 && l12) {
                    width0BothFlags++;
                }
                if (!terrainOnly && road.SidewalkWidthL > 0f) {
                    sideL++;
                }
                if (!terrainOnly && road.SidewalkWidthR > 0f) {
                    sideR++;
                }
            }
            global::System.Console.WriteLine(
                $"City roads: {city} terrainOnly={cityTerrain} expectSidewalkL={sideL} expectSidewalkR={sideR} " +
                $"width0BothFlagsL={width0BothFlags} thisOriginMismatch={originMismatch}");

            RoadDefLoader.EnsureLoaded();
            global::System.Console.WriteLine(
                $"RoadDef: lineMaterial={RoadDefLoader.GetLineMaterialPath()} lookCount={RoadDefLoader.GetLookCount()}");
            VerifyRoadLook(14, expectLines: false, "city 2_no_lines");
            VerifyRoadLook(4, expectLines: true, "city 9_s4.5");
            VerifyRoadLook(5, expectLines: true, "hw 9_s4.5");
        } catch (Exception e) {
            global::System.Console.Error.WriteLine($"MbdFile failed: {e.Message}");
            return 3;
        }

        global::System.Console.WriteLine("FsSmokeRunner OK");
        return 0;
    }

    static void VerifyRoadLook(uint index, bool expectLines, string expectedName) {
        var look = RoadDefLoader.GetLook(index);
        if (look.name != expectedName) {
            throw new InvalidOperationException($"road_look_data{index} name={look.name}, expected {expectedName}");
        }
        if (look.HasLineMarkings() != expectLines) {
            throw new InvalidOperationException(
                $"road_look_data{index} ({look.name}) HasLineMarkings={look.HasLineMarkings()}, expected {expectLines}");
        }
        global::System.Console.WriteLine(
            $"  road_look_data{index} ({look.name}): lines={look.HasLineMarkings()} " +
            $"lanes={look.laneCountLeft}/{look.laneCountRight} center={look.centerLine} doubleW={look.doubleWLine}");
    }
}
