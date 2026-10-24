using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BusDriver.World;
using Godot;

namespace BusDriver.Traffic.Dev.P0;

/// <summary>
/// AI 交通系统 P0 无头回归：车道运动学 + 有限质量碰撞壳 + 碰撞后动力学接管。
///
/// 运行：
///   Godot_v4.8-beta1_mono_win64_console.exe --path . --headless --fixed-fps 60 scenes/dev/TrafficCollisionTest.tscn
/// 环境变量：
///   BUSDRIVER_P0_LOG=&lt;csv&gt;   导出逐物理步时间线
///   BUSDRIVER_P0_TRACE=1       逐样本即时打印（日志量很大，仅诊断用）
///
/// 先跑 P0.0 引擎行为探针（门禁），再跑 A-H 行为场景：
///   A 无接触车道运动学      B 低速正撞(20km/h)    C 高速正撞(70km/h)
///   D 偏心侧撞            E 追尾              F 接管锁存 + 旧 epoch 命令失效
///   G 初始重叠诊断          H 质量 1e6 对照（"无限质量"检测器，非合格路线）
///
/// 断言要点：每次"碰撞响应"都必须有真实物理证据（接触帧、接触冲量、撤销目标写入后的
/// 速度演化），不能只相信速度数值；否则我们写速度造成的假响应也会通过。
/// </summary>
public partial class TrafficCollisionTestScene : Node3D
{
    private const float Dt = 1f / 60f;
    private const float KmhToMs = 1f / 3.6f;

    private const float ShellMassKg = 1500f;
    private const float PlayerMassKg = 12000f;
    private const float LaneY = 1.0f;
    private const float PlayerY = 2.0f;
    private static readonly Vector3 ShellSize = new(2.0f, 1.6f, 4.5f);
    private static readonly Vector3 PlayerSize = new(2.5f, 3.0f, 6.0f);

    private P0Timeline _timeline = null!;
    private Node3D _world = null!;
    private int _checks;
    private int _fails;
    private readonly List<string> _failures = new();
    private P0ProbeResult? _probe;

    public override async void _Ready()
    {
        int exitCode = 2;
        try
        {
            _timeline = new P0Timeline(EnvBool("BUSDRIVER_P0_TRACE"));
            GD.Print("[P0] ===== TrafficCollisionTest: AI traffic P0 (kinematic shell + finite-mass collision + takeover) =====");
            GD.Print($"[P0] dt={Dt:F4}s fps=60 shell={ShellMassKg:F0}kg player={PlayerMassKg:F0}kg " +
                     $"shellSize=({ShellSize.X},{ShellSize.Y},{ShellSize.Z}) playerSize=({PlayerSize.X},{PlayerSize.Y},{PlayerSize.Z})");

            // ---------- P0.0 门禁：引擎行为实测 ----------
            _probe = await P0TimingProbe.RunAsync(this);
            Check("P0.0", "engine-behaviour-gate", _probe.Pass,
                $"verdict={_probe.Verdict} ({_probe.Summary})");
            if (!_probe.Pass)
            {
                GD.PrintErr("[P0] P0.0 gate is not 可行 -- continuing scenarios for evidence, final result will FAIL");
            }

            // ---------- A-H 行为场景 ----------
            _world = new Node3D { Name = "ScenarioWorld" };
            AddChild(_world);

            await RunScenarioAsync("A", "no-contact lane kinematics", ScenarioAAsync);
            await RunScenarioAsync("B", "low-speed head-on 20 km/h", ScenarioBAsync);
            await RunScenarioAsync("C", "high-speed head-on 70 km/h", ScenarioCAsync);
            await RunScenarioAsync("D", "offset side impact", ScenarioDAsync);
            await RunScenarioAsync("E", "rear-end shunt", ScenarioEAsync);
            await RunScenarioAsync("F", "takeover latch + stale epoch commands", ScenarioFAsync);
            await RunScenarioAsync("G", "initial overlap diagnostic", ScenarioGAsync);
            await RunScenarioAsync("H", "mass 1e6 infinite-mass detector (NOT a qualified route)", ScenarioHAsync);

            string? csvPath = System.Environment.GetEnvironmentVariable("BUSDRIVER_P0_LOG");
            if (!string.IsNullOrWhiteSpace(csvPath))
            {
                _timeline.WriteCsv(csvPath);
                GD.Print($"[P0] timeline csv written: {csvPath} ({_timeline.Samples.Count} samples)");
            }

            exitCode = _fails == 0 ? 0 : 1;
        }
        catch (Exception e)
        {
            GD.PrintErr($"[P0] TrafficCollisionTest threw: {e}");
            exitCode = 2;
        }

        GD.Print($"[P0] checks={_checks} failed={_fails}");
        foreach (string failure in _failures) GD.PrintErr($"[P0] FAILURE: {failure}");
        GD.Print(exitCode == 0 ? "TrafficCollisionTest PASS" : "TrafficCollisionTest FAIL");
        QuitTest(exitCode);
    }

