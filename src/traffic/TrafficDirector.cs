using System;
using System.Collections.Generic;
using System.Diagnostics;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.traffic.graph;
using BusDriver.Core.traffic.recovery;
using BusDriver.Core.traffic.simulation;
using BusDriver.World;
using Godot;
using Vec3 = BusDriver.Core.Vec3;

namespace BusDriver.Traffic;

/// <summary>
/// P4 生产级 AI 交通导演：把 P2 的车道模拟（<see cref="TrafficWorld"/>）、P4 资产库
/// （<see cref="TrafficAssetLibrary"/>）、P4 渲染池（<see cref="TrafficRenderPool"/>）和
/// P4 物理壳桥接（<see cref="TrafficPhysicsBridge"/>，task-7 实现）串成一个可挂在场景里的节点。
///
/// <para><b>职责</b></para>
/// <list type="number">
/// <item><b>生成</b>：围绕玩家/相机在 <see cref="SpawnMinDistance"/>..<see cref="SpawnMaxDistance"/>
/// 的环带里按车道取值；<see cref="SpawnRequest.AllowVisible"/>=false 让核再挡一层（视距内不许生成）；
/// 世界区块未就绪（<see cref="WorldChunkManager.IsCollisionReady(Aabb)"/>）时跳过该候选。</item>
/// <item><b>驱动</b>：固定 <see cref="TickRate"/> Hz（默认 30）跑 <see cref="TrafficWorld.Tick"/>；
/// 车距/路口/安全都由 P2 核负责，本类只提供玩家位置、障碍（玩家车身）和生成/回收请求。</item>
/// <item><b>回收</b>：超出 <see cref="DespawnDistance"/>、卡死超时、区块卸载（
/// <see cref="WorldChunkManager.ChunkBeforeUnload"/>）、或核自己判定到达 sink 时回收；
/// 回收 = 释放渲染节点 + 释放物理壳 + 归还租约。</item>
/// <item><b>物理接管</b>：只有 <see cref="ShellEnterRadius"/>（默认 60 m）内的车才创建碰撞壳
/// （设计稿 §7.3 交互域）；<see cref="TrafficPhysicsBridge.ShellLatched"/> 一触发就把该车从
/// 车道模拟迁到 Jolt 动力学（核里标记 Incident），此后本类<b>不再</b>下发任何位姿命令。</item>
/// </list>
///
/// <para><b>线程</b>：全部主线程（场景树/物理步）。核的并行只在 <see cref="TrafficWorld.Tick"/> 内部。</para>
///
/// <para><b>开关</b>：默认 <see cref="Enabled"/> 由环境变量 <c>BUSDRIVER_TRAFFIC=1</c> 决定（MapDriveTest
/// 集成用）；数量上限 <c>BUSDRIVER_TRAFFIC_MAX</c>。测试场景直接程序化构造，不受环境变量影响。</para>
/// </summary>
public partial class TrafficDirector : Node3D {
    // ------------------------------------------------------------------ exports

    [Export] public bool Enabled = true;

    [Export] public string MapPath = "/map/bus1.mbd";

    /// <summary>测试/基准用：不烘焙真实地图，改用 <see cref="SyntheticSegments"/> 段直链合成图。</summary>
    [Export] public bool UseSyntheticGraph = false;
    [Export] public int SyntheticSegments = 40;
    [Export] public float SyntheticSegmentLength = 100f;
    [Export] public float SyntheticSpeedLimit = 20f;

    [Export] public int MaxVehicles = 120;
    [Export] public float TickRate = 30f;
    [Export] public int SpawnsPerTick = 4;
    /// <summary>生成带内沿：必须 &gt; core 的 ViewDistance(150) 才能避开 "视野内不许生成(-4)"。policy=170。</summary>
    [Export] public float SpawnMinDistance = 170f;
    /// <summary>生成带外沿：与渲染"近/中"档边界对齐。policy=220。</summary>
    [Export] public float SpawnMaxDistance = 220f;
    /// <summary>回收距离：生成带外沿 + 80 m 回差。policy=300。</summary>
    [Export] public float DespawnDistance = 300f;
    /// <summary>玩家离开车道图覆盖范围时，生成带放宽到的半径（米）。见 <see cref="UpdatePlayerRoadAnchor"/>。</summary>
    [Export] public float OffGraphSpawnBandRadius = 1200f;
    /// <summary>核的"视距内不许生成"距离；比 <see cref="SpawnMinDistance"/> 小才有意义。</summary>
    [Export] public float PlayerVisibilityDistance = 150f;
    /// <summary>密度控制：每个 200 m 网格最多这么多辆（sim-core director-policy 推荐 200 m / 8 辆）。</summary>
    [Export] public float CellSizeMeters = 200f;
    [Export] public int CellLimit = 8;

    /// <summary>交互域：进入该半径的车创建碰撞壳。</summary>
    [Export] public float ShellEnterRadius = 60f;
    /// <summary>离开该半径且未锁存的车释放碰撞壳。</summary>
    [Export] public float ShellExitRadius = 90f;
    /// <summary>事故车离玩家超过该距离才回收（事故车不参与车道回收）。policy=650。</summary>
    [Export] public float IncidentDespawnDistance = 650f;

    [Export] public float StuckDespawnSeconds = 20f;
    [Export] public int Seed = 20251024;

    // ---------------------------------------------------------------- 事故车恢复（B 方案）

    /// <summary>
    /// 事故车恢复总开关：被撞锁存后若停稳、没被挡且仍直立，就把车（运动学壳）自主开/倒回最近车道，
    /// 再发 rejoin 交还给车道模拟（<c>BUSDRIVER_TRAFFIC_RECOVER=0</c> 可关闭）。
    /// </summary>
    [Export] public bool RecoveryEnabled = true;
    /// <summary>锁存后至少等这么久（秒）才开始尝试恢复（给残骸滑行/翻滚留出时间）。</summary>
    [Export] public float RecoverDelaySeconds = 4f;
    /// <summary>恢复判定前要求"最近这段时间没有非地面接触"（被别的车/建筑挡住时不起步）。</summary>
    [Export] public float RecoverClearSeconds = 1f;
    /// <summary>开始恢复的速度上限：壳线速度 &lt; 该值、角速度 &lt; <see cref="RecoverMaxAngularSpeed"/> 才起步。</summary>
    [Export] public float RecoverMaxSpeedMs = 0.5f;
    [Export] public float RecoverMaxAngularSpeed = 1.0f;
    /// <summary>回车道机动的巡航速度（米/秒）。</summary>
    [Export] public float RecoverManeuverSpeedMs = 2f;
    /// <summary>rejoin 后视觉从残骸位姿过渡到车道位姿的时长（秒）。</summary>
    [Export] public float RecoverBlendSeconds = 0.25f;
    /// <summary>每辆事故车最多尝试恢复的次数；超过后交给 <see cref="RecoverGiveUpDespawnSeconds"/> 兜底回收。</summary>
    [Export] public int RecoverMaxAttempts = 3;
    /// <summary>残骸离自己车道中心线的横向偏差超过该值就放弃恢复（被撞下路基/撞进建筑，交给最终回收）。</summary>
    [Export] public float RecoverMaxLateralMeters = 12f;
    /// <summary>恢复多次失败后，事故车在场上保留这么久（秒）就回收，避免永久堵住车道。</summary>
    [Export] public float RecoverGiveUpDespawnSeconds = 45f;

    [Export] public bool CreatePhysicsShells = true;
    /// <summary>把玩家车身作为障碍喂给核（AI 会为玩家刹车/停车）。</summary>
    [Export] public bool SpawnPlayerObstacle = true;
    [Export] public Vector3 PlayerHalfExtents = new(1.3f, 1.6f, 6f);

    [Export] public NodePath PlayerNodePath = new("");
    [Export] public NodePath ChunkManagerPath = new("");

    /// <summary>
    /// 红绿灯总开关：真实图上有 prefab 灯记录时自动生成信号计划并驱动模拟 + 场景灯杆。
    /// 关掉即回到"无信号路口按冲突让行"的行为（旧基线）。
    /// </summary>
    [Export] public bool EnableTrafficSignals = true;
    /// <summary>每相位组绿灯时长（秒）。原版取证默认 20 s（见 TrafficSignalController 注释）。</summary>
    [Export] public float SignalGreenSeconds = TrafficSignalController.DefaultGreenSeconds;
    /// <summary>每相位组黄灯时长（秒）。原版取证默认 2 s。</summary>
    [Export] public float SignalYellowSeconds = TrafficSignalController.DefaultYellowSeconds;
    /// <summary>相位组之间的全红清空时长（秒）。项目默认 1 s（原版常量未取证）。</summary>
    [Export] public float SignalAllRedSeconds = TrafficSignalController.DefaultAllRedSeconds;

    // ------------------------------------------------------------------ public state

    public TrafficWorld? World => _world;
    public TrafficPhysicsBridge? PhysicsBridge => _bridge;
    public TrafficRenderPool? RenderPool => _renderPool;
    public TrafficLaneGraph? LaneGraph => _laneGraph;
    /// <summary>信号周期控制器（真实图有 prefab 灯记录时非空；见 <see cref="EnableTrafficSignals"/>）。</summary>
    public TrafficSignalController? SignalController => _signalController;
    /// <summary>路口红绿灯渲染器（与控制器同时创建）。</summary>
    public TrafficSignalRenderer? SignalRenderer => _signalRenderer;
    /// <summary>信号计划数（每个带灯记录的 prefab placement 一个）。</summary>
    public int SignalPlanCount => _signalController?.PlanCount ?? 0;
    /// <summary>模拟时间（秒），信号相位与渲染共用。</summary>
    public float SimTime => _simTime;

    public int GraphLaneCount => _laneGraph?.LaneCount ?? _world?.Lanes.LaneCount ?? 0;
    public int GraphSampleCount => _laneGraph?.Samples.Length ?? 0;
    public float GraphBuildMs { get; private set; }
    public float WorldBuildMs { get; private set; }

