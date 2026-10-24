using System;
using System.Collections.Generic;
using System.Globalization;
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
    Node3D? _highlightedStopRoot;
    int _highlightedStopIndex = -1;
    int _debugDockStop = -1;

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
        // Bus stop looks are route-stable: hand the map loader the active route's stop IDs before it
        // joins the tree and starts streaming, so every chunk (including re-streamed ones) applies the
        // green "active" look at spawn time.
        var routeStopIds = new HashSet<uint>();
        foreach (RouteStopDefinition stop in _route.Stops) {
            routeStopIds.Add(stop.StopId);
        }
        _manager.RouteBusStopIds = routeStopIds;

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

        if (System.Environment.GetEnvironmentVariable("BUSDRIVER_ROUTE_STOP_MARKERS") == "0") {
            SpawnStopMarkers = false;
        }

        SpawnRouteStops();

        // Dev aid: a free camera for screenshots/inspection (e.g. top-down views of the bus stops).
        // BUSDRIVER_ROUTE_CAMERA_POS=x,y,z and optional BUSDRIVER_ROUTE_CAMERA_TARGET=x,y,z.
        Camera3D camera;
        Vector3? debugCameraPosition = ParseEnvVector("BUSDRIVER_ROUTE_CAMERA_POS");
        if (debugCameraPosition.HasValue) {
            bool orthogonalTopDown = System.Environment.GetEnvironmentVariable("BUSDRIVER_ROUTE_CAMERA_ORTHO") == "1";
            var debugCamera = new Camera3D {
                Name = "DebugCamera",
                Position = debugCameraPosition.Value,
                Current = true,
            };
            if (orthogonalTopDown) {
                debugCamera.Projection = Camera3D.ProjectionType.Orthogonal;
                debugCamera.Size = Mathf.Max(ParseEnvInt("BUSDRIVER_ROUTE_CAMERA_ORTHO_SIZE", 80), 4);
                debugCamera.RotationDegrees = new Vector3(-90f, 0f, 0f);
            }

            AddChild(debugCamera);
            Vector3 target = ParseEnvVector("BUSDRIVER_ROUTE_CAMERA_TARGET") ?? spawnPosition;
            if (!orthogonalTopDown && debugCameraPosition.Value.DistanceTo(target) > 0.01f) {
                debugCamera.LookAt(target, Vector3.Up);
            }

            camera = debugCamera;
            GD.Print($"RouteDriveTest: debug camera pos={debugCameraPosition.Value} target={target} " +
                     $"ortho={orthogonalTopDown}");
        } else {
            var vehicleCamera = new VehicleMultiViewCamera {
                Name = "MultiViewCamera",
                Target = _vehicle,
                Profile = _vehicle.CameraProfile,
                CockpitLocalPosition = CockpitLocalPosition,
                CockpitLocalRotationDegrees = CockpitLocalRotationDegrees,
                Current = true,
            };
            AddChild(vehicleCamera);
            camera = vehicleCamera;
        }

        _manager.SetStreamingCamera(camera);
        _manager.StreamingEnabled = true;

        AddChild(new VehicleDashboardHud { Name = "Dashboard", Target = _vehicle });

        _controller = new RouteDriveController { Name = "RouteDrive" };
        AddChild(_controller);
        _controller.Configure(_route, _vehicle);

        var hud = new RouteHud { Name = "RouteHud", Controller = _controller };
        AddChild(hud);

        string? debugDock = System.Environment.GetEnvironmentVariable("BUSDRIVER_ROUTE_DEBUG_DOCK");
        if (int.TryParse(debugDock, out int dockStop) && dockStop > 0 && dockStop < _route.StopCount) {
            _debugDockStop = dockStop;
            GD.Print($"RouteDriveTest: debug dock mode at stop #{dockStop} " +
                     $"({StopNodeName(_route.Stops[dockStop])}, approach " +
                     $"{_route.Stops[dockStop].ApproachHeadingDegrees:0.##}°)");
        }

        string? capturePath = System.Environment.GetEnvironmentVariable("BUSDRIVER_ROUTE_CAPTURE");
        if (!string.IsNullOrWhiteSpace(capturePath)) {
            _ = CaptureAsync(capturePath!.Trim());
        }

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

        // The map chunk stream already spawns every BusStop origin through BusStopOriginHandler
        // (plate + shelter + trigger zone). This scene only adds route-level beacons on top of the
        // existing stops; re-running BusStopSpawner.AttachTo here duplicated the visual stop meshes.
        var root = new Node3D { Name = "RouteStops" };
        AddChild(root);
        foreach (RouteStopDefinition stop in _route.Stops) {
            var stopRoot = new Node3D {
                Name = $"Stop_{stop.Order}_{stop.StopId}",
                Position = ToGodot(stop.Position),
                Rotation = MbdModelSpawner.RotationFromNodeDirection(stop.Direction),
            };
            root.AddChild(stopRoot);
            _beacons.Add(CreateBeacon(stopRoot, stop.Order));
        }
    }

    static MeshInstance3D CreateBeacon(Node3D parent, int order) {
        // Floating marker above the roof line: the stop node is where the bus parks, so a full-height
        // column would pass through the vehicle.
        var mesh = new MeshInstance3D {
            Name = "beacon",
            Position = new Vector3(0f, 5.5f, 0f),
            Mesh = new CylinderMesh {
                TopRadius = 0.35f,
                BottomRadius = 0.35f,
                Height = 2f,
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
        UpdateTargetStopPlate();

        // Debug dock: hold the bus at the configured stop so a windowed capture shows the parking
        // accuracy readout (distance/angle/speed/hold) without driving the route by hand.
        if (_debugDockStop > 0 && _controller != null && !_controller.Finished &&
            _controller.Session.NextStopIndex == _debugDockStop) {
            HoldBusAt(_route.Stops[_debugDockStop]);
        }
    }

    /// <summary>
    /// Highlights the upcoming stop with the original's active ground plate (the orange stop area).
    /// The map chunk stream always builds the inactive plate; the route scene swaps the plate of the
    /// current target stop and restores it when the session advances or finishes.
    /// </summary>
    void UpdateTargetStopPlate() {
        if (_controller?.Session == null) {
            return;
        }

        int next = _controller.Finished ? -1 : _controller.Session.NextStopIndex;
        if (_highlightedStopRoot != null && !GodotObject.IsInstanceValid(_highlightedStopRoot)) {
            // The chunk that owned the stop was unloaded; re-apply once it streams back in.
            _highlightedStopRoot = null;
        }

        if (next != _highlightedStopIndex) {
            if (_highlightedStopRoot != null) {
                BusStopSpawner.SetPlateActive(_highlightedStopRoot, false);
                _highlightedStopRoot = null;
            }

            _highlightedStopIndex = next;
        }

        if (next < 0 || next >= _route.Stops.Length) {
            return;
        }

        if (_highlightedStopRoot == null) {
            Node3D? node = FindMapStop(_route.Stops[next]);
            if (node != null && BusStopSpawner.SetPlateActive(node, true)) {
                _highlightedStopRoot = node;
            }
        }
    }

    /// <summary>
    /// Applies the original's per-route bus-stop look: stops used by the active route show the green
    /// "active" shelter look (smiling signs), every other stop keeps the map's gray "inactive" look.
    /// The look is route-stable, so it is applied by the chunk loader at spawn time through
    /// <see cref="WorldChunkManager.RouteBusStopIds"/>; this scene does not rescan stop nodes per frame.
    /// </summary>
    Node3D? FindMapStop(RouteStopDefinition stop) {
        string nodeName = StopNodeName(stop);
        return GetTree().Root.FindChild(nodeName, recursive: true, owned: false) as Node3D;
    }

    static string StopNodeName(RouteStopDefinition stop) =>
        $"bus_stop_{stop.BusStopOriginIndex}_{stop.StopId}";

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

    int CheckSpawnPose() {
        if (_vehicle == null) {
            GD.PushError("RouteDriveTest self-test: no vehicle to verify spawn pose");
            return 1;
        }

        float yawError = Mathf.RadToDeg(Mathf.AngleDifference(_vehicle.Rotation.Y, Mathf.DegToRad(_route.Spawn.HeadingDegrees)));
        if (Mathf.Abs(yawError) > 1f) {
            GD.PushError($"RouteDriveTest self-test: vehicle yaw {Mathf.RadToDeg(_vehicle.Rotation.Y):0.###}° " +
                         $"!= spawn heading {_route.Spawn.HeadingDegrees:0.###}° (error {yawError:0.###}°)");
            return 1;
        }

        GD.Print($"RouteDriveTest self-test spawn: pos={_vehicle.GlobalPosition}, " +
                 $"yaw={Mathf.RadToDeg(_vehicle.Rotation.Y):0.###}° (first-leg heading), stops[0].node.dir={_route.Stops[0].HeadingDegrees:0.###}°");
        return 0;
    }

    int CheckNoDuplicateStopVisuals() {
        Node? routeStops = GetNodeOrNull("RouteStops");
        if (routeStops == null) {
            GD.PushError("RouteDriveTest self-test: RouteStops root missing");
            return 1;
        }

        int stopNodes = 0;
        int visualMeshes = 0;
        int beacons = 0;
        foreach (Node child in routeStops.GetChildren()) {
            if (!child.Name.ToString().StartsWith("Stop_", StringComparison.Ordinal)) {
                continue;
            }

            stopNodes++;
            foreach (Node grandChild in child.GetChildren()) {
                string name = grandChild.Name.ToString();
                if (name.StartsWith("plate_", StringComparison.Ordinal) || name.StartsWith("shelter_", StringComparison.Ordinal)) {
                    visualMeshes++;
                } else if (name == "beacon") {
                    beacons++;
                }
            }
        }

        if (stopNodes != _route.StopCount) {
            GD.PushError($"RouteDriveTest self-test: RouteStops nodes {stopNodes} != stops {_route.StopCount}");
            return 1;
        }

        if (visualMeshes != 0) {
            GD.PushError($"RouteDriveTest self-test: {visualMeshes} duplicate stop visual mesh(es) under RouteStops; " +
                         "the map chunk stream already spawns every BusStop origin");
            return 1;
        }

        if (beacons != _route.StopCount) {
            GD.PushError($"RouteDriveTest self-test: beacons {beacons} != stops {_route.StopCount}");
            return 1;
        }

        GD.Print($"RouteDriveTest self-test stops: {stopNodes} route marker node(s), {beacons} beacon(s), " +
                 "0 duplicate plate/shelter meshes (map chunk spawn owns stop visuals)");
        return 0;
    }

    int CheckStopLook(RouteStopDefinition stop, bool expectedActive, string label, bool allowMissing = false) {
        Node3D? node = FindMapStop(stop);
        if (node == null) {
            if (allowMissing) {
                GD.Print($"RouteDriveTest self-test look: stop {stop.Order} node {StopNodeName(stop)} " +
                         $"not loaded, skipped ({label})");
                return 0;
            }

            GD.PushError($"RouteDriveTest self-test look: stop {stop.Order} node {StopNodeName(stop)} not loaded ({label})");
            return 1;
        }

        return CheckNodeStopLook(node, expectedActive, label);
    }

    int CheckNodeStopLook(Node3D node, bool expectedActive, string label) {
        if (!BusStopSpawner.HasShelterModel(node)) {
            GD.Print($"RouteDriveTest self-test look: {node.Name} has no shelter model (route marker), skipped ({label})");
            return 0;
        }

        bool active = BusStopSpawner.IsStopActive(node);
        if (active != expectedActive) {
            GD.PushError($"RouteDriveTest self-test look: {node.Name} active={active} expected={expectedActive} ({label})");
            return 1;
        }

        GD.Print($"RouteDriveTest self-test look: {node.Name} active={active} [{label}]");
        return 0;
    }

    Node3D? FindNonRouteStopNode() {
        var routeNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (RouteStopDefinition stop in _route.Stops) {
            routeNames.Add(StopNodeName(stop));
        }

        return FindNonRouteStopNode(GetTree().Root, routeNames);
    }

    static Node3D? FindNonRouteStopNode(Node node, HashSet<string> routeNames) {
        foreach (Node child in node.GetChildren()) {
            if (child is Node3D candidate && candidate.Name.ToString().StartsWith("bus_stop_", StringComparison.Ordinal)
                && !routeNames.Contains(candidate.Name)) {
                return candidate;
            }

            Node3D? nested = FindNonRouteStopNode(child, routeNames);
            if (nested != null) {
                return nested;
            }
        }

        return null;
    }

    int CheckStopPlate(RouteStopDefinition stop, bool expectedActive, string label, bool allowMissing = false) {
        Node3D? node = FindMapStop(stop);
        if (node == null) {
            if (allowMissing) {
                GD.Print($"RouteDriveTest self-test plate: stop {stop.Order} node {StopNodeName(stop)} " +
                         $"not loaded, skipped ({label})");
                return 0;
            }

            GD.PushError($"RouteDriveTest self-test plate: stop {stop.Order} node {StopNodeName(stop)} not loaded ({label})");
            return 1;
        }

        bool active = BusStopSpawner.IsPlateActive(node);
        if (active != expectedActive) {
            GD.PushError($"RouteDriveTest self-test plate: stop {stop.Order} ({StopNodeName(stop)}) " +
                         $"active={active} expected={expectedActive} ({label})");
            return 1;
        }

        GD.Print($"RouteDriveTest self-test plate: stop {stop.Order} ({StopNodeName(stop)}) active={active} [{label}]");
        return 0;
    }

    async Task<Node3D?> WaitForMapStopAsync(RouteStopDefinition stop, int maxFrames) {
        for (int i = 0; i < maxFrames; i++) {
            Node3D? node = FindMapStop(stop);
            if (node != null) {
                return node;
            }

            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        return FindMapStop(stop);
    }

    async Task<Node3D?> WaitForMapStopHeldAsync(RouteStopDefinition stop, int maxFrames) {
        // The chunk stream follows the camera, so the bus must be moved to the next stop first;
        // otherwise a stop hundreds of metres away is never loaded and its plate can't be checked.
        for (int i = 0; i < maxFrames; i++) {
            HoldBusAt(stop);
            Node3D? node = FindMapStop(stop);
            if (node != null) {
                return node;
            }

            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        return FindMapStop(stop);
    }

    async Task RunSelfTestAsync(int timeScale) {
        _controller.DebugTimeScale = timeScale;
        GD.Print($"RouteDriveTest self-test: scale={timeScale}x, expected stops={_route.StopCount}");
        for (int i = 0; i < 30; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        int failures = 0;
        failures += CheckSpawnPose();
        failures += CheckNoDuplicateStopVisuals();

        Node3D? initialTarget = await WaitForMapStopAsync(_route.Stops[1], 300);
        if (initialTarget == null) {
            GD.PushError($"RouteDriveTest self-test: initial target stop node {StopNodeName(_route.Stops[1])} not loaded");
            failures++;
        } else {
            failures += CheckStopPlate(_route.Stops[1], true, "initial target");
            failures += CheckStopPlate(_route.Stops[0], false, "start stop", allowMissing: true);
            failures += CheckStopLook(_route.Stops[1], true, "initial target look");
            failures += CheckStopLook(_route.Stops[0], true, "start stop look", allowMissing: true);
            Node3D? otherStop = FindNonRouteStopNode();
            if (otherStop == null) {
                GD.Print("RouteDriveTest self-test look: no non-route stop loaded, gray check skipped");
            } else {
                failures += CheckNodeStopLook(otherStop, false, "non-route stop stays gray");
            }
        }

        for (int stop = 1; stop < _route.StopCount; stop++) {
            if (_controller.Session.NextStopIndex != stop) {
                GD.PushError($"RouteDriveTest self-test: expected next stop {stop}, got {_controller.Session.NextStopIndex}");
                failures++;
                break;
            }

            RouteStopDefinition definition = _route.Stops[stop];
            Node3D? targetNode = await WaitForMapStopHeldAsync(definition, 300);
            if (targetNode == null) {
                GD.PushError($"RouteDriveTest self-test: target stop {stop} node " +
                             $"{StopNodeName(definition)} not loaded");
                failures++;
                break;
            }

            failures += CheckStopPlate(definition, true, $"target stop {stop}");
            failures += CheckStopPlate(_route.Stops[stop - 1], false, $"served stop {stop - 1}", allowMissing: true);
            failures += CheckStopLook(definition, true, $"target stop {stop} look");
            failures += CheckStopLook(_route.Stops[stop - 1], true, $"served stop {stop - 1} look", allowMissing: true);

            int frames = 0;

            // Park exactly at the stop facing the approach direction. The controller must report
            // docking-ready from distance/angle/standstill alone; it must NOT serve the stop yet.
            while (frames < 300 && !_controller.DockingReady) {
                HoldBusAt(definition);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                frames++;
            }

            if (!_controller.DockingReady) {
                GD.PushError($"RouteDriveTest self-test: stop {stop} never became docking-ready " +
                             $"(dist={_controller.DistanceToNextStop:0.0}, angle={_controller.StopAngleDegrees:0.0}°, " +
                             $"speed={Mathf.Abs(_vehicle.ForwardSpeed):0.00}, hold={_controller.StopHoldSeconds:0.0}, " +
                             $"phase={_controller.Session.Phase})");
                failures++;
                break;
            }

            // Doors are still closed: the session must stay on the same stop (opening the doors is
            // the player action that confirms the stop in the original).
            for (int i = 0; i < 10; i++) {
                HoldBusAt(definition);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }

            if (_controller.Session.NextStopIndex != stop) {
                GD.PushError($"RouteDriveTest self-test: stop {stop} advanced without opening the doors");
                failures++;
                break;
            }

            _vehicle.Doors.Snap(true);
            frames = 0;
            while (frames < 300 && _controller.Session.NextStopIndex == stop && !_controller.Finished) {
                HoldBusAt(definition);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                frames++;
            }

            // The last served stop ends the mission without advancing NextStopIndex, so the
            // self-test must also treat a finished session as "arrived".
            bool arrived = _controller.Session.NextStopIndex > stop || _controller.Finished;
            if (!arrived) {
                GD.PushError($"RouteDriveTest self-test: stop {stop} was not served within {frames} frames after " +
                             $"opening the doors (phase={_controller.Session.Phase}, " +
                             $"distance={_controller.DistanceToNextStop:0.0}, dockingReady={_controller.DockingReady})");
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

        for (int i = 0; i < 5; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        failures += CheckStopPlate(_route.Stops[^1], false, "mission finished clears highlight");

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

    async Task CaptureAsync(string path) {
        int frames = Mathf.Max(ParseEnvInt("BUSDRIVER_ROUTE_CAPTURE_FRAMES", 120), 1);
        for (int i = 0; i < frames; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        Image image = GetViewport().GetTexture().GetImage();
        Error error = image.SavePng(path);
        GD.Print($"RouteDriveTest capture: path={path} error={error} " +
                 $"size={image.GetWidth()}x{image.GetHeight()} camera={GetViewport().GetCamera3D()?.Name}");
        if (_vehicle != null) {
            GD.Print($"RouteDriveTest capture: vehicle pos={_vehicle.GlobalPosition} " +
                     $"yaw={Mathf.RadToDeg(_vehicle.Rotation.Y):0.###}° forwardSpeed={_vehicle.ForwardSpeed:0.###}");
        }
        if (System.Environment.GetEnvironmentVariable("BUSDRIVER_ROUTE_CAPTURE_KEEP") != "1") {
            GetTree().Quit();
        }
    }

    void HoldBusAt(RouteStopDefinition stop) {
        _vehicle.GlobalPosition = ToGodot(stop.Position);
        _vehicle.Rotation = new Vector3(0f, Mathf.DegToRad(stop.ApproachHeadingDegrees), 0f);
        _vehicle.LinearVelocity = Vector3.Zero;
        _vehicle.AngularVelocity = Vector3.Zero;
    }

    static Vector3 ToGodot(Vec3 value) => new(value.x, value.y, value.z);

    static Vector3? ParseEnvVector(string name) {
        string? text = System.Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(text)) {
            return null;
        }

        string[] parts = text.Split(',');
        if (parts.Length != 3
            || !float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x)
            || !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y)
            || !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float z)) {
            return null;
        }

        return new Vector3(x, y, z);
    }

    static int ParseEnvInt(string name, int fallback) {
        string? text = System.Environment.GetEnvironmentVariable(name);
        return int.TryParse(text, out int value) ? value : fallback;
    }
}