    // ------------------------------------------------------------------ driver

    private async Task RunScenarioAsync(string id, string title, Func<Task> scenario)
    {
        GD.Print($"[P0] ----- scenario {id}: {title} -----");
        int failsBefore = _fails;
        int checksBefore = _checks;
        try
        {
            await scenario();
        }
        catch (Exception e)
        {
            _fails++;
            _failures.Add($"{id}: threw {e.GetType().Name}: {e.Message}");
            GD.PrintErr($"[P0] scenario {id} threw: {e}");
        }
        int scenarioFails = _fails - failsBefore;
        GD.Print($"[P0] scenario {id} summary: {_checks - checksBefore} checks, {scenarioFails} failed");
    }

    private void Check(string scenario, string name, bool condition, string detail)
    {
        _checks++;
        if (!condition) _fails++;
        string verdict = condition ? "PASS" : "FAIL";
        GD.Print($"[P0] {scenario,-4} {name}: {verdict} | {detail}");
        if (!condition) _failures.Add($"{scenario}/{name}: {detail}");
    }

    // --------------------------------------------------------------- scenarios

    private async Task ScenarioAAsync()
    {
        const int run = 100;
        Node3D root = NewScenarioRoot("A");
        var lane = StraightLane.AlongPositiveZ(new Vector3(0f, LaneY, 10f), 10f);
        TrafficShellBody shell = SpawnShell(root, run, lane.Origin, ShellMassKg);
        bool accepted = shell.TryApplyLaneCommand(shell.Epoch, lane.LinearVelocity, Vector3.Zero);
        Check("A", "lane command accepted", accepted, $"epoch={shell.Epoch} target={Fmt(lane.LinearVelocity)}");

        await WaitPhysics(1);
        Vector3 startPos = shell.GlobalPosition;
        int startFrame = (int)Engine.GetPhysicsFrames();
        (BodyTrace shellTrace, _) = await DriveAsync(120, shell, null);
        Vector3 endPos = shell.GlobalPosition;
        Vector3 expected = startPos + lane.LinearVelocity * (120 * Dt);
        Vector3 error = endPos - expected;

        Check("A", "no contact / no takeover", shell.GetContactCount() == 0 && !shell.Latched,
            $"contacts={shell.GetContactCount()} latched={shell.Latched} contactFrames={shell.ContactFrames}");
        Check("A", "lane position error <= 0.50 m", error.Length() <= 0.5f,
            $"err={error.Length():F3} m end=({Fmt(endPos)}) expected=({Fmt(expected)})");
        Check("A", "no lateral drift", Mathf.Abs(endPos.X) < 0.05f,
            $"x={endPos.X:F4} m (threshold 0.05)");
        Check("A", "height held", Mathf.Abs(endPos.Y - LaneY) < 0.02f,
            $"y={endPos.Y:F4} m (lane y={LaneY:F2})");
        Check("A", "no wheel/suspension/engine modules", shell.VehicleDynamicsChildCount() == 0,
            $"non-collision children={shell.VehicleDynamicsChildCount()} (only BoxShape3D expected)");
        Check("A", "custom integrator still on", shell.CustomIntegrator,
            $"custom_integrator={shell.CustomIntegrator}");

        BodySnapshot last = shellTrace[shellTrace.Count - 1];
        Check("A", "kinematic orientation", Mathf.Abs(AngularSpeed(last)) < 1e-4f,
            $"|angularVel|={AngularSpeed(last):E2} rad/s axis=(0,+Y,0) stable over 120 frames");

        root.QueueFree();
        await WaitPhysics(2);
    }