    public int VehicleCount => _world?.VehicleCount ?? 0;
    public int ActiveVehicleCount => _world?.ActiveVehicleCount ?? 0;
    public int SpawnedTotal { get; private set; }
    public int RetiredTotal { get; private set; }
    public int TakeoverTotal { get; private set; }
    public int ShellSpawnTotal { get; private set; }
    public int ShellDespawnTotal { get; private set; }
    /// <summary>出生位姿解算成功次数（<c>TrafficPhysicsBridge.TryResolveSpawnPose</c> 返回 true）。</summary>
    public int ShellResolveCount { get; private set; }
    /// <summary>出生位姿解算失败次数（拿不到地面法线/没有 Road|Terrain 命中，退回核心位姿）。</summary>
    public int ShellResolveFailures { get; private set; }
    /// <summary>出生位姿被碰撞体（建筑/车/已有交通壳）判定为穿透而拒绝建壳的次数。</summary>
    public int ShellUnclearRejects { get; private set; }
    public int CommandsAccepted { get; private set; }
    /// <summary>锁存后仍尝试下发位姿的次数；契约要求恒为 0。</summary>
    public int CommandsAfterLatch { get; private set; }
    public int SpawnRejectsNoSpace { get; private set; }
    public int SpawnRejectsVisible { get; private set; }
    public int SpawnRejectsChunk { get; private set; }
    /// <summary>本 tick 24 次环带采样都找不到合法车道/落在生成带外的次数（诊断生成卡住用）。</summary>
    public int SpawnPickFails { get; private set; }
    public int SpawnPickNoLane { get; private set; }
    public int SpawnPickLaneRejected { get; private set; }
    public int SpawnPickBandFails { get; private set; }
    public int DespawnRequests { get; private set; }
    /// <summary>事故车区块保留租约：已获取/已释放次数（用于验证租约不泄漏）。</summary>
    public int IncidentLeasesAcquired { get; private set; }
    public int IncidentLeasesReleased { get; private set; }
    /// <summary>当前仍持有租约的事故车数量。</summary>
    public int ActiveIncidentLeaseCount {
        get {
            int count = 0;
            foreach (KeyValuePair<int, CarState> pair in _cars) {
                if (pair.Value.Lease is not null) {
                    count++;
                }
            }
            return count;
        }
    }
    public int ChunkUnloadRecycles { get; private set; }
    public int StuckRecycles { get; private set; }

    // --- 事故恢复（B 方案）统计 ---
    /// <summary>成功规划出"回车道"机动的次数。</summary>
    public int RecoveryPlannedTotal { get; private set; }

    /// <summary>已下发机动的轨迹段总数（&gt;0 表示真的规划了"开/倒回车道"的路径，而不是原地 rejoin）。</summary>
    public int RecoveryManeuverSegments { get; private set; }
    /// <summary>规划失败（离车道太远/投不到本车道/次数用尽/位置被挡）的次数。</summary>
    public int RecoveryPlanFailures { get; private set; }
    /// <summary>机动被挡超过阈值的放弃次数。</summary>
    public int RecoveryBlockedAborts { get; private set; }
    /// <summary>完成机动并成功 rejoin 交还模拟的次数。</summary>
    public int RecoveryCompletedTotal { get; private set; }
    /// <summary>恢复失败多次后兜底回收的事故车数量。</summary>
    public int RecoveryGiveUpRecycles { get; private set; }
    /// <summary>当前正在执行恢复机动的车数。</summary>
    public int ActiveRecoveryCount {
        get {
            int count = 0;
            foreach (KeyValuePair<int, CarState> pair in _cars) {
                if (pair.Value.Recovery is not null) {
                    count++;
                }
            }
            return count;
        }
    }
    /// <summary>该 lane 上已有本 Director 生成的车，跳过（避免同一车道重复撒点）。</summary>
    public int SpawnRejectsLaneOccupied { get; private set; }
    /// <summary>出生点与已有车的 OBB 间距不足（纵向 &lt;6.5 m 且横向 &lt;2.4 m 才算冲突）。</summary>
    public int SpawnRejectsSpacing { get; private set; }
    /// <summary>被 200 m 网格密度上限（<see cref="CellLimit"/>）拒绝的生成次数。</summary>
    public int SpawnRejectsCellLimit { get; private set; }
    /// <summary>物理壳命令位姿与其它壳重叠而被跳过下发的次数（避免运动学壳互撞误锁存）。</summary>
    public int OverlapCommandSkips { get; private set; }
    /// <summary>玩家当前不在任何车道 60 m 内（离开路网）的 tick 数；此时按最后一次在路网的位置维持车流。</summary>
    public int PlayerOffGraphTicks { get; private set; }
    /// <summary>生成车道表大小与参与连通的弱连通分量数（真实图诊断用）。</summary>
    public int SpawnLaneComponentSize { get; private set; }
    public int SpawnLaneComponentCount { get; private set; }
    /// <summary>当前存活车占用的 lane 数（每 lane 最多 1 辆生成车，被后车自然驶入的除外）。</summary>
    public int LaneOccupantCount => LaneOccupants.Count;

    public int TickCount { get; private set; }
    public float LastTickMs { get; private set; }
    /// <summary>关掉后不再生成新车（回收测试/清场用；已存在的车继续跑）。</summary>
    public bool SpawnEnabled { get; set; } = true;
    public bool Initialized => _world is not null;

    /// <summary>玩家/相机参考点（世界坐标）。</summary>
    public Vector3 PlayerPosition => _playerNode is not null && IsInstanceValid(_playerNode)
        ? _playerNode.GlobalPosition
        : _camera is not null && IsInstanceValid(_camera) ? _camera.GlobalPosition : Vector3.Zero;

    // ------------------------------------------------------------------ internals

    private sealed class CarState {
        public TrafficId Id;
        public TrafficModelInfo Asset = null!;
        public int Lane = -1;
        public int ShellGeneration;
        public bool HasShell;
        public bool Incident;
        public float StuckSeconds;
        public float LastSpeed;
        public bool Released;
        /// <summary>事故车持有的区块保留租约（防止物理壳下方的区块被流式卸载，导致车辆掉进虚空）。</summary>
        public WorldChunkManager.PhysicsRegionLease? Lease;

        // --- 事故恢复状态机（B 方案：运动学回车道 → rejoin 交还模拟） ---
        /// <summary>锁存后经过的秒数（恢复延时/兜底回收用）。</summary>
        public float IncidentSeconds;
        /// <summary>锁存时所在车道（用冻结的 pose.LaneId 投影，避免投到对向/邻车道）。</summary>
        public int IncidentLane = -1;
        /// <summary>已尝试恢复的次数。</summary>
        public int RecoverAttempts;
        /// <summary>当前正在执行的机动轨迹（null = 还没规划/等待条件）。</summary>
        public RecoveryTrajectory? Recovery;
        /// <summary>已沿轨迹执行的里程（米）。</summary>
        public float RecoveryDistance;
        /// <summary>当前机动速度（米/秒，含起步/收尾限速）。</summary>
        public float RecoverySpeed;
        /// <summary>当前机动被挡累计秒数（超过 0.5 s 放弃本次尝试）。</summary>
        public float RecoveryBlockedSeconds;
        /// <summary>rejoin 已提交、等核在下一 tick 把实体改回 Active（期间保持 Incident 语义，避免视觉回跳）。</summary>
        public bool RejoinPending;
        /// <summary>恢复完成后的视觉混合剩余时间（秒）。</summary>
        public float RecoveryBlendRemaining;
        /// <summary>rejoin 交还后的车道 / 纵向位置（供断言/诊断）。</summary>
        public int RecoveryLane = -1;
        public float RecoveryS;
    }

    private readonly Dictionary<int, CarState> _cars = new();
    private readonly List<int> _carScratch = new();
    /// <summary>lane → 生成该 lane 上车辆的 serial id（每 lane 只生成 1 辆）。</summary>
    private readonly Dictionary<int, int> LaneOccupants = new();
    /// <summary>最小纵向/横向间距（米）：生成与壳命令都按 OBB 检查，避免"出生即接触"被判事故。</summary>
    private const float MinSpawnLongitudinalGap = 6.5f;
    private const float MinSpawnLateralGap = 2.4f;
    private int _spawnLaneRoot = -1;
    /// <summary>最后一次"玩家在路网上"的位置；玩家离开路网时用它维持车流（不把车全回收）。</summary>
    private Vector3 _lastRoadPlayerPosition;
    private bool _hasRoadAnchor;
    private bool _playerOnRoadThisTick;
    /// <summary>本 tick 的生成带半径（玩家在路网上 = 配置值；离开路网时放宽到 <see cref="OffGraphSpawnBandRadius"/>）。</summary>
    private float _bandMin = 120f;
    private float _bandMax = 280f;

    private TrafficWorld? _world;
    private TrafficLaneGraph? _laneGraph;
    private float _junctionConflictClearance = 2f;
    private TrafficPhysicsBridge? _bridge;
    private TrafficRenderPool? _renderPool;
    private TrafficSignalController? _signalController;
    private TrafficSignalRenderer? _signalRenderer;
    private float _simTime;
    private List<TrafficModelInfo> _assets = [];
    private TrafficModelInfo[] _assetByName = [];

    private Node3D? _playerNode;
    private Camera3D? _camera;
    private Node3D? _playerBody;
    private WorldChunkManager? _chunks;

    private int[] _spawnLanes = [];
    private Random _random = new(20251024);

    private TrafficTickInput _input;
    private readonly ObstacleSnapshot[] _obstacles = new ObstacleSnapshot[4];
    private readonly IncidentRequest[] _incidents = new IncidentRequest[64];
    private readonly TrafficId[] _despawns = new TrafficId[64];
    private readonly RejoinRequest[] _rejoins = new RejoinRequest[16];
    private readonly List<TrafficId> _despawnQueue = new();
    private int _rejoinCount;
    private readonly List<IncidentRequest> _pendingIncidents = new();

    private float _accumulator;
    private int _tickCounter;
    private bool _shutdown;
    private bool _envChecked;
    private bool _loggedDisabled;

    private readonly float[] _tickMsRing = new float[512];
    private int _tickMsCount;
    private int _tickMsNext;

    public TrafficDirector() {
        _input = TrafficTickInput.Create();
        _input.Obstacles = _obstacles;
        _input.Incidents = _incidents;
        _input.Despawns = _despawns;
        _input.Rejoins = _rejoins;
    }

    // ------------------------------------------------------------------ lifecycle

    public override void _Ready() {
        if (PlayerNodePath is { IsEmpty: false }) {
            _playerBody = GetNodeOrNull<Node3D>(PlayerNodePath);
            _playerNode = _playerBody;
        }
        if (ChunkManagerPath is { IsEmpty: false }) {
            _chunks = GetNodeOrNull<WorldChunkManager>(ChunkManagerPath);
        }
        if (_chunks is null) {
            _chunks = FindAncestorChunkManager();
        }
        if (!ApplyEnvironmentGates()) {
            SetProcess(false);
            return;
        }
        Initialize();
    }

    private bool ApplyEnvironmentGates() {
        if (_envChecked) {
            return Enabled;
        }
        _envChecked = true;
        string flag = OS.GetEnvironment("BUSDRIVER_TRAFFIC");
        if (!string.IsNullOrEmpty(flag)) {
            Enabled = flag.Trim() == "1" || flag.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
        }
        string max = OS.GetEnvironment("BUSDRIVER_TRAFFIC_MAX");
        if (!string.IsNullOrEmpty(max) && int.TryParse(max, out int parsed) && parsed > 0) {
            MaxVehicles = parsed;
        }
        string recover = OS.GetEnvironment("BUSDRIVER_TRAFFIC_RECOVER");
        if (!string.IsNullOrEmpty(recover)) {
            RecoveryEnabled = recover.Trim() != "0" &&
                              !recover.Trim().Equals("false", StringComparison.OrdinalIgnoreCase);
        }
        if (!Enabled && !_loggedDisabled) {
            _loggedDisabled = true;
            GD.Print("TrafficDirector: disabled (BUSDRIVER_TRAFFIC != 1); scene keeps its original behaviour");
        }
        return Enabled;
    }

