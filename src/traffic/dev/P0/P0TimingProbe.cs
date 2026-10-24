using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BusDriver.World;
using Godot;

namespace BusDriver.Traffic.Dev.P0;

/// <summary>单次 P0.0 探针 run 的结论数值（全部为实测，不做假设）。</summary>
public sealed class P0ProbeRunResult
{
    public int Run;
    public string Name = "";
    public bool CustomIntegrator;
    public float ShellMass = P0TimingProbe.ShellMass;
    public float PlayerMass = P0TimingProbe.PlayerMass;

    // 碰撞时序
    public int StartFrame = -1;
    public int ImpactFrame = -1;          // 壳的 _IntegrateForces 首次看到 contacts>0 的物理帧
    public int ShellSignalFrame = -1;     // body_entered 信号到达帧
    public int LatchFrame = -1;
    public string LatchReason = "";
    public int PContactsAtImpact = -1;    // 撞击帧 _PhysicsProcess 里壳看到的接触数
    public int FContactsAtImpact = -1;    // 撞击帧 _IntegrateForces 里壳看到的接触数
    public bool ContactVisibleInIF;
    public bool ContactVisibleInPP;

    // 速度（z 分量；+Z 是壳的车道前进方向，玩家沿 -Z 撞来）
    public float ShellVzBefore = float.NaN;    // 撞击前最后一步
    public float ShellVzAtImpact = float.NaN;  // 撞击帧 IF 入口（上一物理步的结果）
    public float ShellVzSettled = float.NaN;   // 撞击后 4..12 帧 IF 入口均值（冲量解算已稳定）
    public float ShellVzEnd = float.NaN;
    public float PlayerVzBefore = float.NaN;
    public float PlayerVzAtImpact = float.NaN;
    public float PlayerVzSettled = float.NaN;
    public float PlayerVzEnd = float.NaN;
    public float ImpulseZAtImpact = float.NaN; // 撞击帧 if 可见的接触冲量 z 之和
    public float MomentumDelta;                // m_shell*(settled-before)+m_player*(player settled-before)

    // 覆盖证据
    public int WritesAfterContact;
    public float OverwriteEntryVzMin = float.NaN; // 被覆盖的那一帧入口速度（应 < 0 表示物理已经把壳打回来过）

    // 重力 run
    public float ShellYStart = float.NaN;
    public float ShellYEnd = float.NaN;
    public float ShellFall => ShellYStart - ShellYEnd;

    public string Notes = "";
}

/// <summary>P0.0 汇总判定。</summary>
public sealed class P0ProbeResult
{
    public readonly List<P0ProbeRunResult> Runs = new();
    public readonly List<string> Evidence = new();

    public bool BaselineFiniteMass;        // custom=false 时 Jolt 按双方有限质量解算
    public bool CustomFiniteMass;          // custom=true 时仍保留碰撞响应（核心问题）
    public bool ContactVisibleBeforeWrite; // 接触信息在"写车道速度之前"可见
    public bool LatchPreservesImpulse;     // 锁存后不再写、速度保持物理结果
    public bool CustomIntegratorNoGravity; // custom=true 关闭默认重力（文档声称）
    public bool OverwriteDemonstrated;     // 负对照：不锁存时确实能覆盖首次冲量（证明断言有效）
    public bool CallbackOrderDocumented;   // 已测到 PP/IF 先后顺序

    public string Verdict = "不可行";       // 可行 / 需修正 / 不可行
    public string Summary = "";
    public bool Pass => Verdict == "可行";
}

