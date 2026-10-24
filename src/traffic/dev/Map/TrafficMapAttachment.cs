using System;
using System.Threading.Tasks;
using BusDriver.Vehicle;
using BusDriver.World;
using Godot;

namespace BusDriver.Traffic.Dev.Map;

/// <summary>
/// 驾驶/地图场景的 AI 交通挂载点，默认由场景里的 <see cref="Enabled"/> 决定
/// （<c>scenes/dev/MapDriveTest.tscn</c> 与 <c>scenes/MapTest.tscn</c> 都设为 true，便于在编辑器里
/// 直接调试车流）；环境变量 <c>BUSDRIVER_TRAFFIC</c> 可覆盖场景设置：<c>0</c>/<c>false</c> 强制休眠、
/// <c>1</c>/<c>true</c> 强制开启，便于无头回归临时关掉它。
///
/// <para>启用后，等场景里的玩家载体（有 <see cref="VehicleController"/> 就用它，否则退化为
/// 自由相机 <see cref="Camera3D"/>）就绪，再创建 <see cref="TrafficDirector"/>：
/// 车道图烘焙 → 资产库 → 模拟核 → 渲染池 → 物理桥；如果有 <see cref="WorldChunkManager"/>
/// 就接上区块就绪/保留，没有（如 <c>MapTest.tscn</c> 的全图加载场景）则跳过区块门控。
/// 让 AI 车随玩家/相机移动生成/回收、近距车的物理壳由 P4 桥接管。可选
/// <c>BUSDRIVER_TRAFFIC_MAX</c> 覆盖车辆上限。</para>
///
/// <para>节点在 <c>scenes/dev/MapDriveTest.tscn</c> / <c>scenes/MapTest.tscn</c> 里以
/// <c>TrafficIntegration</c> 命名挂载；本文件属于 <c>src/traffic/dev/Map/</c> 写域，
/// 不改 <c>src/vehicle/**</c>。</para>
/// </summary>
public partial class TrafficMapAttachment : Node {
    /// <summary>
    /// 场景默认是否开启交通。MapDriveTest / MapTest 里设为 true（调试车流用）；
    /// <c>BUSDRIVER_TRAFFIC</c> 非空时由它覆盖本值。
    /// </summary>
    [Export] public bool Enabled = false;

    /// <summary>等待玩家载体就绪的最大帧数（超时则打印错误并放弃）。</summary>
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
    private Camera3D? _camera;
    private Node3D? _player;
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
        GD.Print("TrafficMapAttachment: armed (debug traffic); waiting for player vehicle/camera");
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
        if (_camera is null || !IsInstanceValid(_camera)) {
            _camera = FindInScene<Camera3D>();
        }
        if (_chunks is null || !IsInstanceValid(_chunks)) {
            _chunks = FindInScene<WorldChunkManager>();
        }

