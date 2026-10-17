using Godot;
using BusDriver.World;

namespace BusDriver;

/// <summary>Legacy entry point; delegates to WorldChunkManager for spatial map loading.</summary>
public partial class MbdSceneBuilder : Node {
    [Export] public string MapPath = "/map/bus1.mbd";
    [Export] public uint MaxOrigins = 0;
    [Export] public bool SpawnPrefabs = true;
    [Export] public bool SpawnModels = true;
    [Export] public bool SpawnBuildings = true;
    [Export] public bool SpawnMovers = true;
    [Export] public bool ShowMoverPaths;
    [Export] public bool ShowDebugMarkers;
    [Export] public NodePath MapRootPath = new NodePath("../../MapRoot");
    [Export] public float LoadRadius = 512f;
    [Export] public float UnloadRadius = 768f;
    [Export] public bool SpawnAllOnStart = false;

    WorldChunkManager? _manager;

    public override void _Ready() {
        _manager = new WorldChunkManager {
            Name = "WorldChunkManager",
            MapPath = MapPath,
            SpawnPrefabs = SpawnPrefabs,
            SpawnModels = SpawnModels,
            SpawnBuildings = SpawnBuildings,
            SpawnMovers = SpawnMovers,
            ShowMoverPaths = ShowMoverPaths,
            ShowDebugMarkers = ShowDebugMarkers,
            LoadRadius = LoadRadius,
            UnloadRadius = UnloadRadius,
            SpawnAllChunksOnReady = SpawnAllOnStart,
            PreloadMetadataOnReady = true,
        };
        AddChild(_manager);

        if (!MapRootPath.IsEmpty && HasNode(MapRootPath)) {
            _manager.MapRootPath = _manager.GetPathTo(GetNode(MapRootPath));
        } else {
            _manager.MapRootPath = new NodePath("../../MapRoot");
        }

        var camera = GetTree()?.CurrentScene?.GetNodeOrNull<Camera3D>("Camera3D");
        if (camera != null) {
            _manager.CameraPath = _manager.GetPathTo(camera);
        }

        if (MaxOrigins > 0 && !SpawnAllOnStart) {
            GD.PushWarning("MbdSceneBuilder.MaxOrigins is deprecated; use LoadRadius or SpawnAllOnStart=false.");
        }
    }

    public void LoadMapAsync() {
        if (_manager == null) {
            return;
        }
        if (_manager.TotalOriginCount == 0) {
            _manager.LoadMapMetadata();
        }
        _manager.BeginStreaming();
        _ = _manager.LoadAllChunksAsyncPublic();
    }
}