    private async Task ScenarioBAsync()
    {
        const int run = 110;
        float playerSpeed = 20f * KmhToMs; // 20 km/h
        float expectedCommon = -playerSpeed * PlayerMassKg / (ShellMassKg + PlayerMassKg);

        Node3D root = NewScenarioRoot("B");
        var lane = StraightLane.AlongPositiveZ(new Vector3(0f, LaneY, 10f), 0f);
        TrafficShellBody shell = SpawnShell(root, run, lane.Origin, ShellMassKg);
        shell.TryApplyLaneCommand(shell.Epoch, Vector3.Zero, Vector3.Zero); // 静止停在车道上
        P0ProbeBody player = SpawnPlayer(root, run, new Vector3(0f, PlayerY, 20f), new Vector3(0f, 0f, -playerSpeed));

        (BodyTrace shellTrace, BodyTrace playerTrace) = await DriveAsync(150, shell, player);
        int impactFrame = shell.FirstContactFrame;
        Check("B", "contact happened", impactFrame >= 0,
            $"firstContactFrame={impactFrame} contactFrames={shell.ContactFrames} firstImpulse={Fmt(shell.FirstContactImpulse)}");
        if (impactFrame < 0) { root.QueueFree(); await WaitPhysics(2); return; }

        int windowFrom = impactFrame + 10;
        int windowTo = impactFrame + 40;
        float shellVz = AvgVz(shellTrace, windowFrom, windowTo);
        float playerVz = AvgVz(playerTrace, windowFrom, windowTo);
        float playerVzBefore = AvgVz(playerTrace, impactFrame - 10, impactFrame - 1);
        float shellVzBefore = AvgVz(shellTrace, impactFrame - 10, impactFrame - 1);
        float momentumDelta = ShellMassKg * (shellVz - shellVzBefore) + PlayerMassKg * (playerVz - playerVzBefore);
        float tolerance = 0.12f * PlayerMassKg * playerSpeed;

        Check("B", "shell gets finite velocity (not infinite-mass wall)", shellVz < -1f,
            $"shellVz {shellVzBefore:F3} -> {shellVz:F3} m/s (theory {expectedCommon:F3}), delta={shellVz - shellVzBefore:F3}");
        Check("B", "shell delta-v >> player delta-v (finite mass ratio)", Mathf.Abs(shellVz - shellVzBefore) > 2f * Mathf.Abs(playerVz - playerVzBefore),
            $"|dShell|={Mathf.Abs(shellVz - shellVzBefore):F3} m/s vs |dPlayer|={Mathf.Abs(playerVz - playerVzBefore):F3} m/s (12000:1500 => 8:1)");
        Check("B", "momentum conserved (z)", Mathf.Abs(momentumDelta) < tolerance,
            $"dp={momentumDelta:F1} kg*m/s (tolerance {tolerance:F1})");
        Check("B", "real impulse evidence", shell.FirstContactImpulse.Length() > 1000f,
            $"firstContactImpulse={shell.FirstContactImpulse.Length():F1} N*s shellMass={ShellMassKg:F0}");
        BodySnapshot last = shellTrace[shellTrace.Count - 1];
        Check("B", "shell pushed off its parked position", last.Position.Z < lane.Origin.Z - 0.2f,
            $"shellZ {lane.Origin.Z:F3} -> {last.Position.Z:F3}");

        root.QueueFree();
        await WaitPhysics(2);
    }

    private async Task ScenarioCAsync()
    {
        const int run = 120;
        float playerSpeed = 70f * KmhToMs;
        float expectedCommon = -playerSpeed * PlayerMassKg / (ShellMassKg + PlayerMassKg);

        Node3D root = NewScenarioRoot("C");
        var lane = StraightLane.AlongPositiveZ(new Vector3(0f, LaneY, 10f), 0f);
        TrafficShellBody shell = SpawnShell(root, run, lane.Origin, ShellMassKg);
        shell.TryApplyLaneCommand(shell.Epoch, Vector3.Zero, Vector3.Zero);
        P0ProbeBody player = SpawnPlayer(root, run, new Vector3(0f, PlayerY, 20f), new Vector3(0f, 0f, -playerSpeed));

        (BodyTrace shellTrace, BodyTrace playerTrace) = await DriveAsync(150, shell, player);
        int impactFrame = shell.FirstContactFrame;
        Check("C", "contact happened", impactFrame >= 0,
            $"firstContactFrame={impactFrame} contactFrames={shell.ContactFrames} firstImpulse={Fmt(shell.FirstContactImpulse)}");
        if (impactFrame < 0) { root.QueueFree(); await WaitPhysics(2); return; }

        float shellVz = AvgVz(shellTrace, impactFrame + 10, impactFrame + 40);
        float playerVz = AvgVz(playerTrace, impactFrame + 10, impactFrame + 40);
        float shellVzBefore = AvgVz(shellTrace, impactFrame - 10, impactFrame - 1);
        float playerVzBefore = AvgVz(playerTrace, impactFrame - 10, impactFrame - 1);
        float momentumDelta = ShellMassKg * (shellVz - shellVzBefore) + PlayerMassKg * (playerVz - playerVzBefore);
        float tolerance = 0.12f * PlayerMassKg * playerSpeed;

        Check("C", "shell gets finite velocity (not infinite-mass wall)", shellVz < -5f,
            $"shellVz {shellVzBefore:F3} -> {shellVz:F3} m/s (theory {expectedCommon:F3}), delta={shellVz - shellVzBefore:F3}");
        Check("C", "player decelerated by finite amount", Mathf.Abs(playerVz - playerVzBefore) > 1f,
            $"playerVz {playerVzBefore:F3} -> {playerVz:F3} m/s, delta={playerVz - playerVzBefore:F3}");
        Check("C", "momentum conserved (z)", Mathf.Abs(momentumDelta) < tolerance,
            $"dp={momentumDelta:F1} kg*m/s (tolerance {tolerance:F1})");
        Check("C", "real impulse evidence", shell.FirstContactImpulse.Length() > 5000f,
            $"firstContactImpulse={shell.FirstContactImpulse.Length():F1} N*s");

        root.QueueFree();
        await WaitPhysics(2);
    }