/// <summary>
/// P0.0：Godot 4.8(beta1)/Jolt 下"车道运动学 + 有限质量碰撞壳 + 碰撞后动力学接管"的引擎行为实测。
///
/// 6 个 run：
///  run1 custom_integrator=false，_IntegrateForces 写车道速度，IF 见接触即锁存（基线）
///  run2 custom_integrator=true ，同上（目标路线）
///  run3 custom_integrator=true ，_PhysicsProcess 写车道速度，仅 body_entered 信号锁存（最差情形）
///  run4 custom_integrator=true ，IF 写车道速度，不锁存（负对照，用来证明"覆盖首次冲量"能被检测到）
///  run5 custom_integrator=false，无目标驱动，从 y=5 自由落体（重力基线）
///  run6 custom_integrator=true ，同上（验证 custom integrator 关闭默认重力）
///
/// 输出：逐物理步样本（内存 + 可选 CSV）、关键窗口日志、判定行。
/// </summary>
public static class P0TimingProbe
{
    public const int FramesPerCollisionRun = 130;
    public const int FramesPerGravityRun = 90;
    public const float ShellMass = 1500f;
    public const float PlayerMass = 12000f;
    public const float ShellTargetSpeed = 8f;   // 壳沿 +Z 的车道目标速度
    public const float PlayerSpeed = 25f;       // 玩家沿 -Z 撞来（90 km/h 量级）
    public const float PlayerStartZ = 40f;
    public const float ShellStartY = 2f;
    public const float GravityStartY = 5f;

    /// <summary>完全非弹性正撞理论终速：(1500*8 + 12000*(-25)) / 13500 ≈ -21.33 m/s。</summary>
    public static readonly float ExpectedInelasticVz =
        (ShellMass * ShellTargetSpeed + PlayerMass * -PlayerSpeed) / (ShellMass + PlayerMass);

    // 判定阈值
    private const float SettledTolerance = 4f;    // 与理论终速的允许偏差（m/s）
    private const float MinCollisionSpeed = 5f;   // 壳被撞后至少要有这个量级的反向速度
    private const float PlayerDeltaMin = 1.5f;    // 玩家速度至少要变化这么多（有限质量证据）
    private const float GravityDropMin = 1.0f;    // custom=false 的自由落体至少下落 1 m
    private const float GravityDropMax = 0.05f;   // custom=true 不应因默认重力下落

    public static async Task<P0ProbeResult> RunAsync(Node host)
    {
        var timeline = new P0Timeline(EnvBool("BUSDRIVER_P0_TRACE"));
        var result = new P0ProbeResult();
        var world = new Node3D { Name = "P0ProbeWorld" };
        host.AddChild(world);
        AddGround(world);

        try
        {
            result.Runs.Add(await CollisionRunAsync(host, world, timeline, 1,
                "custom=false + IF-write + latch-on-contact (baseline)",
                customIntegrator: false, writeInPhysicsProcess: false, writeInIntegrateForces: true,
                latchOnContact: true, latchOnSignal: false));
            result.Runs.Add(await CollisionRunAsync(host, world, timeline, 2,
                "custom=true + IF-write + latch-on-contact (candidate route)",
                customIntegrator: true, writeInPhysicsProcess: false, writeInIntegrateForces: true,
                latchOnContact: true, latchOnSignal: false));
            result.Runs.Add(await CollisionRunAsync(host, world, timeline, 3,
                "custom=true + PP-write + latch-on-signal (worst case)",
                customIntegrator: true, writeInPhysicsProcess: true, writeInIntegrateForces: false,
                latchOnContact: false, latchOnSignal: true));
            result.Runs.Add(await CollisionRunAsync(host, world, timeline, 4,
                "custom=true + IF-write + no latch (negative control)",
                customIntegrator: true, writeInPhysicsProcess: false, writeInIntegrateForces: true,
                latchOnContact: false, latchOnSignal: false));
            result.Runs.Add(await GravityRunAsync(host, world, timeline, 5, customIntegrator: false));
            result.Runs.Add(await GravityRunAsync(host, world, timeline, 6, customIntegrator: true));
        }
        finally
        {
            world.QueueFree();
            await WaitPhysics(host, 2);
        }

        string? csvPath = System.Environment.GetEnvironmentVariable("BUSDRIVER_P0_LOG");
        if (!string.IsNullOrWhiteSpace(csvPath))
        {
            timeline.WriteCsv(csvPath);
            GD.Print($"[P0.0] timeline csv written: {csvPath} ({timeline.Samples.Count} samples)");
        }

        Evaluate(result, timeline);
        PrintReport(result, timeline);
        return result;
    }

    // ------------------------------------------------------------------ runs