    private WorldChunkManager? FindAncestorChunkManager() {
        Node? node = GetParent();
        while (node is not null) {
            if (node is WorldChunkManager manager) {
                return manager;
            }
            if (node.GetNodeOrNull<WorldChunkManager>("WorldChunkManager") is { } child) {
                return child;
            }
            node = node.GetParent();
        }
        return GetTree()?.Root?.FindChild("WorldChunkManager", true, false) as WorldChunkManager;
    }

    /// <summary>烘焙车道图 + 资产库 + 模拟核 + 渲染池 + 物理桥。可重复调用（幂等）。</summary>
    public bool Initialize() {
        if (_world is not null) {
            return true;
        }
        try {
            var buildWatch = Stopwatch.StartNew();
            ITrafficGraphSource source;
            if (UseSyntheticGraph) {
                source = SyntheticGraphs.Chain(Math.Max(2, SyntheticSegments),
                    Math.Max(20f, SyntheticSegmentLength), Math.Max(2f, SyntheticSpeedLimit));
                _laneGraph = null;
            } else {
                GamePaths.MountGameData();
                if (!GamePaths.ValidateBase(out string baseMessage)) {
                    GD.PushError("TrafficDirector: base not mounted: " + baseMessage);
                    return false;
                }
                var mbd = new MbdFile(MapPath);
                RoadDefLoader.EnsureLoaded();
                Cache.PreLoadPrefabDef();
                TrafficGraphBuildResult result = TrafficGraphBuilder.Build(mbd);
                _laneGraph = result.Graph;
                source = new TrafficLaneGraphSource(_laneGraph);
            }
            GraphBuildMs = (float)buildWatch.Elapsed.TotalMilliseconds;

            // 资产库要先加载：路口冲突净距按车队最宽车体推导（见 ResolveJunctionConflictClearance）。
            _assets = TrafficAssetLibrary.LoadAll();
            if (_assets.Count == 0) {
                GD.PushError("TrafficDirector: no AI traffic assets (base/vehicle/ai/*/!desc.sii)");
                return false;
            }
            _assetByName = new TrafficModelInfo[_assets.Count];
            for (int i = 0; i < _assets.Count; i++) {
                _assetByName[i] = _assets[i];
            }

            var worldWatch = Stopwatch.StartNew();
            _junctionConflictClearance = ResolveJunctionConflictClearance();
            var settings = new TrafficSimSettings {
                Seed = Seed,
                MaxVehicles = Math.Max(8, MaxVehicles),
                ViewDistance = Math.Max(50f, PlayerVisibilityDistance),
                EnableStageTiming = true,
                AutoRecycleSink = true,
                JunctionConflictClearance = _junctionConflictClearance,
            };
            _world = new TrafficWorld(source, settings);
            WorldBuildMs = (float)worldWatch.Elapsed.TotalMilliseconds;

            // 红绿灯：prefab PDD 的灯记录 + 每入口 lightTime 相位组 → 模拟控制器 + 场景渲染器。
            if (EnableTrafficSignals && _laneGraph is not null && _laneGraph.SignalPlans.Length > 0) {
                _signalController = new TrafficSignalController(_laneGraph.SignalPlans,
                    SignalGreenSeconds, SignalYellowSeconds, SignalAllRedSeconds);
                if (_signalRenderer is null) {
                    _signalRenderer = new TrafficSignalRenderer { Name = "TrafficSignalRenderer" };
                    AddChild(_signalRenderer);
                    _signalRenderer.Configure(_signalController);
                }
                GD.Print($"TrafficDirector: signals plans={_signalController.PlanCount} " +
                         $"junctions={_signalController.SignalCount} " +
                         $"cycle(green/yellow/allRed)={SignalGreenSeconds}/{SignalYellowSeconds}/" +
                         $"{SignalAllRedSeconds}s");
            } else {
                _signalController = null;
            }

            _random = new Random(Seed);
            BuildSpawnLaneTable();

            if (_renderPool is null) {
                _renderPool = new TrafficRenderPool { Name = "TrafficRenderPool" };
                AddChild(_renderPool);
                _renderPool.Configure(_assets);
            }

            if (CreatePhysicsShells && _bridge is null) {
                _bridge = new TrafficPhysicsBridge { Name = "TrafficPhysicsBridge" };
                AddChild(_bridge);
                _bridge.ShellLatched += OnShellLatched;
            }

            if (_chunks is not null) {
                _chunks.ChunkBeforeUnload += OnChunkBeforeUnload;
            }

            SetProcess(true);
            GD.Print($"TrafficDirector: init graph={GraphLaneCount} lanes samples={GraphSampleCount} " +
                     $"build={GraphBuildMs:F1}ms world={WorldBuildMs:F1}ms assets={_assets.Count} " +
                     $"spawnLanes={_spawnLanes.Length} max={MaxVehicles} tickRate={TickRate} " +
                     $"junctionClearance={_junctionConflictClearance:F2}m " +
                     $"synthetic={UseSyntheticGraph} chunks={(_chunks is null ? "none" : "yes")}");
            return true;
        } catch (Exception e) {
            GD.PushError("TrafficDirector: init failed: " + e);
            _world = null;
            return false;
        }
    }

    /// <summary>
    /// 路口冲突净距：两个 connector lane 的中心线最小距离小于它即判"轨迹冲突"、不得同时获准。
    /// 取车队最宽车体 + 0.1 m 余量（当前 19 款最宽是 fire_dep 2.71 m → 2.81 m），再夹到 [2.0, 3.0]。
    /// 本图实测 1.0/1.5/2.0/2.5/3.0 m 生成的冲突表几乎完全相同（2420–2421 对），
    /// 所以按宽车取更保守的净距几乎不损失吞吐，却能避免宽车在汇流/相邻转弯通道上视觉穿插。
    /// </summary>
    private float ResolveJunctionConflictClearance() {
        float widest = 0f;
        for (int i = 0; i < _assets.Count; i++) {
            Vector3 size = _assets[i].BoundingBox.Size;
            widest = Mathf.Max(widest, Mathf.Abs(size.X));
        }
        if (widest <= 0f) {
            widest = 2.0f;
        }
        return Mathf.Clamp(widest + 0.1f, 2f, 3f);
    }

    /// <summary>
    /// 生成用车道表：可用 / 非禁用 / 长度与限速达标 / 至少一侧有邻居，且**只保留最大弱连通分量**。
    /// 真实图 5779 条 lane 里有约 9% 的分量外车道易形成死胡同（车开进去出不来，只能等卡死回收），
    /// 高密度下会放大"停住/瞬移"观感，所以生成侧先把它们排掉。
    /// 同时排除路口内部 connector lane（`LaneJunction >= 0`）：那是"正穿过路口"的位置，
    /// 在路口中间凭空出现既不合逻辑也会放大路口互斥冲突（实测排除后 N=500 stopped 7.4%→5.2%）。
    /// </summary>
    private void BuildSpawnLaneTable() {
        LaneTable lanes = _world!.Lanes;
        int laneCount = lanes.LaneCount;
        int[] parent = new int[laneCount];
        int[] size = new int[laneCount];
        for (int i = 0; i < laneCount; i++) {
            parent[i] = i;
            size[i] = 1;
        }
        for (int lane = 0; lane < laneCount; lane++) {
            int start = lanes.SuccStart[lane];
            int count = lanes.SuccCount[lane];
            for (int i = 0; i < count; i++) {
                Union(parent, size, lane, lanes.Succ(lane, i));
            }
            start = lanes.PredStart[lane];
            count = lanes.PredCount[lane];
            for (int i = 0; i < count; i++) {
                Union(parent, size, lane, lanes.Pred(lane, i));
            }
        }

        var candidates = new List<int>(Math.Max(64, laneCount / 4));
        var perComponent = new Dictionary<int, int>();
        for (int lane = 0; lane < laneCount; lane++) {
            if (!lanes.LaneUsable[lane] || lanes.LaneAiForbidden[lane]) {
                continue;
            }
            if (lanes.LaneLength[lane] < 40f || lanes.LaneSpeedLimit[lane] < 3f) {
                continue;
            }
            if (lanes.LaneJunction[lane] >= 0) {
                // 不在路口内部生成：出生点应在正常路段，而不是正穿过路口。
                continue;
            }
            if (lanes.SuccCount[lane] == 0 && lanes.PredCount[lane] == 0) {
                continue;
            }
            int root = Find(parent, lane);
            perComponent.TryGetValue(root, out int seen);
            perComponent[root] = seen + 1;
            candidates.Add(lane);
        }

        int bestRoot = -1;
        int bestCount = 0;
        foreach (KeyValuePair<int, int> pair in perComponent) {
            if (pair.Value > bestCount) {
                bestCount = pair.Value;
                bestRoot = pair.Key;
            }
        }
        _spawnLaneRoot = bestRoot;
        var list = new List<int>(bestCount);
        for (int i = 0; i < candidates.Count; i++) {
            if (Find(parent, candidates[i]) == bestRoot) {
                list.Add(candidates[i]);
            }
        }
        _spawnLanes = list.ToArray();
        SpawnLaneComponentCount = perComponent.Count;
        SpawnLaneComponentSize = _spawnLanes.Length;
        LaneOccupants.Clear();
    }

    private static int Find(int[] parent, int x) {
        while (parent[x] != x) {
            parent[x] = parent[parent[x]];
            x = parent[x];
        }
        return x;
    }

    private static void Union(int[] parent, int[] size, int a, int b) {
        if (a < 0 || b < 0 || a >= parent.Length || b >= parent.Length) {
            return;
        }
        int ra = Find(parent, a);
        int rb = Find(parent, b);
        if (ra == rb) {
            return;
        }
        if (size[ra] < size[rb]) {
            (ra, rb) = (rb, ra);
        }
        parent[rb] = ra;
        size[ra] += size[rb];
    }

    public override void _Process(double delta) {
        if (_shutdown || _world is null) {
            return;
        }
        _accumulator += (float)delta;
        float step = 1f / Math.Max(1f, TickRate);
        int guard = 0;
        while (_accumulator >= step && guard++ < 6) {
            _accumulator -= step;
            TickOnce(step);
        }
    }

    /// <summary>显式推进一步（测试用；正常由 <see cref="_Process"/> 按 TickRate 驱动）。</summary>
    public void Advance(float dt) {
        if (_shutdown || _world is null) {
            return;
        }
        TickOnce(dt);
    }

    // ------------------------------------------------------------------ references

    public void SetPlayer(Node3D player) {
        _playerNode = player;
        _playerBody = player;
    }

    public void SetCamera(Camera3D camera) {
        _camera = camera;
        if (_playerNode is null) {
            _playerNode = camera;
        }
    }

    public void SetChunkManager(WorldChunkManager manager) {
        if (_chunks == manager) {
            return;
        }
        if (_chunks is not null && IsInstanceValid(_chunks)) {
            _chunks.ChunkBeforeUnload -= OnChunkBeforeUnload;
        }
        _chunks = manager;
        if (_chunks is not null) {
            _chunks.ChunkBeforeUnload += OnChunkBeforeUnload;
        }
    }