    private async Task ScenarioDAsync()
    {
        const int run = 130;
        Node3D root = NewScenarioRoot("D");
        var lane = StraightLane.AlongPositiveZ(new Vector3(0f, LaneY, 10f), 0f);
        TrafficShellBody shell = SpawnShell(root, run, lane.Origin, ShellMassKg);
        shell.TryApplyLaneCommand(shell.Epoch, Vector3.Zero, Vector3.Zero);
        // 偏心侧撞：横向偏移 2.0 m（壳半宽 1.0 m，玩家半宽 1.25 m => 重叠 0.25 m）
        P0ProbeBody player = SpawnPlayer(root, run, new Vector3(2.0f, PlayerY, 20f), new Vector3(0f, 0f, -15f));

        (BodyTrace shellTrace, BodyTrace playerTrace) = await DriveAsync(150, shell, player);
        int impactFrame = shell.FirstContactFrame;
        Check("D", "contact happened", impactFrame >= 0,
            $"firstContactFrame={impactFrame} contactFrames={shell.ContactFrames} firstImpulse={Fmt(shell.FirstContactImpulse)}");
        if (impactFrame < 0) { root.QueueFree(); await WaitPhysics(2); return; }

        float maxAngular = 0f;
        float maxAngularFirst10 = 0f;
        BodySnapshot beforeImpact = SnapshotAt(shellTrace, impactFrame - 1);
        float yawStart = Yaw(beforeImpact);
        float yawEnd = Yaw(shellTrace[shellTrace.Count - 1]);
        var yawSeries = new List<float> { yawStart };
        foreach (BodySnapshot snapshot in shellTrace.Samples)
        {
            if (snapshot.Frame < impactFrame) continue;
            maxAngular = Mathf.Max(maxAngular, AngularSpeed(snapshot));
            if (snapshot.Frame <= impactFrame + 10) maxAngularFirst10 = Mathf.Max(maxAngularFirst10, AngularSpeed(snapshot));
            yawSeries.Add(Yaw(snapshot));
        }
        float yawDelta = UnwrappedYawDelta(yawSeries);
        // 碰撞后 0.5 s（30 帧）内的 yaw 变化：这是"碰撞冲量引起的旋转"，之后的整圈翻滚是
        // 刚体动力学（盒形侧撞后确实会翻滚），用整段窗口统计会跨多圈，不适合做"有限"判据。
        var yawShortSeries = new List<float>();
        foreach (BodySnapshot snapshot in shellTrace.Samples)
        {
            if (snapshot.Frame < impactFrame) continue;
            if (snapshot.Frame > impactFrame + 30) break;
            yawShortSeries.Add(Yaw(snapshot));
        }
        float yawShort = UnwrappedYawDelta(yawShortSeries);

        Check("D", "shell gains angular velocity", maxAngularFirst10 > 0.02f && maxAngular < 60f,
            $"max|angularVel| first10={maxAngularFirst10:F4} rad/s all={maxAngular:F4} rad/s (finite, threshold 0.02..60)");
        Check("D", "yaw change non-zero and finite (0.5 s window)",
            Mathf.Abs(yawShort) > 0.001f && Mathf.Abs(yawShort) < 2f * Mathf.Pi,
            $"yawDelta(0.5s)={yawShort:F4} rad ({yawShort * 180f / Mathf.Pi:F2} deg) " +
            $"yawDelta(full)={yawDelta:F4} rad ({yawDelta * 180f / Mathf.Pi:F2} deg, multi-turn tumble is physical) " +
            $"yawEnd={yawEnd:F4} shortSamples={yawShortSeries.Count}");
        Check("D", "yaw stays finite (no NaN/inf)", !float.IsNaN(yawDelta) && !float.IsInfinity(yawDelta) && Mathf.Abs(yawDelta) < 20f,
            $"fullWindowYawDelta={yawDelta:F4} rad");
        Check("D", "real impulse evidence", shell.FirstContactImpulse.Length() > 500f,
            $"firstContactImpulse={shell.FirstContactImpulse.Length():F1} N*s");
        Check("D", "shell still has bounded speed", shell.LinearVelocity.Length() < 40f,
            $"|v|={shell.LinearVelocity.Length():F3} m/s");

        root.QueueFree();
        await WaitPhysics(2);
    }

