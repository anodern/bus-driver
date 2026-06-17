using System;
using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver.Core;

/// <summary>Headless smoke test runnable via: dotnet run --project "Bus Driver.csproj" (if OutputType exe) or Godot scene.</summary>
public static class FsSmokeRunner {
    public static int Run(string[] args) {
        if (args.Length > 0 && !string.IsNullOrWhiteSpace(args[0])) {
            GamePaths.BasePath = args[0];
        }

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
            var mapPath = GamePaths.CombineBase("/map/bus1.mbd");
            var mbd = new MbdFile(mapPath);
            global::System.Console.WriteLine($"MbdFile: nodes={mbd.nodeCount} origins={mbd.originCount}");
            for (uint i = 0; i < Math.Min(6, mbd.originCount); i++) {
                if (mbd.origins[i].nodeType == OriginType.Road) {
                    var road = (MbdFile.Road)mbd.origins[i];
                    global::System.Console.WriteLine($"Road{i}: offset_left={road.dataLeft.railOffset} offset_right={road.dataRight.railOffset}");
                }
            }
        } catch (Exception e) {
            global::System.Console.Error.WriteLine($"MbdFile failed: {e.Message}");
            return 3;
        }

        global::System.Console.WriteLine("FsSmokeRunner OK");
        return 0;
    }
}