    private static async Task<P0ProbeRunResult> CollisionRunAsync(
        Node host, Node3D world, P0Timeline timeline, int run, string name,
        bool customIntegrator, bool writeInPhysicsProcess, bool writeInIntegrateForces,
        bool latchOnContact, bool latchOnSignal)
    {
        var root = new Node3D { Name = $"Run{run}" };
        world.AddChild(root);

        P0ProbeBody shell = CreateBody(root, timeline, run, "shell", ShellMass,
            new Vector3(2.0f, 1.6f, 4.5f), customIntegrator, laneDrive: true);
        shell.WriteInPhysicsProcess = writeInPhysicsProcess;
        shell.WriteInIntegrateForces = writeInIntegrateForces;
        shell.LatchOnContact = latchOnContact;
        shell.LatchOnSignal = latchOnSignal;
        shell.TargetLinearVelocity = new Vector3(0f, 0f, ShellTargetSpeed);
        shell.GlobalTransform = new Transform3D(Basis.Identity, new Vector3(0f, ShellStartY, 0f));

        P0ProbeBody player = CreateBody(root, timeline, run, "player", PlayerMass,
            new Vector3(2.5f, 3.0f, 12.0f), customIntegrator: false, laneDrive: false);
        player.GlobalTransform = new Transform3D(Basis.Identity, new Vector3(0f, ShellStartY, PlayerStartZ));
        player.LinearVelocity = new Vector3(0f, 0f, -PlayerSpeed);

        // 让刚体状态在物理服务里落定后再开始计数（第一帧变换提交不进样本窗口）。
        await WaitPhysics(host, 1);
        int startFrame = (int)Engine.GetPhysicsFrames();
        await WaitPhysics(host, FramesPerCollisionRun);
        await WaitPhysics(host, 2);

        P0ProbeRunResult result = AnalyzeCollision(timeline, run, name, customIntegrator, startFrame);
        root.QueueFree();
        await WaitPhysics(host, 2);
        return result;
    }

    private static async Task<P0ProbeRunResult> GravityRunAsync(
        Node host, Node3D world, P0Timeline timeline, int run, bool customIntegrator)
    {
        var root = new Node3D { Name = $"Run{run}" };
        world.AddChild(root);

        P0ProbeBody shell = CreateBody(root, timeline, run, "shell", ShellMass,
            new Vector3(2.0f, 1.6f, 4.5f), customIntegrator, laneDrive: false);
        shell.GravityScale = 1f; // 与 run1-4 的 0 不同：本 run 专门测默认重力是否生效
        shell.GlobalTransform = new Transform3D(Basis.Identity, new Vector3(0f, GravityStartY, 0f));

        await WaitPhysics(host, 1);
        var result = new P0ProbeRunResult
        {
            Run = run,
            Name = customIntegrator ? "gravity, custom=true" : "gravity, custom=false (baseline)",
            CustomIntegrator = customIntegrator,
            StartFrame = (int)Engine.GetPhysicsFrames(),
            ShellYStart = shell.GlobalPosition.Y,
        };
        await WaitPhysics(host, FramesPerGravityRun);
        await WaitPhysics(host, 1);
        result.ShellYEnd = shell.GlobalPosition.Y;
        result.Notes = $"y {result.ShellYStart:F3} -> {result.ShellYEnd:F3} (drop {result.ShellFall:F3} m)";
        timeline.Add(run, "shell", "END", shell.LinearVelocity, shell.GlobalPosition, 0, default,
            false, result.Notes);
        root.QueueFree();
        await WaitPhysics(host, 2);
        return result;
    }

    // -------------------------------------------------------------- analysis