    private void OnChunkBeforeUnload(WorldChunk chunk) {
        // 渲染节点由 Director 自己持有（不是 chunk 子节点），所以区块卸载不会误删它们；
        // 但保险起见，落在该区块里的车立刻排入回收队列，避免"悬空车"留在卸载区域上空。
        (int cx, int cz) = chunk.Coord;
        _carScratch.Clear();
        foreach (KeyValuePair<int, CarState> pair in _cars) {
            if (pair.Value.Released) {
                continue;
            }
            Vector3 position = pair.Value.Id.Id >= 0
                ? _renderPool?.GetVisualPosition(pair.Key) ?? Vector3.Zero
                : Vector3.Zero;
            int carCx = Mathf.FloorToInt(position.X / Math.Max(1f, chunkChunkSize));
            int carCz = Mathf.FloorToInt(position.Z / Math.Max(1f, chunkChunkSize));
            if (carCx == cx && carCz == cz) {
                _carScratch.Add(pair.Key);
            }
        }
        for (int i = 0; i < _carScratch.Count; i++) {
            RequestRecycle(_carScratch[i], chunkUnload: true);
        }
    }

    private const float chunkChunkSize = 256f;

    // ------------------------------------------------------------------ tick

    private void TickOnce(float dt) {
        TrafficWorld world = _world!;
        _tickCounter++;

        // 1) 聚合并下发事故锁存（桥接事件 → 核 IncidentRequest）。
        int incidentCount = FillIncidents();
        // 2) 距离/卡死回收队列。
        int despawnCount = FillDespawns();
        // 3) 输入。
        _input.TickId = _tickCounter;
        _input.GraphVersion = world.GraphVersion;
        _input.WorldEpoch = world.WorldEpoch;
        Vector3 player = PlayerPosition;
        UpdatePlayerRoadAnchor(player);
        _input.PlayerPosition = new Vec3(player.X, player.Y, player.Z);
        _input.ViewDistance = PlayerVisibilityDistance;
        _input.ObstacleCount = FillObstacles();
        _input.IncidentCount = incidentCount;
        _input.DespawnCount = despawnCount;
        _input.RejoinCount = _rejoinCount;
        if (_signalController is { SignalCount: > 0 }) {
            _simTime += dt;
            _signalController.Update(_simTime);
            _input.Signals = _signalController.SignalsArray;
            _input.SignalCount = _signalController.SignalCount;
        } else {
            _input.SignalCount = 0;
        }

        var watch = Stopwatch.StartNew();
        TrafficTickOutput output = world.Tick(_input, dt);
        watch.Stop();
        // rejoin 请求已在下发这一 tick 前写入核输入；清空计数，等 SyncCars 在下一 tick 重新提交。
        _rejoinCount = 0;
        LastTickMs = (float)watch.Elapsed.TotalMilliseconds;
        _tickMsRing[_tickMsNext] = LastTickMs;
        _tickMsNext = (_tickMsNext + 1) % _tickMsRing.Length;
        if (_tickMsCount < _tickMsRing.Length) {
            _tickMsCount++;
        }
        TickCount++;

        if (output.StaleEpoch) {
            GD.PushWarning($"TrafficDirector: stale tick input (graph={_input.GraphVersion}/{world.GraphVersion} " +
                           $"epoch={_input.WorldEpoch}/{world.WorldEpoch})");
        }

        // 4) 事件：回收的车从所有视图里移除。
        ReadOnlySpan<TrafficEvent> events = world.Events;
        for (int i = 0; i < events.Length; i++) {
            if (events[i].Kind == TrafficEventKind.Retired) {
                ReleaseCar(events[i].Id);
            }
        }

        // 5) 位姿 → 渲染池 + 壳命令 + 距离回收统计。
        SyncCars(dt, player);
        _signalRenderer?.UpdateView(player, _simTime);

        // 6) 生成。
        TrySpawn(player, dt);
    }

    /// <summary>
    /// 记录"玩家是否还在路网上"。MapDriveTest 这类直行场景里玩家会开出车道图覆盖范围
    /// （实测 z≈315 m 处最近车道已在 4.8 km 外），此时若继续按距离回收会把车流清空。
    /// 离开路网后按最后一次在路网的位置维持车流，并暂停距离回收，等玩家回到路上再恢复。
    /// </summary>
    private void UpdatePlayerRoadAnchor(Vector3 player) {
        if (_laneGraph is null) {
            _playerOnRoadThisTick = true;
            return;
        }
        var playerVec = new Vec3(player.X, player.Y, player.Z);
        int lane = _laneGraph.FindNearestLane(playerVec, 60f);
        _playerOnRoadThisTick = lane >= 0;
        if (lane >= 0) {
            _lastRoadPlayerPosition = player;
            _hasRoadAnchor = true;
            return;
        }
        PlayerOffGraphTicks++;
        // 每 15 tick 尝试把"车流锚点"一次性挂到最近的路上（搜索半径放大到 2 km）：
        // MapDriveTest 的桥面本身不在车道图里，但旁边 ~111 m 处有路，把车流放在那里
        // 玩家仍然看得到；找不到路才真正退化为"维持原锚点"。
        if (!_hasRoadAnchor || (PlayerOffGraphTicks % 15) == 0) {
            int fallback = _laneGraph.FindNearestLane(playerVec, 2000f);
            if (fallback >= 0) {
                LaneTable lanes = _world!.Lanes;
                float mid = lanes.LaneLength[fallback] * 0.5f;
                if (lanes.TryGetFrame(fallback, mid, out Vec3 p, out _)) {
                    _lastRoadPlayerPosition = new Vector3(p.x, p.y, p.z);
                    _hasRoadAnchor = true;
                }
            }
        }
    }

    /// <summary>生成带中心：玩家在路网上用玩家位置，否则退回最近一次锚定的路网位置。</summary>
    private Vector3 SpawnBandCenter(Vector3 player) {
        return _playerOnRoadThisTick || !_hasRoadAnchor ? player : _lastRoadPlayerPosition;
    }

    private int FillIncidents() {
        if (_pendingIncidents.Count == 0) {
            return 0;
        }
        int count = 0;
        for (int i = 0; i < _pendingIncidents.Count && count < _incidents.Length; i++) {
            IncidentRequest request = _pendingIncidents[i];
            if (_cars.TryGetValue(request.Id.Id, out CarState? car) && !car.Released && car.Incident) {
                _incidents[count++] = request;
            }
        }
        _pendingIncidents.Clear();
        return count;
    }

    private int FillDespawns() {
        int count = 0;
        while (_despawnQueue.Count > 0 && count < _despawns.Length) {
            TrafficId id = _despawnQueue[0];
            _despawnQueue.RemoveAt(0);
            if (!id.IsValid) {
                continue;
            }
            // 队列由 RequestRecycle 登记，而回收会立刻把车从 _cars/渲染池/壳里移除（视觉立即消失），
            // 所以这里不能再用 _cars 校验；核侧 RetireIfPresent 对失效 id 是幂等 no-op。
            _despawns[count++] = id;
            DespawnRequests++;
        }
        return count;
    }

    private int FillObstacles() {
        if (!SpawnPlayerObstacle || _playerBody is not PhysicsBody3D body || !IsInstanceValid(body)) {
            return 0;
        }
        Vector3 position = body.GlobalPosition;
        Basis basis = body.GlobalBasis;
        Vector3 forward = -basis.Z;
        Vector3 velocity = body is RigidBody3D rigid ? rigid.LinearVelocity : Vector3.Zero;
        Vector3 center = position + basis.Y * PlayerHalfExtents.Y;
        Vector3 extents = new(Mathf.Abs(PlayerHalfExtents.X), Mathf.Abs(PlayerHalfExtents.Y),
            Mathf.Abs(PlayerHalfExtents.Z));
        _obstacles[0] = ObstacleSnapshot.Create(
            new Vec3(center.X, center.Y, center.Z),
            new Vec3(forward.X, forward.Y, forward.Z),
            extents.Z, extents.X, extents.Y,
            new Vec3(velocity.X, velocity.Y, velocity.Z));
        _obstacles[0].Kind = 0;
        return 1;
    }

    private void SyncCars(float dt, Vector3 player) {
        ReadOnlySpan<PoseSnapshot> poses = _world!.Poses;
        // 回收参考点：玩家在路网上就是玩家；否则是"锚定到最近路网"的车流中心。
        // 这样玩家开出车道图覆盖范围时车流仍然正常回收/重生（而不是被冻结或清空）。
        Vector3 recycleCenter = SpawnBandCenter(player);
        for (int i = 0; i < poses.Length; i++) {
            PoseSnapshot pose = poses[i];
            if (!_cars.TryGetValue(pose.Id, out CarState? car) || car.Released) {
                continue;
            }
            Vector3 position = new(pose.Position.x, pose.Position.y, pose.Position.z);
            Vector3 forward = new(pose.Forward.x, pose.Forward.y, pose.Forward.z);
            Vector3 up = new(pose.Up.x, pose.Up.y, pose.Up.z);
            float distance = XzDistance(position, player);
            car.LastSpeed = pose.Speed;

            if (car.Incident) {
                if (car.IncidentLane < 0) {
                    car.IncidentLane = pose.LaneId;
                }
                car.IncidentSeconds += dt;
                // 事故车：位姿由物理壳决定，Director 不下发普通命令（恢复机动除外）。
                if (_bridge is not null && _bridge.TryGetState(pose.Id, out TrafficShellState state)) {
                    if (!car.RejoinPending) {
                        // 壳盒不含轮子，落地后刚体原点沉到路面下方一个轮腔；把探测到的地面交给渲染池，
                        // 由它把模型连续抬回轮平面（否则轮胎/车体陷进地面）。
                        bool hasGround = _bridge.TryProbeWreckGround(state.Position, out float groundY);
                        _renderPool?.ApplyShellTransform(pose.Id,
                            new Transform3D(QuaternionToBasis(state.Rotation), state.Position), hasGround, groundY);
                        UpdateIncidentRecovery(car, pose, state, dt);
                    }
                }
                // rejoin 已被核接受（flags 清掉 CollisionTakeover）→ 事故车回到普通车流。
                if (car.RejoinPending && (pose.Flags & TrafficPoseFlags.CollisionTakeover) == 0) {
                    car.Incident = false;
                    car.RejoinPending = false;
                    car.Lane = car.RecoveryLane;
                    if (car.Lane >= 0 && !LaneOccupants.ContainsKey(car.Lane)) {
                        LaneOccupants[car.Lane] = car.Id.Id;
                    }
                    ReleaseIncidentLease(car);
                    RecoveryCompletedTotal++;
                    GD.Print($"TrafficDirector: recovery complete id={pose.Id} lane={car.RecoveryLane} " +
                             $"s={car.RecoveryS:F1} attempts={car.RecoverAttempts} " +
                             $"(driver resumes lane simulation)");
                    continue;
                }
                if (car.Incident && distance > IncidentDespawnDistance) {
                    RequestRecycle(pose.Id, chunkUnload: false);
                }
                continue;
            }

            _renderPool?.SyncPose(pose, car.Asset, distance);

            // 物理壳：交互域内的车才有壳；未锁存时逐 tick 下发目标位姿。
            if (_bridge is not null && CreatePhysicsShells) {
                if (!car.HasShell && distance <= ShellEnterRadius
                    && IsSpacingClearAgainstCars(position, forward, pose.Id)) {
                    AcquireShell(car, pose);
                } else if (car.HasShell && distance > ShellExitRadius) {
                    ReleaseShell(car);
                }
                if (car.HasShell) {
                    var target = new TrafficPoseSnapshot(position, RotationFrom(forward, up).GetRotationQuaternion(),
                        forward * pose.Speed,
                        Vector3.Zero);
                    // 运动学壳互不重叠：与其它车的目标位姿太近就跳过本 tick 下发，
                    // 否则 Jolt 会把"自己开上来的车"当成接触 → 误锁存。
                    if (!IsSpacingClearAgainstCars(position, forward, pose.Id)) {
                        OverlapCommandSkips++;
                    } else if (_bridge.TryApplyPoseCommand(pose.Id, car.ShellGeneration, target)) {
                        CommandsAccepted++;
                    } else if (_bridge.IsPhysicsOwned(pose.Id)) {
                        car.Incident = true;
                        // 壳已被物理接管但 ShellLatched 事件还没派发到（或只是命令被拒）：
                        // 这里兜底也拿租约，确保事故车脚下区块不会被卸载。
                        AcquireIncidentLease(car, position);
                    }
                }
            }

            // 回收判定：离回收参考点太远 / 卡死太久（参考点见 SyncCars 顶部）。
            float recycleDistance = XzDistance(position, recycleCenter);
            if (recycleDistance > DespawnDistance) {
                RequestRecycle(pose.Id, chunkUnload: false);
                continue;
            }
            if (pose.Speed < 0.2f) {
                car.StuckSeconds += dt;
                if (car.StuckSeconds > StuckDespawnSeconds && recycleDistance > ShellExitRadius) {
                    StuckRecycles++;
                    RequestRecycle(pose.Id, chunkUnload: false);
                }
            } else {
                car.StuckSeconds = 0f;
            }
        }
    }