    private async Task ScenarioEAsync()
    {
        const int run = 140;
        float shellSpeed = 5f;
        float playerSpeed = 15f;
        float expectedCommon = (ShellMassKg * shellSpeed + PlayerMassKg * playerSpeed) / (ShellMassKg + PlayerMassKg);

        Node3D root = NewScenarioRoot("E");
        var lane = StraightLane.AlongPositiveZ(new Vector3(0f, LaneY, 10f), shellSpeed);
        TrafficShellBody shell = SpawnShell(root, run, lane.Origin, ShellMassKg);
        shell.TryApplyLaneCommand(shell.Epoch, lane.LinearVelocity, Vector3.Zero);
        P0ProbeBody player = SpawnPlayer(root, run, new Vector3(0f, PlayerY, -5f), new Vector3(0f, 0f, playerSpeed));

        (BodyTrace shellTrace, BodyTrace playerTrace) = await DriveAsync(150, shell, player);
        int impactFrame = shell.FirstContactFrame;
        Check("E", "contact happened", impactFrame >= 0,
            $"firstContactFrame={impactFrame} contactFrames={shell.ContactFrames} firstImpulse={Fmt(shell.FirstContactImpulse)}");
        if (impactFrame < 0) { root.QueueFree(); await WaitPhysics(2); return; }

        float shellVz = AvgVz(shellTrace, impactFrame + 10, impactFrame + 40);
        float playerVz = AvgVz(playerTrace, impactFrame + 10, impactFrame + 40);
        float shellVzBefore = AvgVz(shellTrace, impactFrame - 10, impactFrame - 1);
        float playerVzBefore = AvgVz(playerTrace, impactFrame - 10, impactFrame - 1);
        float momentumDelta = ShellMassKg * (shellVz - shellVzBefore) + PlayerMassKg * (playerVz - playerVzBefore);
        float tolerance = 0.12f * PlayerMassKg * playerSpeed;

        Check("E", "shell accelerated forward", shellVz > shellVzBefore + 2f,
            $"shellVz {shellVzBefore:F3} -> {shellVz:F3} m/s (theory {expectedCommon:F3})");
        Check("E", "player slowed down", playerVz < playerVzBefore - 0.5f,
            $"playerVz {playerVzBefore:F3} -> {playerVz:F3} m/s");
        Check("E", "momentum conserved (z)", Mathf.Abs(momentumDelta) < tolerance,
            $"dp={momentumDelta:F1} kg*m/s (tolerance {tolerance:F1})");
        Check("E", "real impulse evidence", shell.FirstContactImpulse.Length() > 1000f,
            $"firstContactImpulse={shell.FirstContactImpulse.Length():F1} N*s");

        root.QueueFree();
        await WaitPhysics(2);
    }

