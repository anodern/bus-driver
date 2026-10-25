namespace BusDriver.Audio;

/// <summary>
/// 音频声部租约（voice 预算）。由 <see cref="AudioWorld.AcquireVoice"/> 发放、由
/// <see cref="AudioWorld.ReleaseVoice"/> 归还。
///
/// <para><b>语义</b>：<see cref="Granted"/> 为 false 时 <see cref="Slot"/> 为 -1，调用方必须静音降级；
/// 授权后 <see cref="Slot"/> 唯一标识本次租约。<see cref="IsValid"/> 表示“可在当前帧按此租约播放/归还”。
/// 租约不持有 <c>Node</c> 强引用，也不应跨场景/世界纪元缓存。</para>
///
/// <para>P0 不实现抢占：声部满时直接拒绝（返回未授权），由调用方做虚拟化/静音降级。这样不会出现
/// “被抢占者稍后误归还新持有者”的悬空释放问题。</para>
/// </summary>
public readonly struct AudioVoiceTicket {
    /// <summary>未授权的空租约。</summary>
    public static readonly AudioVoiceTicket None = default;

    public AudioVoiceTicket(bool granted, int slot, int priority) {
        Granted = granted && slot >= 0;
        Slot = Granted ? slot : -1;
        Priority = priority;
    }

    /// <summary>是否获得声部。</summary>
    public bool Granted { get; }

    /// <summary>声部槽号（未授权 = -1）。</summary>
    public int Slot { get; }

    /// <summary>申请时给出的优先级（仅用于调试/统计，P0 不做抢占排序）。</summary>
    public int Priority { get; }

    /// <summary>可用于播放或归还。</summary>
    public bool IsValid => Granted && Slot >= 0;

    public override string ToString() =>
        IsValid ? $"voice#{Slot}(p{Priority})" : "voice(none)";
}
