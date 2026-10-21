using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BusDriver.Core;
using BusDriver.Core.Game;
using BusDriver.Vehicle;
using BusDriver.World;
using Godot;

namespace BusDriver.Game;

/// <summary>
/// Dev scene for the first route vertical slice: loads a mission through the engine-independent
/// data layer, spawns the mission vehicle at the data-derived spawn pose, streams the map around
/// the bus and runs the mission state machine / original score ledger.
///
/// <para>Data driven: nothing about a specific route is hard-coded here (mission id, map file,
/// vehicle SII path and start pose all come from <see cref="RouteDefinition"/>).</para>
///
/// <para><b>Headless self-test</b>: set <c>BUSDRIVER_ROUTE_SELFTEST=1</c> and run the scene with
/// <c>--headless --fixed-fps 60</c>. The scene teleports the bus through every route stop (speed 0,
/// aligned with the stop direction), lets the controller detect/board/advance, then asserts the
/// session finished, printed <c>RouteDriveTest PASS/FAIL</c> and exits 0/1. The time multiplier for
/// the dwell timer comes from <c>BUSDRIVER_ROUTE_SELFTEST_SPEED</c> (default 8).</para>
/// </summary>
public partial class RouteDriveTestScene : Node3D {
    [Export] public string MissionId = "airport1";
    [Export] public Vector3 CockpitLocalPosition = new(0.7f, 1.5f, 2.0f);
    [Export] public Vector3 CockpitLocalRotationDegrees = Vector3.Zero;

    [ExportGroup("Range streaming")]
    [Export] public float LoadRadius = 512f;
    [Export] public float UnloadRadius = 768f;
    [Export] public int OriginsPerFrame = 8;
    [Export] public bool LoadWholeMap;

    [ExportGroup("Mission presentation")]
    /// <summary>Apply the mission's <c>sun_idx</c>/<c>sky_idx</c> presets (first entry) through the data tables.</summary>
    [Export] public bool ApplyMissionEnvironment = true;

    /// <summary>Instantiate the bus stop meshes from <c>bus_stop.def</c> plus a small marker beacon.</summary>
    [Export] public bool SpawnStopMarkers = true;

    RouteDefinition _route = null!;
    VehicleController _vehicle = null!;
    WorldChunkManager _manager = null!;
    RouteDriveController _controller = null!;
    readonly List<MeshInstance3D> _beacons = new();

    public override async void _Ready() {
        try {
            await ReadyAsync();
        } catch (Exception e) {
            GD.PushError($"RouteDriveTest: setup failed: {e}");
            GetTree().Quit(2);
        }
    }

    async Task ReadyAsync() {
        bool selfTest = System.Environment.GetEnvironmentVariable("BUSDRIVER_ROUTE_SELFTEST") == "1";
        bool loadWholeMap = LoadWholeMap
            || System.Environment.GetEnvironmentVariable("BUSDRIVER_ROUTE_LOAD_ALL") == "1";

        _route = RouteAssembler.LoadRoute(MissionId);
        GD.Print($"RouteDriveTest: mission '{_route.MissionId}' stops={_route.StopCount} " +
                 $"map='{_route.MapPath}' vehicle='{_route.VehicleSiiPath}' " +
                 $"timetable={( _route.TimetableAvailable ? "countdown" : "none")}");

        var mapRoot = new Node3D { Name = "MapRoot" };
        AddChild(mapRoot);

        ApplyLighting();

        var spawnPosition = ToGodot(_route.Spawn.Position);
        _manager = new WorldChunkManager {
            Name = "WorldChunkManager",
            MapPath = _route.MapPath,
            MapRootPath = new NodePath("../MapRoot"),
            SpawnAllChunksOnReady = loadWholeMap,
            StreamingEnabled = false,
            LoadRadius = Mathf.Max(LoadRadius, 64f),
            UnloadRadius = Mathf.Max(UnloadRadius, Mathf.Max(LoadRadius, 64f) + 1f),
            OriginsPerFrame = Mathf.Max(OriginsPerFrame, 1),
            SpawnPrefabs = true,
            SpawnModels = true,
            SpawnBuildings = true,
        };
        AddChild(_manager);
        _manager.UpdateStreaming(spawnPosition);
        await WaitForSpawnAreaAsync(spawnPosition);

        float groundY = ResolveGroundY(spawnPosition);
        _vehicle = VehicleLoader.LoadFromSii(
            "/" + _route.VehicleSiiPath,
            this,
            groundY: groundY,
            readPlayerInput: !selfTest);
        _vehicle.Position = new Vector3(spawnPosition.X, _vehicle.Position.Y, spawnPosition.Z);
        _vehicle.Rotation = new Vector3(0f, Mathf.DegToRad(_route.Spawn.HeadingDegrees), 0f);

        SpawnRouteStops();

        var camera = new VehicleMultiViewCamera {
            Name = "MultiViewCamera",
            Target = _vehicle,
            Profile = _vehicle.CameraProfile,
            CockpitLocalPosition = CockpitLocalPosition,
            CockpitLocalRotationDegrees = CockpitLocalRotationDegrees,
            Current = true,
        };
        AddChild(camera);
        _manager.SetStreamingCamera(camera);
        _manager.StreamingEnabled = true;

        AddChild(new VehicleDashboardHud { Name = "Dashboard", Target = _vehicle });

        _controller = new RouteDriveController { Name = "RouteDrive" };
        AddChild(_controller);
        _controller.Configure(_route, _vehicle);

        var hud = new RouteHud { Name = "RouteHud", Controller = _controller };
        AddChild(hud);

        GD.Print($"RouteDriveTest: spawn pos={_route.Spawn.Position} heading={_route.Spawn.HeadingDegrees:0.##}° " +
                 $"forward={_route.Spawn.Forward} (evidence: {_route.Spawn.Evidence})");
        GD.Print($"RouteDriveTest: streaming enabled, chunks={_manager.LoadedChunkCount}/{_manager.TotalChunkCount} " +
                 $"origins={_manager.LoadedOriginCount}/{_manager.TotalOriginCount}");

        if (selfTest) {
            int scale = ParseEnvInt("BUSDRIVER_ROUTE_SELFTEST_SPEED", 8);
            _ = RunSelfTestAsync(Mathf.Max(scale, 1));
        }
    }

