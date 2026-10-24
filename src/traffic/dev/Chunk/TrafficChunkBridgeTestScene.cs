using System;
using System.Collections.Generic;
using BusDriver.World;
using Godot;

namespace BusDriver.Traffic.Dev.Chunk;

/// <summary>
/// Headless regression for the P4 chunk bridge (<see cref="WorldChunkManager"/> traffic partial):
/// chunk-ready / before-unload notifications, collision readiness, and ref-counted physics-region
/// retention. Asserts the numbers the AI traffic layer depends on:
///
/// <list type="number">
/// <item>streaming in the anchor chunk fires <c>ChunkReady</c> and makes <c>IsCollisionReady</c> true;</item>
/// <item>a far chunk is <b>not</b> ready/loaded until a physics region is acquired for it;</item>
/// <item>a retained chunk loads even though the camera is far away, stays loaded while the camera
/// leaves (no <c>ChunkBeforeUnload</c>), and unloads once the last lease is released;</item>
/// <item>two leases on the same region ref-count: releasing one keeps the chunk, releasing both unloads;</item>
/// <item><c>ResetTrafficStreaming</c> clears retention and makes old leases stale no-ops;</item>
/// <item>after all releases the plain 512/768-style hysteresis works again.</item>
/// </list>
///
/// Run: <c>godot --headless --fixed-fps 60 scenes/dev/TrafficChunkBridgeTest.tscn</c>.
/// Prints <c>TrafficChunkBridgeTest PASS/FAIL</c> and exits 0/1 via <c>GetTree().Quit</c> (so the exit code is
/// visible to the console wrapper; <c>System.Environment.Exit</c> aborts the mono runtime mid-frame and reports 127). Spawning of prefab/model/building/mover/sign origins is disabled: this test
/// exercises chunk state, not geometry, so it stays fast and independent of map content.
/// </summary>
public partial class TrafficChunkBridgeTestScene : Node3D {
    [Export] public string MapPath = "/map/bus1.mbd";
    [Export] public int ChunkSize = 256;
    [Export] public float LoadRadius = 280f;
    [Export] public float UnloadRadius = 420f;
    [Export] public int TimeoutFrames = 2400;

    Node3D _mapRoot = null!;
    Camera3D _camera = null!;
    WorldChunkManager _manager = null!;

    readonly List<string> _failures = [];
    readonly HashSet<(int cx, int cz)> _ready = [];
    readonly HashSet<(int cx, int cz)> _beforeUnload = [];
    int _readyNotifications;
    int _beforeUnloadNotifications;
    int _checks;

    public override async void _Ready() {
        try {
            await RunAsync();
        } catch (Exception e) {
            GD.PrintErr($"TrafficChunkBridgeTest: unhandled exception: {e}");
            Finish();
        }
    }

