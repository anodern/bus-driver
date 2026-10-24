using System;
using System.Collections.Generic;
using BusDriver.World;
using Godot;

namespace BusDriver.Traffic;

/// <summary>壳的生命周期阶段。</summary>
public enum TrafficShellPhase {
    /// <summary>车道运动学：由外部目标快照驱动，<c>CustomIntegrator=true</c>（无重力/阻尼）。</summary>
    Kinematic = 0,
    /// <summary>碰撞后动力学：Jolt 全权接管（<c>CustomIntegrator=false</c>, gravity=1）。永久状态。</summary>
    PhysicsOwned = 1,
    /// <summary>已回收（节点已 QueueFree，仅作为查询结果存在）。</summary>
    Recycled = 2,
}

/// <summary>逐 tick 下发给壳的目标位姿快照（车道运动学阶段使用，物理接管后失效）。</summary>
public readonly record struct TrafficPoseSnapshot(
    Vector3 Position,
    Quaternion Rotation,
    Vector3 LinearVelocity,
    Vector3 AngularVelocity) {
    public Transform3D ToTransform() => new(new Basis(Rotation), Position);

    public static TrafficPoseSnapshot FromTransform(Transform3D transform, Vector3 linearVelocity = default,
                                                   Vector3 angularVelocity = default) => new(
        transform.Origin, transform.Basis.GetRotationQuaternion(), linearVelocity, angularVelocity);
}

/// <summary>锁存事件载荷：壳接触后进入物理接管，Director 用它把 AI 从"车道模拟"迁到"事故处理"。</summary>
public readonly record struct TrafficIncidentRequest(
    int Id,
    int Generation,
    string VehicleName,
    int Frame,
    int ContactCount,
    Vector3 Impulse,
    Vector3 Position,
    Vector3 LinearVelocity,
    Vector3 AngularVelocity);

/// <summary>只读壳状态快照（渲染池 / 诊断 / 测试读，不做分配）。</summary>
public readonly record struct TrafficShellState(
    int Id,
    int Generation,
    TrafficShellPhase Phase,
    string VehicleName,
    float MassKg,
    Vector3 Position,
    Quaternion Rotation,
    Vector3 LinearVelocity,
    Vector3 AngularVelocity,
    int ContactFrames,
    int LatchFrame,
    int WritesAfterLatch);

/// <summary>
/// 生产级 AI 交通物理桥接（task-7）。
///
/// <para><b>职责边界</b>：本类只管理"每辆被接管 AI 车 = 一个 <see cref="TrafficPhysicsShell"/> 刚体"，
/// 不关心车道图、不持有 Director 状态、不渲染。Director（task-6）通过本类 API 创建/驱动/回收壳，
/// 并消费 <see cref="ShellLatched"/> 事件。</para>
///
/// <para><b>线程归属</b>：全部 API 与事件都在主线程（Godot 场景树 / 物理步）调用。
/// <see cref="ShellLatched"/> 在 <see cref="_PhysicsProcess"/> 里派发，位于同一物理帧
/// <c>_IntegrateForces</c> 之后；因此 Director 可在帧内同步处理，也可排队到下一 tick。</para>
///
/// <para><b>生命周期</b>：SpawnShell → （每 tick）TryApplyPoseCommand → ShellLatched（锁存，此后命令被拒）
/// → DespawnShell（可选回收，重建时 Generation+1）。</para>
/// </summary>
public sealed partial class TrafficPhysicsBridge : Node3D {
    /// <summary>每个壳上报的最大接触数（P0 实测正撞 4 点、初始重叠 4 点足够）。</summary>
    public const int MaxContactsReported = 8;

    /// <summary>
    /// 车道运动学阶段**不**用于接管判定的接触层（地面）：AI 车壳正常贴着路面，
    /// 若地面接触也算接管，壳出生即被误锁存。只有与 Traffic/Vehicle（或未知层）的接触才锁存。
    /// </summary>
    public const uint KinematicGroundContactLayers = WorldPhysicsLayers.Road | WorldPhysicsLayers.Terrain;

    /// <summary>均质盒惯量（kg·m²）。Godot/Jolt 在未显式设置时也会算，这里显式设置保证与 <paramref name="massKg"/> 一致。</summary>
    public static Vector3 BoxInertia(float massKg, Vector3 size) {
        float x = size.X;
        float y = size.Y;
        float z = size.Z;
        return new Vector3(
            massKg / 12f * (y * y + z * z),
            massKg / 12f * (x * x + z * z),
            massKg / 12f * (x * x + y * y));
    }

    /// <summary>壳锁存后派发（主线程，同一物理帧内，_IntegrateForces 之后）。</summary>
    public event Action<TrafficIncidentRequest>? ShellLatched;