    private static P0ProbeRunResult AnalyzeCollision(
        P0Timeline timeline, int run, string name, bool customIntegrator, int startFrame)
    {
        var result = new P0ProbeRunResult
        {
            Run = run,
            Name = name,
            CustomIntegrator = customIntegrator,
            StartFrame = startFrame,
        };

        List<P0Sample> shellIf = timeline.Samples
            .Where(s => s.Run == run && s.Body == "shell" && s.Phase == "IF").ToList();
        List<P0Sample> shellPp = timeline.Samples
            .Where(s => s.Run == run && s.Body == "shell" && s.Phase == "PP").ToList();
        List<P0Sample> playerIf = timeline.Samples
            .Where(s => s.Run == run && s.Body == "player" && s.Phase == "IF").ToList();
        P0Sample? latch = timeline.Samples
            .FirstOrDefault(s => s.Run == run && s.Body == "shell" && s.Phase == "LATCH");
        P0Sample? signal = timeline.Samples
            .FirstOrDefault(s => s.Run == run && s.Body == "shell" && s.Phase == "SIG");

        if (latch is { } ls)
        {
            result.LatchFrame = ls.Frame;
            result.LatchReason = ls.Note;
        }
        if (signal is { } ss) result.ShellSignalFrame = ss.Frame;

        int impactIdx = shellIf.FindIndex(s => s.Frame >= startFrame && s.Contacts > 0);
        if (impactIdx < 0)
        {
            result.Notes = "NO CONTACT OBSERVED";
            result.ShellVzEnd = shellIf.Count > 0 ? shellIf[^1].Velocity.Z : float.NaN;
            return result;
        }

        P0Sample impact = shellIf[impactIdx];
        result.ImpactFrame = impact.Frame;
        result.ContactVisibleInIF = true;
        result.FContactsAtImpact = impact.Contacts;
        result.ImpulseZAtImpact = impact.Impulse.Z;
        result.ShellVzAtImpact = impact.Velocity.Z;
        if (impactIdx > 0) result.ShellVzBefore = shellIf[impactIdx - 1].Velocity.Z;

        int ppIdx = shellPp.FindIndex(s => s.Frame == impact.Frame);
        if (ppIdx >= 0)
        {
            result.PContactsAtImpact = shellPp[ppIdx].Contacts;
            result.ContactVisibleInPP = shellPp[ppIdx].Contacts > 0;
        }

        result.ShellVzSettled = AverageVz(shellIf, impact.Frame + 4, impact.Frame + 12);
        result.ShellVzEnd = shellIf[^1].Velocity.Z;

        int playerImpactIdx = playerIf.FindIndex(s => s.Frame >= startFrame && s.Contacts > 0);
        if (playerImpactIdx >= 0)
        {
            P0Sample pImpact = playerIf[playerImpactIdx];
            result.PlayerVzAtImpact = pImpact.Velocity.Z;
            if (playerImpactIdx > 0) result.PlayerVzBefore = playerIf[playerImpactIdx - 1].Velocity.Z;
            result.PlayerVzSettled = AverageVz(playerIf, pImpact.Frame + 4, pImpact.Frame + 12);
            result.PlayerVzEnd = playerIf[^1].Velocity.Z;
        }
        else if (playerIf.Count > 0)
        {
            result.PlayerVzBefore = playerIf[0].Velocity.Z;
            result.PlayerVzEnd = playerIf[^1].Velocity.Z;
        }

        // 覆盖证据：撞击后仍然"写车道目标"的样本（PPW/IFW），以及被覆盖那帧的入口速度。
        List<P0Sample> writesAfter = timeline.Samples
            .Where(s => s.Run == run && s.Body == "shell" && s.Frame >= impact.Frame
                        && ((s.Phase == "IFW" && s.Note == "after_write")
                            || (s.Phase == "PPW" && s.Note == "after_write")))
            .ToList();
        result.WritesAfterContact = writesAfter.Count;

        List<P0Sample> overwriteEntries = timeline.Samples
            .Where(s => s.Run == run && s.Body == "shell" && s.Frame >= impact.Frame
                        && s.Phase == "IF" && s.Note == "write" && s.Contacts > 0)
            .ToList();
        if (overwriteEntries.Count > 0)
        {
            result.OverwriteEntryVzMin = overwriteEntries.Min(s => s.Velocity.Z);
        }

        // 动量守恒方向检查：m_shell Δv_shell + m_player Δv_player 应接近 0（无外力、无摩擦、纯法向）。
        if (!float.IsNaN(result.ShellVzSettled) && !float.IsNaN(result.ShellVzBefore)
            && !float.IsNaN(result.PlayerVzSettled) && !float.IsNaN(result.PlayerVzBefore))
        {
            result.MomentumDelta =
                ShellMass * (result.ShellVzSettled - result.ShellVzBefore)
                + PlayerMass * (result.PlayerVzSettled - result.PlayerVzBefore);
        }
        else
        {
            result.MomentumDelta = float.NaN;
        }

        return result;
    }

