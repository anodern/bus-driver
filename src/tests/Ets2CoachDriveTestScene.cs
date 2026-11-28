using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using BusDriver.Core;
using BusDriver.Core.Vfs;
using BusDriver.Vehicle;
using BusDriver.World;
using Godot;

namespace BusDriver.Tests;

/// <summary>
/// Dev scene: drives an ETS2 coach (Coaches DLC body via <see cref="Ets2BusVehicleLoader"/>) on the
/// streamed <c>bus1</c> map using the project's own <see cref="VehicleController"/> physics.
/// <para>
/// This is the playable half of the <c>ets2_coach_mod</c> example: the mod only ships a data unit
/// (<c>def/ets2_coach/man_lions_24.sii</c>), <see cref="Ets2CoachDriveRig"/> composes the ETS2 body and
/// generates a complete <see cref="VehiclePreset"/> from the ETS2 defs (chassis axle layout / kerb
/// weights / steering lock, engine torque curve, gearbox ratios, diff), then attaches the body to the
/// physics body. Base game data is never edited.
/// </para>
/// <para>
/// <b>Headless selftest</b> (<c>BUSDRIVER_ETS2_DRIVE_SELFTEST=1</c>): spawns the coach on the road,
/// asserts the chassis is upright and every wheel is grounded, then applies keyboard-style throttle for
/// ~6 s and asserts forward travel &gt; 30 m, printing <c>Ets2CoachDriveTest PASS/FAIL</c> and exiting
/// 0/1 (0 with <c>SKIP</c> when the ETS2 data is not mounted).
/// </para>
/// <para>
/// <b>Capture</b> (<c>BUSDRIVER_ETS2_DRIVE_CAPTURE=&lt;png&gt;</c>, non-headless):
/// <c>BUSDRIVER_ETS2_DRIVE_VIEW=three_quarter|side|front|rear|top</c> + <c>_FRAMES</c>.
/// </para>
/// <para>
/// <b>Env</b>: <c>BUS_DRIVER_ETS2_EXTRA</c> + <c>BUS_DRIVER_ETS2_MODE=extra</c> (+
/// <c>BUS_DRIVER_ETS2_DLC=bus</c>) make the ETS2 install an additive layer below Bus Driver data, so the
/// bus1 map still wins. <c>BUSDRIVER_ETS2_ANIM=wiper|doors|both</c> opts into the M5 PMA playback.
/// </para>
/// </summary>
public partial class Ets2CoachDriveTestScene : Node3D {
    [Export] public string MapPath = "/map/bus1.mbd";

    /// <summary>Overlay definition consumed by <see cref="Ets2CoachDriveRig"/> (mod or built-in defaults).</summary>
    [Export] public string CoachDefPath = Ets2CoachDriveDef.DefaultGamePath;

    /// <summary>
    /// Default spawn = the first on-road bus stop of the <c>schoolbus2</c> route on <c>bus1</c>
    /// (MBD node 14347, layer Road), facing the first leg. Override to spawn anywhere on the map.
    /// </summary>
    [Export] public Vector3 SpawnPosition = new(2078.835f, 76.179f, -4006.164f);

    /// <summary>Spawn yaw in degrees (0 = +Z front, 90 = +X), matching the bus1 stop heading.</summary>
    [Export] public float SpawnHeadingDegrees = -115.792f;

    [ExportGroup("Range streaming")]
    [Export] public float LoadRadius = 512f;
    [Export] public float UnloadRadius = 768f;
    [Export] public int OriginsPerFrame = 8;

    WorldChunkManager? _manager;
    Ets2CoachDriveRig? _rig;
    VehicleController? _vehicle;
    Camera3D? _camera;
    VehicleMultiViewCamera? _multiViewCamera;
    VehicleDashboardHud? _dashboard;
    VehicleMirrorRig? _mirrorRig;
    bool _streaming;
    bool _selftest;
    string _capturePath = "";
    int _exitCode;
    bool _finished;

    public override async void _Ready() {
        try {
            await ReadyAsync();
        } catch (Exception exception) {
            GD.PushError($"[ets2-coach] setup failed: {exception}");
            Finish(2);
        }
    }

