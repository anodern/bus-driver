using Godot;
using BusDriver.Core.fs;
using BusDriver.World;
using System.Globalization;

namespace BusDriver;

/// <summary>Free camera + chunk streaming HUD for map inspection.</summary>
public partial class WorldLoadTestScene : Node3D {
    [Export] public string MapPath = "/map/bus1.mbd";
    [Export] public Vector3 CameraStart = new(0f, 40f, 80f);

    Label? _hud;
    WorldChunkManager? _manager;

    public override void _Ready() {
        var mapRoot = new Node3D { Name = "MapRoot" };
        AddChild(mapRoot);

        // P0 material work: optional lighting from the shipped sun_data/sky_data tables
        // (BUSDRIVER_LIGHTING=1, optional BUSDRIVER_SUN / BUSDRIVER_SKY indices).
        bool useEnvironmentLighting = System.Environment.GetEnvironmentVariable("BUSDRIVER_LIGHTING") == "1";
        int sunIndex = ParseEnvInt("BUSDRIVER_SUN", 0);
        int skyIndex = ParseEnvInt("BUSDRIVER_SKY", 0);
        if (useEnvironmentLighting) {
            EnvironmentLighting.Apply(this, sunIndex, skyIndex);
        } else {
            AddChild(OutdoorSceneLighting.CreateSun());
            AddChild(OutdoorSceneLighting.CreateWorldEnvironment());
        }
        if (SunSkyDatabase.TryGetSun(sunIndex, out SunDef sun) && SunSkyDatabase.TryGetSky(skyIndex, out SkyDef sky)) {
            MaterialGlobals.SetSunSky(sun, sky);
            MaterialGlobals.NightBlend = sun.Night ? 1f : 0f;
        }

        var camera = new Camera3D {
            Name = "Camera3D",
            Position = CameraStart,
            Current = true,
        };
        AddChild(camera);
        ApplyDebugCameraOverride(camera);

        _manager = new WorldChunkManager {
            Name = "WorldChunkManager",
            MapPath = MapPath,
            MapRootPath = new NodePath("../MapRoot"),
            CameraPath = new NodePath("../Camera3D"),
            SpawnPrefabs = true,
            SpawnModels = true,
            SpawnBuildings = true,
            // Movers are real world objects (helicopters, cranes, signs, flags) with their own animation;
            // ShowDebugMarkers only affects the other origin types' markers, not whether movers appear.
            SpawnMovers = true,
            // Roads carry sign objects; BUSDRIVER_SIGNS=0 is the A/B switch for sign debugging.
            SpawnSigns = System.Environment.GetEnvironmentVariable("BUSDRIVER_SIGNS") != "0",
            ShowDebugMarkers = true,
        };
        AddChild(_manager);

        _hud = new Label {
            Name = "Hud",
            OffsetLeft = 12f,
            OffsetTop = 12f,
        };
        AddChild(_hud);

        InitBenchmark();

        string? capturePath = System.Environment.GetEnvironmentVariable("BUS_DRIVER_DEBUG_CAPTURE");
        if (!string.IsNullOrWhiteSpace(capturePath)) {
            _ = CaptureDebugFrame(capturePath);
        }

        // Debug probe: BUSDRIVER_DEBUG_MESH_AT="x,y,z,radius" dumps every MeshInstance3D whose world
        // AABB intersects the given sphere (material/shader, surface format, vertex colour stats).
        // Used to diagnose dark decal/line meshes without opening the editor.
        string? meshDump = System.Environment.GetEnvironmentVariable("BUSDRIVER_DEBUG_MESH_AT");
        if (!string.IsNullOrWhiteSpace(meshDump)) {
            _ = DumpMeshesNear(meshDump);
        }
    }