    private static float AverageVz(List<P0Sample> samples, int fromFrame, int toFrame)
    {
        var values = samples.Where(s => s.Frame >= fromFrame && s.Frame <= toFrame)
            .Select(s => s.Velocity.Z).ToList();
        return values.Count > 0 ? values.Average() : float.NaN;
    }

    // ----------------------------------------------------------- evaluation

    private static void Evaluate(P0ProbeResult result, P0Timeline timeline)
    {
        P0ProbeRunResult baseline = result.Runs[0];
        P0ProbeRunResult candidate = result.Runs[1];
        P0ProbeRunResult worstCase = result.Runs[2];
        P0ProbeRunResult noLatch = result.Runs[3];
        P0ProbeRunResult gravityOff = result.Runs[4];
        P0ProbeRunResult gravityOn = result.Runs[5];

        result.BaselineFiniteMass =
            baseline.ContactVisibleInIF
            && baseline.ShellVzSettled < -MinCollisionSpeed
            && Math.Abs(baseline.ShellVzSettled - ExpectedInelasticVz) < SettledTolerance
            && Math.Abs(baseline.PlayerVzSettled - ExpectedInelasticVz) < SettledTolerance;

        // 核心问题：custom_integrator=true 时接触是否仍按双方有限质量改变速度。
        result.CustomFiniteMass =
            candidate.ContactVisibleInIF
            && candidate.ShellVzSettled < -MinCollisionSpeed
            && Math.Abs(candidate.ShellVzSettled - ExpectedInelasticVz) < SettledTolerance
            && Math.Abs(candidate.PlayerVzSettled - ExpectedInelasticVz) < SettledTolerance;

        // 接触信息必须在写速度之前可见：候选路线在 IF 入口看到接触并于同一帧锁存，且该帧无写入。
        result.ContactVisibleBeforeWrite =
            candidate.LatchFrame >= 0
            && candidate.LatchFrame == candidate.ImpactFrame
            && candidate.LatchReason == "if_contact"
            && candidate.WritesAfterContact == 0;

        // 锁存后不再写车道目标，速度保持物理结果。
        result.LatchPreservesImpulse =
            candidate.WritesAfterContact == 0
            && Math.Abs(candidate.ShellVzSettled - ExpectedInelasticVz) < SettledTolerance;

        result.CustomIntegratorNoGravity =
            gravityOn.ShellFall < GravityDropMax
            && gravityOff.ShellFall > GravityDropMin;

        // 负对照：不锁存时我们确实能覆盖物理结果（说明上面的断言不是空转）。
        result.OverwriteDemonstrated =
            noLatch.WritesAfterContact > 0
            && !float.IsNaN(noLatch.OverwriteEntryVzMin)
            && noLatch.OverwriteEntryVzMin < -MinCollisionSpeed;

        result.CallbackOrderDocumented = FindOrderEvidence(timeline, 1, out string orderNote);
        if (result.CallbackOrderDocumented) result.Evidence.Add(orderNote);

        // 最差情形（PP 写 + 仅信号锁存）：接触后仍被写回 +8 至少一次，则说明"信号锁存"路线不可用。
        if (worstCase.WritesAfterContact > 0)
        {
            result.Evidence.Add(
                $"worst-case run3 (PP-write + signal-latch): {worstCase.WritesAfterContact} lane writes after contact, " +
                $"entry vz before overwrite = {Fmt(worstCase.OverwriteEntryVzMin)} m/s, " +
                $"signal frame={worstCase.ShellSignalFrame}, impact frame={worstCase.ImpactFrame}");
        }

        if (!result.CustomFiniteMass)
        {
            result.Verdict = "不可行";
            result.Summary =
                "custom_integrator=true 下未观察到有限质量碰撞响应（壳被撞后速度没有按动量守恒改变），" +
                "当前 4.8/Jolt 组合不能把 custom integrator 当作'保留碰撞响应'的壳。";
        }
        else if (!result.ContactVisibleBeforeWrite || !result.LatchPreservesImpulse
                 || !result.CustomIntegratorNoGravity)
        {
            result.Verdict = "需修正";
            var missing = new List<string>();
            if (!result.ContactVisibleBeforeWrite) missing.Add("contact-not-visible-before-write");
            if (!result.LatchPreservesImpulse) missing.Add("latch-does-not-preserve-impulse");
            if (!result.CustomIntegratorNoGravity) missing.Add("custom-integrator-gravity-unexpected");
            result.Summary = "custom integrator 保留了碰撞响应，但时序/语义与设计假设不完全一致：" +
                             string.Join(", ", missing);
        }
        else
        {
            result.Verdict = "可行";
            result.Summary =
                "custom_integrator=true 保留有限质量碰撞响应；接触在 _IntegrateForces 入口可见，" +
                "先锁存后不写即可保住 Jolt 解出的首次冲量；custom integrator 同时屏蔽默认重力。";
        }

        if (!result.BaselineFiniteMass)
        {
            result.Evidence.Add("WARNING: baseline(custom=false) 也不符合理论完全非弹性终速，" +
                $"shell settled={Fmt(baseline.ShellVzSettled)} expected={Fmt(ExpectedInelasticVz)}");
        }
    }