    void ApplyLighting() {
        if (ApplyMissionEnvironment && _route.Suns.Length > 0 && _route.Skies.Length > 0) {
            EnvironmentLighting.Apply(this, _route.Suns[0], _route.Skies[0]);
            return;
        }

        AddChild(OutdoorSceneLighting.CreateSun());
        AddChild(OutdoorSceneLighting.CreateWorldEnvironment());
    }

    void SpawnRouteStops() {
        if (!SpawnStopMarkers) {
            return;
        }

        var root = new Node3D { Name = "RouteStops" };
        AddChild(root);
        foreach (RouteStopDefinition stop in _route.Stops) {
            var stopRoot = new Node3D {
                Name = $"Stop_{stop.Order}_{stop.StopId}",
                Position = ToGodot(stop.Position),
                Rotation = MbdModelSpawner.RotationFromNodeDirection(stop.Direction),
            };
            root.AddChild(stopRoot);
            BusStopSpawner.AttachTo(stopRoot, stop.StopNum, stop.BusStopOriginIndex);
            _beacons.Add(CreateBeacon(stopRoot, stop.Order));
        }
    }

    static MeshInstance3D CreateBeacon(Node3D parent, int order) {
        var mesh = new MeshInstance3D {
            Name = "beacon",
            Position = new Vector3(0f, 3f, 0f),
            Mesh = new CylinderMesh {
                TopRadius = 0.35f,
                BottomRadius = 0.35f,
                Height = 6f,
                RadialSegments = 8,
            },
            MaterialOverride = new StandardMaterial3D {
                AlbedoColor = new Color(1f, 0.8f, 0.2f),
                EmissionEnabled = true,
                Emission = new Color(1f, 0.7f, 0.1f),
                EmissionEnergyMultiplier = 2f,
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            },
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        };
        parent.AddChild(mesh);
        return mesh;
    }

    public override void _Process(double delta) {
        UpdateBeacons();
    }

    void UpdateBeacons() {
        if (_controller?.Session == null) {
            return;
        }

        int next = _controller.Session.NextStopIndex;
        for (int i = 0; i < _beacons.Count; i++) {
            StandardMaterial3D? material = _beacons[i].MaterialOverride as StandardMaterial3D;
            if (material == null) {
                continue;
            }

            Color color = i < next ? new Color(0.3f, 0.9f, 0.3f)   // already served
                : i == next ? new Color(1f, 0.8f, 0.2f)            // current target
                : new Color(0.5f, 0.5f, 0.5f);                     // later stop
            material.AlbedoColor = color;
            material.Emission = color;
        }
    }

