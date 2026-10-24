using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Godot;

namespace BusDriver.Traffic.Dev.P0;

/// <summary>
/// 一个逐物理步采样点。P0.0 探针用它记录"谁先跑、看到什么状态、写了什么"。
/// </summary>
public readonly record struct P0Sample(
    int Run,
    int Frame,
    int Order,          // 全局单调递增序号：同一物理帧内回调先后顺序由它体现
    string Phase,       // PP=_PhysicsProcess / IF=_IntegrateForces / PPW=写后 / IFW=写后 / SIG=body_entered / LATCH
    string Body,        // shell / player
    Vector3 Velocity,   // 该回调入口看到的速度
    Vector3 Position,   // 该回调入口看到的位置
    int Contacts,       // PhysicsDirectBodyState3D.GetContactCount() 或 RigidBody3D.GetContactCount()
    Vector3 Impulse,    // 该帧接触冲量之和（GetContactImpulse 求和；PP 回调里为 0，因为不在状态对象上）
    bool Latched,
    string Note);

/// <summary>
/// P0.0 逐物理步时间线：内存样本 + 可选 CSV 导出（BUSDRIVER_P0_LOG）。
/// 纯数据类，不依赖场景树；可由任意 P0 测试复用。
/// </summary>
public sealed class P0Timeline
{
    private readonly StringBuilder _csv = new();
    private int _order;

    public readonly List<P0Sample> Samples = new();

    /// <summary>true 时每个样本都即时打印（BUSDRIVER_P0_TRACE=1；日志量很大，只用于诊断）。</summary>
    public readonly bool TraceAll;

    public P0Timeline(bool traceAll = false)
    {
        TraceAll = traceAll;
        _csv.AppendLine("run,frame,order,phase,body,velX,velY,velZ,posX,posY,posZ,contacts,impX,impY,impZ,latched,note");
    }

    public void Add(int run, string body, string phase, Vector3 velocity, Vector3 position,
                    int contacts = 0, Vector3 impulse = default, bool latched = false, string note = "")
    {
        int frame = (int)Engine.GetPhysicsFrames();
        int order = ++_order;
        var sample = new P0Sample(run, frame, order, phase, body, velocity, position, contacts, impulse, latched, note);
        Samples.Add(sample);
        _csv.AppendLine(FormattableString.Invariant(
            $"{run},{frame},{order},{phase},{body},{velocity.X:F4},{velocity.Y:F4},{velocity.Z:F4},{position.X:F4},{position.Y:F4},{position.Z:F4},{contacts},{impulse.X:F4},{impulse.Y:F4},{impulse.Z:F4},{(latched ? 1 : 0)},{note}"));
        if (TraceAll) GD.Print(Format(sample));
    }

    public static string Format(P0Sample s) =>
        FormattableString.Invariant($"[P0.0] run{s.Run} f={s.Frame} #{s.Order} {s.Phase,-4} {s.Body,-6} ") +
        FormattableString.Invariant($"vel=({s.Velocity.X,7:F2},{s.Velocity.Y,6:F2},{s.Velocity.Z,7:F2}) ") +
        FormattableString.Invariant($"pos=({s.Position.X,6:F2},{s.Position.Y,5:F2},{s.Position.Z,7:F2}) ") +
        FormattableString.Invariant($"contacts={s.Contacts} imp=({s.Impulse.X,6:F1},{s.Impulse.Y,6:F1},{s.Impulse.Z,6:F1}) ") +
        FormattableString.Invariant($"latched={(s.Latched ? 1 : 0)} {s.Note}");

    /// <summary>打印某 run 在 [fromFrame, toFrame] 内的样本（带过滤，避免刷屏）。</summary>
    public void PrintWindow(int run, int fromFrame, int toFrame, params string[] phases)
    {
        foreach (var s in Samples)
        {
            if (s.Run != run || s.Frame < fromFrame || s.Frame > toFrame) continue;
            if (phases.Length > 0 && System.Array.IndexOf(phases, s.Phase) < 0) continue;
            GD.Print(Format(s));
        }
    }

    public void WriteCsv(string path) => System.IO.File.WriteAllText(path, _csv.ToString());
}