    async System.Threading.Tasks.Task DumpMeshesNear(string spec) {
        for (int i = 0; i < 240; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        string[] parts = spec.Split(',');
        if (parts.Length < 3
            || !float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x)
            || !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y)
            || !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float z)) {
            GD.PushError($"BUSDRIVER_DEBUG_MESH_AT invalid: {spec}");
            return;
        }
        float radius = parts.Length > 3
            && float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float r)
            ? r : 25f;
        var center = new Vector3(x, y, z);
        GD.Print($"MESH_DUMP center={center} radius={radius}");
        int found = 0;
        DumpMeshesRecursive(this, center, radius, ref found);
        GD.Print($"MESH_DUMP done found={found}");
    }

    static void DumpMeshesRecursive(Node node, Vector3 center, float radius, ref int found) {
        foreach (Node child in node.GetChildren()) {
            if (child is MeshInstance3D mi && mi.Mesh != null) {
                Aabb worldAabb = mi.GlobalTransform * mi.GetAabb();
                if (worldAabb.Grow(radius).HasPoint(center)) {
                    found++;
                    string material = "null";
                    var mat = mi.MaterialOverride ?? (mi.Mesh.GetSurfaceCount() > 0 ? mi.Mesh.SurfaceGetMaterial(0) : null);
                    if (mat != null) {
                        material = mat.ResourceName;
                        if (mat is ShaderMaterial sm && sm.Shader != null) {
                            material += $" shader={sm.Shader.ResourcePath}";
                        } else {
                            material = $"{mat.GetType().Name} name={material}";
                        }
                    }
                    var sb = new System.Text.StringBuilder();
                    sb.Append($"MESH_DUMP node='{mi.Name}' path='{mi.GetPath()}' aabbWorld={worldAabb} material={material}");
                    if (mi.Mesh is ArrayMesh am) {
                        for (int s = 0; s < am.GetSurfaceCount(); s++) {
                            Mesh.ArrayFormat fmt = am.SurfaceGetFormat(s);
                            bool hasColor = (fmt & Mesh.ArrayFormat.FormatColor) != 0;
                            sb.Append($" surface[{s}] format={fmt} hasColor={hasColor}");
                            if (hasColor) {
                                Godot.Collections.Array arrays = am.SurfaceGetArrays(s);
                                if (arrays[(int)Mesh.ArrayType.Color].VariantType == Variant.Type.PackedColorArray) {
                                    Color[] colors = arrays[(int)Mesh.ArrayType.Color].AsColorArray();
                                    float min = float.MaxValue, max = float.MinValue;
                                    int zero = 0;
                                    foreach (Color c in colors) {
                                        float v = Mathf.Max(c.R, Mathf.Max(c.G, c.B));
                                        min = Mathf.Min(min, v);
                                        max = Mathf.Max(max, v);
                                        if (v <= 0.001f) {
                                            zero++;
                                        }
                                    }
                                    sb.Append($" colors={colors.Length} rgbMax[min={min:F3},max={max:F3}] blackVerts={zero}");
                                }
                            }
                        }
                    }
                    GD.Print(sb.ToString());
                }
            }
            if (child is Node3D) {
                DumpMeshesRecursive(child, center, radius, ref found);
            }
        }
    }

    public override void _Process(double delta) {
        if (_hud == null || _manager == null) {
            return;
        }

        _hud.Text =
            $"Chunks loaded: {_manager.LoadedChunkCount}\n" +
            $"Origins spawned: {_manager.LoadedOriginCount} / {_manager.TotalOriginCount}\n" +
            $"Prefab templates: {PrefabLibrary.LoadedTemplateCount}\n" +
            $"Materials: {MaterialConverter.CreatedCount} shader / {MaterialConverter.FallbackCount} fallback";

        UpdateBenchmark(delta);
    }

    // ------------------------------------------------------------------------------------------
    // Optional frame-time benchmark (P1.7 performance check).
    // BUSDRIVER_BENCH=1 + optional BUSDRIVER_BENCH_WARMUP (default 90) / BUSDRIVER_BENCH_FRAMES
    // (default 120) / BUSDRIVER_BENCH_QUIT=0. Prints one BENCH line and quits by default so the
    // run can be scripted for day/night/material/shadow comparisons.
    // ------------------------------------------------------------------------------------------
    bool _benchEnabled;
    bool _benchQuit;
    int _benchWarmup;
    int _benchWindowFrames;
    int _benchFrame;
    int _benchSamples;
    double _benchAccumMs;
    double _benchMinMs = double.MaxValue;
    double _benchMaxMs;

    void InitBenchmark() {
        _benchEnabled = System.Environment.GetEnvironmentVariable("BUSDRIVER_BENCH") == "1";
        if (!_benchEnabled) {
            return;
        }
        _benchWarmup = ParseEnvInt("BUSDRIVER_BENCH_WARMUP", 90);
        _benchWindowFrames = ParseEnvInt("BUSDRIVER_BENCH_FRAMES", 120);
        _benchQuit = System.Environment.GetEnvironmentVariable("BUSDRIVER_BENCH_QUIT") != "0";
        // The project ships with a 60 FPS cap for normal play; benchmarks need the uncapped cost.
        Engine.MaxFps = 0;
        DisplayServer.WindowSetVsyncMode(DisplayServer.VSyncMode.Disabled);
        _benchFrame = 0;
        _benchSamples = 0;
        _benchAccumMs = 0;
        _benchMinMs = double.MaxValue;
        _benchMaxMs = 0;
    }

    void UpdateBenchmark(double delta) {
        if (!_benchEnabled) {
            return;
        }
        _benchFrame++;
        if (_benchFrame <= _benchWarmup) {
            return;
        }
        double ms = delta * 1000.0;
        _benchSamples++;
        _benchAccumMs += ms;
        _benchMinMs = Math.Min(_benchMinMs, ms);
        _benchMaxMs = Math.Max(_benchMaxMs, ms);
        if (_benchSamples < _benchWindowFrames) {
            return;
        }

        double avgMs = _benchAccumMs / _benchSamples;
        double fps = avgMs > 0 ? 1000.0 / avgMs : 0;
        GD.Print($"BENCH fps_avg={fps:F1} frame_ms_avg={avgMs:F2} frame_ms_min={_benchMinMs:F2} " +
                 $"frame_ms_max={_benchMaxMs:F2} samples={_benchSamples} chunks={_manager?.LoadedChunkCount ?? 0} " +
                 $"origins={_manager?.LoadedOriginCount ?? 0} materials_shader={MaterialConverter.CreatedCount} " +
                 $"materials_fallback={MaterialConverter.FallbackCount} " +
                 $"draw_calls={Performance.GetMonitor(Performance.Monitor.RenderTotalDrawCallsInFrame)} " +
                 $"primitives={Performance.GetMonitor(Performance.Monitor.RenderTotalPrimitivesInFrame)} " +
                 $"nodes={Performance.GetMonitor(Performance.Monitor.ObjectNodeCount)}");

        _benchSamples = 0;
        _benchAccumMs = 0;
        _benchMinMs = double.MaxValue;
        _benchMaxMs = 0;
        if (_benchQuit) {
            GetTree().Quit(0);
        }
    }

    static void ApplyDebugCameraOverride(Camera3D camera) {
        if (TryParseVector3(
                System.Environment.GetEnvironmentVariable("BUS_DRIVER_DEBUG_CAMERA_POS"),
                out var position)) {
            camera.Position = position;
        }

        if (TryParseVector3(
                System.Environment.GetEnvironmentVariable("BUS_DRIVER_DEBUG_CAMERA_TARGET"),
                out var target)) {
            camera.LookAt(target, Vector3.Up);
        }
    }

    async System.Threading.Tasks.Task CaptureDebugFrame(string capturePath) {
        // World origins and materials load synchronously in the first frames, while
        // the renderer still needs a short warm-up before the viewport can be read.
        for (int i = 0; i < 180; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        var image = GetViewport().GetTexture().GetImage();
        var error = image.SavePng(capturePath);
        GD.Print($"Terrain debug capture: path={capturePath} error={error}");
        GD.Print($"WORLD_CAPTURE materials_shader={MaterialConverter.CreatedCount} materials_fallback={MaterialConverter.FallbackCount}");
        GetTree().Quit(error == Error.Ok ? 0 : 1);
    }

    static int ParseEnvInt(string name, int fallback) {
        string? value = System.Environment.GetEnvironmentVariable(name);
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ? parsed : fallback;
    }

    static bool TryParseVector3(string? value, out Vector3 result) {
        result = Vector3.Zero;
        if (string.IsNullOrWhiteSpace(value)) {
            return false;
        }

        string[] parts = value.Split(',');
        if (parts.Length != 3
            || !float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x)
            || !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y)
            || !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float z)) {
            GD.PushWarning($"Invalid debug camera vector: {value}");
            return false;
        }

        result = new Vector3(x, y, z);
        return true;
    }
}