    // ------------------------------------------------------------------ incident recovery

    /// <summary>
    /// 事故车恢复（B 方案）：锁存后若停稳、没被挡、仍直立，就在运动学壳上规划一段
    /// "开/倒回本车道"的机动，逐 tick 执行，到点后 <c>ExitPhysicsOwned</c> + 发 <see cref="RejoinRequest"/>
    /// 把同一辆车交还给车道模拟（不是回收重生，视觉上就是这辆车自己开回车道）。
    ///
    /// <para>起步门槛：距锁存 ≥ <see cref="RecoverDelaySeconds"/>、壳线速度/角速度足够小、
    /// 最近 <see cref="RecoverClearSeconds"/> 内没有非地面接触（被别的车/建筑挡住就等）、
    /// 车体近似直立、残骸投影到冻结车道的横向偏差 ≤ <see cref="RecoverMaxLateralMeters"/>。</para>
    /// </summary>
    private void UpdateIncidentRecovery(CarState car, in PoseSnapshot pose, in TrafficShellState state, float dt) {
        if (!RecoveryEnabled || _bridge is null || car.Released) {
            return;
        }
        if (car.RejoinPending) {
            return;   // 等核在下一 tick 接受 rejoin
        }

        if (car.Recovery is not null) {
            ExecuteRecovery(car, pose, dt);
            return;
        }

        if (car.RecoverAttempts >= RecoverMaxAttempts) {
            if (car.IncidentSeconds >= RecoverGiveUpDespawnSeconds) {
                RecoveryGiveUpRecycles++;
                GD.Print($"TrafficDirector: recovery gave up id={pose.Id} attempts={car.RecoverAttempts} " +
                         $"incident={car.IncidentSeconds:F0}s -> recycle wreck");
                RequestRecycle(pose.Id, chunkUnload: false);
            }
            return;
        }

        if (car.IncidentSeconds < RecoverDelaySeconds) {
            return;
        }
        if (state.LinearVelocity.Length() > RecoverMaxSpeedMs ||
            state.AngularVelocity.Length() > RecoverMaxAngularSpeed) {
            return;
        }
        int physicsFrame = (int)Engine.GetPhysicsFrames();
        int clearFrames = Mathf.RoundToInt(RecoverClearSeconds * 60f);
        if (state.LastOwnedBlockedFrame >= 0 && physicsFrame - state.LastOwnedBlockedFrame < clearFrames) {
            return;   // 最近还被别的车/建筑顶着，先等
        }
        if ((state.Rotation * Vector3.Up).Y < 0.85f) {
            return;   // 翻车/侧躺不自动恢复
        }
        TryBeginRecovery(car, pose, state);
    }

    private void TryBeginRecovery(CarState car, in PoseSnapshot pose, in TrafficShellState state) {
        int lane = car.IncidentLane >= 0 ? car.IncidentLane : pose.LaneId;
        if (lane < 0 || lane >= _world!.Lanes.LaneCount) {
            FailRecoveryAttempt(car, pose.Id, $"no usable incident lane (lane={lane})");
            return;
        }

        LaneTable lanes = _world!.Lanes;
        var wreck = new Vec3(state.Position.X, state.Position.Y, state.Position.Z);
        if (!lanes.TryProject(lane, wreck, out float s, out float lateral, out _)) {
            FailRecoveryAttempt(car, pose.Id, "wreck does not project onto incident lane");
            return;
        }
        if (Mathf.Abs(lateral) > RecoverMaxLateralMeters) {
            FailRecoveryAttempt(car, pose.Id, $"wreck {lateral:F1} m off its lane (limit {RecoverMaxLateralMeters:F1})");
            return;
        }

        float halfLength = Mathf.Max(1f, car.Asset.BodySize.Z * 0.5f);
        float laneLength = lanes.LaneLength[lane];
        float targetS = Mathf.Clamp(s, halfLength, Mathf.Max(halfLength, laneLength - halfLength));
        if (!lanes.TryGetFrame(lane, targetS, out Vec3 goalPosition, out Vec3 goalForward)) {
            FailRecoveryAttempt(car, pose.Id, "lane frame unavailable at target S");
            return;
        }

        // 计划在"轮平面"里做：残骸刚体原点沉在路面下 cavity，先抬回轮平面，机动结束交还时
        // 车道位姿也正好在这个平面，不会在 rejoin 瞬间跳一下。
        float cavity = TrafficRenderPool.WheelClearance(car.Asset);
        Vector3 startPosition = state.Position + Vector3.Up * cavity;
        Basis wreckBasis = QuaternionToBasis(state.Rotation);
        float startHeading = HeadingFromForward(-wreckBasis.Z);
        float goalHeading = HeadingFromForward(new Vector3(goalForward.x, goalForward.y, goalForward.z));
        var startPose = new RecoveryPose(new Vec3(startPosition.X, startPosition.Y, startPosition.Z), startHeading);
        var goalPose = new RecoveryPose(goalPosition, goalHeading);

        // 起步位姿本身不能嵌在建筑/别的车里（否则机动第一步就穿模）。
        var startSnapshot = new TrafficPoseSnapshot(startPosition,
            RotationFrom(-wreckBasis.Z, Vector3.Up).GetRotationQuaternion(), Vector3.Zero, Vector3.Zero);
        if (!_bridge!.IsRecoveryPoseClear(car.Asset, startSnapshot, pose.Id, out string startReason)) {
            FailRecoveryAttempt(car, pose.Id, $"wreck pose blocked ({startReason})");
            return;
        }

        float wheelbase = Mathf.Max(2f, car.Asset.BodySize.Z * 0.55f);
        if (!TrafficRecoveryPlanner.TryPlan(startPose, goalPose, wheelbase,
                TrafficRecoveryPlanner.DefaultMaxSteerRadians, out RecoveryTrajectory trajectory)) {
            FailRecoveryAttempt(car, pose.Id, "planner found no manoeuvre");
            return;
        }

        // 机动在运动学壳上执行：必须先退出物理接管，否则同一 generation 的位姿命令全被拒
        // （TryApplyPoseCommand 在 PhysicsOwned 时直接返回 false）。重试时壳可能已经退出过。
        if (_bridge!.IsPhysicsOwned(pose.Id) && !_bridge.TryExitPhysicsOwned(pose.Id, car.ShellGeneration)) {
            FailRecoveryAttempt(car, pose.Id, "wreck still physics-owned (cannot drive it)");
            return;
        }

        car.Recovery = trajectory;
        car.RecoveryDistance = 0f;
        car.RecoverySpeed = 0f;
        car.RecoveryBlockedSeconds = 0f;
        car.RecoverAttempts++;
        RecoveryPlannedTotal++;
        RecoveryManeuverSegments += trajectory.Count;
        GD.Print($"TrafficDirector: recovery planned id={pose.Id} {car.Asset.VehicleName} lane={lane} " +
                 $"lateral={lateral:F1} m distance={trajectory.TotalDistance:F1} m " +
                 $"segments={trajectory.Count} attempts={car.RecoverAttempts}");
    }

    private void ExecuteRecovery(CarState car, in PoseSnapshot pose, float dt) {
        RecoveryTrajectory trajectory = car.Recovery!;
        float remaining = trajectory.TotalDistance - car.RecoveryDistance;
        if (remaining <= 0.02f) {
            CompleteRecovery(car, pose);
            return;
        }

        // 起步/收尾限速：不超过 RecoverManeuverSpeedMs，临近终点按减速度收油。
        const float accel = 2f;
        const float brake = 1.2f;
        float targetSpeed = Mathf.Min(RecoverManeuverSpeedMs, Mathf.Sqrt(2f * brake * remaining));
        if (car.RecoverySpeed < targetSpeed) {
            car.RecoverySpeed = Mathf.Min(targetSpeed, car.RecoverySpeed + accel * dt);
        } else {
            car.RecoverySpeed = Mathf.Max(targetSpeed, car.RecoverySpeed - accel * dt);
        }
        car.RecoverySpeed = Mathf.Max(0.3f, car.RecoverySpeed);
        car.RecoveryDistance = Mathf.Min(trajectory.TotalDistance,
            car.RecoveryDistance + car.RecoverySpeed * dt);

        trajectory.SampleAt(car.RecoveryDistance, out Vec3 samplePosition, out Vec3 sampleForward,
            out RecoveryGear gear);

        Vector3 forward = new(sampleForward.x, sampleForward.y, sampleForward.z);
        Vector3 position = new(samplePosition.x, stateGroundY(samplePosition, samplePosition.y),
            samplePosition.z);
        Vector3 signedVelocity = forward * (gear == RecoveryGear.Reverse ? -car.RecoverySpeed : car.RecoverySpeed);
        var target = new TrafficPoseSnapshot(position,
            RotationFrom(forward, Vector3.Up).GetRotationQuaternion(), signedVelocity, Vector3.Zero);

        if (!_bridge!.IsRecoveryPoseClear(car.Asset, target, pose.Id, out string reason)) {
            car.RecoveryBlockedSeconds += dt;
            if (car.RecoveryBlockedSeconds > 0.5f) {
                AbortRecovery(car, pose.Id, $"blocked ({reason})");
            }
            return;
        }
        car.RecoveryBlockedSeconds = 0f;

        if (!_bridge.TryApplyPoseCommand(pose.Id, car.ShellGeneration, target)) {
            AbortRecovery(car, pose.Id, "pose command rejected (shell lost or re-latched)");
            return;
        }
        // 运动学壳下一物理帧才到目标，渲染这一帧直接用计划位姿（同 tick 更跟手）；轮平面已贴地。
        _renderPool?.ApplyShellTransform(pose.Id,
            new Transform3D(RotationFrom(forward, Vector3.Up), position), true, position.Y);
    }