    async Task ReadyAsync() {
        _selftest = EnvBool("BUSDRIVER_ETS2_DRIVE_SELFTEST");
        _capturePath = Env("BUSDRIVER_ETS2_DRIVE_CAPTURE");
        ApplySpawnOverride();
        bool capture = !string.IsNullOrWhiteSpace(_capturePath);
        bool loadWholeMap = EnvBool("BUSDRIVER_MAP_LOAD_ALL");
        _streaming = !loadWholeMap;

        GD.Print($"[ets2-coach] scene: map={MapPath} streaming={_streaming} selftest={_selftest} " +
                 $"capture={(capture ? _capturePath : "-")}");

        AddChild(new Node3D { Name = "MapRoot" });
        AddChild(OutdoorSceneLighting.CreateSun());
        AddChild(OutdoorSceneLighting.CreateWorldEnvironment());

        _manager = new WorldChunkManager {
            Name = "WorldChunkManager",
            MapPath = MapPath,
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

        if (_streaming) {
            _manager.UpdateStreaming(SpawnPosition);
        }
        await WaitForSpawnAreaAsync();

        float groundY = ResolveSpawnGroundY(out int groundLayer);
        GD.Print($"[ets2-coach] spawn ground y={groundY:F2} colliderLayer=0x{groundLayer:X} " +
                 $"(road bit={(groundLayer & WorldPhysicsLayers.Road) != 0})");

        string animation = Env("BUSDRIVER_ETS2_ANIM");
        _rig = Ets2CoachDriveRig.Build(
            GamePaths.Vfs,
            this,
            groundY,
            CoachDefPath,
            readPlayerInput: true,
            animation: animation);
        if (!_rig.Ok) {
            HandleBuildFailure(groundY);
            return;
        }

        _vehicle = _rig.Vehicle!;
        _vehicle.Position = new Vector3(SpawnPosition.X, _vehicle.Position.Y, SpawnPosition.Z);
        _vehicle.Rotation = new Vector3(0f, Mathf.DegToRad(SpawnHeadingDegrees), 0f);
        _exitCode = 0;

        if (capture) {
            _camera = new Camera3D {
                Name = "CaptureCamera",
                Current = true,
                Near = 0.05f,
                Far = 2000,
                Fov = 55,
            };
            AddChild(_camera);
            // Frame the static coach right away; the capture coroutine re-frames after settling.
            FrameCaptureCamera("three_quarter");
        } else {
            _multiViewCamera = new VehicleMultiViewCamera {
                Name = "MultiViewCamera",
                Target = _vehicle,
                Profile = _vehicle.CameraProfile,
                Current = true,
            };
            AddChild(_multiViewCamera);
            _camera = _multiViewCamera;
        }

        if (_streaming) {
            // The streaming camera must already sit at the vehicle before the camera-driven pass is
            // enabled, otherwise the first frame unloads the spawn chunk under the coach.
            _manager.SetStreamingCamera(_camera!);
            _manager.StreamingEnabled = true;
        }

        if (!capture) {
            _dashboard = new VehicleDashboardHud { Name = "Dashboard", Target = _vehicle };
            AddChild(_dashboard);

            // M2-23 rear-view mirrors (same rig as MapDrive/RouteDrive; width comes from the coach AABB).
            _mirrorRig = new VehicleMirrorRig { Name = "Mirrors", Target = _vehicle };
            AddChild(_mirrorRig);
        }

        _ = PrintSummaryDeferredAsync(groundLayer, animation);

        if (_selftest) {
            _ = RunSelftestAsync(groundLayer);
        } else if (capture) {
            _ = RunCaptureAsync();
        }
    }

    /// <summary>Reads <c>BUSDRIVER_ETS2_DRIVE_SPAWN="x,y,z[,headingDeg]"</c> to override the export.</summary>
    void ApplySpawnOverride() {
        string raw = Env("BUSDRIVER_ETS2_DRIVE_SPAWN");
        if (string.IsNullOrWhiteSpace(raw)) {
            return;
        }
        string[] parts = raw.Split(',');
        if (parts.Length < 3
            || !float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x)
            || !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y)
            || !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float z)) {
            GD.PushWarning($"[ets2-coach] ignoring malformed BUSDRIVER_ETS2_DRIVE_SPAWN='{raw}'");
            return;
        }
        SpawnPosition = new Vector3(x, y, z);
        if (parts.Length >= 4
            && float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float heading)) {
            SpawnHeadingDegrees = heading;
        }
        GD.Print($"[ets2-coach] spawn override: ({x:F2},{y:F2},{z:F2}) heading={SpawnHeadingDegrees:F1}deg");
    }

    void HandleBuildFailure(float groundY) {
        string error = _rig?.Error ?? "unknown ETS2 coach build error";
        GD.PrintErr($"[ets2-coach] build failed: {error}");
        if (_rig != null) {
            GD.PrintErr($"[ets2-coach] wheels={_rig.Visual?.WheelInstances.Count ?? -1} " +
                        $"axles={_rig.Axles.Count} parts={_rig.Visual?.Parts.Count ?? -1} " +
                        $"meshes={_rig.MeshInstances} tris={_rig.Triangles}");
            foreach (string warning in _rig.Warnings) {
                GD.PrintErr($"[ets2-coach] warning: {warning}");
            }
            foreach (string visualError in _rig.Visual?.Errors ?? new List<string>()) {
                GD.PrintErr($"[ets2-coach] visual error: {visualError}");
            }
        }
        // A missing ETS2 install is a SKIP (like Ets2BusTest), not a test failure.
        bool missingData = !GamePaths.Vfs.Exists(Ets2CoachDriveDef.DefaultEts2VehiclePath);
        if (_selftest) {
            if (missingData) {
                GD.Print("[ets2-coach] Ets2CoachDriveTest SKIP (ETS2 coach data not mounted)");
                Finish(0);
            } else {
                GD.Print($"Ets2CoachDriveTest FAIL ({error})");
                Finish(1);
            }
            return;
        }
        GD.PushError("[ets2-coach] mount the ETS2 install additively: BUS_DRIVER_ETS2_EXTRA=<install> " +
                     "BUS_DRIVER_ETS2_MODE=extra BUS_DRIVER_ETS2_DLC=bus");
        Finish(missingData ? 0 : 1);
    }

    /// <summary>Prints the rig summary once the suspension has settled enough to report wheel contact.</summary>
    async Task PrintSummaryDeferredAsync(int groundLayer, string animation) {
        await FramesAsync(30);
        PrintSummary(groundLayer, animation);
    }

    void PrintSummary(int groundLayer, string animation) {
        if (_rig == null || _vehicle == null) {
            return;
        }

        string defSource = string.IsNullOrWhiteSpace(_rig.Def.SourcePath)
            ? "builtin"
            : $"{_rig.Def.SourcePath}{(_rig.Def.FromMod ? " (mod)" : "")}";
        int wheels = _vehicle.GetWheels().Count;
        int grounded = 0;
        foreach (WheelController wheel in _vehicle.GetWheels()) {
            if (wheel.IsGrounded) {
                grounded++;
            }
        }
        GD.Print($"[ets2-coach] def={defSource} ets2={_rig.Def.Ets2VehiclePath}");
        GD.Print($"[ets2-coach] mass={_rig.Def.Mass:F0}kg axles={_rig.Axles.Count} wheels={wheels} " +
                 $"grounded={grounded}/{wheels} meshes={_rig.MeshInstances} tris={_rig.Triangles} " +
                 $"anim={(string.IsNullOrEmpty(animation) ? "-" : animation)}");
        if (_rig.WheelVisuals != null) {
            GD.Print($"[ets2-coach] wheel visuals: {_rig.WheelVisuals.Describe()}");
        }
        foreach (Ets2CoachAxleInfo axle in _rig.Axles) {
            GD.Print($"[ets2-coach]   axle{axle.Index} locator={axle.Locator} z={axle.PositionZ:F2} " +
                     $"mountY={axle.MountHeight:F2} track={axle.TrackWidth:F2} r={axle.Radius:F3} " +
                     $"steer={(axle.IsSteering ? axle.SteerCoefficient.ToString("F2", CultureInfo.InvariantCulture) : "no")} " +
                     $"drive={(axle.IsPowered ? "yes" : "no")} kerb={axle.KerbWeight:F0}kg " +
                     $"spring={axle.SpringMaxForce:F0}N");
        }
        if (_rig.HasModelBounds) {
            Aabb bounds = _rig.ModelBounds;
            GD.Print($"[ets2-coach] model bounds pos=({bounds.Position.X:F2},{bounds.Position.Y:F2}," +
                     $"{bounds.Position.Z:F2}) size=({bounds.Size.X:F2},{bounds.Size.Y:F2},{bounds.Size.Z:F2})");
        }
        GD.Print($"[ets2-coach] body origin y={_rig.BodyOriginHeight:F2}m above ground; " +
                 $"visual={_rig.VisualTransform.Origin} yaw={Mathf.RadToDeg(_rig.VisualTransform.Basis.GetEuler().Y):F1}deg");
        if (_rig.Warnings.Count > 0) {
            foreach (string warning in _rig.Warnings) {
                GD.Print($"[ets2-coach] warning: {warning}");
            }
        }
    }

    // ------------------------------------------------------------------------------------------
    // Headless selftest
    // ------------------------------------------------------------------------------------------

    async Task RunSelftestAsync(int groundLayer) {
        var failures = new List<string>();
        int checks = 0;

        void Check(bool condition, string description) {
            checks++;
            if (!condition) {
                failures.Add(description);
                GD.Print($"[ets2-coach] check FAIL: {description}");
            }
        }

        await FramesAsync(40);

        IReadOnlyList<WheelController> wheels = _vehicle!.GetWheels();
        Check(_rig!.Axles.Count >= 2, $"axle count >= 2 (got {_rig.Axles.Count})");
        Check(wheels.Count == _rig.Axles.Count * 2, $"wheels = 2 per axle (got {wheels.Count})");
        Check(_rig.MeshInstances > 100, $"coach body meshes > 100 (got {_rig.MeshInstances})");
        Check(_rig.VisualRoot != null && _rig.VisualRoot.IsInsideTree(), "coach visual body attached to physics body");

        int grounded = 0;
        float minLoad = float.MaxValue;
        foreach (WheelController wheel in wheels) {
            if (wheel.IsGrounded) {
                grounded++;
                minLoad = Mathf.Min(minLoad, wheel.Load);
            }
        }
        Check(grounded == wheels.Count, $"all wheels grounded ({grounded}/{wheels.Count})");
        Check(minLoad > 1000f, $"wheel loads sane (min {minLoad:F0} N)");
        Check((groundLayer & WorldPhysicsLayers.VehicleGroundMask) != 0,
            $"spawn raycast lands on a drivable collider (layer=0x{groundLayer:X}, " +
            $"road={(groundLayer & WorldPhysicsLayers.Road) != 0})");

        float upDot = _vehicle.GlobalTransform.Basis.Y.Dot(Vector3.Up);
        Check(upDot > 0.9f, $"body upright (up·Y={upDot:F3})");
        float restHeight = _vehicle.GlobalPosition.Y - _rig.GroundY;
        Check(Mathf.Abs(restHeight - _rig.BodyOriginHeight) < 0.6f,
            $"body origin rests at {_rig.BodyOriginHeight:F2} m above ground (got {restHeight:F2} m)");

        // M2-23: the mirror cameras are placed from this coach's own body AABB, never a hard-coded
        // bus width (Bus Driver original ~2.55 m body vs ETS2 coach here), so the PIP panes cannot
        // sit inside the body on a wider vehicle.
        Check(_mirrorRig != null && GodotObject.IsInstanceValid(_mirrorRig) && _mirrorRig.Hud != null,
            "mirror rig attached to the ETS2 coach");
        float coachHalfWidth = _mirrorRig?.BodyHalfWidth ?? 0f;
        float coachSideOffset = _mirrorRig != null ? Mathf.Abs(_mirrorRig.LeftCameraLocalPosition.X) : 0f;
        Check(coachHalfWidth > 1.0f && coachSideOffset > coachHalfWidth + 0.2f,
            $"mirror cameras clear the coach body width (half={coachHalfWidth:F2} m, " +
            $"side offset={coachSideOffset:F2} m)");

        Vector3 spawnPosition = _vehicle.GlobalPosition;
        float spawnYaw = _vehicle.Rotation.Y;

        // Keyboard-style drive: actions drive the same GodotVehicleInputSource a player would use.
        Input.ActionRelease("brake");
        Input.ActionRelease("handbrake");
        Vector3 start = _vehicle.GlobalPosition;
        Vector3 forwardAxis = _vehicle.GlobalTransform.Basis.Z;
        forwardAxis.Y = 0f;
        forwardAxis = forwardAxis.LengthSquared() > 1e-4f ? forwardAxis.Normalized() : Vector3.Forward;
        Input.ActionPress("throttle", 1f);
        Input.ActionPress("pedal_boost", 1f);
        int frames = EnvInt("BUSDRIVER_ETS2_DRIVE_FRAMES", 390);
        int logEvery = EnvInt("BUSDRIVER_ETS2_DRIVE_LOG", 0);
        float maxSpeed = 0f;
        for (int frame = 0; frame < frames; frame++) {
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            maxSpeed = Mathf.Max(maxSpeed, _vehicle.SpeedKmh);
            if (logEvery > 0 && frame % logEvery == 0) {
                GD.Print($"[ets2-coach] t={frame / 60f:F1}s speed={_vehicle.SpeedKmh:F1}km/h " +
                         $"gear={_vehicle.Powertrain.Gear} rpm={_vehicle.Powertrain.EngineRpm:F0} " +
                         $"pos=({_vehicle.GlobalPosition.X:F1},{_vehicle.GlobalPosition.Z:F1})");
            }
        }
        Input.ActionRelease("throttle");
        Input.ActionRelease("pedal_boost");
        await FramesAsync(10);

        Vector3 end = _vehicle.GlobalPosition;
        Vector3 delta = end - start;
        delta.Y = 0f;
        float travelled = delta.Length();
        // Forward is the body's +Z axis (project frame), so it works for any spawn heading.
        float forward = delta.Dot(forwardAxis);
        GD.Print($"[ets2-coach] drive frames={frames} travelled={travelled:F1}m forward={forward:F1}m " +
                 $"maxSpeed={maxSpeed:F1}km/h endSpeed={_vehicle.SpeedKmh:F1}km/h " +
                 $"bodyY={_vehicle.GlobalPosition.Y - _rig.GroundY:F2}m yaw={Mathf.RadToDeg(_vehicle.Rotation.Y):F1}deg");
        Check(travelled > 30f, $"drove forward > 30 m (got {travelled:F1} m)");
        Check(forward > 25f, $"drove along the body forward axis (got {forward:F1} m)");
        Check(maxSpeed > 15f, $"reached driving speed > 15 km/h (got {maxSpeed:F1} km/h)");

        // ---- ETS2 wheel visuals: the tyres must roll and steer with the physics, not stay rigid ----
        CheckWheelVisuals(Check, travelled, wheels.Count);

        // ---- Brake dive: teleport back to the clean spawn stretch (the drive above runs onto the stop area
        // where curbs/edges make ground-contact measurements unreliable), accelerate straight, then brake
        // hard. The body pitches; the tyres must follow the physical suspension and stay on the road — a
        // body-welded wheel hovers above the ground here (the reported rear-tyre lift).
        _vehicle.GlobalPosition = spawnPosition;
        _vehicle.Rotation = new Vector3(0f, spawnYaw, 0f);
        _vehicle.LinearVelocity = Vector3.Zero;
        _vehicle.AngularVelocity = Vector3.Zero;
        await FramesAsync(40);
        Ets2CoachWheelVisuals? diveVisuals = _rig.WheelVisuals;
        Input.ActionPress("throttle", 1f);
        Input.ActionPress("pedal_boost", 1f);
        await FramesAsync(240);
        Input.ActionRelease("throttle");
        Input.ActionRelease("pedal_boost");
        float diveStartSpeed = _vehicle.SpeedKmh;
        float worstHubError = 0f;
        float worstContactError = 0f;
        float maxAbsLift = 0f;
        float minForwardUp = 0f;
        int minGrounded = wheels.Count;
        int flatContactFrames = 0;
        int worstFrame = -1;
        int worstGroup = -1;
        string worstDetail = "";
        Input.ActionPress("brake", 1f);
        for (int frame = 0; frame < 90; frame++) {
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            minForwardUp = Mathf.Min(minForwardUp, _vehicle.GlobalTransform.Basis.Z.Y);
            int groundedNow = 0;
            foreach (WheelController wheel in _vehicle.GetWheels()) {
                if (wheel.IsGrounded) {
                    groundedNow++;
                }
            }
            minGrounded = Mathf.Min(minGrounded, groundedNow);
            if (diveVisuals != null) {
                bool anyFlat = false;
                for (int g = 0; g < diveVisuals.GroupCount; g++) {
                    worstHubError = Mathf.Max(worstHubError, diveVisuals.HubErrorOf(g));
                    maxAbsLift = Mathf.Max(maxAbsLift, Mathf.Abs(diveVisuals.LiftOf(g)));
                    float contact = diveVisuals.GroundContactErrorOf(g);
                    anyFlat |= diveVisuals.IsFlatContactOf(g);
                    if (contact > worstContactError) {
                        worstContactError = contact;
                        worstFrame = frame;
                        worstGroup = g;
                        worstDetail = $"bodyY={_vehicle.GlobalPosition.Y - _rig.GroundY:F3} " +
                                      diveVisuals.ContactDetailOf(g);
                    }
                }
                if (anyFlat) {
                    flatContactFrames++;
                }
            }
        }
        Input.ActionRelease("brake");
        float diveDegrees = Mathf.RadToDeg(Mathf.Asin(Mathf.Clamp(minForwardUp, -1f, 1f)));
        GD.Print($"[ets2-coach] brake dive: {diveStartSpeed:F1}->{_vehicle.SpeedKmh:F1} km/h " +
                 $"pitch={diveDegrees:F2}deg worstHubError={worstHubError:F4}m " +
                 $"worstContactError={worstContactError:F4}m maxLift={maxAbsLift:F3}m " +
                 $"flatFrames={flatContactFrames} minGrounded={minGrounded}/{wheels.Count}");
        if (worstGroup >= 0) {
            GD.Print($"[ets2-coach] brake dive worst contact: frame={worstFrame} group={worstGroup} " +
                     worstDetail);
        }
        Check(diveDegrees < -0.15f, $"body dives under braking (nose-down {diveDegrees:F2}°)");
        Check(diveVisuals != null && worstHubError < 0.01f,
            $"tyres follow the physical suspension hubs during brake dive (worst error {worstHubError:F4} m)");
        Check(worstContactError < 0.005f,
            $"grounded tyres stay on the road while braking (worst clearance {worstContactError:F4} m)");
        Check(flatContactFrames > 10,
            $"flat-road contact sampled while braking (got {flatContactFrames} frames)");
        Check(maxAbsLift > 0.005f,
            $"suspension travel visibly moves the tyre meshes (max {maxAbsLift:F3} m)");
        await FramesAsync(10);

        // Steer while (nearly) stopped so the captured wheel angle is stable, then assert the ETS2 wheel
        // meshes actually turned by the physical steering angle.
        Input.ActionPress("steer_left", 1f);
        await FramesAsync(45);
        Input.ActionRelease("steer_left");
        Ets2CoachWheelVisuals? visuals = _rig.WheelVisuals;
        if (visuals != null) {
            int steered = 0;
            for (int i = 0; i < visuals.GroupCount; i++) {
                float steer = visuals.SteerAngleOf(i);
                if (Mathf.Abs(steer) < 5f) {
                    continue;
                }
                steered++;
                float visualDegrees = visuals.VisualSteerDegreesOf(i);
                // +SteerAngle = right turn (vehicle −X); the model's visual yaw is measured about +X, so the
                // two agree with a negative sign.
                Check(Mathf.Abs(visualDegrees + steer) < 2f,
                    $"wheel '{visuals.LocatorOf(i)}' visual steer {visualDegrees:F1}° matches physics " +
                    $"{-steer:F1}° (left input)");
            }
            Check(steered >= 2, $"at least the two front wheels steer (got {steered})");
        }
        await FramesAsync(10);

        int stillGrounded = 0;
        foreach (WheelController wheel in _vehicle.GetWheels()) {
            if (wheel.IsGrounded) {
                stillGrounded++;
            }
        }
        Check(stillGrounded >= wheels.Count - 1, $"at most one wheel briefly unloaded after driving ({stillGrounded}/{wheels.Count})");
        Check(Mathf.Abs(_vehicle.GlobalPosition.Y - _rig.GroundY - _rig.BodyOriginHeight) < 1.0f,
            "coach did not sink or launch while driving");

        GD.Print($"[ets2-coach] selftest checks={checks} failed={failures.Count}");
        bool pass = failures.Count == 0;
        GD.Print(pass ? "Ets2CoachDriveTest PASS" : "Ets2CoachDriveTest FAIL");
        Finish(pass ? 0 : 1);
    }

    /// <summary>
    /// Asserts the ETS2 wheel meshes are driven by the physical wheels: every locator group is paired, the
    /// accumulated roll angle matches distance / radius, and positive roll pushes the contact patch backwards
    /// (i.e. the tyres rotate the correct way for forward travel).
    /// </summary>
    void CheckWheelVisuals(Action<bool, string> check, float travelled, int wheelCount) {
        Ets2CoachWheelVisuals? visuals = _rig?.WheelVisuals;
        check(visuals != null, "ETS2 wheel meshes bound to the physics wheels (Ets2CoachWheelVisuals)");
        if (visuals == null) {
            return;
        }

        GD.Print($"[ets2-coach] wheel visuals: {visuals.Describe()}");
        check(visuals.GroupCount == wheelCount,
            $"one ETS2 wheel group per physical wheel ({visuals.GroupCount}/{wheelCount})");
        check(visuals.UnmatchedWheelCount == 0,
            $"no physical wheel without an ETS2 mesh (got {visuals.UnmatchedWheelCount})");
        check(visuals.UnknownGroupCount == 0,
            $"no unobtainable chassis wheel locator (got {visuals.UnknownGroupCount})");
        check(visuals.NodeCount >= wheelCount,
            $"ETS2 mesh nodes driven by the physics (got {visuals.NodeCount} nodes for {wheelCount} wheels)");
        int bound = 0;
        for (int i = 0; i < visuals.GroupCount; i++) {
            if (visuals.IsBoundToWheelHierarchyOf(i)) {
                bound++;
            }
        }
        check(bound == visuals.GroupCount,
            $"every ETS2 wheel group is parented under its physics wheel's Visual ({bound}/{visuals.GroupCount})");

        // Roll distance check: a wheel of radius r that rolled x metres without slip turns x/r radians. Slip
        // and the short brake phase make the measured angle smaller, so only a generous window is asserted.
        int sample = 0;
        float expected = travelled / Mathf.Max(visuals.RadiusOf(sample), 0.05f);
        float spin = Mathf.Abs(visuals.SpinTotalOf(sample));
        float spinMore = 0f;
        for (int i = 1; i < visuals.GroupCount; i++) {
            spinMore = Mathf.Max(spinMore, Mathf.Abs(visuals.SpinTotalOf(i)));
        }
        check(spin > 5f || spinMore > 5f,
            $"wheels rotated while driving (max |spin| {Mathf.Max(spin, spinMore):F1} rad, expected ~{expected:F1})");
        check(spin > expected * 0.6f, $"wheel roll angle matches travelled distance ({spin:F1} vs ~{expected:F1} rad)");
        check(Mathf.Abs(spin - expected) < expected * 0.25f + 2f,
            $"wheel roll angle within 25% of distance/radius ({spin:F1} vs ~{expected:F1} rad)");

        GD.Print($"[ets2-coach] wheel debug: {visuals.DebugOf(sample)} " +
                 $"spinTotal={visuals.SpinTotalOf(sample):F3} bottom={visuals.BottomMotionPerRadianOf(sample)}");
        // The tyre's outer sidewall faces +X in the SCS wheel models and the PMD picks the mirrored variant
        // for the other side, so the rest placement must not rotate the wheel about its axle/up axes.
        float worstAxle = 1f;
        for (int i = 0; i < visuals.GroupCount; i++) {
            worstAxle = Mathf.Min(worstAxle, visuals.RestAxleOf(i).Dot(Vector3.Right));
        }
        check(worstAxle > 0.95f,
            $"wheels keep their outer sidewall outward (worst rest axle X = {worstAxle:F3})");
        Vector3 bottomMotion = visuals.BottomMotionPerRadianOf(sample);
        check(bottomMotion.Z < -0.5f,
            $"positive roll moves the contact patch backwards (Δz={bottomMotion.Z:F3} per rad)");
    }

    // ------------------------------------------------------------------------------------------
    // Screenshot capture (non-headless)
    // ------------------------------------------------------------------------------------------

    async Task RunCaptureAsync() {
        int frames = EnvInt("BUSDRIVER_ETS2_DRIVE_CAPTURE_FRAMES", 90);
        // Optional posing for the screenshot: hold a steering lock (wheels visibly turned) and/or drive a bit
        // so the wheel spin is not the same as the rest pose.
        string steer = Env("BUSDRIVER_ETS2_DRIVE_CAPTURE_STEER").Trim().ToLowerInvariant();
        string steerAction = steer switch {
            "left" => "steer_left",
            "right" => "steer_right",
            _ => "",
        };
        bool drive = EnvBool("BUSDRIVER_ETS2_DRIVE_CAPTURE_DRIVE");
        bool brake = EnvBool("BUSDRIVER_ETS2_DRIVE_CAPTURE_BRAKE");
        if (steerAction.Length > 0) {
            Input.ActionPress(steerAction, 1f);
        }
        if (drive) {
            Input.ActionPress("throttle", 1f);
            Input.ActionPress("pedal_boost", 1f);
        }
        await FramesAsync(frames);
        if (brake) {
            // Catch the brake-dive transient: the body pitches while the tyres stay on the road (the
            // suspension-driven wheel offset). Hold the brake through the screenshot.
            Input.ActionPress("brake", 1f);
            await FramesAsync(EnvInt("BUSDRIVER_ETS2_DRIVE_CAPTURE_BRAKE_FRAMES", 12));
        }
        if (steerAction.Length > 0) {
            Input.ActionRelease(steerAction);
        }
        if (drive) {
            Input.ActionRelease("throttle");
            Input.ActionRelease("pedal_boost");
        }
        if (_rig?.WheelVisuals is { } posed) {
            GD.Print($"[ets2-coach] capture wheel visuals: {posed.Describe()} " +
                     $"spin0={posed.SpinAngleOf(0):F2}rad steer0={posed.SteerAngleOf(0):F1}deg");
        }
        string view = Env("BUSDRIVER_ETS2_DRIVE_VIEW");
        FrameCaptureCamera(string.IsNullOrWhiteSpace(view) ? "three_quarter" : view);
        await FramesAsync(3);
        SaveCapture();
        if (brake) {
            Input.ActionRelease("brake");
        }
        Finish(_exitCode);
    }

    void FrameCaptureCamera(string view) {
        if (_camera == null || _rig == null || _vehicle == null) {
            return;
        }

        Aabb bounds = CoachWorldBounds();
        Vector3 center = bounds.GetCenter();
        float radius = Mathf.Max(bounds.Size.Length() * 0.5f, 3f);
        // Optional close-up of one wheel, so a screenshot can show the steering lock and which face of the
        // rim is visible (outer = correct, inner = mirrored model). BUSDRIVER_ETS2_DRIVE_CAPTURE_WHEEL
        // selects the group index (0 = first chassis locator); otherwise the most steered wheel is framed and
        // the camera looks at it from its own outboard side.
        Vector3 localDirection;
        string normalizedView = view.Trim().ToLowerInvariant();
        if (normalizedView is "wheel" or "front_wheel" &&
            _rig.WheelVisuals is { GroupCount: > 0 } wheels) {
            int index = 0;
            if (!int.TryParse(Env("BUSDRIVER_ETS2_DRIVE_CAPTURE_WHEEL"), out index) ||
                index < 0 || index >= wheels.GroupCount) {
                index = 0;
                for (int i = 1; i < wheels.GroupCount; i++) {
                    if (Mathf.Abs(wheels.SteerAngleOf(i)) > Mathf.Abs(wheels.SteerAngleOf(index)) + 1f) {
                        index = i;
                    }
                }
            }
            Vector3 wheelCenter = wheels.NodeGlobalPositionOf(index);
            center = wheelCenter + new Vector3(0f, 0.15f, 0f);
            radius = 1.3f;
            Vector3 bodyLocal = _vehicle.GlobalTransform.AffineInverse() * wheelCenter;
            float outward = bodyLocal.X >= 0f ? 1f : -1f; // +X = vehicle left
            localDirection = new Vector3(outward, 0.15f, 0.35f);
            GD.Print($"[ets2-coach] wheel close-up: group={index} locator={wheels.LocatorOf(index)} " +
                     $"bodyX={bodyLocal.X:F2} outward={outward:F0}");
        } else {
            // Directions are body-relative: +Z = front, +X = left (project frame is -X = right).
            localDirection = normalizedView switch {
                "side" => new Vector3(1f, 0.18f, 0f),
                "front" => new Vector3(0f, 0.22f, 1f),
                "rear" => new Vector3(0f, 0.22f, -1f),
                "top" => new Vector3(0.05f, 1f, 0.05f),
                _ => new Vector3(1f, 0.38f, 1f), // three_quarter: front-left and slightly above
            };
        }
        Basis bodyBasis = _vehicle.GlobalTransform.Basis.Orthonormalized();
        Vector3 direction = bodyBasis * localDirection.Normalized();
        Vector3 position = center + direction.Normalized() * radius * 1.65f;
        _camera.GlobalPosition = position;
        _camera.LookAt(center + new Vector3(0f, 0.3f, 0f), Vector3.Up);
        _camera.Far = Mathf.Max(2000f, radius * 40f);
        GD.Print($"[ets2-coach] capture view={view} center=({center.X:F1},{center.Y:F1},{center.Z:F1}) " +
                 $"radius={radius:F1} camera=({position.X:F1},{position.Y:F1},{position.Z:F1})");
    }

    /// <summary>World-space AABB of the coach visual body, using the model AABB + attached transform.</summary>
    Aabb CoachWorldBounds() {
        if (_rig is not { HasModelBounds: true } || _vehicle == null) {
            return new Aabb(new Vector3(-7f, 0f, -7f), new Vector3(14f, 4f, 14f));
        }
        Transform3D modelToBody = _rig.VisualTransform;
        Transform3D bodyToWorld = _vehicle.GlobalTransform;
        return (bodyToWorld * modelToBody) * _rig.ModelBounds;
    }

    void SaveCapture() {
        if (string.IsNullOrWhiteSpace(_capturePath)) {
            return;
        }
        try {
            Image image = GetViewport().GetTexture().GetImage();
            if (image == null || image.IsEmpty()) {
                GD.PrintErr("[ets2-coach] capture failed: viewport image is empty (is the run headless?)");
                _exitCode = 1;
                return;
            }
            Error error = image.SavePng(_capturePath);
            if (error != Error.Ok) {
                GD.PrintErr($"[ets2-coach] capture failed: SavePng({_capturePath}) = {error}");
                _exitCode = 1;
            } else {
                GD.Print($"[ets2-coach] capture saved: {_capturePath} ({image.GetWidth()}x{image.GetHeight()})");
            }
        } catch (Exception exception) {
            GD.PrintErr($"[ets2-coach] capture threw: {exception.Message}");
            _exitCode = 1;
        }
    }

    // ------------------------------------------------------------------------------------------
    // Map streaming + helpers
    // ------------------------------------------------------------------------------------------

    async Task WaitForSpawnAreaAsync() {
        if (_manager == null) {
            return;
        }

        int timeoutFrames = EnvInt("BUSDRIVER_MAP_PRELOAD_TIMEOUT", 1800);
        int frame = 0;
        while (frame < timeoutFrames && !_manager.IsPositionLoaded(SpawnPosition)) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            frame++;
        }
        if (!_manager.IsPositionLoaded(SpawnPosition)) {
            GD.PushError($"[ets2-coach] spawn chunk at {SpawnPosition} still not loaded after {timeoutFrames} frames");
        } else {
            GD.Print($"[ets2-coach] spawn chunk loaded in {frame} frames " +
                     $"(chunks={_manager.LoadedChunkCount} origins={_manager.LoadedOriginCount})");
        }

        for (int i = 0; i < 2; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
    }

    float ResolveSpawnGroundY(out int colliderLayer) {
        colliderLayer = 0;
        var space = GetWorld3D()?.DirectSpaceState;
        if (space == null) {
            return SpawnPosition.Y;
        }

        if (TryRaycastGround(space, SpawnPosition, out float groundY, out colliderLayer)
            && (colliderLayer & WorldPhysicsLayers.Road) != 0) {
            return groundY;
        }

        // Route-start stop markers sit on the shoulder in bus1, so the point can land on the terrain
        // collider. Snap to the nearest road collider within a small fan around the configured point
        // (lateral first, then longitudinal) so the coach really starts on the tarmac.
        Vector3 forward = new(Mathf.Sin(Mathf.DegToRad(SpawnHeadingDegrees)), 0f,
            Mathf.Cos(Mathf.DegToRad(SpawnHeadingDegrees)));
        Vector3 lateral = new(forward.Z, 0f, -forward.X);
        for (float radius = 0.5f; radius <= 10f; radius += 0.5f) {
            for (int side = -1; side <= 1; side += 2) {
                Vector3 candidate = SpawnPosition + lateral * (side * radius);
                if (!TryRaycastGround(space, candidate, out groundY, out int layer)
                    || (layer & WorldPhysicsLayers.Road) == 0) {
                    continue;
                }
                GD.Print($"[ets2-coach] spawn snapped to road collider {radius:F1} m " +
                         $"{(side < 0 ? "left" : "right")}: ({candidate.X:F2},{candidate.Z:F2})");
                SpawnPosition = new Vector3(candidate.X, SpawnPosition.Y, candidate.Z);
                colliderLayer = layer;
                return groundY;
            }
            for (int side = -1; side <= 1; side += 2) {
                Vector3 candidate = SpawnPosition + forward * (side * radius);
                if (!TryRaycastGround(space, candidate, out groundY, out int layer)
                    || (layer & WorldPhysicsLayers.Road) == 0) {
                    continue;
                }
                GD.Print($"[ets2-coach] spawn snapped to road collider {radius:F1} m " +
                         $"{(side < 0 ? "behind" : "ahead")}: ({candidate.X:F2},{candidate.Z:F2})");
                SpawnPosition = new Vector3(candidate.X, SpawnPosition.Y, candidate.Z);
                colliderLayer = layer;
                return groundY;
            }
        }

        if (TryRaycastGround(space, SpawnPosition, out groundY, out colliderLayer)) {
            GD.PushWarning($"[ets2-coach] no road collider near spawn; sticking with {colliderLayer:X} at y={groundY:F2}");
            return groundY;
        }

        GD.PushWarning($"[ets2-coach] no road/terrain under spawn {SpawnPosition}; using configured Y={SpawnPosition.Y:F2}");
        return SpawnPosition.Y;
    }

    static bool TryRaycastGround(
        PhysicsDirectSpaceState3D space, Vector3 position, out float groundY, out int colliderLayer) {
        groundY = position.Y;
        colliderLayer = 0;
        const float probeHeight = 500f;
        var query = PhysicsRayQueryParameters3D.Create(
            position + new Vector3(0f, probeHeight, 0f),
            position + new Vector3(0f, -probeHeight, 0f),
            WorldPhysicsLayers.VehicleGroundMask);
        query.CollideWithAreas = false;

        Godot.Collections.Dictionary hit = space.IntersectRay(query);
        if (hit.Count == 0 || !hit.TryGetValue("position", out Variant hitPosition)) {
            return false;
        }
        groundY = hitPosition.AsVector3().Y;
        if (hit.TryGetValue("collider", out Variant collider)
            && collider.AsGodotObject() is CollisionObject3D body) {
            colliderLayer = (int)body.CollisionLayer;
        }
        return true;
    }

    async Task FramesAsync(int count) {
        for (int i = 0; i < count; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
        }
    }

    void Finish(int code) {
        if (_finished) {
            return;
        }
        _finished = true;
        _exitCode = code;
        // Avoid the Godot C# Godot.Collections.Array finalizer crash at shutdown.
        System.GC.Collect();
        System.GC.WaitForPendingFinalizers();
        GetTree().Quit(code);
    }

    static string Env(string name) => System.Environment.GetEnvironmentVariable(name) ?? "";

    static bool EnvBool(string name) {
        string value = Env(name).Trim();
        return value is "1" or "true" or "TRUE" or "yes" or "on";
    }

    static int EnvInt(string name, int fallback) =>
        int.TryParse(Env(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : fallback;
}