    /// <summary>仅测试用：把壳质量替换为 <see cref="DiagnosticInfiniteMassKg"/> 以复现"无限质量墙"错误行为。默认关闭。</summary>
    public bool DiagnosticInfiniteMass { get; set; }

    /// <summary>仅测试用 + <see cref="DiagnosticInfiniteMass"/> 时生效，默认 1e6 kg。</summary>
    public float DiagnosticInfiniteMassKg { get; set; } = 1_000_000f;

    /// <summary>壳节点挂载的父节点；为空时自动在第一个壳创建时建立 <c>Shells</c> 子节点。</summary>
    public Node3D? ShellContainer { get; set; }

    public int SpawnedShellCount { get; private set; }
    public int RecycledShellCount { get; private set; }
    public int ActiveShellCount => _shells.Count;
    public int AcceptedCommandCount { get; private set; }
    public int RejectedStaleGenerationCount { get; private set; }
    public int RejectedOwnedCommandCount { get; private set; }
    public int MissingShellCommandCount { get; private set; }
    public int IncidentCount { get; private set; }
    public int PendingIncidentCount => _pendingIncidents.Count;

    /// <summary>当前存活壳的 ID（升序，主线程快照）。</summary>
    public IReadOnlyList<int> ShellIds => _shellIds;

    private readonly Dictionary<int, TrafficPhysicsShell> _shells = new();
    private readonly List<int> _shellIds = new();
    private readonly Queue<TrafficIncidentRequest> _pendingIncidents = new();
    private Node3D? _defaultContainer;

    // ------------------------------------------------------------------ lifecycle

    public override void _Ready() {
        EnsureContainer();
        SetPhysicsProcess(true);
    }

    private Node3D EnsureContainer() {
        if (ShellContainer != null && IsInstanceValid(ShellContainer)) {
            return ShellContainer;
        }
        if (_defaultContainer != null && IsInstanceValid(_defaultContainer)) {
            return _defaultContainer;
        }
        _defaultContainer = new Node3D { Name = "Shells" };
        AddChild(_defaultContainer);
        ShellContainer = _defaultContainer;   // 回写属性，外部（测试/场景）可观察容器
        return _defaultContainer;
    }

    // ------------------------------------------------------------------ spawn / recycle

    /// <summary>
    /// 为一辆 AI 车创建有限质量碰撞壳。<paramref name="id"/> 已存在时返回 null（必须显式 Despawn 再重建）。
    /// </summary>
    /// <param name="id">业务 ID（Director 的实体 ID）。</param>
    /// <param name="generation">代次；重建时递增，旧代次命令全部失效。</param>
    /// <param name="info">资产库的车辆信息（壳尺寸/中心/质量/惯量来源）。</param>
    /// <param name="initialPose">初始位姿+速度（车道运动学阶段起点）。</param>
    public TrafficPhysicsShell? SpawnShell(int id, int generation, TrafficModelInfo info,
                                           in TrafficPoseSnapshot initialPose) {
        if (_shells.ContainsKey(id)) {
            GD.PushError($"TrafficPhysicsBridge.SpawnShell: shell#{id} already exists; despawn first");
            return null;
        }
        if (info == null) {
            GD.PushError("TrafficPhysicsBridge.SpawnShell: null TrafficModelInfo");
            return null;
        }
        if (!info.HasCollisionShell) {
            GD.PushWarning($"TrafficPhysicsBridge.SpawnShell: {info.VehicleName} has no collision shell; " +
                           $"using BodySize as fallback");
        }

        Vector3 size = info.CollisionShellSize;
        if (size.X <= 0.05f || size.Y <= 0.05f || size.Z <= 0.05f) {
            size = info.BodySize;
        }
        if (size.X <= 0.05f || size.Y <= 0.05f || size.Z <= 0.05f) {
            size = new Vector3(1.9f, 1.4f, 4.6f);
        }
        Vector3 center = info.HasCollisionShell ? info.CollisionShellCenter : Vector3.Zero;
        float massKg = DiagnosticInfiniteMass
            ? Mathf.Max(1f, DiagnosticInfiniteMassKg)
            : Mathf.Max(1f, info.CollisionShellMassKg > 0f ? info.CollisionShellMassKg : info.MassKg);

        var shell = new TrafficPhysicsShell();
        // 必须先入树再 Configure：Node3D.GlobalPosition/GlobalBasis 在未入树时会报
        // "Condition !is_inside_tree() is true" 并被忽略（初版 T8 五个壳全部堆在原点就是这个 bug）。
        EnsureContainer().AddChild(shell);
        shell.Configure(this, id, generation, info.VehicleName, massKg, size, center, initialPose);

        _shells[id] = shell;
        _shellIds.Add(id);
        _shellIds.Sort();
        SpawnedShellCount++;
        return shell;
    }

