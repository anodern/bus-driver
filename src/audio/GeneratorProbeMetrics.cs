namespace BusDriver.Audio;

/// <summary>
/// <see cref="GeneratorProbe"/> 的一次运行测量快照。
///
/// <para><b>口径</b>：<see cref="CapacityFrames"/> 是 playback 就绪后第一次读取
/// <c>GetFramesAvailable()</c> 得到的**真实可写容量帧**（不是 <c>BufferLength × Fs</c> 推算值）；
/// <see cref="QueuedFrames"/> 是“已提交 − 音频线程已消费”的近似（容量 − 当前空位）；
/// <see cref="FramesPushed"/> 是 C# 本轮实际提交的帧数；<see cref="FramesConsumedApprox"/> 是
/// 当前推定已被音频线程消费的帧数 —— 在 headless/dummy 驱动里，它是否增长就是“音频时钟是否在
/// 推进”的可测判据，但**不能**证明真实设备上的声音可听/延迟。</para>
/// </summary>
public struct GeneratorProbeMetrics {
    /// <summary>是否正在测量。</summary>
    public bool Running;

    /// <summary>生成器自定义采样率（Hz），来自 AudioServer.GetMixRate 或显式参数。</summary>
    public int MixRate;

    /// <summary>请求的 BufferLength（秒）。</summary>
    public float BufferLengthSeconds;

    /// <summary>每次 PushBuffer 的 block 帧数上限。</summary>
    public int BlockFrames;

    /// <summary>playback 就绪后测得的真实容量帧（未就绪 = 0）。</summary>
    public int CapacityFrames;

    /// <summary>当前排队帧数近似（容量 − 空位）。</summary>
    public int QueuedFrames;

    /// <summary>稳态目标排队帧数。</summary>
    public int TargetQueuedFrames;

    /// <summary>累计提交帧数（= 生成的音频时间 × Fs）。</summary>
    public long FramesPushed;

    /// <summary>累计成功 PushBuffer 次数。</summary>
    public long BlocksPushed;

    /// <summary><c>GetSkips()</c> 的累计值（当前 playback 自播放以来欠载次数）。</summary>
    public int SkipsTotal;

    /// <summary>相对上一次采样的 Skips 增量（检测到重播重置时为负，已被夹为 0 并记录重置）。</summary>
    public int SkipsDelta;

    /// <summary>Skips 计数器发生回退（playback 重建）的次数。</summary>
    public int SkipsResets;

    /// <summary>观测到的空缓冲（欠载）次数下界：仅当已预热且 <see cref="QueuedFrames"/> 为 0 时计一次。</summary>
    public int UnderrunBlocks;

    /// <summary>PushBuffer/CanPushBuffer 失败次数。</summary>
    public int PushFailures;

    /// <summary>Play 之后等待 playback 就绪的毫秒数（首次测得时写入）。</summary>
    public double PlaybackReadyMs;

    /// <summary>最近一次错误（空 = 无错误）。测量继续前应检查。</summary>
    public string LastError;

    /// <summary>推定已被音频线程消费的帧数（提交 − 排队）。增长即音频时钟在推进。</summary>
    public readonly long FramesConsumedApprox {
        get {
            long consumed = FramesPushed - QueuedFrames;
            return consumed > 0 ? consumed : 0;
        }
    }

    /// <summary>推定已渲染的音频时间（秒）。</summary>
    public readonly double RenderedSeconds => MixRate > 0 ? FramesPushed / (double)MixRate : 0.0;

    /// <summary>推定已消费的音频时间（秒）。</summary>
    public readonly double ConsumedSeconds => MixRate > 0 ? FramesConsumedApprox / (double)MixRate : 0.0;
}
