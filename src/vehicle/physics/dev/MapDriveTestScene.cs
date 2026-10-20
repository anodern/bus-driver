using Godot;
using BusDriver.Vehicle;
using BusDriver.World;

namespace BusDriver;

/// <summary>
/// Dev scene: full bus1 map streaming + drivable vehicle on road collision.
///
/// <para><b>P1.7 性能基准</b>：<c>BUSDRIVER_BENCH=1</c> + 可选 <c>BUSDRIVER_LIGHTING=1</c>
/// （数据驱动 sun/sky 预设，用于白昼/夜景 + 路灯/hybrid 天空的完整地图开销）。
/// <c>BUSDRIVER_MAP_CAPTURE=&lt;png&gt;</c> 可在第 240 帧截图并退出（非 headless）。</para>
/// </summary>
public partial class MapDriveTestScene : Node3D {
    [Export] public string MapPath = "/map/bus1.mbd";
    [Export] public string SiiPath = "/vehicle/driveable/remark1.sii";
    [Export] public Vector3 SpawnPosition = new(0f, 0f, 0f);
    [Export] public Vector3 CockpitLocalPosition = new(0.7f, 1.5f, 2.0f);
    [Export] public Vector3 CockpitLocalRotationDegrees = Vector3.Zero;

    WorldChunkManager? _manager;

    public override void _Ready() {
        var mapRoot = new Node3D { Name = "MapRoot" };
        AddChild(mapRoot);

        // P1.7: optional data-driven lighting (sun_data/sky_data) so the full-map benchmark can
        // measure day/night, street lamps and the hybrid sky. Default keeps the flat dev lighting.
        bool dataLighting = System.Environment.GetEnvironmentVariable("BUSDRIVER_LIGHTING") == "1";
        if (dataLighting) {
            EnvironmentLighting.Apply(this, ParseEnvInt("BUSDRIVER_SUN", 0), ParseEnvInt("BUSDRIVER_SKY", 0));
        } else {
            AddChild(OutdoorSceneLighting.CreateSun());
            AddChild(OutdoorSceneLighting.CreateWorldEnvironment());
        }

        _manager = new WorldChunkManager {
            Name = "WorldChunkManager",
            MapPath = MapPath,
            MapRootPath = new NodePath("../MapRoot"),
            SpawnAllChunksOnReady = true,
            SpawnPrefabs = true,
            SpawnModels = true,
            SpawnBuildings = true,
        };
        AddChild(_manager);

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

        var dash = new VehicleDashboardHud {
            Name = "Dashboard",
            Target = vehicle,
        };
        AddChild(dash);

        // The old text HUD is still useful when debugging physics, opt in with BUSDRIVER_DEBUG_HUD=1.
        if (System.Environment.GetEnvironmentVariable("BUSDRIVER_DEBUG_HUD") == "1") {
            var hud = new VehicleDebugHud {
                Name = "Hud",
                Target = vehicle,
                Camera = cam,
            };
            AddChild(hud);
        }

        InitBenchmark();
        string? capturePath = System.Environment.GetEnvironmentVariable("BUSDRIVER_MAP_CAPTURE");
        if (!string.IsNullOrWhiteSpace(capturePath)) {
            _ = CaptureDebugFrame(capturePath);
        }
    }

    public override void _Process(double delta) {
        UpdateBenchmark(delta);
    }

    // ------------------------------------------------------------------------------------------
    // Optional frame-time benchmark (matches WorldLoadTestScene: BUSDRIVER_BENCH=1,
    // BUSDRIVER_BENCH_WARMUP=240, BUSDRIVER_BENCH_FRAMES=180, BUSDRIVER_BENCH_QUIT=0).
    // ------------------------------------------------------------------------------------------
    bool _benchEnabled;
    bool _benchQuit;
    bool _benchWaitStreaming;
    bool _benchStarted;
    int _benchWarmup;
    int _benchWindowFrames;
    int _benchLoadTimeout;
    int _benchFrame;
    int _benchStreamingSettleFrames;
    int _benchLastChunkCount = -1;
    int _benchChunkStableFrames;
    int _benchSamples;
    int _benchSlow16;
    int _benchSlow33;
    int _benchSlow100;
    double _benchAccumMs;
    double _benchMinMs = double.MaxValue;
    double _benchMaxMs;

    void InitBenchmark() {
        _benchEnabled = System.Environment.GetEnvironmentVariable("BUSDRIVER_BENCH") == "1";
        if (!_benchEnabled) {
            return;
        }
        _benchWarmup = ParseEnvInt("BUSDRIVER_BENCH_WARMUP", 240);
        _benchWindowFrames = ParseEnvInt("BUSDRIVER_BENCH_FRAMES", 180);
        _benchLoadTimeout = ParseEnvInt("BUSDRIVER_BENCH_LOAD_TIMEOUT", 1800);
        // Whole-map scene: measure only after chunk streaming has been stable for 2 s (+60 settle
        // frames), otherwise the in-flight chunk load dominates the number.
        _benchWaitStreaming = System.Environment.GetEnvironmentVariable("BUSDRIVER_BENCH_STREAMING") != "0";
        _benchQuit = System.Environment.GetEnvironmentVariable("BUSDRIVER_BENCH_QUIT") != "0";
        Engine.MaxFps = 0;
        DisplayServer.WindowSetVsyncMode(DisplayServer.VSyncMode.Disabled);
        _benchFrame = 0;
        _benchStreamingSettleFrames = 0;
        _benchLastChunkCount = -1;
        _benchChunkStableFrames = 0;
        _benchSamples = 0;
        _benchSlow16 = 0;
        _benchSlow33 = 0;
        _benchSlow100 = 0;
        _benchAccumMs = 0;
        _benchMinMs = double.MaxValue;
        _benchMaxMs = 0;
    }