    async Task WaitForSpawnAreaAsync(Vector3 spawnPosition) {
        int timeoutFrames = ParseEnvInt("BUSDRIVER_ROUTE_PRELOAD_TIMEOUT", 1800);
        int frame = 0;
        while (frame < timeoutFrames && !_manager.IsPositionLoaded(spawnPosition)) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            frame++;
        }

        if (!_manager.IsPositionLoaded(spawnPosition)) {
            GD.PushError($"RouteDriveTest: spawn area still not loaded after {timeoutFrames} frames");
        } else {
            GD.Print($"RouteDriveTest: spawn area loaded in {frame} frames");
        }

        for (int i = 0; i < 2; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
    }

    float ResolveGroundY(Vector3 spawnPosition) {
        var space = GetWorld3D()?.DirectSpaceState;
        if (space == null) {
            return spawnPosition.Y;
        }

        const float probeHeight = 500f;
        var query = PhysicsRayQueryParameters3D.Create(
            spawnPosition + new Vector3(0f, probeHeight, 0f),
            spawnPosition + new Vector3(0f, -probeHeight, 0f),
            WorldPhysicsLayers.VehicleGroundMask);
        query.CollideWithAreas = false;
        Godot.Collections.Dictionary hit = space.IntersectRay(query);
        if (hit.Count > 0 && hit.TryGetValue("position", out Variant hitPosition)) {
            return hitPosition.AsVector3().Y;
        }

        GD.PushWarning("RouteDriveTest: no road/terrain under spawn; using configured Y");
        return spawnPosition.Y;
    }

    async Task RunSelfTestAsync(int timeScale) {
        _controller.DebugTimeScale = timeScale;
        GD.Print($"RouteDriveTest self-test: scale={timeScale}x, expected stops={_route.StopCount}");
        for (int i = 0; i < 30; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        int failures = 0;
        for (int stop = 1; stop < _route.StopCount; stop++) {
            if (_controller.Session.NextStopIndex != stop) {
                GD.PushError($"RouteDriveTest self-test: expected next stop {stop}, got {_controller.Session.NextStopIndex}");
                failures++;
                break;
            }

            RouteStopDefinition definition = _route.Stops[stop];
            bool arrived = false;
            int frames = 0;
            while (frames < 900) {
                // Hold the bus inside the stop radius, facing the stop node direction.
                _vehicle.GlobalPosition = ToGodot(definition.Position);
                _vehicle.Rotation = new Vector3(0f, Mathf.DegToRad(definition.HeadingDegrees), 0f);
                _vehicle.LinearVelocity = Vector3.Zero;
                _vehicle.AngularVelocity = Vector3.Zero;
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                frames++;
                // The last served stop ends the mission without advancing NextStopIndex, so the
                // self-test must also treat a finished session as "arrived".
                if (_controller.Session.NextStopIndex > stop || _controller.Finished) {
                    arrived = true;
                    break;
                }
            }

            if (!arrived) {
                GD.PushError($"RouteDriveTest self-test: stop {stop} was not served within {frames} frames " +
                             $"(phase={_controller.Session.Phase}, distance={_controller.DistanceToNextStop:0.0})");
                failures++;
                break;
            }
        }

        if (!_controller.Finished) {
            GD.PushError($"RouteDriveTest self-test: mission not finished (phase={_controller.Session.Phase})");
            failures++;
        }

        // The last CompleteStop() switches the session to Finished, but the controller builds the
        // debriefing summary in its next physics step, so let a few frames pass before reading it.
        for (int i = 0; i < 60 && _controller.Debriefing == null; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        RouteDebriefing? debriefing = _controller.Debriefing;
        if (debriefing == null) {
            GD.PushError("RouteDriveTest self-test: no debriefing produced");
            failures++;
        } else {
            GD.Print("RouteDriveTest self-test debriefing:");
            foreach (string line in debriefing.Lines) {
                GD.Print($"  {line}");
            }

            int expectedArrivals = _route.StopCount - 1;
            if (debriefing.ArrivedStops != expectedArrivals) {
                GD.PushError($"RouteDriveTest self-test: arrived stops {debriefing.ArrivedStops} != {expectedArrivals}");
                failures++;
            }
        }

        if (failures == 0) {
            GD.Print("RouteDriveTest PASS");
            GetTree().Quit(0);
        } else {
            GD.PushError($"RouteDriveTest FAIL ({failures})");
            GetTree().Quit(1);
        }
    }

    static Vector3 ToGodot(Vec3 value) => new(value.x, value.y, value.z);

    static int ParseEnvInt(string name, int fallback) {
        string? text = System.Environment.GetEnvironmentVariable(name);
        return int.TryParse(text, out int value) ? value : fallback;
    }
}