    async System.Threading.Tasks.Task RunAsync() {
        GD.Print($"TrafficChunkBridgeTest: start map={MapPath} chunk={ChunkSize} " +
                 $"loadRadius={LoadRadius} unloadRadius={UnloadRadius}");
        BuildScene();
        GD.Print($"TrafficChunkBridgeTest: metadata chunks={_manager.TotalChunkCount} " +
                 $"origins={_manager.TotalOriginCount}");
        Check(_manager.TotalChunkCount > 0, $"map metadata has chunks ({_manager.TotalChunkCount})");
        if (_manager.TotalChunkCount == 0) {
            Finish();
            return;
        }

        if (!TryFindNearestChunk(out var anchorA)) {
            Check(false, "found an existing chunk near the origin");
            Finish();
            return;
        }

        Vector3 centerA = ChunkCenter(anchorA);
        if (!TryFindFarChunk(anchorA, out var anchorB)) {
            Check(false, $"found an existing chunk farther than {UnloadRadius + 2 * ChunkSize:F0} m from A={anchorA}");
            Finish();
            return;
        }

        Vector3 centerB = ChunkCenter(anchorB);
        float abDistance = XzDistance(centerA, centerB);
        GD.Print($"TrafficChunkBridgeTest: anchorA={anchorA} center={centerA} " +
                 $"anchorB={anchorB} center={centerB} distance={abDistance:F1}");

        Aabb boxA = BoxAround(centerA, 48f, 12f);
        Aabb boxB = BoxAround(centerB, 24f, 12f);

        // ---- 1. normal streaming at A ------------------------------------------------------------
        _camera.GlobalPosition = new Vector3(centerA.X, 40f, centerA.Z);
        _manager.UpdateStreaming(_camera.GlobalPosition);

        bool aLoaded = await WaitUntil(() => _manager.IsCollisionReady(boxA), "chunk A collision ready");
        Check(aLoaded, $"A becomes collision-ready (chunks={_manager.LoadedChunkCount} " +
                       $"readyNotifications={_readyNotifications})");
        Check(_ready.Contains(anchorA), $"ChunkReady fired for A={anchorA}");
        Check(_manager.IsPositionLoaded(centerA), "IsPositionLoaded(A) == true");
        Check(_readyNotifications == _manager.ChunkReadyCount,
            $"ChunkReady notification count matches manager counter ({_readyNotifications} vs {_manager.ChunkReadyCount})");

        // ---- 2. readiness consistency: far chunk is not ready and not loaded ---------------------
        bool bLoadedBefore = _manager.IsPositionLoaded(centerB);
        bool bReadyBefore = _manager.IsCollisionReady(boxB);
        Check(!bLoadedBefore, $"B={anchorB} is not loaded before any lease (loaded={bLoadedBefore})");
        Check(!bReadyBefore, $"IsCollisionReady(B)==false before the lease (ready={bReadyBefore})");

        // ---- 3. acquire a far region: it must stream in and stay retained ------------------------
        var lease = _manager.AcquirePhysicsRegion("bridge-test:far", boxB);
        Check(lease.ChunkCount == 1, $"lease covers 1 chunk ({lease.ChunkCount})");
        Check(_manager.RetainedChunkCount == 1, $"retainedChunks=1 ({_manager.RetainedChunkCount})");
        Check(_manager.PhysicsRegionLeaseCount == 1, $"leases=1 ({_manager.PhysicsRegionLeaseCount})");
        Check(_manager.IsChunkRetainedAt(centerB), "IsChunkRetainedAt(B) == true");
        GD.Print($"TrafficChunkBridgeTest: regions after acquire: {_manager.DescribePhysicsRegions()}");

        _manager.UpdateStreaming(_camera.GlobalPosition);
        bool bLoaded = await WaitUntil(() => _manager.IsCollisionReady(boxB), "retained chunk B loaded");
        Check(bLoaded, $"retained chunk B loads while the camera stays at A " +
                       $"(chunks={_manager.LoadedChunkCount})");
        Check(_ready.Contains(anchorB), $"ChunkReady fired for retained B={anchorB}");

        // ---- 4. camera leaves: retained B survives, unreferenced A unloads -----------------------
        Vector3 farCamera = new(centerB.X + 4000f, 40f, centerB.Z);
        _camera.GlobalPosition = farCamera;
        _manager.UpdateStreaming(farCamera);
        for (int i = 0; i < 60; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            _manager.UpdateStreaming(farCamera);
        }

        Check(_manager.IsPositionLoaded(centerB), "retained B is still loaded after the camera moved away");
        Check(!_beforeUnload.Contains(anchorB), "no ChunkBeforeUnload for retained B");
        Check(!_manager.IsPositionLoaded(centerA), "unretained A unloaded after the camera moved away");
        Check(_beforeUnload.Contains(anchorA), "ChunkBeforeUnload fired for A");
        Check(_manager.RetainedChunkCount == 1, $"retainedChunks=1 while camera far ({_manager.RetainedChunkCount})");

        // ---- 5. ref counting: 2 leases, release one, then the other ------------------------------
        var lease2 = _manager.AcquirePhysicsRegion("bridge-test:far-2", boxB);
        Check(_manager.PhysicsRegionLeaseCount == 2, $"leases=2 ({_manager.PhysicsRegionLeaseCount})");
        Check(_manager.RetainedChunkCount == 1, $"retainedChunks still 1 with 2 leases ({_manager.RetainedChunkCount})");

        lease.Dispose();
        Check(_manager.PhysicsRegionLeaseCount == 1, $"leases=1 after first release ({_manager.PhysicsRegionLeaseCount})");
        Check(_manager.RetainedChunkCount == 1, "chunk stays retained while one lease remains");
        lease.Dispose();
        Check(_manager.PhysicsRegionLeaseCount == 1, "double Dispose is a no-op");

        lease2.Dispose();
        Check(_manager.PhysicsRegionLeaseCount == 0, $"leases=0 ({_manager.PhysicsRegionLeaseCount})");
        Check(_manager.RetainedChunkCount == 0, $"retainedChunks=0 after last release ({_manager.RetainedChunkCount})");
        GD.Print($"TrafficChunkBridgeTest: regions after release: {_manager.DescribePhysicsRegions()}");

        _manager.UpdateStreaming(farCamera);
        bool bUnloaded = await WaitUntil(() => !_manager.IsPositionLoaded(centerB), "released chunk B unloads");
        Check(bUnloaded, "B unloads once the last lease is released");
        Check(_beforeUnload.Contains(anchorB), "ChunkBeforeUnload fired for released B");

        // ---- 6. reset: stale leases become no-ops and normal hysteresis returns ------------------
        var stale = _manager.AcquirePhysicsRegion("bridge-test:stale", boxB);
        Check(_manager.RetainedChunkCount == 1, $"retainedChunks=1 before reset ({_manager.RetainedChunkCount})");
        int epochBefore = _manager.PhysicsStreamEpoch;
        _manager.ResetTrafficStreaming();
        Check(_manager.RetainedChunkCount == 0, $"retainedChunks=0 after reset ({_manager.RetainedChunkCount})");
        Check(_manager.PhysicsRegionLeaseCount == 0, $"leases=0 after reset ({_manager.PhysicsRegionLeaseCount})");
        Check(_manager.PhysicsStreamEpoch == epochBefore + 1,
            $"epoch advanced ({epochBefore} -> {_manager.PhysicsStreamEpoch})");
        Check(!stale.IsActive, "lease acquired before reset is stale");
        stale.Dispose();
        Check(_manager.PhysicsRegionLeaseCount == 0 && _manager.RetainedChunkCount == 0,
            "Dispose of a stale lease changes nothing");

        _camera.GlobalPosition = new Vector3(centerA.X, 40f, centerA.Z);
        _manager.UpdateStreaming(_camera.GlobalPosition);
        bool aReloaded = await WaitUntil(() => _manager.IsPositionLoaded(centerA), "A reloads after reset");
        Check(aReloaded, "normal camera-driven streaming still loads A after reset");
        for (int i = 0; i < 20; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            _manager.UpdateStreaming(_camera.GlobalPosition);
        }
        Check(!_manager.IsPositionLoaded(centerB), "B is not retained after reset (camera back at A)");

        // ---- 7. diagnostics ---------------------------------------------------------------------
        Check(_beforeUnloadNotifications == _manager.ChunkBeforeUnloadCount,
            $"ChunkBeforeUnload count matches manager counter ({_beforeUnloadNotifications} vs {_manager.ChunkBeforeUnloadCount})");
        Check(_manager.ChunkBridgeErrorCount == 0, $"no handler exceptions ({_manager.ChunkBridgeErrorCount})");
        GD.Print($"TrafficChunkBridgeTest: counters ready={_manager.ChunkReadyCount} " +
                 $"beforeUnload={_manager.ChunkBeforeUnloadCount} errors={_manager.ChunkBridgeErrorCount} " +
                 $"chunks={_manager.LoadedChunkCount} regions={_manager.PhysicsRegionLeaseCount} " +
                 $"retained={_manager.RetainedChunkCount}");
        Finish();
    }