    /// <summary>机动执行时采样点的地面高度（路平面）；探测失败退回计划平面高度。</summary>
    private float stateGroundY(in Vec3 sample, float fallback) {
        if (_bridge is null) {
            return fallback;
        }
        var probe = new Vector3(sample.x, fallback + 1f, sample.z);
        return _bridge.TryProbeWreckGround(probe, out float groundY) ? groundY : fallback;
    }

    private void CompleteRecovery(CarState car, in PoseSnapshot pose) {
        RecoveryTrajectory trajectory = car.Recovery!;
        int lane = car.IncidentLane >= 0 ? car.IncidentLane : pose.LaneId;
        if (lane < 0) {
            AbortRecovery(car, pose.Id, "lost incident lane before rejoin");
            return;
        }
        trajectory.SampleAt(trajectory.TotalDistance, out Vec3 endPosition, out _, out _);
        LaneTable lanes = _world!.Lanes;
        Vec3 endVec = endPosition;
        if (!lanes.TryProject(lane, endVec, out float s, out _, out _)) {
            AbortRecovery(car, pose.Id, "end pose does not project onto lane");
            return;
        }
        // 机动开始时已退出物理接管；这里兜底（例如刚起步就被 abort 的路径）。
        if (_bridge!.IsPhysicsOwned(pose.Id)) {
            _bridge.TryExitPhysicsOwned(pose.Id, car.ShellGeneration);
        }
        if (_rejoinCount < _rejoins.Length) {
            _rejoins[_rejoinCount++] = new RejoinRequest {
                Id = car.Id,
                LaneId = lane,
                S = s,
                Speed = 0f,
            };
        }
        _renderPool?.ResumeLaneControl(pose.Id, RecoverBlendSeconds);
        car.RejoinPending = true;
        car.RecoveryLane = lane;
        car.RecoveryS = s;
        car.Recovery = null;
        car.RecoveryDistance = 0f;
        car.RecoverySpeed = 0f;
        car.RecoveryBlockedSeconds = 0f;
    }

    private void AbortRecovery(CarState car, int id, string reason) {
        RecoveryBlockedAborts++;
        GD.Print($"TrafficDirector: recovery aborted id={id} attempt={car.RecoverAttempts} reason={reason}");
        car.Recovery = null;
        car.RecoveryDistance = 0f;
        car.RecoverySpeed = 0f;
        car.RecoveryBlockedSeconds = 0f;
        // 壳仍是物理接管状态：保持残骸，等下一次尝试或最终回收。
    }

    private void FailRecoveryAttempt(CarState car, int id, string reason) {
        RecoveryPlanFailures++;
        car.RecoverAttempts++;
        if (car.RecoverAttempts <= 3 || car.RecoverAttempts % 10 == 0) {
            GD.Print($"TrafficDirector: recovery check failed id={id} attempts={car.RecoverAttempts} reason={reason}");
        }
    }

    private static float HeadingFromForward(Vector3 forward) {
        if (forward.LengthSquared() < 1e-6f) {
            return 0f;
        }
        return Mathf.Atan2(forward.X, forward.Z);
    }

    /// <summary>
    /// 建壳三步（p0-collision task-13 API）：位姿解算（多点地面探测）→ 碰撞体不重叠检查 → 建壳。
    /// 失败只记计数并跳过本 tick（下一 tick 车已驶离，位姿会变），绝不带着穿透/悬空建壳。
    /// </summary>
    private void AcquireShell(CarState car, in PoseSnapshot pose) {
        if (_bridge is null) {
            return;
        }
        TrafficModelInfo asset = car.Asset;
        Vector3 position = new(pose.Position.x, pose.Position.y, pose.Position.z);
        Vector3 forward = new(pose.Forward.x, pose.Forward.y, pose.Forward.z);
        Vector3 up = new(pose.Up.x, pose.Up.y, pose.Up.z);
        var desired = new TrafficPoseSnapshot(position, RotationFrom(forward, up).GetRotationQuaternion(),
            forward * pose.Speed, Vector3.Zero);
        TrafficPoseSnapshot resolved = desired;
        if (!_bridge.TryResolveSpawnPose(asset, desired, out resolved, out string resolveReason)) {
            ShellResolveFailures++;
            if (ShellResolveFailures == 1 || ShellResolveFailures % 120 == 0) {
                GD.Print($"TrafficDirector: shell spawn pose unresolved id={pose.Id} {asset.VehicleName} " +
                         $"reason={resolveReason} failures={ShellResolveFailures} " +
                         $"requested=({position.X:F1},{position.Y:F2},{position.Z:F1})");
            }
            resolved = desired;
        } else {
            ShellResolveCount++;
            if (ShellResolveCount == 1) {
                GD.Print($"TrafficDirector: first shell spawn pose resolved id={pose.Id} {asset.VehicleName} " +
                         $"resolved=({resolved.Position.X:F2},{resolved.Position.Y:F3},{resolved.Position.Z:F2})");
            }
        }
        if (!_bridge.IsSpawnPoseClear(asset, resolved, out string clearReason)) {
            ShellUnclearRejects++;
            if (ShellUnclearRejects == 1 || ShellUnclearRejects % 120 == 0) {
                GD.Print($"TrafficDirector: shell spawn pose not clear id={pose.Id} {asset.VehicleName} " +
                         $"reason={clearReason} rejects={ShellUnclearRejects}");
            }
            return;
        }
        car.ShellGeneration++;
        if (_bridge.SpawnShell(pose.Id, car.ShellGeneration, asset, resolved) is not null) {
            car.HasShell = true;
            ShellSpawnTotal++;
        }
    }

    private void ReleaseShell(CarState car) {
        if (_bridge is null || !car.HasShell) {
            return;
        }
        if (_bridge.DespawnShell(car.Id.Id)) {
            ShellDespawnTotal++;
        }
        car.HasShell = false;
    }

    private void OnShellLatched(TrafficIncidentRequest incident) {
        if (!_cars.TryGetValue(incident.Id, out CarState? car) || car.Released) {
            return;
        }
        if (car.ShellGeneration != incident.Generation) {
            return;
        }
        if (car.Incident) {
            return;
        }
        car.Incident = true;
        TakeoverTotal++;
        AcquireIncidentLease(car, incident.Position);
        _pendingIncidents.Add(new IncidentRequest {
            Id = car.Id,
            ImpactSpeed = incident.LinearVelocity.Length(),
        });
        GD.Print($"TrafficDirector: takeover id={incident.Id} {incident.VehicleName} " +
                 $"frame={incident.Frame} contacts={incident.ContactCount} impulse={incident.Impulse.Length():F1} " +
                 $"speed={incident.LinearVelocity.Length():F2}");
    }

    private void RequestRecycle(int serialId, bool chunkUnload) {
        if (!_cars.TryGetValue(serialId, out CarState? car) || car.Released) {
            return;
        }
        if (chunkUnload) {
            ChunkUnloadRecycles++;
        }
        car.Released = true;
        _despawnQueue.Add(car.Id);
        // 立即释放壳/视觉/区块租约，避免等一个 tick；核的 Retired 事件再兜底一次（幂等）。
        // 事故车的租约必须在这里释放，否则车辆回收后区块会被永久保留（遇到过 early-return 泄漏）。
        ReleaseIncidentLease(car);
        ReleaseShell(car);
        _renderPool?.Release(serialId);
        if (car.Lane >= 0 && LaneOccupants.TryGetValue(car.Lane, out int laneOwner) && laneOwner == car.Id.Id) {
            LaneOccupants.Remove(car.Lane);
        }
        _cars.Remove(serialId);
    }

    private void ReleaseCar(TrafficId id) {
        if (_cars.TryGetValue(id.Id, out CarState? car) && car.Id.Equals(id)) {
            ReleaseIncidentLease(car);
            ReleaseShell(car);
            _renderPool?.Release(id.Id);
            _cars.Remove(id.Id);
            if (car.Lane >= 0 && LaneOccupants.TryGetValue(car.Lane, out int owner) && owner == id.Id) {
                LaneOccupants.Remove(car.Lane);
            }
        }
        RetiredTotal++;
        DespawnRequests = Math.Max(DespawnRequests, 0);
    }

    /// <summary>
    /// OBB 间距检查：候选点与任意已有车的纵向间距 &lt;6.5 m 且横向间距 &lt;2.4 m 视为冲突。
    /// 真实图高密度下如果出生点贴到邻车，Jolt 第一帧就会把两个运动学壳判成接触 → 误锁存。
    /// </summary>
    private bool IsSpawnSpacingClear(Vector3 point, int lane, Vec3 laneFrameForward) {
        Vector3 forward = new(laneFrameForward.x, laneFrameForward.y, laneFrameForward.z);
        if (forward.LengthSquared() < 1e-6f) {
            return true;
        }
        forward = forward.Normalized();
        return IsSpacingClearAgainstCars(point, forward, -1);
    }

    /// <summary>给定中心点与朝向，检查与"已有车"（可排除指定 serial）的 OBB 间距是否满足最小值。</summary>
    private bool IsSpacingClearAgainstCars(Vector3 point, Vector3 forward, int excludeSerial) {
        TrafficWorld world = _world;
        if (world is null) {
            return true;
        }
        foreach (KeyValuePair<int, CarState> pair in _cars) {
            if (pair.Key == excludeSerial || pair.Value.Released) {
                continue;
            }
            if (!world.TryGetPose(pair.Value.Id, out PoseSnapshot pose)) {
                continue;
            }
            var other = new Vector3(pose.Position.x, pose.Position.y, pose.Position.z);
            Vector3 delta = other - point;
            float along = delta.Dot(forward);
            float lateral = (delta - forward * along).Length();
            if (Mathf.Abs(along) < MinSpawnLongitudinalGap && lateral < MinSpawnLateralGap) {
                return false;
            }
        }
        return true;
    }

    /// <summary>事故车持有的区块保留租约：让物理壳所在区块在流式加载中不被卸载。</summary>
    private void AcquireIncidentLease(CarState car, Vector3 position) {
        if (_chunks is null || car.Lease is not null) {
            return;
        }
        const float half = 16f;
        var bounds = new Aabb(
            position - new Vector3(half, half, half),
            new Vector3(half * 2f, half * 2f, half * 2f));
        try {
            car.Lease = _chunks.AcquirePhysicsRegion($"traffic:incident:{car.Id.Id}", bounds);
            IncidentLeasesAcquired++;
        } catch (Exception e) {
            GD.PushWarning($"TrafficDirector: incident lease for #{car.Id.Id} failed: {e.Message}");
        }
    }