    private static bool FindOrderEvidence(P0Timeline timeline, int run, out string note)
    {
        note = "";
        var frames = timeline.Samples.Where(s => s.Run == run).Select(s => s.Frame).Distinct().OrderBy(f => f);
        foreach (int frame in frames)
        {
            P0Sample? shellPp = timeline.Samples.FirstOrDefault(
                s => s.Run == run && s.Frame == frame && s.Body == "shell" && s.Phase == "PP");
            P0Sample? shellIf = timeline.Samples.FirstOrDefault(
                s => s.Run == run && s.Frame == frame && s.Body == "shell" && s.Phase == "IF");
            P0Sample? playerPp = timeline.Samples.FirstOrDefault(
                s => s.Run == run && s.Frame == frame && s.Body == "player" && s.Phase == "PP");
            if (!shellPp.HasValue || !shellIf.HasValue || !playerPp.HasValue) continue;

            P0Sample? playerIf = timeline.Samples.FirstOrDefault(
                s => s.Run == run && s.Frame == frame && s.Body == "player" && s.Phase == "IF");
            string order = shellPp.Value.Order < shellIf.Value.Order
                ? "_PhysicsProcess 先于 _IntegrateForces（同一物理帧）"
                : "_IntegrateForces 先于 _PhysicsProcess（同一物理帧）";
            note = $"[P0.0] order @f={frame}: shell.PP=#{shellPp.Value.Order} player.PP=#{playerPp.Value.Order} " +
                   $"shell.IF=#{shellIf.Value.Order} player.IF=#{(playerIf.HasValue ? playerIf.Value.Order : 0)}" +
                   $" => {order}";
            return true;
        }
        return false;
    }

    // --------------------------------------------------------------- report