    void BuildScene() {
        _mapRoot = new Node3D { Name = "MapRoot" };
        AddChild(_mapRoot);

        _camera = new Camera3D { Name = "Camera3D", Current = true, Position = new Vector3(0f, 40f, 0f) };
        AddChild(_camera);

        _manager = new WorldChunkManager {
            Name = "WorldChunkManager",
            MapPath = MapPath,
            MapRootPath = new NodePath(), // resolve the "MapRoot" child of this scene
            CameraPath = new NodePath(),
            ChunkSize = ChunkSize,
            LoadRadius = LoadRadius,
            UnloadRadius = UnloadRadius,
            OriginsPerFrame = 64,
            SpawnPrefabs = false,
            SpawnModels = false,
            SpawnBuildings = false,
            SpawnMovers = false,
            SpawnSigns = false,
            StreamingEnabled = false, // the test drives UpdateStreaming explicitly for determinism
            PreloadMetadataOnReady = true,
        };
        _manager.ChunkReady += OnChunkReady;
        _manager.ChunkBeforeUnload += OnChunkBeforeUnload;
        AddChild(_manager);
        _manager.SetStreamingCamera(_camera);
    }

    void OnChunkReady(WorldChunk chunk) {
        _readyNotifications++;
        _ready.Add(chunk.Coord);
    }