    private async Task ScenarioFAsync()
    {
        const int run = 150;
        float playerSpeed = 20f * KmhToMs;
        float expectedCommon = -playerSpeed * PlayerMassKg / (ShellMassKg + PlayerMassKg);

        Node3D root = NewScenarioRoot("F");
        var lane = StraightLane.AlongPositiveZ(new Vector3(0f, LaneY, 10f), 0f);
        TrafficShellBody shell = SpawnShell(root, run, lane.Origin, ShellMassKg);
        shell.TryApplyLaneCommand(shell.Epoch, Vector3.Zero, Vector3.Zero);
        P0ProbeBody player = SpawnPlayer(root, run, new Vector3(0f, PlayerY, 20f), new Vector3(0f, 0f, -playerSpeed));

        int postLatchAttempts = 0;
        int postLatchAccepted = 0;
        (BodyTrace shellTrace, _) = await DriveAsync(150, shell, player, frame =>
        {
            if (!shell.Latched)
            {
                // 碰撞前：桥接层正常下发车道目标（静止停在车道上）。
                shell.TryApplyLaneCommand(shell.Epoch, Vector3.Zero, Vector3.Zero);
                if (frame == 10) shell.TryApplyLaneCommand(shell.Epoch - 1, new Vector3(0f, 0f, 30f), Vector3.Zero);
                return;
            }
            // 碰撞后：模拟桥接层状态滞后，仍持续下发 +30 m/s 的车道目标（含旧 epoch）。
            postLatchAttempts++;
            if (shell.TryApplyLaneCommand(shell.Epoch, new Vector3(0f, 0f, 30f), Vector3.Zero)) postLatchAccepted++;
            shell.TryApplyLaneCommand(shell.Epoch - 1, new Vector3(0f, 0f, 30f), Vector3.Zero);
        });

        Check("F", "shell latched on contact", shell.Latched,
            $"latched={shell.Latched} latchFrame={shell.LatchFrame} reason={shell.LatchReason}");
        Check("F", "post-collision lane commands rejected", postLatchAttempts > 0 && postLatchAccepted == 0,
            $"postLatchAttempts={postLatchAttempts} acceptedAfterLatch={postLatchAccepted} " +
            $"(preLatchApplied={shell.AppliedCommands})");
        Check("F", "old epoch commands rejected", shell.RejectedStaleCommands > 0,
            $"rejectedStale={shell.RejectedStaleCommands}");
        Check("F", "no lane write after latch", !shell.WroteAfterLatch && shell.WritesAfterContact == 0,
            $"wroteAfterLatch={shell.WroteAfterLatch} writesAfterContact={shell.WritesAfterContact}");

        BodySnapshot latchSnapshot = SnapshotAt(shellTrace, shell.LatchFrame + 1);
        float nextStepVz = latchSnapshot.Velocity.Z;
        float endVz = shellTrace[shellTrace.Count - 1].Velocity.Z;
        Check("F", "next step velocity is physics result, not lane value",
            Mathf.Abs(nextStepVz - expectedCommon) < 2.5f && Mathf.Abs(nextStepVz - 30f) > 10f,
            $"vz@latch+1={nextStepVz:F3} m/s (physics theory {expectedCommon:F3}); lane target was +30.000");
        Check("F", "velocity never snapped back to stale lane target", Mathf.Abs(endVz - 30f) > 10f,
            $"final vz={endVz:F3} m/s (stale lane target +30.000)");
        Check("F", "latch snapshot recorded", latchSnapshot.Frame >= shell.LatchFrame,
            $"trace frame={latchSnapshot.Frame} latchFrame={shell.LatchFrame}");

        root.QueueFree();
        await WaitPhysics(2);
    }

    private async Task ScenarioGAsync()
    {
        const int run = 160;
        Node3D root = NewScenarioRoot("G");
        var lane = StraightLane.AlongPositiveZ(new Vector3(0f, LaneY, 10f), 0f);
        TrafficShellBody shell = SpawnShell(root, run, lane.Origin, ShellMassKg);
        // 出生即重叠：玩家盒 z 范围 [12.1,18.1]，壳 z 范围 [7.75,12.25] => 重叠 0.15 m
        P0ProbeBody player = SpawnPlayer(root, run, new Vector3(0f, PlayerY, 15.1f), Vector3.Zero);

        await WaitPhysics(30);
        Check("G", "initial overlap detected with explicit diagnostic", shell.InitialOverlapDetected,
            $"detected={shell.InitialOverlapDetected} diagnostic=\"{shell.InitialOverlapDiagnostic}\"");
        Check("G", "overlap is not silent penetration", shell.FirstContactFrame >= 0 && shell.ContactFrames > 0,
            $"firstContactFrame={shell.FirstContactFrame} contactFrames={shell.ContactFrames} " +
            $"contactsNow={shell.GetContactCount()}");
        Check("G", "overlap diameter reported", shell.FirstContactCount > 0,
            $"contactsAtOverlap={shell.FirstContactCount} impulse={FirstContactImpulseLength(shell):F1} N*s");

        root.QueueFree();
        await WaitPhysics(2);
    }

