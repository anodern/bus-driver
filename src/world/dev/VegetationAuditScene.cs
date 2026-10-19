using System;
using System.Linq;
using Godot;
using BusDriver.Core.world;
using BusDriver.World;

namespace BusDriver;

/// <summary>
/// Whole-map vegetation audit: loads every chunk (roads + prefabs only), then sums the vegetation
/// MultiMesh instance counts and compares them with the expected magnitude derived from the data
/// analysis (~16.4k instances on <c>bus1</c>: 545 built road sides + 17 prefab slots).
///
/// Run headless: <c>godot --headless scenes/dev/VegetationAudit.tscn</c>; exit code 0 = PASS.
/// Env overrides: <c>BUSDRIVER_VEG_MIN</c> / <c>BUSDRIVER_VEG_MAX</c>.
/// </summary>
public partial class VegetationAuditScene : Node3D {
    [Export] public string MapPath = "/map/bus1.mbd";
    [Export] public int MaxLoadFrames = 5000;
    [Export] public int MinInstances = 8000;
    [Export] public int MaxInstances = 30000;

    public override async void _Ready() {
        var mapRoot = new Node3D { Name = "MapRoot" };
        AddChild(mapRoot);

        var camera = new Camera3D {
            Name = "Camera3D",
            Position = new Vector3(0f, 40f, 80f),
            Current = true,
        };
        AddChild(camera);

        int minInstances = ParseEnvInt("BUSDRIVER_VEG_MIN", MinInstances);
        int maxInstances = ParseEnvInt("BUSDRIVER_VEG_MAX", MaxInstances);

        VegetationDefLoader.EnsureLoaded();
        VegetationBuildStats.Reset();

        var manager = new WorldChunkManager {
            Name = "WorldChunkManager",
            MapPath = MapPath,
            MapRootPath = new NodePath("../MapRoot"),
            CameraPath = new NodePath("../Camera3D"),
            SpawnPrefabs = true,
            SpawnModels = false,
            SpawnBuildings = false,
            SpawnMovers = false,
            SpawnSigns = false,
            ShowDebugMarkers = false,
            SpawnAllChunksOnReady = true,
        };
        AddChild(manager);

        // Wait until the all-chunks loader stops making progress.
        int lastOrigins = -1;
        int lastChunks = -1;
        int stableFrames = 0;
        for (int frame = 0; frame < MaxLoadFrames; frame++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            if (manager.LoadedOriginCount == lastOrigins && manager.LoadedChunkCount == lastChunks) {
                stableFrames++;
                if (stableFrames >= 45 && manager.LoadedChunkCount > 0) {
                    break;
                }
            } else {
                lastOrigins = manager.LoadedOriginCount;
                lastChunks = manager.LoadedChunkCount;
                stableFrames = 0;
            }
        }

        int instances = 0;
        int modelGroups = 0;
        int shadowQuads = 0;
        int shadowGroups = 0;
        Collect(mapRoot, ref instances, ref modelGroups, ref shadowQuads, ref shadowGroups);

        GD.Print($"VegetationAudit: origins={manager.LoadedOriginCount} chunks={manager.LoadedChunkCount} " +
                 $"instances={instances} modelGroups={modelGroups} shadowQuads={shadowQuads} shadowGroups={shadowGroups} " +
                 $"plannedInstances={VegetationBuildStats.TotalInstances} roadSides={VegetationBuildStats.RoadSides} " +
                 $"prefabSlots={VegetationBuildStats.PrefabSlots} " +
                 $"expected=[{minInstances},{maxInstances}]");

        // Per-scheme planned instances (road + prefab). The data-side expectation for bus1 is:
        // oak5 3692, spruce2_s 2881, spruce2 2448, oak1 1606, oak2 1425, spruce3_far_s 986, ...
        var schemes = VegetationBuildStats.GetSchemeInstances()
            .OrderByDescending(pair => pair.Value)
            .Take(20);
        foreach (var pair in schemes) {
            var scheme = VegetationDefLoader.GetScheme((ushort)pair.Key);
            VegetationBuildStats.GetSchemeSides().TryGetValue(pair.Key, out int sides);
            GD.Print($"VegetationAudit: scheme {pair.Key} '{scheme?.Name ?? "?"}' planned={pair.Value} sides={sides}");
        }

        if (instances != VegetationBuildStats.TotalInstances) {
            GD.PrintErr($"VegetationAudit: rendered instances {instances} != planned {VegetationBuildStats.TotalInstances} " +
                        "(some models failed to load or were out of range)");
        }

        bool pass = instances >= minInstances && instances <= maxInstances
                    && modelGroups > 0
                    && shadowQuads > 0;
        if (!pass) {
            GD.PrintErr($"VegetationAudit: instance count outside expected range or no vegetation rendered " +
                        $"(instances={instances}, min={minInstances}, max={maxInstances}, groups={modelGroups})");
        }

        GD.Print(pass ? "VegetationAudit PASS" : "VegetationAudit FAIL");
        GetTree().Quit(pass ? 0 : 1);
    }

    static void Collect(Node node, ref int instances, ref int modelGroups, ref int shadowQuads, ref int shadowGroups) {
        if (node is MultiMeshInstance3D multi && multi.Multimesh != null && IsUnderVegetation(node, out bool shadow)) {
            if (shadow) {
                shadowQuads += multi.Multimesh.InstanceCount;
                shadowGroups++;
            } else {
                instances += multi.Multimesh.InstanceCount;
                modelGroups++;
            }
        } else if (node is MeshInstance3D shadowMesh && shadowMesh.Mesh is ArrayMesh shadowArray
                   && IsUnderVegetation(node, out bool isShadow) && isShadow) {
            // 假阴影是一张普通 ArrayMesh：每 4 个顶点 = 一个 band 四边形。
            for (int surface = 0; surface < shadowArray.GetSurfaceCount(); surface++) {
                var arrays = shadowArray.SurfaceGetArrays(surface);
                if (arrays[(int)Mesh.ArrayType.Vertex].VariantType == Variant.Type.PackedVector3Array) {
                    shadowQuads += arrays[(int)Mesh.ArrayType.Vertex].AsVector3Array().Length / 4;
                }
            }

            shadowGroups++;
        }

        foreach (var child in node.GetChildren()) {
            Collect(child, ref instances, ref modelGroups, ref shadowQuads, ref shadowGroups);
        }
    }

    static bool IsUnderVegetation(Node node, out bool shadow) {
        shadow = false;
        Node? current = node;
        while (current != null) {
            string name = current.Name.ToString();
            if (name.StartsWith("vegetation_shadows", StringComparison.Ordinal)) {
                shadow = true;
                return true;
            }

            if (name.StartsWith("vegetation", StringComparison.Ordinal)) {
                return true;
            }

            current = current.GetParent();
        }

        return false;
    }

    static int ParseEnvInt(string name, int fallback) =>
        int.TryParse(System.Environment.GetEnvironmentVariable(name), out int value) ? value : fallback;
}
