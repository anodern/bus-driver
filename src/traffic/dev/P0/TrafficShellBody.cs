using System;
using Godot;

namespace BusDriver.Traffic.Dev.P0;

/// <summary>
/// P0 的"有限质量碰撞壳"原型（生产桥接的行为参照，不是生产代码）：
///
///  - 普通 <see cref="RigidBody3D"/>，有限 Mass/惯量、简化盒形、Freeze=false，
///    物理身份从头到尾不变（禁止碰撞后删旧建新）。
///  - 车道运动学阶段：CustomIntegrator=true（屏蔽重力/阻尼），每个物理步在
///    <c>_IntegrateForces</c>（安全状态回调）写目标线速度/角速度。
///  - 接管：在该回调里先读接触（GetContactCount/GetContactImpulse），只要出现接触就先
///    锁存（DynamicIncident），同一帧绝不写目标速度；锁存时仅把 CustomIntegrator 关掉并
///    恢复重力（同一 RigidBody3D、同一 CollisionShape3D），之后完全由 Jolt 动力学接管。
///  - 旧 epoch 的车道命令被拒绝；锁存后任何车道命令都被拒绝（P0 不做恢复，恢复是后续阶段）。
///  - 初始重叠诊断：出生后第一个物理步就出现接触时明确判定 InitialOverlapDetected，
///    打印穿透诊断，而不是静默穿透。
///
/// 回归日志：Timeline 非空时按 run 记录 PP / IF / IFW / LATCH / SIG 样本。
/// </summary>
public partial class TrafficShellBody : RigidBody3D
{
    public P0Timeline? Timeline;
    public int Run;
    public string Tag = "shell";

    /// <summary>车道命令 epoch；桥接层每次重建路线/接管状态时自增。</summary>
    public int Epoch = 1;

    public bool Latched { get; private set; }
    public int LatchFrame = -1;
    public string LatchReason = "";

    public int SpawnFrame = -1;
    public int FirstContactFrame = -1;
    public int FirstContactCount;
    public int ContactFrames { get; private set; }
    public bool InitialOverlapDetected { get; private set; }
    public string InitialOverlapDiagnostic { get; private set; } = "";

    public int AppliedCommands { get; private set; }
    public int RejectedStaleCommands { get; private set; }
    public int RejectedLatchedCommands { get; private set; }
    public bool WroteAfterLatch { get; private set; }
    public int WritesAfterContact { get; private set; }
    public Vector3 FirstContactImpulse;
    public float TotalImpulseMagnitudeSeen;

    private Vector3 _targetLinear;
    private Vector3 _targetAngular;
    private bool _hasCommand;

    public override void _Ready()
    {
        ContactMonitor = true;
        MaxContactsReported = 8;
        Freeze = false;
        CanSleep = false;
        ContinuousCd = true;
        CustomIntegrator = true;   // 车道运动学阶段
        GravityScale = 1f;         // custom integrator 开启时被忽略；接管后生效
        LinearDamp = 0f;
        AngularDamp = 0f;
        LinearDampMode = RigidBody3D.DampMode.Replace;
        AngularDampMode = RigidBody3D.DampMode.Replace;
        SpawnFrame = (int)Engine.GetPhysicsFrames();
        BodyEntered += OnBodyEntered;
    }

    /// <summary>桥接层下发车道目标（epoch 必须匹配，且壳未接管）。返回是否被接受。</summary>
    public bool TryApplyLaneCommand(int epoch, Vector3 linearVelocity, Vector3 angularVelocity)
    {
        if (epoch != Epoch)
        {
            RejectedStaleCommands++;
            return false;
        }
        if (Latched)
        {
            RejectedLatchedCommands++;
            return false;
        }
        _targetLinear = linearVelocity;
        _targetAngular = angularVelocity;
        _hasCommand = true;
        AppliedCommands++;
        return true;
    }

    private void OnBodyEntered(Node body)
    {
        if (Timeline == null) return;
        string other = body is Node3D n3 ? n3.Name : body.Name;
        Timeline.Add(Run, Tag, "SIG", LinearVelocity, GlobalPosition, GetContactCount(), default, Latched,
            $"body_entered:{other}");
    }

    public override void _PhysicsProcess(double delta)
    {
        if (Timeline == null) return;
        int contacts = GetContactCount();
        if (contacts > 0) ContactFrames++;
        Timeline.Add(Run, Tag, "PP", LinearVelocity, GlobalPosition, contacts, default, Latched, "");
    }