    private void ReleaseIncidentLease(CarState car) {
        if (car.Lease is null) {
            return;
        }
        car.Lease.Dispose();
        car.Lease = null;
        IncidentLeasesReleased++;
    }

    // ------------------------------------------------------------------ spawning

    private void TrySpawn(Vector3 player, float dt) {
        if (!SpawnEnabled || _world is null || _spawnLanes.Length == 0) {
            return;
        }
        int budget = Math.Max(1, SpawnsPerTick);
        int live = _world.VehicleCount;
        // 生成带：玩家在路网上用配置的 [SpawnMin,SpawnMax]；玩家离开车道图覆盖范围时
        // 放宽到 OffGraphSpawnBandRadius，否则锚点周围的那几条短车道很快被占满 → 车流清零。
        _bandMin = Mathf.Max(20f, SpawnMinDistance);
        _bandMax = Mathf.Max(_bandMin + 20f, SpawnMaxDistance);
        if (!_playerOnRoadThisTick) {
            _bandMax = Mathf.Max(_bandMax, OffGraphSpawnBandRadius);
        }
        while (budget-- > 0 && live < MaxVehicles) {
            if (!TryPickSpawnPose(player, out int lane, out float s, out Vector3 point)) {
                SpawnPickFails++;
                if (SpawnPickFails % 240 == 1 && _laneGraph is not null) {
                    int nearest = _laneGraph.FindNearestLane(new Vec3(player.X, player.Y, player.Z), 4000f);
                    GD.Print($"TrafficDirector: spawn pick stuck player=({player.X:F1},{player.Y:F1}," +
                             $"{player.Z:F1}) nearestLaneId={nearest} live={live} max={MaxVehicles}");
                }
                continue;
            }
            // 每 lane 最多生成 1 辆（后车驶入不算），避免同一车道叠点。
            if (LaneOccupants.ContainsKey(lane)) {
                SpawnRejectsLaneOccupied++;
                continue;
            }
            if (_chunks is not null) {
                var bounds = new Aabb(point - new Vector3(4f, 3f, 8f), new Vector3(8f, 6f, 16f));
                if (!_chunks.IsCollisionReady(bounds)) {
                    SpawnRejectsChunk++;
                    continue;
                }
            }
            TrafficModelInfo asset = _assets[_random.Next(_assets.Count)];
            float speedLimit = _world.Lanes.LaneSpeedLimit[lane];
            float speed = Mathf.Min(Mathf.Max(2f, asset.Speed), speedLimit) * 0.9f;
            float length = Mathf.Max(2.5f, asset.BodySize.Z);
            float width = Mathf.Max(1.2f, asset.BodySize.X);
            float height = Mathf.Max(0.9f, asset.BodySize.Y);
            // OBB 间距：与已有车的纵向 <6.5 m 且横向 <2.4 m 视为冲突，换点重试（否则出生即判事故）。
            if (!IsSpawnSpacingClear(point, lane, _world.Lanes.TryGetFrame(lane, s, out Vec3 spawnFrame, out _) ? spawnFrame : default)) {
                SpawnRejectsSpacing++;
                continue;
            }
            var request = SpawnRequest.Create(lane, s, speed);
            request.Length = length;
            request.Width = width;
            request.Height = height;
            request.AllowVisible = false;
            request.DesiredSpeedFactor = 1f;
            int serial = _world.Spawn(request);
            if (serial < 0) {
                if (serial == -4) {
                    SpawnRejectsVisible++;
                } else if (serial == -3) {
                    SpawnRejectsNoSpace++;
                }
                continue;
            }
            if (!_world.TryGetId(serial, out TrafficId id)) {
                continue;
            }
            if (!_world.TryGetPose(id, out PoseSnapshot pose)) {
                continue;
            }
            var car = new CarState { Id = id, Asset = asset, Lane = lane };
            _cars[serial] = car;
            LaneOccupants[lane] = serial;
            SpawnedTotal++;
            live++;
            Vector3 position = new(pose.Position.x, pose.Position.y, pose.Position.z);
            Vector3 forward = new(pose.Forward.x, pose.Forward.y, pose.Forward.z);
            Vector3 up = new(pose.Up.x, pose.Up.y, pose.Up.z);
            _renderPool?.Acquire(serial, asset, new Transform3D(RotationFrom(forward, up), position));
        }
    }

    /// <summary>
    /// 从玩家所在车道沿后继链向前走（最多 8 段 / 覆盖数百米），在 [SpawnMin,SpawnMax] 环带里取点。
    /// 玩家始终在一条可行驶路上，因此这条链一定存在，生成点也一定落在玩家要开的路上；
    /// 相比"环带随机探点 + 最近车道 35 m"的写法，在桥梁/高架/稀疏路网不会因四周无路而完全饿死。
    /// </summary>
    private bool TryPickLaneAheadOfPlayer(Vector3 player, float min, float max, out int lane, out float s, out Vector3 point) {
        lane = -1;
        s = 0f;
        point = default;
        var playerVec = new Vec3(player.X, player.Y, player.Z);
        int current = _laneGraph is null ? -1 : _laneGraph.FindNearestLane(playerVec, 60f);
        if (current < 0) {
            SpawnPickNoLane++;
            return false;
        }
        LaneTable lanes = _world!.Lanes;
        float targetRadius = (min + max) * 0.5f;
        for (int depth = 0; depth < 8 && current >= 0; depth++) {
            if (IsSpawnLane(current)
                && TryPickLanePointInBand(current, player, targetRadius, out float candidateS, out Vector3 candidatePoint)
                && TryAcceptSpawnCandidate(current, candidateS, candidatePoint)) {
                lane = current;
                s = candidateS;
                point = candidatePoint;
                return true;
            }
            int succCount = lanes.SuccCount[current];
            if (succCount <= 0) {
                break;
            }
            current = lanes.Succ(current, _random.Next(succCount));
        }
        return false;
    }

    /// <summary>
    /// 候选点验收：每 lane 最多 1 辆 + 与已有车的纵向 ≥6.5 m / 横向 ≥2.4 m。
    /// 放在拾取循环内部，被拒后才继续找下一个候选（否则同一 lane/同一点会被反复拾取，
    /// 生成预算全花在"被占"上，车流永远铺不满）。
    /// </summary>
    private bool TryAcceptSpawnCandidate(int lane, float s, Vector3 point) {
        if (LaneOccupants.ContainsKey(lane)) {
            SpawnRejectsLaneOccupied++;
            return false;
        }
        Vec3 forward = default;
        if (_world!.Lanes.TryGetFrame(lane, s, out Vec3 frame, out _)) {
            forward = frame;
        }
        if (!IsSpawnSpacingClear(point, lane, forward)) {
            SpawnRejectsSpacing++;
            return false;
        }
        if (CellLimit > 0 && CellSizeMeters > 1f && CountCarsInCell(point) >= CellLimit) {
            SpawnRejectsCellLimit++;
            return false;
        }
        return true;
    }

    /// <summary>落在同一 <see cref="CellSizeMeters"/> 网格里的存活车数（密度上限用；活动车上限 500 内直遍历即可）。</summary>
    private int CountCarsInCell(Vector3 point) {
        int cx = Mathf.FloorToInt(point.X / CellSizeMeters);
        int cz = Mathf.FloorToInt(point.Z / CellSizeMeters);
        int count = 0;
        foreach (KeyValuePair<int, CarState> pair in _cars) {
            if (pair.Value.Released || !_world!.TryGetPose(pair.Value.Id, out PoseSnapshot pose)) {
                continue;
            }
            if (Mathf.FloorToInt(pose.Position.x / CellSizeMeters) == cx
                && Mathf.FloorToInt(pose.Position.z / CellSizeMeters) == cz) {
                count++;
            }
        }
        return count;
    }

    private bool TryPickSpawnPose(Vector3 player, out int lane, out float s, out Vector3 point) {
        lane = -1;
        s = 0f;
        point = default;
        float min = _bandMin;
        float max = _bandMax;
        // 生成带以"玩家在路网上的最后位置"为准：玩家开出车道图覆盖范围时不至于把车流清空。
        Vector3 center = SpawnBandCenter(player);
        // 真实地图首选：沿玩家所在车道的后继链取点。环带探点在桥/高架/稀疏路网会大面积失败
        // （玩家四周 120–280 m 内只有脚下这一条路），回收后车流补不回来。
        if (_laneGraph is not null && TryPickLaneAheadOfPlayer(center, min, max, out lane, out s, out point)) {
            return true;
        }
        for (int attempt = 0; attempt < 24; attempt++) {
            int candidate;
            if (_laneGraph is not null) {
                // 真实地图：在玩家周围的环带里随机采点，用车道空间索引找最近车道，
                // 再在该车道的采样里挑"与玩家 XZ 距离落在生成带内"的点。
                // （直接沿整条车道随机取 s 会把点甩到几百米外，长车道上几乎必然被带外拒绝。）
                float angle = (float)(_random.NextDouble() * Math.PI * 2.0);
                float radius = min + (float)_random.NextDouble() * (max - min);
                var probe = new Vec3(center.X + Mathf.Cos(angle) * radius, center.Y,
                    center.Z + Mathf.Sin(angle) * radius);
                candidate = _laneGraph.FindNearestLane(probe, 35f);
                if (candidate < 0) {
                    SpawnPickNoLane++;
                    continue;
                }
                if (!IsSpawnLane(candidate)) {
                    SpawnPickLaneRejected++;
                    continue;
                }
                if (!TryPickLanePointInBand(candidate, center, radius, out s, out point)) {
                    SpawnPickBandFails++;
                    continue;
                }
                if (!TryAcceptSpawnCandidate(candidate, s, point)) {
                    continue;
                }
                lane = candidate;
                return true;
            }
            candidate = _spawnLanes[_random.Next(_spawnLanes.Length)];
            if (candidate < 0 || !IsSpawnLane(candidate)) {
                continue;
            }
            float laneLength = _world!.Lanes.LaneLength[candidate];
            float centre = 6f + (float)_random.NextDouble() * Mathf.Max(1f, laneLength - 12f);
            if (!_world.Lanes.TryGetFrame(candidate, centre, out Vec3 framePosition, out _)) {
                continue;
            }
            var world = new Vector3(framePosition.x, framePosition.y, framePosition.z);
            float distance = XzDistance(world, center);
            if (distance < min || distance > max) {
                continue;
            }
            if (!TryAcceptSpawnCandidate(candidate, centre, world)) {
                continue;
            }
            lane = candidate;
            s = centre;
            point = world;
            return true;
        }

        if (_laneGraph is not null) {
            // 回退：稀疏路网（或玩家离路较远）时，环带里的随机点常常离任何车道都 >35 m。
            // 直接随机抽可用车道，再在它的采样里找落在生成带内的点。
            for (int attempt = 0; attempt < 64; attempt++) {
                int candidate = _spawnLanes[_random.Next(_spawnLanes.Length)];
                if (!TryPickLanePointInBand(candidate, center, (min + max) * 0.5f, out s, out point)) {
                    continue;
                }
                if (!TryAcceptSpawnCandidate(candidate, s, point)) {
                    continue;
                }
                lane = candidate;
                return true;
            }
        }
        return false;
    }

