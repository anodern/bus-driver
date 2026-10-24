using System;
using System.Threading.Tasks;
using BusDriver.Vehicle;
using BusDriver.World;
using Godot;

namespace BusDriver.Traffic.Dev.Map;

/// <summary>
/// MapDriveTest / 驾驶场景的 AI 交通挂载点。是否启用由场景里的 <see cref="Enabled"/> 决定
/// （<c>scenes/dev/MapDriveTest.tscn</c> 默认开启，便于在编辑器里直接调试车流）；
/// 环境变量 <c>BUSDRIVER_TRAFFIC</c> 可覆盖场景设置：<c>0</c>/<c>false</c> 强制休眠、
/// <c>1</c>/<c>true</c> 强制开启，便于无头回归临时关掉它。
///
/// <para>启用后，等场景里的 <see cref="VehicleController"/> 与
/// <see cref="WorldChunkManager"/> 就绪，再创建 <see cref="TrafficDirector"/>：
/// 车道图烘焙 → 资产库 → 模拟核 → 渲染池 → 物理桥，并把玩家（车辆）与区块管理器接上，
/// 让 AI 车随玩家移动生成/回收、近距车的物理壳由 P4 桥接管。可选
/// <c>BUSDRIVER_TRAFFIC_MAX</c> 覆盖车辆上限。</para>
///
/// <para>节点在 <c>scenes/dev/MapDriveTest.tscn</c> 里以 <c>TrafficIntegration</c> 命名挂载；
/// 本文件属于 <c>src/traffic/dev/Map/</c> 写域，不改 <c>src/vehicle/**</c>。</para>
/// </summary>
public partial class TrafficMapAttachment : Node {
    /// <summary>
    /// 场景默认是否开启交通。MapDriveTest 里设为 true（调试车流用）；
    /// <c>BUSDRIVER_TRAFFIC</c> 非空时由它覆盖本值。
    /// </summary>
    [Export] public bool Enabled = false;

    /// <summary>等待车辆/区块管理器就绪的最大帧数（超时则打印错误并放弃）。</summary>
    [Export] public int SetupTimeoutFrames = 1200;

    /// <summary>
    /// 调试用：把生成带压到玩家近处（40–160 m）并放宽"视距内不生成"（20 m），
    /// 让车流立刻出现在视野里（代价是车辆会在视野内凭空出现，不适合正式游玩）。
    /// 也可用环境变量 <c>BUSDRIVER_TRAFFIC_NEAR=1</c> 临时打开。
    /// </summary>
    [Export] public bool DebugCloseSpawns = false;

    /// <summary>运行时把 Director 的诊断行打印到控制台的间隔（秒）；&lt;= 0 关闭。</summary>
    [Export] public float LogIntervalSeconds = 2f;

    private TrafficDirector? _director;
    private VehicleController? _vehicle;
    private WorldChunkManager? _chunks;
    private int _frames;
    private float _logTimer;
    private bool _disabled;

    public override void _Ready() {
        bool enabled = ResolveEnabled() == "1";
        if (!enabled) {
            _disabled = true;
            SetProcess(false);
            string why = OS.GetEnvironment("BUSDRIVER_TRAFFIC").Trim().Length > 0
                ? "BUSDRIVER_TRAFFIC=0"
                : OS.GetEnvironment("BUSDRIVER_BENCH").Trim() == "1" ? "BUSDRIVER_BENCH=1" : "Enabled=false";
            GD.Print($"TrafficMapAttachment: dormant ({why}; set Enabled=true in the scene or BUSDRIVER_TRAFFIC=1)");
            return;
        }
        GD.Print("TrafficMapAttachment: armed (debug traffic); waiting for vehicle + chunk manager");
    }

    /// <summary>
    /// 决定是否启用：环境变量优先（非空即生效），否则用场景里的 <see cref="Enabled"/>。
    /// <c>BUSDRIVER_BENCH=1</c> 时默认休眠，避免改变既有性能基准口径（显式设 BUSDRIVER_TRAFFIC 仍可覆盖）。
    /// 返回 "1" / "0"。
    /// </summary>
    private string ResolveEnabled() {
        string flag = OS.GetEnvironment("BUSDRIVER_TRAFFIC").Trim();
        if (flag.Length > 0) {
            return flag == "1" || flag.Equals("true", StringComparison.OrdinalIgnoreCase) ? "1" : "0";
        }
        if (OS.GetEnvironment("BUSDRIVER_BENCH").Trim() == "1") {
            return "0";
        }
        return Enabled ? "1" : "0";
    }