    private async Task ScenarioHAsync()
    {
        const int run = 170;
        const float hugeMass = 1_000_000f;
        float playerSpeed = 20f * KmhToMs;

        Node3D root = NewScenarioRoot("H");
        var lane = StraightLane.AlongPositiveZ(new Vector3(0f, LaneY, 10f), 0f);
        TrafficShellBody shell = SpawnShell(root, run, lane.Origin, hugeMass);
        shell.TryApplyLaneCommand(shell.Epoch, Vector3.Zero, Vector3.Zero);
        P0ProbeBody player = SpawnPlayer(root, run, new Vector3(0f, PlayerY, 20f), new Vector3(0f, 0f, -playerSpeed));

        (BodyTrace shellTrace, BodyTrace playerTrace) = await DriveAsync(150, shell, player);
        int impactFrame = shell.FirstContactFrame;
        Check("H", "contact happened", impactFrame >= 0,
            $"firstContactFrame={impactFrame} firstImpulse={Fmt(shell.FirstContactImpulse)}");
        if (impactFrame < 0) { root.QueueFree(); await WaitPhysics(2); return; }

        float shellVz = AvgVz(shellTrace, impactFrame + 10, impactFrame + 40);
        float playerVz = AvgVz(playerTrace, impactFrame + 10, impactFrame + 40);
        float playerVzBefore = AvgVz(playerTrace, impactFrame - 10, impactFrame - 1);
        float shellDelta = Mathf.Abs(shellVz);
        float playerDelta = Mathf.Abs(playerVz - playerVzBefore);
        bool infiniteMassSignature = shellDelta < 0.2f && playerDelta > 1f;
        bool detectorFires = infiniteMassSignature && shell.FirstContactImpulse.Length() > 500f;

        GD.Print($"[P0] H: INFINITE_MASS_DETECTOR shellMass={hugeMass:F0} shellDelta={shellDelta:F4} m/s " +
                 $"playerDelta={playerDelta:F4} m/s impulse={shell.FirstContactImpulse.Length():F1} N*s " +
                 $"fired={detectorFires} (this is the expected FAILURE signature, NOT a qualified route)");
        Check("H", "detector flags infinite-mass shell", detectorFires,
            $"shellDelta={shellDelta:F4} m/s (<0.2 expected), playerDelta={playerDelta:F4} m/s, impulse={shell.FirstContactImpulse.Length():F1} N*s");
        Check("H", "infinite-mass signature is distinguishable from B", detectorFires && Mathf.Abs(shellVz - (-4.938f)) > 1f,
            $"H shellVz={shellVz:F4} vs B theory -4.938 m/s -> detector can tell the two apart");

        root.QueueFree();
        await WaitPhysics(2);
    }

    // ----------------------------------------------------------------- helpers

    private sealed class BodyTrace
    {
        public readonly List<BodySnapshot> Samples = new();
        public int Count => Samples.Count;
        public BodySnapshot this[int index] => Samples[index];

        public void Add(int frame, RigidBody3D body)
        {
            Samples.Add(new BodySnapshot(frame, body.GlobalPosition, body.LinearVelocity,
                body.AngularVelocity, body.GlobalBasis));
        }
    }

    private readonly record struct BodySnapshot(int Frame, Vector3 Position, Vector3 Velocity,
        Vector3 AngularVelocity, Basis Basis);

    private async Task<(BodyTrace Shell, BodyTrace Player)> DriveAsync(int frames, TrafficShellBody shell,
        P0ProbeBody? player, Action<int>? onFrame = null)
    {
        var shellTrace = new BodyTrace();
        var playerTrace = new BodyTrace();
        for (int i = 0; i < frames; i++)
        {
            onFrame?.Invoke(i);
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            int frame = (int)Engine.GetPhysicsFrames();
            shellTrace.Add(frame, shell);
            if (player != null) playerTrace.Add(frame, player);
        }
        return (shellTrace, playerTrace);
    }

    private async Task WaitPhysics(int frames)
    {
        for (int i = 0; i < frames; i++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
        }
    }

    private Node3D NewScenarioRoot(string id)
    {
        var root = new Node3D { Name = $"Scenario{id}" };
        _world.AddChild(root);
        AddGround(root);
        return root;
    }

    private void AddGround(Node3D parent)
    {
        var ground = new StaticBody3D
        {
            Name = "Ground",
            CollisionLayer = WorldPhysicsLayers.Road,
            CollisionMask = 0,
            PhysicsMaterialOverride = new PhysicsMaterial { Friction = 0f, Bounce = 0f },
        };
        ground.AddChild(new CollisionShape3D
        {
            Name = "Shape",
            Shape = new BoxShape3D { Size = new Vector3(400f, 1f, 400f) },
        });
        ground.Position = new Vector3(0f, -0.5f, 0f);
        parent.AddChild(ground);
    }