    private static void PrintReport(P0ProbeResult result, P0Timeline timeline)
    {
        GD.Print("[P0.0] ===== Godot/Jolt callback & custom_integrator probe =====");
        GD.Print($"[P0.0] engine={Engine.GetVersionInfo()["string"]} physics_frames={Engine.GetPhysicsFrames()} " +
                 $"expected_inelastic_vz={ExpectedInelasticVz:F3}");

        foreach (P0ProbeRunResult r in result.Runs)
        {
            GD.Print($"[P0.0] run{r.Run} {r.Name}");
            GD.Print($"[P0.0]   custom={r.CustomIntegrator} impactFrame={r.ImpactFrame} signalFrame={r.ShellSignalFrame} " +
                     $"latchFrame={r.LatchFrame}({r.LatchReason})");
            GD.Print($"[P0.0]   contacts@impact: PP={r.PContactsAtImpact} IF={r.FContactsAtImpact} " +
                     $"impulseZ@impact={Fmt(r.ImpulseZAtImpact)} N*s");
            GD.Print($"[P0.0]   shellVz: before={Fmt(r.ShellVzBefore)} atImpact={Fmt(r.ShellVzAtImpact)} " +
                     $"settled={Fmt(r.ShellVzSettled)} end={Fmt(r.ShellVzEnd)}");
            GD.Print($"[P0.0]   playerVz: before={Fmt(r.PlayerVzBefore)} atImpact={Fmt(r.PlayerVzAtImpact)} " +
                     $"settled={Fmt(r.PlayerVzSettled)} end={Fmt(r.PlayerVzEnd)}");
            GD.Print($"[P0.0]   momentumDelta={Fmt(r.MomentumDelta)} kg*m/s, writesAfterContact={r.WritesAfterContact}, " +
                     $"overwriteEntryVzMin={Fmt(r.OverwriteEntryVzMin)}");
            if (!string.IsNullOrEmpty(r.Notes)) GD.Print($"[P0.0]   notes: {r.Notes}");
        }

        // 关键窗口日志：撞击前后各 2 帧（如果发生过接触）。
        foreach (P0ProbeRunResult r in result.Runs)
        {
            if (r.ImpactFrame < 0) continue;
            GD.Print($"[P0.0] --- run{r.Run} window f={r.ImpactFrame - 2}..f={r.ImpactFrame + 3} ---");
            timeline.PrintWindow(r.Run, r.ImpactFrame - 2, r.ImpactFrame + 3,
                "PP", "IF", "IFW", "PPW", "SIG", "LATCH");
        }

        // 负对照窗口：不锁存时撞击后若干帧的覆盖全过程。
        P0ProbeRunResult noLatch = result.Runs[3];
        if (noLatch.ImpactFrame >= 0)
        {
            GD.Print($"[P0.0] --- run4 (negative control) window f={noLatch.ImpactFrame}..f={noLatch.ImpactFrame + 3} ---");
            timeline.PrintWindow(4, noLatch.ImpactFrame, noLatch.ImpactFrame + 3, "IF", "IFW", "PP");
        }

        foreach (string line in result.Evidence) GD.Print(line);

        GD.Print($"[P0.0] checks: baselineFiniteMass={result.BaselineFiniteMass} " +
                 $"customFiniteMass={result.CustomFiniteMass} contactVisibleBeforeWrite={result.ContactVisibleBeforeWrite} " +
                 $"latchPreservesImpulse={result.LatchPreservesImpulse} customIntegratorNoGravity={result.CustomIntegratorNoGravity} " +
                 $"overwriteDemonstrated={result.OverwriteDemonstrated} callbackOrderDocumented={result.CallbackOrderDocumented}");
        GD.Print($"[P0.0] VERDICT: {result.Verdict}");
        GD.Print($"[P0.0] REASON: {result.Summary}");
    }

    // ---------------------------------------------------------------- world

    private static P0ProbeBody CreateBody(Node parent, P0Timeline timeline, int run, string tag,
        float mass, Vector3 size, bool customIntegrator, bool laneDrive)
    {
        var body = new P0ProbeBody
        {
            Name = tag,
            Tag = tag,
            Timeline = timeline,
            Run = run,
            LaneDrive = laneDrive,
            Mass = mass,
            CustomIntegrator = customIntegrator,
            Freeze = false,
            CanSleep = false,
            ContactMonitor = true,
            MaxContactsReported = 8,
            ContinuousCd = true,
            GravityScale = 0f,
            LinearDamp = 0f,
            AngularDamp = 0f,
            LinearDampMode = RigidBody3D.DampMode.Replace,
            AngularDampMode = RigidBody3D.DampMode.Replace,
            CollisionLayer = WorldPhysicsLayers.Vehicle,
            CollisionMask = WorldPhysicsLayers.Road | WorldPhysicsLayers.Vehicle,
            PhysicsMaterialOverride = new PhysicsMaterial { Friction = 0f, Bounce = 0f },
        };
        body.AddChild(new CollisionShape3D
        {
            Name = "Shape",
            Shape = new BoxShape3D { Size = size },
        });
        parent.AddChild(body);
        return body;
    }

    private static void AddGround(Node3D parent)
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

    // ---------------------------------------------------------------- utils

    private static async Task WaitPhysics(Node host, int frames)
    {
        for (int i = 0; i < frames; i++)
        {
            await host.ToSignal(host.GetTree(), SceneTree.SignalName.PhysicsFrame);
        }
    }

    private static string Fmt(float value) => float.IsNaN(value) ? "n/a" : value.ToString("F3");

    private static bool EnvBool(string name)
    {
        string? raw = System.Environment.GetEnvironmentVariable(name);
        return !string.IsNullOrWhiteSpace(raw) && raw != "0" && !raw.Equals("false", StringComparison.OrdinalIgnoreCase);
    }
}