    void UpdateBenchmark(double delta) {
        if (!_benchEnabled) {
            return;
        }
        _benchFrame++;

        if (!_benchStarted) {
            // SpawnAllChunksOnReady loads the map through the normal per-frame origin queue
            // (OriginsPerFrame = 8), so "streaming finished" == loaded-chunk count stopped growing.
            int chunks = _manager?.LoadedChunkCount ?? 0;
            if (_benchWaitStreaming && _manager != null) {
                if (chunks == _benchLastChunkCount) {
                    _benchChunkStableFrames++;
                } else {
                    _benchChunkStableFrames = 0;
                    _benchLastChunkCount = chunks;
                }
                // 485 chunks in bus1; 120 stable frames (≈2 s) is enough for origin queue drain.
                if (_benchChunkStableFrames >= 120 && chunks >= 400) {
                    _benchStreamingSettleFrames++;
                    if (_benchStreamingSettleFrames >= 60) {
                        _benchStarted = true;
                    }
                }
            } else if (_benchWaitStreaming && _benchFrame > _benchLoadTimeout) {
                GD.PushWarning($"MapDriveTest bench: streaming timeout after {_benchLoadTimeout} frames " +
                               $"({_manager?.LoadedOriginCount}/{_manager?.TotalOriginCount}), measuring anyway");
                _benchStarted = true;
            } else if (!_benchWaitStreaming && _benchFrame > _benchWarmup) {
                _benchStarted = true;
            }
            if (_benchStarted) {
                GD.Print($"BENCH_MAP begin after frame={_benchFrame} chunks={_manager?.LoadedChunkCount} " +
                         $"origins={_manager?.LoadedOriginCount}/{_manager?.TotalOriginCount}");
            }
            return;
        }

        double ms = delta * 1000.0;
        _benchSamples++;
        _benchAccumMs += ms;
        _benchMinMs = Math.Min(_benchMinMs, ms);
        _benchMaxMs = Math.Max(_benchMaxMs, ms);
        if (ms > 16.7) {
            _benchSlow16++;
        }
        if (ms > 33.3) {
            _benchSlow33++;
        }
        if (ms > 100.0) {
            _benchSlow100++;
        }
        if (_benchSamples < _benchWindowFrames) {
            return;
        }

        double avgMs = _benchAccumMs / _benchSamples;
        double fps = avgMs > 0 ? 1000.0 / avgMs : 0;
        GD.Print($"BENCH_MAP fps_avg={fps:F1} frame_ms_avg={avgMs:F2} frame_ms_min={_benchMinMs:F2} " +
                 $"frame_ms_max={_benchMaxMs:F2} samples={_benchSamples} " +
                 $"slow16={_benchSlow16} slow33={_benchSlow33} slow100={_benchSlow100} " +
                 $"chunks={_manager?.LoadedChunkCount ?? 0} origins={_manager?.LoadedOriginCount ?? 0}/{_manager?.TotalOriginCount ?? 0} " +
                 $"materials_shader={MaterialConverter.CreatedCount} " +
                 $"materials_fallback={MaterialConverter.FallbackCount} " +
                 $"draw_calls={Performance.GetMonitor(Performance.Monitor.RenderTotalDrawCallsInFrame)} " +
                 $"primitives={Performance.GetMonitor(Performance.Monitor.RenderTotalPrimitivesInFrame)} " +
                 $"nodes={Performance.GetMonitor(Performance.Monitor.ObjectNodeCount)}");

        _benchSamples = 0;
        _benchSlow16 = 0;
        _benchSlow33 = 0;
        _benchSlow100 = 0;
        _benchAccumMs = 0;
        _benchMinMs = double.MaxValue;
        _benchMaxMs = 0;
        if (_benchQuit) {
            GetTree().Quit(0);
        }
    }

    async System.Threading.Tasks.Task CaptureDebugFrame(string capturePath) {
        // The full map streams origins at 8/frame (~800 frames for 6.4k origins); wait long
        // enough that the screenshot shows the loaded map instead of the first chunk only.
        int captureFrames = ParseEnvInt("BUSDRIVER_MAP_CAPTURE_FRAMES", 1200);
        for (int i = 0; i < captureFrames; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        Image image = GetViewport().GetTexture().GetImage();
        Error error = image.SavePng(capturePath);
        GD.Print($"MAP_CAPTURE path={capturePath} error={error} chunks={_manager?.LoadedChunkCount ?? 0} " +
                 $"origins={_manager?.LoadedOriginCount ?? 0} materials_shader={MaterialConverter.CreatedCount} " +
                 $"materials_fallback={MaterialConverter.FallbackCount}");
        GetTree().Quit(error == Error.Ok ? 0 : 1);
    }

    static int ParseEnvInt(string name, int fallback) {
        string? value = System.Environment.GetEnvironmentVariable(name);
        return int.TryParse(value, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out int parsed) ? parsed : fallback;
    }
}