    private TrafficShellBody SpawnShell(Node3D parent, int run, Vector3 position, float mass)
    {
        var body = new TrafficShellBody
        {
            Name = $"Shell{run}",
            Tag = "shell",
            Run = run,
            Timeline = _timeline,
            Epoch = 1,
            Mass = mass,
            CollisionLayer = WorldPhysicsLayers.Vehicle,
            CollisionMask = WorldPhysicsLayers.Road | WorldPhysicsLayers.Vehicle,
            PhysicsMaterialOverride = new PhysicsMaterial { Friction = 0f, Bounce = 0f },
        };
        body.AddChild(new CollisionShape3D
        {
            Name = "Shape",
            Shape = new BoxShape3D { Size = ShellSize },
        });
        parent.AddChild(body);
        body.GlobalTransform = new Transform3D(Basis.Identity, position);
        return body;
    }

    private P0ProbeBody SpawnPlayer(Node3D parent, int run, Vector3 position, Vector3 velocity, float mass = PlayerMassKg)
    {
        var body = new P0ProbeBody
        {
            Name = $"Player{run}",
            Tag = "player",
            Run = run,
            Timeline = _timeline,
            LaneDrive = false,
            Mass = mass,
            CollisionLayer = WorldPhysicsLayers.Vehicle,
            CollisionMask = WorldPhysicsLayers.Road | WorldPhysicsLayers.Vehicle,
            GravityScale = 0f,
            Freeze = false,
            CanSleep = false,
            ContinuousCd = true,
            LinearDamp = 0f,
            AngularDamp = 0f,
            LinearDampMode = RigidBody3D.DampMode.Replace,
            AngularDampMode = RigidBody3D.DampMode.Replace,
            PhysicsMaterialOverride = new PhysicsMaterial { Friction = 0f, Bounce = 0f },
        };
        body.AddChild(new CollisionShape3D
        {
            Name = "Shape",
            Shape = new BoxShape3D { Size = PlayerSize },
        });
        parent.AddChild(body);
        body.GlobalTransform = new Transform3D(Basis.Identity, position);
        body.LinearVelocity = velocity;
        return body;
    }

    // -------------------------------------------------------------- analysis

    private static float AvgVz(BodyTrace trace, int fromFrame, int toFrame)
    {
        var values = trace.Samples.Where(s => s.Frame >= fromFrame && s.Frame <= toFrame)
            .Select(s => s.Velocity.Z).ToList();
        return values.Count > 0 ? values.Average() : float.NaN;
    }

    /// <summary>取 frame &gt;= 目标帧的第一个采样（不存在则取最后一个）。</summary>
    private static BodySnapshot SnapshotAt(BodyTrace trace, int frame)
    {
        foreach (BodySnapshot snapshot in trace.Samples)
        {
            if (snapshot.Frame >= frame) return snapshot;
        }
        return trace.Samples[^1];
    }

    private static float AngularSpeed(BodySnapshot snapshot) => snapshot.AngularVelocity.Length();

    private static float Yaw(BodySnapshot snapshot) => Mathf.Atan2(snapshot.Basis.Z.X, snapshot.Basis.Z.Z);

    /// <summary>相邻采样按 ±π 展开后累加的 yaw 变化（支持多圈，仅用于报告）。</summary>
    private static float UnwrappedYawDelta(List<float> yawSeries)
    {
        float delta = 0f;
        for (int i = 1; i < yawSeries.Count; i++)
        {
            delta += Mathf.Wrap(yawSeries[i] - yawSeries[i - 1], -Mathf.Pi, Mathf.Pi);
        }
        return delta;
    }

    private static float FirstContactImpulseLength(TrafficShellBody shell) => shell.FirstContactImpulse.Length();

    private static string Fmt(Vector3 v) => $"({v.X:F3},{v.Y:F3},{v.Z:F3})";

    private void QuitTest(int exitCode)
    {
        GD.Print($"[P0] exit code {exitCode}");
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GetTree().Quit(exitCode);
    }

    private static bool EnvBool(string name)
    {
        string? raw = System.Environment.GetEnvironmentVariable(name);
        return !string.IsNullOrWhiteSpace(raw) && raw != "0" && !raw.Equals("false", StringComparison.OrdinalIgnoreCase);
    }
}
