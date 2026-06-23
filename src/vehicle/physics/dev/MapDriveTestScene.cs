using Godot;
using BusDriver.Vehicle;
using BusDriver.World;

namespace BusDriver;

/// <summary>Dev scene: full bus1 map streaming + drivable vehicle on road collision.</summary>
public partial class MapDriveTestScene : Node3D {
    [Export] public string MapPath = "/map/bus1.mbd";
    [Export] public string SiiPath = "/vehicle/driveable/remark1.sii";
    [Export] public Vector3 SpawnPosition = new(0f, 0f, 0f);
    [Export] public Vector3 CockpitLocalPosition = new(0.7f, 1.5f, 2.0f);
    [Export] public Vector3 CockpitLocalRotationDegrees = Vector3.Zero;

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
                AmbientLightSource = Godot.Environment.AmbientSource.Sky,
            },
        };
        AddChild(envNode);

        var manager = new WorldChunkManager {
            Name = "WorldChunkManager",
            MapPath = MapPath,
            MapRootPath = new NodePath("../MapRoot"),
            SpawnAllChunksOnReady = true,
            SpawnPrefabs = true,
            SpawnModels = true,
            SpawnBuildings = true,
        };
        AddChild(manager);

        VehicleController vehicle = VehicleLoader.LoadFromSii(
            SiiPath,
            this,
            groundY: SpawnPosition.Y,
            readPlayerInput: true);
        vehicle.Position = new Vector3(SpawnPosition.X, vehicle.Position.Y, SpawnPosition.Z);

        var cam = new VehicleMultiViewCamera {
            Name = "MultiViewCamera",
            Target = vehicle,
            Profile = vehicle.CameraProfile,
            CockpitLocalPosition = CockpitLocalPosition,
            CockpitLocalRotationDegrees = CockpitLocalRotationDegrees,
            Current = true,
        };
        AddChild(cam);

        var hud = new VehicleDebugHud {
            Name = "Hud",
            Target = vehicle,
            Camera = cam,
        };
        AddChild(hud);
    }
}
