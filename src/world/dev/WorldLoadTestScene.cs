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

        string? capturePath = System.Environment.GetEnvironmentVariable("BUS_DRIVER_DEBUG_CAPTURE");
        if (!string.IsNullOrWhiteSpace(capturePath)) {
            _ = CaptureDebugFrame(capturePath);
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