        // 玩家载体：优先整车控制器；没有驾驶车辆的场景（如 scenes/MapTest.tscn 的自由相机场景）
        // 退化为用相机位置当"玩家"，让车流围绕相机生成/回收。
        Node3D? player = _vehicle is not null ? _vehicle : _camera;
        if (player is null || !IsInstanceValid(player)) {
            if (_frames > SetupTimeoutFrames) {
                GD.PushError($"TrafficMapAttachment: no vehicle/camera after {_frames} frames " +
                             $"(vehicle={_vehicle is not null} camera={_camera is not null}); giving up");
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
        _player = player;
        director.SetPlayer(player);
        if (_camera is not null) {
            director.SetCamera(_camera);
        }
        if (_chunks is not null) {
            director.SetChunkManager(_chunks);
        }
        _director = director;
        float nearestLane = DescribeNearestLane(out int nearestLaneId, out Vector3 nearestLanePoint,
            out Vector3 nearestLaneForward);
        string mode = _vehicle is not null ? "vehicle" : "camera";
        GD.Print($"TrafficMapAttachment: attached (lanes={director.GraphLaneCount} " +
                 $"graphBuild={director.GraphBuildMs:F1}ms worldBuild={director.WorldBuildMs:F1}ms " +
                 $"maxVehicles={director.MaxVehicles} spawnBand={director.SpawnMinDistance:F0}-" +
                 $"{director.SpawnMaxDistance:F0}m nearestLane={nearestLane:F0}m player={mode} " +
                 $"chunks={(_chunks is not null ? "yes" : "none")}" +
                 $"{(closeSpawns ? " closeSpawns=true" : "")})");
        GD.Print($"TrafficMapAttachment: nearest lane id={nearestLaneId} at " +
                 $"({nearestLanePoint.X:F1}, {nearestLanePoint.Y:F1}, {nearestLanePoint.Z:F1}) " +
                 $"distance={nearestLane:F1}m");
        if (closeSpawns && nearestLane > 30f && _vehicle is not null) {
            // 近距离调试时玩家若在路网外（MapDriveTest 默认出生点距最近车道 111 m，桥面/地形隔开），
            // 直接把巴士挪到最近车道上，否则视野里始终没有车。自由相机场景不挪相机。
            TrySnapPlayerOntoLane(nearestLaneId, nearestLanePoint, nearestLaneForward, nearestLane);
        }
        if (nearestLane > director.SpawnMaxDistance) {
            // 玩家出生点离路网太远时（例如 MapDriveTest 出生点距最近车道 111 m），生成带内几乎没有可用车道，
            // 车流会很少——这是几何限制而不是 director 故障，打一行提示避免调试时误判。
            GD.Print($"TrafficMapAttachment: note - player is {nearestLane:F0}m from the nearest lane " +
                     $"(spawn band ends at {director.SpawnMaxDistance:F0}m); traffic will be sparse until you " +
                     "move onto the road network");
        }
    }

    /// <summary>
    /// 玩家到最近车道的 XZ 距离（&gt; 生成半径时 Director 不会生成任何车，便于诊断），
    /// 同时返回车道 id 与最近采样点世界坐标（可直接拿去设 <c>SpawnPosition</c>）。
    /// </summary>
    private float DescribeNearestLane(out int laneId, out Vector3 lanePoint, out Vector3 laneForward) {
        laneId = -1;
        lanePoint = Vector3.Zero;
        laneForward = Vector3.Forward;
        Node3D? anchor = _player ?? _vehicle;
        if (_director?.LaneGraph is not { } graph || anchor is null || !IsInstanceValid(anchor)) {
            return -1f;
        }
        Vector3 position = anchor.GlobalPosition;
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
                laneId = lane;
                lanePoint = new Vector3(p.x, p.y, p.z);
                BusDriver.Core.Vec3 f = samples[i].Forward;
                laneForward = new Vector3(f.x, 0f, f.z).Normalized();
            }
        }
        return best;
    }

    /// <summary>
    /// 调试用：把玩家从"路网外"（如 MapDriveTest 默认出生点距车道 111 m）挪到最近车道中心，
    /// 朝向沿车道前进方向，让车流立刻出现在视野里。只由 <see cref="DebugCloseSpawns"/> /
    /// <c>BUSDRIVER_TRAFFIC_NEAR=1</c> 触发；车辆速度清零，落地由物理自行完成。
    /// </summary>
    private void TrySnapPlayerOntoLane(int laneId, Vector3 lanePoint, Vector3 laneForward, float nearestLane) {
        if (laneId < 0 || nearestLane <= 30f || _vehicle is null) {
            return;
        }
        float yaw = Mathf.Atan2(laneForward.X, laneForward.Z);
        _vehicle.GlobalPosition = new Vector3(lanePoint.X, lanePoint.Y + 0.35f, lanePoint.Z);
        _vehicle.GlobalRotation = new Vector3(0f, yaw, 0f);
        _vehicle.LinearVelocity = Vector3.Zero;
        _vehicle.AngularVelocity = Vector3.Zero;
        GD.Print($"TrafficMapAttachment: snapped player onto lane {laneId} at " +
                 $"({lanePoint.X:F1}, {lanePoint.Y + 0.35f:F1}, {lanePoint.Z:F1}) yaw={Mathf.RadToDeg(yaw):F1}° " +
                 $"(was {nearestLane:F0}m away) for close-spawn debugging");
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