    /// <summary>回收壳（QueueFree，节点在本帧末释放）。必须在主线程非物理回调中调用。</summary>
    public bool DespawnShell(int id) {
        if (!_shells.TryGetValue(id, out TrafficPhysicsShell? shell)) {
            return false;
        }
        _shells.Remove(id);
        _shellIds.Remove(id);
        if (IsInstanceValid(shell)) {
            shell.QueueFree();
        }
        RecycledShellCount++;
        return true;
    }

    public void DespawnAll() {
        foreach (int id in _shellIds.ToArray()) {
            DespawnShell(id);
        }
    }

    // ------------------------------------------------------------------ commands

    /// <summary>
    /// 未锁存时下发给定的车道目标（位姿+速度）。返回 false = 命令被拒（壳不存在/代次过期/已物理接管），
    /// 此时调用方应停止驱动该车。旧 generation 的命令一律无效。
    /// </summary>
    public bool TryApplyPoseCommand(int id, int generation, in TrafficPoseSnapshot pose) {
        if (!_shells.TryGetValue(id, out TrafficPhysicsShell? shell) || !IsInstanceValid(shell)) {
            MissingShellCommandCount++;
            return false;
        }
        if (shell.Generation != generation) {
            RejectedStaleGenerationCount++;
            shell.NotifyRejected();
            return false;
        }
        if (shell.PhysicsOwned) {
            RejectedOwnedCommandCount++;
            shell.NotifyRejectedOwned();
            return false;
        }
        if (!shell.ApplyPoseCommand(generation, pose)) {
            RejectedOwnedCommandCount++;
            return false;
        }
        AcceptedCommandCount++;
        return true;
    }

    // ------------------------------------------------------------------ queries

    public TrafficPhysicsShell? GetShell(int id) => _shells.TryGetValue(id, out TrafficPhysicsShell? shell) ? shell : null;

    public TrafficShellPhase? GetPhase(int id) {
        if (!_shells.TryGetValue(id, out TrafficPhysicsShell? shell)) {
            return null;
        }
        return shell.PhysicsOwned ? TrafficShellPhase.PhysicsOwned : TrafficShellPhase.Kinematic;
    }

    public bool IsPhysicsOwned(int id) => _shells.TryGetValue(id, out TrafficPhysicsShell? shell) && shell.PhysicsOwned;

    /// <summary>读取壳当前物理状态（渲染池/诊断用）。</summary>
    public bool TryGetState(int id, out TrafficShellState state) {
        state = default;
        if (!_shells.TryGetValue(id, out TrafficPhysicsShell? shell) || !IsInstanceValid(shell)) {
            return false;
        }
        state = new TrafficShellState(
            shell.ShellId, shell.Generation,
            shell.PhysicsOwned ? TrafficShellPhase.PhysicsOwned : TrafficShellPhase.Kinematic,
            shell.VehicleName, shell.Mass,
            shell.GlobalPosition, shell.GlobalBasis.GetRotationQuaternion(),
            shell.LinearVelocity, shell.AngularVelocity,
            shell.ContactFrames, shell.LatchFrame, shell.WritesAfterLatch);
        return true;
    }

    /// <summary>壳的实际物理刚体（测试/诊断用；Director 一般只用 <see cref="TryGetState"/>）。</summary>
    public TrafficPhysicsShell? GetShellBody(int id) => GetShell(id);

    /// <summary>当前存活 RigidBody3D 数（含已被回收但尚未释放的节点；泄漏断言用）。</summary>
    public int LiveRigidBodyCount {
        get {
            int count = 0;
            foreach (TrafficPhysicsShell? shell in _shells.Values) {
                if (IsInstanceValid(shell)) {
                    count++;
                }
            }
            return count;
        }
    }

    // ------------------------------------------------------------------ incidents

    /// <summary>轮询式消费锁存事件（与 <see cref="ShellLatched"/> 事件等价，二选一）。</summary>
    public bool TryDequeueIncident(out TrafficIncidentRequest incident) => _pendingIncidents.TryDequeue(out incident);

    internal void OnShellLatched(TrafficPhysicsShell shell) {
        if (shell.PendingIncident is not { } incident) {
            return;
        }
        _pendingIncidents.Enqueue(incident);
        IncidentCount++;
    }

    internal void LogShellSignal(int shellId, Node body) {
        // 信号仅作诊断：P0 已证明"仅信号锁存"会损失首次冲量，生产路线禁止依赖它。
        if (OS.IsDebugBuild()) {
            GD.Print($"[TrafficPhysics] shell#{shellId} body_entered={body?.Name} " +
                     "(diagnostic only; latch is done in _IntegrateForces)");
        }
    }

    public override void _PhysicsProcess(double delta) {
        while (_pendingIncidents.Count > 0) {
            TrafficIncidentRequest incident = _pendingIncidents.Dequeue();
            ShellLatched?.Invoke(incident);
        }
    }
}