    void OnChunkBeforeUnload(WorldChunk chunk) {
        _beforeUnloadNotifications++;
        _beforeUnload.Add(chunk.Coord);
    }

    bool TryFindNearestChunk(out (int cx, int cz) coord) {
        coord = default;
        bool found = false;
        float best = float.MaxValue;
        for (int cz = -40; cz <= 40; cz++) {
            for (int cx = -40; cx <= 40; cx++) {
                Vector3 center = ChunkCenter((cx, cz));
                if (!_manager.HasChunkAt(center)) {
                    continue;
                }

                float distance = center.X * center.X + center.Z * center.Z;
                if (distance < best) {
                    best = distance;
                    coord = (cx, cz);
                    found = true;
                }
            }
        }

        return found;
    }

    bool TryFindFarChunk((int cx, int cz) near, out (int cx, int cz) coord) {
        Vector3 nearCenter = ChunkCenter(near);
        float minDistance = UnloadRadius + 2f * ChunkSize;
        coord = default;
        bool found = false;
        float best = minDistance;
        for (int cz = -60; cz <= 60; cz++) {
            for (int cx = -60; cx <= 60; cx++) {
                Vector3 center = ChunkCenter((cx, cz));
                if (!_manager.HasChunkAt(center)) {
                    continue;
                }

                float distance = XzDistance(center, nearCenter);
                if (distance > best) {
                    best = distance;
                    coord = (cx, cz);
                    found = true;
                }
            }
        }

        return found;
    }

    async System.Threading.Tasks.Task<bool> WaitUntil(Func<bool> condition, string label) {
        for (int frame = 0; frame < TimeoutFrames; frame++) {
            if (condition()) {
                GD.Print($"TrafficChunkBridgeTest: {label} after {frame} frames");
                return true;
            }

            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        GD.PrintErr($"TrafficChunkBridgeTest: TIMEOUT waiting for {label} ({TimeoutFrames} frames)");
        return false;
    }

    void Check(bool condition, string message) {
        _checks++;
        if (condition) {
            GD.Print($"  ok   {message}");
            return;
        }

        _failures.Add(message);
        GD.PrintErr($"  FAIL {message}");
    }

    void Finish() {
        int exitCode = _failures.Count == 0 ? 0 : 1;
        GD.Print($"TrafficChunkBridgeTest: checks={_checks} failures={_failures.Count}");
        foreach (string failure in _failures) {
            GD.PrintErr($"TrafficChunkBridgeTest: FAILED - {failure}");
        }
        GD.Print($"TrafficChunkBridgeTest {(exitCode == 0 ? "PASS" : "FAIL")}");
        // Quit (not System.Environment.Exit): on Godot 4.8 beta1 mono, exiting the CLR directly while the
        // engine is still inside its frame aborts with "managed code after the .NET runtime thread state
        // has been destroyed" and the shell sees 127 instead of the test result. SceneTree.Quit carries
        // the exit code through Godot's normal shutdown (same pattern as MapDriveTest/VehicleSystemsTest).
        GetTree().Quit(exitCode);
    }

    Vector3 ChunkCenter((int cx, int cz) coord) =>
        new((coord.cx + 0.5f) * ChunkSize, 0f, (coord.cz + 0.5f) * ChunkSize);

    static float XzDistance(Vector3 a, Vector3 b) {
        float dx = a.X - b.X;
        float dz = a.Z - b.Z;
        return Mathf.Sqrt(dx * dx + dz * dz);
    }

    static Aabb BoxAround(Vector3 center, float halfExtentXz, float halfExtentY) =>
        new(center - new Vector3(halfExtentXz, halfExtentY, halfExtentXz),
            new Vector3(halfExtentXz * 2f, halfExtentY * 2f, halfExtentXz * 2f));
}