    public override void _Process(double delta) {
        if (_disabled) {
            return;
        }
        if (_director is null) {
            _frames++;
            TryAttach();
            return;
        }
        if (LogIntervalSeconds > 0f) {
            _logTimer += (float)delta;
            if (_logTimer >= LogIntervalSeconds) {
                _logTimer = 0f;
                GD.Print("TrafficMapAttachment: " + _director.Describe());
            }
        }
    }

    private void TryAttach() {
        if (_vehicle is null || !IsInstanceValid(_vehicle)) {
            _vehicle = FindInScene<VehicleController>();
        }
        if (_chunks is null || !IsInstanceValid(_chunks)) {
            _chunks = FindInScene<WorldChunkManager>();
        }
        if (_vehicle is null || _chunks is null) {
            if (_frames > SetupTimeoutFrames) {
                GD.PushError($"TrafficMapAttachment: no vehicle/chunk manager after {_frames} frames " +
                             $"(vehicle={_vehicle is not null} chunks={_chunks is not null}); giving up");
                SetProcess(false);
            }
            return;
        }

        var director = new TrafficDirector {
            Name = "TrafficDirector",
            Enabled = true,
            UseSyntheticGraph = false,
            SpawnPlayerObstacle = true,
        };
        bool closeSpawns = DebugCloseSpawns || OS.GetEnvironment("BUSDRIVER_TRAFFIC_NEAR").Trim() == "1";
        if (closeSpawns) {
            director.SpawnMinDistance = 40f;
            director.SpawnMaxDistance = 160f;
            director.PlayerVisibilityDistance = 20f;
        }
        AddChild(director);
        if (!director.Initialized) {
            GD.PushError("TrafficMapAttachment: TrafficDirector failed to initialize");
            director.QueueFree();
            SetProcess(false);
            return;
        }
        director.SetPlayer(_vehicle);
        director.SetChunkManager(_chunks);
        if (FindInScene<Camera3D>() is { } camera) {
            director.SetCamera(camera);
        }
        _director = director;
        float nearestLane = DescribeNearestLane();
        GD.Print($"TrafficMapAttachment: attached (lanes={director.GraphLaneCount} " +
                 $"graphBuild={director.GraphBuildMs:F1}ms worldBuild={director.WorldBuildMs:F1}ms " +
                 $"maxVehicles={director.MaxVehicles} spawnBand={director.SpawnMinDistance:F0}-" +
                 $"{director.SpawnMaxDistance:F0}m nearestLane={nearestLane:F0}m" +
                 $"{(closeSpawns ? " closeSpawns=true" : "")})");
        if (nearestLane > director.SpawnMaxDistance) {
            // 玩家出生点离路网太远时（例如 MapDriveTest 出生点距最近车道 111 m），生成带内几乎没有可用车道，
            // 车流会很少——这是几何限制而不是 director 故障，打一行提示避免调试时误判。
            GD.Print($"TrafficMapAttachment: note - player is {nearestLane:F0}m from the nearest lane " +
                     $"(spawn band ends at {director.SpawnMaxDistance:F0}m); traffic will be sparse until the bus " +
                     "drives onto the road network");
        }
    }

    /// <summary>玩家到最近车道的 XZ 距离（&gt; 生成半径时 Director 不会生成任何车，便于诊断）。</summary>
    private float DescribeNearestLane() {
        if (_director?.LaneGraph is not { } graph || _vehicle is null) {
            return -1f;
        }
        Vector3 position = _vehicle.GlobalPosition;
        int lane = graph.FindNearestLane(new BusDriver.Core.Vec3(position.X, position.Y, position.Z), 10000f);
        if (lane < 0 || !graph.TryGetSamples(lane, out var samples) || samples.Length == 0) {
            return -1f;
        }
        float best = float.MaxValue;
        for (int i = 0; i < samples.Length; i++) {
            BusDriver.Core.Vec3 p = samples[i].Position;
            float dx = p.x - position.X;
            float dz = p.z - position.Z;
            float distance = Mathf.Sqrt(dx * dx + dz * dz);
            if (distance < best) {
                best = distance;
            }
        }
        return best;
    }

    /// <summary>在场景树里找第一个 <typeparamref name="T"/>（跳过本节点自身子树）。</summary>
    private T? FindInScene<T>() where T : Node {
        Node? scene = GetTree()?.CurrentScene;
        return scene is null ? null : FindRecursive<T>(scene);
    }

    private T? FindRecursive<T>(Node node) where T : Node {
        if (node is T match && node != this) {
            return match;
        }
        int children = node.GetChildCount();
        for (int i = 0; i < children; i++) {
            if (node.GetChild(i) is { } child && FindRecursive<T>(child) is { } found) {
                return found;
            }
        }
        return null;
    }
}