    /// <summary>在指定车道的采样点里找与参考点 XZ 距离落在生成带 [<see cref="_bandMin"/>,<see cref="_bandMax"/>]
    /// 且最接近目标半径的点。</summary>
    private bool TryPickLanePointInBand(int lane, Vector3 player, float targetRadius, out float s, out Vector3 point) {
        s = 0f;
        point = default;
        LaneTable lanes = _world!.Lanes;
        int start = lanes.LaneSampleStart[lane];
        int count = lanes.LaneSampleCount[lane];
        float min = _bandMin;
        float max = _bandMax;
        float bestScore = float.MaxValue;
        bool found = false;
        for (int i = 0; i < count; i++) {
            int sample = start + i;
            Vec3 p = lanes.SamplePosition[sample];
            var world = new Vector3(p.x, p.y, p.z);
            float distance = XzDistance(world, player);
            if (distance < min || distance > max) {
                continue;
            }
            float score = Mathf.Abs(distance - targetRadius);
            if (score < bestScore) {
                bestScore = score;
                found = true;
                s = lanes.SampleS[sample];
                point = world;
            }
        }
        return found;
    }

    private bool IsSpawnLane(int lane) {
        if (lane < 0 || lane >= _world!.Lanes.LaneCount) {
            return false;
        }
        LaneTable lanes = _world!.Lanes;
        return lanes.LaneUsable[lane] && !lanes.LaneAiForbidden[lane]
               && lanes.LaneLength[lane] > 20f && lanes.LaneJunction[lane] < 0;
    }

    // ------------------------------------------------------------------ utilities

    /// <summary>
    /// 由核心前向/上向量构造 Godot 基：局部 **-Z** = 前进方向（与 SCS 模型 -Z 车头一致，故渲染池默认不额外旋转）。
    /// </summary>
    public static Basis BasisFrom(in PoseSnapshot pose) {
        Vector3 forward = new(pose.Forward.x, pose.Forward.y, pose.Forward.z);
        Vector3 up = new(pose.Up.x, pose.Up.y, pose.Up.z);
        return BasisFrom(forward, up);
    }

    public static Basis BasisFrom(Vector3 forward, Vector3 up) {
        Vector3 f = forward.Normalized();
        Vector3 u = up.Normalized();
        if (f.LengthSquared() < 0.5f) {
            f = Vector3.Forward;
        }
        if (u.LengthSquared() < 0.5f) {
            u = Vector3.Up;
        }
        return new Basis(f.Cross(u).Normalized(), u, -f);
    }

    private static Basis RotationFrom(Vector3 forward, Vector3 up) => BasisFrom(forward, up);

    /// <summary>四元数→基（Godot C# 没有 <c>Basis(Quaternion)</c> 构造，这里显式转）。</summary>
    public static Basis QuaternionToBasis(Quaternion q) {
        q = q.Normalized();
        float x = q.X;
        float y = q.Y;
        float z = q.Z;
        float w = q.W;
        float xx = x * x;
        float yy = y * y;
        float zz = z * z;
        float xy = x * y;
        float xz = x * z;
        float yz = y * z;
        float wx = w * x;
        float wy = w * y;
        float wz = w * z;
        var xAxis = new Vector3(1f - 2f * (yy + zz), 2f * (xy + wz), 2f * (xz - wy));
        var yAxis = new Vector3(2f * (xy - wz), 1f - 2f * (xx + zz), 2f * (yz + wx));
        var zAxis = new Vector3(2f * (xz + wy), 2f * (yz - wx), 1f - 2f * (xx + yy));
        return new Basis(xAxis, yAxis, zAxis);
    }

    public static float XzDistance(Vector3 a, Vector3 b) {
        float dx = a.X - b.X;
        float dz = a.Z - b.Z;
        return Mathf.Sqrt(dx * dx + dz * dz);
    }

    /// <summary>最近 <see cref="TrafficWorld.Tick"/> 的 p95（毫秒）。样本不足时返回最大值。</summary>
    public float GetTickP95Ms() {
        if (_tickMsCount == 0) {
            return 0f;
        }
        var copy = new float[_tickMsCount];
        Array.Copy(_tickMsRing, copy, _tickMsCount);
        Array.Sort(copy);
        int index = Mathf.Clamp(Mathf.CeilToInt(copy.Length * 0.95f) - 1, 0, copy.Length - 1);
        return copy[index];
    }

    public float GetTickMeanMs() {
        if (_tickMsCount == 0) {
            return 0f;
        }
        float sum = 0f;
        for (int i = 0; i < _tickMsCount; i++) {
            sum += _tickMsRing[i];
        }
        return sum / _tickMsCount;
    }

    /// <summary>清空所有车（测试收尾/场景切换）：请求核回收全部实体并释放壳与渲染节点。</summary>
    public void DespawnAllVehicles() {
        _carScratch.Clear();
        foreach (KeyValuePair<int, CarState> pair in _cars) {
            _carScratch.Add(pair.Key);
        }
        for (int i = 0; i < _carScratch.Count; i++) {
            RequestRecycle(_carScratch[i], chunkUnload: false);
        }
    }

    /// <summary>完全关闭：解绑事件、释放所有壳/渲染节点、置空核引用。</summary>
    public void Shutdown() {
        if (_shutdown) {
            return;
        }
        _shutdown = true;
        SetProcess(false);
        if (_chunks is not null && IsInstanceValid(_chunks)) {
            _chunks.ChunkBeforeUnload -= OnChunkBeforeUnload;
        }
        if (_bridge is not null) {
            _bridge.ShellLatched -= OnShellLatched;
            _bridge.DespawnAll();
        }
        _renderPool?.Clear();
        _cars.Clear();
        _despawnQueue.Clear();
        _pendingIncidents.Clear();
        _world = null;
    }

    public void FillLiveCarIds(List<int> destination) {
        destination.Clear();
        foreach (KeyValuePair<int, CarState> pair in _cars) {
            destination.Add(pair.Key);
        }
        destination.Sort();
    }

    public bool TryGetCarInfo(int serialId, out string vehicleName, out bool incident, out bool hasShell) {
        vehicleName = "";
        incident = false;
        hasShell = false;
        if (!_cars.TryGetValue(serialId, out CarState? car)) {
            return false;
        }
        vehicleName = car.Asset.VehicleName;
        incident = car.Incident;
        hasShell = car.HasShell;
        return true;
    }

    /// <summary>当前视觉位姿（诊断/事故测试定位用）。</summary>
    public bool TryGetCarPose(int serialId, out Vector3 position, out Vector3 forward) {
        position = Vector3.Zero;
        forward = Vector3.Forward;
        if (_renderPool is null || !_cars.ContainsKey(serialId)) {
            return false;
        }
        if (_renderPool.GetVisualTransform(serialId) is not { } transform) {
            return false;
        }
        position = transform.Origin;
        forward = -transform.Basis.Z;
        return true;
    }

    /// <summary>车道语义的位姿（核心仿真侧）：位置 / 前向 / 上向 / 所在 lane（用于 yaw 硬断言）。</summary>
    public bool TryGetCarLanePose(int serialId, out Vector3 position, out Vector3 forward, out Vector3 up,
        out int laneId, out float speed) {
        position = Vector3.Zero;
        forward = Vector3.Forward;
        up = Vector3.Up;
        laneId = -1;
        speed = 0f;
        if (_world is null || !_cars.TryGetValue(serialId, out CarState? car)) {
            return false;
        }
        if (!_world.TryGetPose(car.Id, out PoseSnapshot pose)) {
            return false;
        }
        position = new Vector3(pose.Position.x, pose.Position.y, pose.Position.z);
        forward = new Vector3(pose.Forward.x, pose.Forward.y, pose.Forward.z);
        up = new Vector3(pose.Up.x, pose.Up.y, pose.Up.z);
        laneId = pose.LaneId;
        speed = pose.Speed;
        return true;
    }

    /// <summary>渲染节点（根 + 车体）基，用于把"实际画出来的车头朝向"与 lane 前向对比。</summary>
    public bool TryGetCarVisualBases(int serialId, out Basis rootBasis, out Basis bodyBasis) {
        rootBasis = Basis.Identity;
        bodyBasis = Basis.Identity;
        return _renderPool is not null && _cars.ContainsKey(serialId)
            && _renderPool.TryGetVisualBases(serialId, out rootBasis, out bodyBasis);
    }

    public int IncidentCarCount {
        get {
            int count = 0;
            foreach (KeyValuePair<int, CarState> pair in _cars) {
                if (pair.Value.Incident) {
                    count++;
                }
            }
            return count;
        }
    }

    public string Describe() {
        string pool = _renderPool?.Describe() ?? "renderPool=none";
        string bridge = _bridge is null
            ? "bridge=none"
            : $"bridge(spawned={_bridge.SpawnedShellCount} live={_bridge.LiveRigidBodyCount} " +
              $"cmd={_bridge.AcceptedCommandCount}/{_bridge.RejectedOwnedCommandCount} " +
              $"takeovers={_bridge.IncidentCount})";
        return $"director vehicles={VehicleCount} active={ActiveVehicleCount} incidents={IncidentCarCount} " +
               $"spawned={SpawnedTotal} retired={RetiredTotal} takeovers={TakeoverTotal} " +
               $"spawnRejects(noSpace={SpawnRejectsNoSpace} visible={SpawnRejectsVisible} " +
               $"chunk={SpawnRejectsChunk} pick={SpawnPickFails} laneOccupied={SpawnRejectsLaneOccupied} " +
               $"spacing={SpawnRejectsSpacing} cellLimit={SpawnRejectsCellLimit} " +
               $"pickDetail(noLane={SpawnPickNoLane} laneRej={SpawnPickLaneRejected} band={SpawnPickBandFails})) " +
               $"lanes(component={SpawnLaneComponentSize}/{SpawnLaneComponentCount} occupants={LaneOccupantCount} " +
               $"overlapSkips={OverlapCommandSkips} offGraphTicks={PlayerOffGraphTicks}) " +
               $"greenDenials(conflict={_world!.LastStats.JunctionGreenConflictDenials} " +
               $"busy={_world.LastStats.JunctionGreenBusyDenials} exit={_world.LastStats.JunctionGreenExitDenials} " +
               $"unknown={_world.LastStats.JunctionGreenUnknownOccupantDenials} " +
               $"denials={_world.LastStats.JunctionDenials}) " +
               $"incidentLeases(acquired={IncidentLeasesAcquired} released={IncidentLeasesReleased} " +
               $"active={ActiveIncidentLeaseCount} retainedChunks={(_chunks is null ? "none" : _chunks.RetainedChunkCount)}) " +
               $"shellSpawn(resolve={ShellResolveCount} resolveFail={ShellResolveFailures} " +
               $"unclear={ShellUnclearRejects} ok={ShellSpawnTotal}) " +
               $"ticks={TickCount} tickMs(mean/p95/last)={GetTickMeanMs():F3}/{GetTickP95Ms():F3}/{LastTickMs:F3} " +
               $"{bridge} {pool}";
    }
}