    public override void _IntegrateForces(PhysicsDirectBodyState3D state)
    {
        if (Timeline == null) return;

        int contacts = state.GetContactCount();
        Vector3 impulse = Vector3.Zero;
        for (int i = 0; i < contacts; i++) impulse += state.GetContactImpulse(i);

        Vector3 entryVelocity = state.LinearVelocity;
        Vector3 entryPosition = state.Transform.Origin;
        int frame = (int)Engine.GetPhysicsFrames();

        if (contacts > 0)
        {
            ContactFrames++;
            if (FirstContactFrame < 0)
            {
                FirstContactFrame = frame;
                FirstContactCount = contacts;
                FirstContactImpulse = impulse;
                TotalImpulseMagnitudeSeen = impulse.Length();
                DetectInitialOverlap(frame, entryVelocity, entryPosition);
            }

            // 关键时序：先读接触/冲量，再决定锁存；锁存后本帧绝不写车道目标。
            if (!Latched)
            {
                Timeline.Add(Run, Tag, "IF", entryVelocity, entryPosition, contacts, impulse, false,
                    "latch_on_contact");
                EnterDynamic($"if_contact(contacts={contacts}, impulse={impulse.Length():F1})", entryVelocity, entryPosition);
                return;
            }
        }

        if (Latched)
        {
            Timeline.Add(Run, Tag, "IF", entryVelocity, entryPosition, contacts, impulse, true, "latched_skip_write");
            return;
        }

        if (!_hasCommand)
        {
            Timeline.Add(Run, Tag, "IF", entryVelocity, entryPosition, contacts, impulse, false, "no_command");
            return;
        }

        if (contacts > 0)
        {
            // 接触已存在却走到"写"的分支：说明锁存前有覆盖窗口（P0 断言会检查）。
            WritesAfterContact++;
            Timeline.Add(Run, Tag, "IF", entryVelocity, entryPosition, contacts, impulse, false,
                "overwrite_after_contact");
        }
        else
        {
            Timeline.Add(Run, Tag, "IF", entryVelocity, entryPosition, contacts, impulse, false, "write");
        }

        state.LinearVelocity = _targetLinear;
        state.AngularVelocity = _targetAngular;
        Timeline.Add(Run, Tag, "IFW", state.LinearVelocity, state.Transform.Origin, contacts, impulse, Latched,
            "after_write");
    }

    /// <summary>碰撞接管：同一物理体/形状，只切换积分模式并恢复重力（设计稿要求的安全点切换）。</summary>
    private void EnterDynamic(string reason, Vector3 velocity, Vector3 position)
    {
        Latched = true;
        LatchFrame = (int)Engine.GetPhysicsFrames();
        LatchReason = reason;
        CustomIntegrator = false;
        GravityScale = 1f;
        Timeline?.Add(Run, Tag, "LATCH", velocity, position, GetContactCount(), default, true, reason);
        GD.Print($"[P0] shell latch @f={LatchFrame} reason={reason} mass={Mass:F0} " +
                 $"vel=({velocity.X:F3},{velocity.Y:F3},{velocity.Z:F3}) -> dynamic takeover " +
                 $"(custom_integrator=false, gravity=1, same body/shape, no respawn)");
    }

    private void DetectInitialOverlap(int frame, Vector3 velocity, Vector3 position)
    {
        if (SpawnFrame < 0 || frame > SpawnFrame + 2) return;
        InitialOverlapDetected = true;
        InitialOverlapDiagnostic =
            $"INITIAL_OVERLAP @f={frame} (spawn f={SpawnFrame}): contacts={FirstContactCount} " +
            $"impulse={FirstContactImpulse.Length():F1} N*s pos=({position.X:F2},{position.Y:F2},{position.Z:F2}) " +
            $"vel=({velocity.X:F2},{velocity.Y:F2},{velocity.Z:F2}) -- spawned intersecting another collider; " +
            "Jolt resolves it with penetration correction. Fix the spawn/route layering, do not ignore.";
        GD.PrintErr($"[P0] {Tag} {InitialOverlapDiagnostic}");
    }

    /// <summary>当前是否还保留整车动力学模块（P0 壳应为 0；仅用于断言"未启用整车动力学"）。</summary>
    public int VehicleDynamicsChildCount()
    {
        int count = 0;
        foreach (Node child in GetChildren())
        {
            if (child is not CollisionShape3D) count++;
        }
        return count;
    }
}
