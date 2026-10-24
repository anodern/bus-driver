using System;
using System.Threading.Tasks;
using BusDriver.Vehicle;
using BusDriver.World;
using Godot;

namespace BusDriver.Traffic.Dev.Map;

/// <summary>
/// MapDriveTest / 驾驶场景的 AI 交通挂载点。默认完全休眠（<c>BUSDRIVER_TRAFFIC != 1</c> 时
/// 只打印一行并 <c>SetProcess(false)</c>），因此既有回归（<c>BUSDRIVER_MAP_STREAM_TEST=1</c>、
/// 动力学/系统测试）行为不变。
///
/// <para>打开 <c>BUSDRIVER_TRAFFIC=1</c> 后，等场景里的 <see cref="VehicleController"/> 与
/// <see cref="WorldChunkManager"/> 就绪，再创建 <see cref="TrafficDirector"/>：
/// 车道图烘焙 → 资产库 → 模拟核 → 渲染池 → 物理桥，并把玩家（车辆）与区块管理器接上，
/// 让 AI 车随玩家移动生成/回收、近距车的物理壳由 P4 桥接管。可选
/// <c>BUSDRIVER_TRAFFIC_MAX</c> 覆盖车辆上限。</para>
///
/// <para>节点在 <c>scenes/dev/MapDriveTest.tscn</c> 里以 <c>TrafficIntegration</c> 命名挂载；
/// 本文件属于 <c>src/traffic/dev/Map/</c> 写域，不改 <c>src/vehicle/**</c>。</para>
/// </summary>
public partial class TrafficMapAttachment : Node {
    /// <summary>等待车辆/区块管理器就绪的最大帧数（超时则打印错误并放弃）。</summary>
    [Export] public int SetupTimeoutFrames = 1200;

    /// <summary>运行时把 Director 的诊断行打印到控制台的间隔（秒）；&lt;= 0 关闭。</summary>
    [Export] public float LogIntervalSeconds = 2f;

    private TrafficDirector? _director;
    private VehicleController? _vehicle;
    private WorldChunkManager? _chunks;
    private int _frames;
    private float _logTimer;
    private bool _disabled;

    public override void _Ready() {
        string flag = OS.GetEnvironment("BUSDRIVER_TRAFFIC");
        bool enabled = flag.Trim() == "1" || flag.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
        if (!enabled) {
            _disabled = true;
            SetProcess(false);
            GD.Print("TrafficMapAttachment: dormant (set BUSDRIVER_TRAFFIC=1 to spawn AI traffic)");
            return;
        }
        GD.Print("TrafficMapAttachment: armed (BUSDRIVER_TRAFFIC=1); waiting for vehicle + chunk manager");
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
        GD.Print($"TrafficMapAttachment: attached (lanes={director.GraphLaneCount} " +
                 $"graphBuild={director.GraphBuildMs:F1}ms worldBuild={director.WorldBuildMs:F1}ms " +
                 $"maxVehicles={director.MaxVehicles} nearestLane={DescribeNearestLane():F0}m)");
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
