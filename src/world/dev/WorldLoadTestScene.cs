using Godot;
using BusDriver.World;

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

        var sun = new DirectionalLight3D {
            Name = "Sun",
            RotationDegrees = new Vector3(-55f, -45f, 0f),
            ShadowEnabled = true,
        };
        AddChild(sun);

        var envNode = new WorldEnvironment {
            Name = "WorldEnvironment",
            Environment = new Godot.Environment {
                BackgroundMode = Godot.Environment.BGMode.Sky,
                Sky = new Sky { SkyMaterial = new ProceduralSkyMaterial() },
            },
        };
        AddChild(envNode);

        var camera = new Camera3D {
            Name = "Camera3D",
            Position = CameraStart,
            Current = true,
        };
        AddChild(camera);

        _manager = new WorldChunkManager {
            Name = "WorldChunkManager",
            MapPath = MapPath,
            MapRootPath = new NodePath("../MapRoot"),
            CameraPath = new NodePath("../Camera3D"),
            SpawnPrefabs = true,
            SpawnModels = true,
            SpawnBuildings = true,
            ShowDebugMarkers = true,
        };
        AddChild(_manager);

        _hud = new Label {
            Name = "Hud",
            OffsetLeft = 12f,
            OffsetTop = 12f,
        };
        AddChild(_hud);
    }

    public override void _Process(double delta) {
        if (_hud == null || _manager == null) {
            return;
        }

        _hud.Text =
            $"Chunks loaded: {_manager.LoadedChunkCount}\n" +
            $"Origins spawned: {_manager.LoadedOriginCount} / {_manager.TotalOriginCount}\n" +
            $"Prefab templates: {PrefabLibrary.LoadedTemplateCount}";
    }
}
