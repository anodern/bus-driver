using Godot;

namespace BusDriver.Traffic.Dev.P0;

/// <summary>
/// P0.0 探针刚体：一个最小 RigidBody3D，用来实测 Godot 4.8(beta1)/Jolt 的回调时序与
/// custom_integrator 语义。它同时记录：
///  - _PhysicsProcess 入口状态（由主线程回调，通常在物理步之前）
///  - _IntegrateForces 入口状态（安全状态回调，可读接触/冲量并写速度）
///  - body_entered 信号到达帧
///  - 可选的车道目标速度写入（PP 或 IF 两个位置，用于 A/B 对照）
///  - 接触/信号触发的"接管锁存"（latched 后不再写任何目标速度）
///
/// 本类是 P0 回归工具（保留在仓库里），生产桥接不得直接依赖它。
/// </summary>
public partial class P0ProbeBody : RigidBody3D
{
    public P0Timeline Timeline = null!;
    public int Run;
    public string Tag = "body";

    // ---- 目标驱动（车道运动学的替身）----
    public bool LaneDrive;
    public bool WriteInPhysicsProcess;
    public bool WriteInIntegrateForces;
    public Vector3 TargetLinearVelocity;
    public Vector3 TargetAngularVelocity;

    // ---- 锁存（碰撞接管）----
    public bool LatchOnContact;      // 在 _IntegrateForces 里看到 contacts>0 就锁存
    public bool LatchOnSignal;       // 只用 body_entered 信号锁存（最差情形对照）
    public bool Latched { get; private set; }
    public int LatchFrame = -1;
    public string LatchReason = "";

    // ---- 观测 ----
    public int FirstSignalFrame = -1;
    public string FirstSignalNote = "";
    public int ContactCallbacks;        // 见到 contacts>0 的回调次数（PP+IF 合计）
    public int WritesAfterContact;      // 已经看到接触后仍然写目标速度的次数（覆盖证据）
    public bool SawContactInPhysicsProcess;
    public bool SawContactInIntegrateForces;

    public override void _Ready()
    {
        ContactMonitor = true;
        MaxContactsReported = 8;
        BodyEntered += OnBodyEntered;
    }

    private void OnBodyEntered(Node body)
    {
        if (Timeline == null) return;
        string other = body is Node3D n3 ? n3.Name : body.Name;
        if (FirstSignalFrame < 0)
        {
            FirstSignalFrame = (int)Engine.GetPhysicsFrames();
            FirstSignalNote = other;
            Timeline.Add(Run, Tag, "SIG", LinearVelocity, GlobalPosition, GetContactCount(),
                default, Latched, $"body_entered:{other}");
        }

        if (LatchOnSignal && !Latched)
        {
            Latch("signal", LinearVelocity, GlobalPosition, GetContactCount());
        }
    }

    public override void _PhysicsProcess(double delta)
    {
        if (Timeline == null) return;

        int contacts = GetContactCount();
        if (contacts > 0)
        {
            ContactCallbacks++;
            SawContactInPhysicsProcess = true;
        }

        Timeline.Add(Run, Tag, "PP", LinearVelocity, GlobalPosition, contacts, default, Latched, "");
        if (!LaneDrive || Latched) return;

        if (LatchOnContact && contacts > 0)
        {
            Latch("pp_contact", LinearVelocity, GlobalPosition, contacts);
            return;
        }

        if (!WriteInPhysicsProcess) return;
        if (contacts > 0)
        {
            // 接触已经存在却仍然写车道目标：这是"覆盖首次冲量"的典型坏路径，记下来。
            WritesAfterContact++;
            Timeline.Add(Run, Tag, "PPW", LinearVelocity, GlobalPosition, contacts, default, Latched,
                "overwrite_after_contact");
        }

        LinearVelocity = TargetLinearVelocity;
        AngularVelocity = TargetAngularVelocity;
        Timeline.Add(Run, Tag, "PPW", LinearVelocity, GlobalPosition, contacts, default, Latched, "after_write");
    }

    public override void _IntegrateForces(PhysicsDirectBodyState3D state)
    {
        if (Timeline == null) return;

        int contacts = state.GetContactCount();
        Vector3 impulse = Vector3.Zero;
        for (int i = 0; i < contacts; i++)
        {
            impulse += state.GetContactImpulse(i);
        }

        if (contacts > 0)
        {
            ContactCallbacks++;
            SawContactInIntegrateForces = true;
        }

        Vector3 entryVelocity = state.LinearVelocity;
        Vector3 entryPosition = state.Transform.Origin;

        if (!LaneDrive || Latched)
        {
            Timeline.Add(Run, Tag, "IF", entryVelocity, entryPosition, contacts, impulse, Latched,
                Latched ? "latched_skip_write" : "no_lane_drive");
            return;
        }

        if (LatchOnContact && contacts > 0)
        {
            // 关键：先读接触（以及冲量），再决定锁存，锁存后本帧绝不写目标速度。
            // 若 Jolt 的接触信息在本回调已经可见，则首次冲量不会被我们覆盖。
            Timeline.Add(Run, Tag, "IF", entryVelocity, entryPosition, contacts, impulse, Latched,
                "latch_on_contact");
            Latch("if_contact", entryVelocity, entryPosition, contacts);
            return;
        }

        Timeline.Add(Run, Tag, "IF", entryVelocity, entryPosition, contacts, impulse, Latched, "write");
        if (contacts > 0) WritesAfterContact++;
        state.LinearVelocity = TargetLinearVelocity;
        state.AngularVelocity = TargetAngularVelocity;
        Timeline.Add(Run, Tag, "IFW", state.LinearVelocity, state.Transform.Origin, contacts, impulse, Latched,
            "after_write");
    }

    private void Latch(string reason, Vector3 velocity, Vector3 position, int contacts)
    {
        if (Latched) return;
        Latched = true;
        LatchFrame = (int)Engine.GetPhysicsFrames();
        LatchReason = reason;
        Timeline?.Add(Run, Tag, "LATCH", velocity, position, contacts, default, true, reason);
    }
}
