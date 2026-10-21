using System;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.fs.units;
using Godot;

namespace BusDriver;

public partial class FsSmokeTest : Node3D {
    [Export] public string DefPath = "/def/world/prefab.def";
    [Export] public string SiiPath = "";
    [Export] public string PmdPath = "";
    [Export] public string MapPath = "/map/bus1.mbd";
    [Export] public bool RunMbdLoad = true;
    [Export] public bool RunPmdLoad = false;
    [Export] public bool RunRoadMeshProbe = false;
    [Export] public bool RunLineProbe = false;

    public override void _Ready() {
        RunSmokeTests();
    }

    void RunSmokeTests() {
        if (!GamePaths.ValidateBase(out var baseMsg)) {
            GD.PushError(baseMsg);
            return;
        }
        GD.Print(baseMsg);

        try {
            var def = new DefReader(DefPath);
            GD.Print($"DefReader OK: {DefPath} keys={def.keys.Count}");
        } catch (Exception e) {
            GD.PushError($"DefReader failed: {e.Message}");
        }

        if (!string.IsNullOrWhiteSpace(SiiPath)) {
            try {
                var sii = new SiiNunit(SiiPath, GameUnitFactory.Instance);
                GD.Print($"SiiNunit OK: units={sii.unitMap.Count} roots={sii.root.Count}");
            } catch (Exception e) {
                GD.PushError($"SiiNunit failed: {e.Message}");
            }
        }

        if (!string.IsNullOrWhiteSpace(PmdPath)) {
            try {
                var pmd = Cache.LoadPmd(PmdPath);
                GD.Print($"PMD OK: meshes={pmd.pmgFile.meshCount} groups={pmd.pmgFile.groupCount}");
                var model = PmgMeshBuilder.Build(PmdPath, parent: this);
                GD.Print($"PMG mesh built: {model.Name}");
                RunPmdLoad = true;
            } catch (Exception e) {
                GD.PushError($"PMD failed: {e.Message}");
            }
        }

        if (RunMbdLoad) {
            var builder = new MbdSceneBuilder {
                MapPath = MapPath,
                SpawnAllOnStart = false,
                SpawnPrefabs = true,
                SpawnModels = true,
                SpawnBuildings = false,
            };
            AddChild(builder);
        }

        if (RunRoadMeshProbe) {
            try {
                var mbd = new MbdFile(MapPath);
                RoadMeshProbe.Run(mbd);
            } catch (Exception e) {
                GD.PushError($"RoadMeshProbe failed: {e.Message}");
            }
        }

        if (RunLineProbe) {
            try {
                var mbd = new MbdFile(MapPath);
                RoadMeshProbe.RunLineProbe(mbd);
            } catch (Exception e) {
                GD.PushError($"RoadLineProbe failed: {e.Message}");
            }
        }
    }
}
