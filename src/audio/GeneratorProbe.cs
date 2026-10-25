using System;
using System.Runtime.InteropServices;
using BusDriver.Core.Audio;
using Godot;

namespace BusDriver.Audio;

/// <summary>
/// <see cref="AudioStreamGenerator"/> 运行探针：用 <see cref="EngineFallbackSynth"/> 生成 PCM，
/// 每渲染帧按“真实容量 − 当前空位”闭环补水，并统计真实容量、提交/消费帧、Skips、欠载与错误。
///
/// <para><b>用途</b>：验证锁定版本 Godot 4.8 beta1 的生成器行为（Play→playback 就绪时序、
/// Span PushBuffer、容量、暂停/停止/销毁），给 Lead 提供“headless 下音频时钟是否推进”的实测数字。
/// 它不是电驱/实车声音，也不代表真实声卡延迟。</para>
///
/// <para><b>headless 环境事实（实测）</b>：<c>--headless</c> 使用 Dummy 音频驱动，<b>没有物理音频输出</b>；
/// 但本环境实测表明捕获 PCM/混音路径与持续消费可以工作：主循环按真实时间推进时消费可持续进行
/// （0.5 s 墙钟消费约 24570 帧，期望约 22050），主循环不受实时节流时则表现为突发推进（阻塞主线程
/// 250 ms 期间消费 0 帧，恢复后一次消费整段）。因此 headless 可验证 PushBuffer/容量/Skips/停止路径
/// 与“音频时钟是否推进”，<b>不能</b>验证真实设备上的可听性、延迟或混音质量。另外 3D 播放器需要
/// 当前 Camera3D 作为 listener（仅 AudioListener3D 的 headless 场景实测 3D 播放器全静音）。</para>
///
/// <para><b>无分配热路径</b>：block 缓冲与 DSP 状态在 <see cref="Start"/> 时一次性分配，每帧只
/// 通过 <c>MemoryMarshal.Cast</c> 把 <c>Vector2[]</c> 当作交错 float 交给合成器，不 new 数组。</para>
/// </summary>
public partial class GeneratorProbe : Node {
    private const float DefaultBufferSeconds = 0.12f;
    private const int DefaultBlockFrames = 512;
    private const int MaxBlocksPerFrame = 8;

    private AudioStreamPlayer? _player;
    private AudioStreamGenerator? _generator;
    private AudioStreamGeneratorPlayback? _playback;
    private EngineFallbackSynth? _synth;
    private Vector2[] _block = Array.Empty<Vector2>();
    private GeneratorProbeMetrics _metrics;
    private float _rpm;
    private float _load01;
    private bool _running;
    private bool _warmupComplete;
    private ulong _playStartMs;
    private bool _probeStarted;

    /// <summary>是否正在运行（playback 可能仍在等待就绪；看 <see cref="Metrics"/> 的容量）。</summary>
    public bool IsRunning => _running;

    /// <summary>最近一次测量快照（值类型副本）。</summary>
    public GeneratorProbeMetrics Metrics => _metrics;

    public override void _Ready() {
        ProcessMode = ProcessModeEnum.Always;
        SetProcess(false);
    }

    /// <summary>
    /// 开始探针。返回 false 表示创建/播放失败（原因见 <see cref="GeneratorProbeMetrics.LastError"/>）。
    /// 重复调用会先停止旧实例再重开。
    /// </summary>
    public bool Start(float bufferSeconds = DefaultBufferSeconds, int blockFrames = DefaultBlockFrames,
        int? mixRate = null) {
        Stop();
        try {
            int rate = mixRate ?? (int)MathF.Round(AudioServer.GetMixRate());
            if (rate <= 0) {
                rate = 48000;
            }
            rate = Math.Clamp(rate, 8000, 192000);
            int block = Math.Clamp(blockFrames, 64, 8192);
            float buffer = float.IsFinite(bufferSeconds)
                ? Math.Clamp(bufferSeconds, 0.04f, 0.5f)
                : DefaultBufferSeconds;

            _generator = new AudioStreamGenerator {
                MixRateMode = AudioStreamGenerator.AudioStreamGeneratorMixRate.Custom,
                MixRate = rate,
                BufferLength = buffer,
            };
            _synth = new EngineFallbackSynth(rate);
            _block = new Vector2[block];

            _player ??= new AudioStreamPlayer { Name = "ProbePlayer" };
            if (!_player.IsInsideTree()) {
                AddChild(_player);
            }
            _player.Stop();
            _player.Stream = _generator;
            _player.VolumeDb = -12f;
            _player.Bus = AudioServer.GetBusIndex(AudioWorld.VehiclesBusName) >= 0
                ? AudioWorld.VehiclesBusName
                : "Master";

            _playback = null;
            _warmupComplete = false;
            _probeStarted = true;
            _metrics = new GeneratorProbeMetrics {
                Running = true,
                MixRate = rate,
                BufferLengthSeconds = buffer,
                BlockFrames = block,
                LastError = "",
            };
            _playStartMs = Time.GetTicksMsec();
            _running = true;
            SetProcess(true);
            _player.Play();
            if (AudioWorld.LogEnabled) {
                GD.Print($"[VehicleAudio] GeneratorProbe.Start rate={rate}Hz block={block} buffer={buffer:0.000}s bus={_player.Bus}");
            }
            return true;
        } catch (Exception e) {
            Fail($"Start failed: {e.GetType().Name}: {e.Message}");
            return false;
        }
    }

    /// <summary>停止并清空生成器缓冲；不销毁节点，可再次 <see cref="Start"/>。</summary>
    public void Stop() {
        _running = false;
        _metrics.Running = false;
        SetProcess(false);
        // Stop + detach the stream: Godot frees the generator playback and its queue. clear_buffer()
        // is deliberately not called because it asserts while the playback is still marked active
        // (the audio thread flips that flag asynchronously after stop).
        try {
            if (_player != null && GodotObject.IsInstanceValid(_player)) {
                _player.Stop();
                _player.Stream = null;
            }
        } catch (Exception e) {
            AudioWorld.WarnOnce("probe-stop:" + e.Message, $"GeneratorProbe player stop failed: {e.Message}");
        }
        _playback = null;
        _generator = null;
    }

    /// <summary>设置合成器控制输入（rpm / 负载 0..1）。可在任意时刻调用。</summary>
    public void SetEngineControl(float rpm, float load01) {
        _rpm = float.IsFinite(rpm) ? MathF.Max(0f, rpm) : 0f;
        _load01 = float.IsFinite(load01) ? Math.Clamp(load01, 0f, 1f) : 0f;
    }

    public override void _Process(double delta) {
        if (!_running) {
            return;
        }
        try {
            if (_player == null || !GodotObject.IsInstanceValid(_player)) {
                Fail("player freed while running");
                return;
            }

            if (_playback == null) {
                if (!_player.HasStreamPlayback()) {
                    if (!_player.Playing) {
                        Fail("player stopped before playback became available");
                    }
                    return;
                }
                if (_player.GetStreamPlayback() is not AudioStreamGeneratorPlayback playback) {
                    Fail("stream playback is not AudioStreamGeneratorPlayback");
                    return;
                }
                _playback = playback;
                _metrics.CapacityFrames = Math.Max(0, playback.GetFramesAvailable());
                _metrics.TargetQueuedFrames = ComputeTargetQueuedFrames(_metrics.CapacityFrames);
                _metrics.SkipsTotal = playback.GetSkips();
                _metrics.PlaybackReadyMs = Time.GetTicksMsec() - _playStartMs;
                if (AudioWorld.LogEnabled) {
                    GD.Print($"[VehicleAudio] GeneratorProbe playback ready in {_metrics.PlaybackReadyMs:0}ms " +
                             $"capacity={_metrics.CapacityFrames}f target={_metrics.TargetQueuedFrames}f rate={_metrics.MixRate}Hz");
                }
            }

            Pump();
        } catch (Exception e) {
            Fail($"_Process: {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>合成器设定时间累计（调试用）。</summary>
    public double RenderedSeconds => _metrics.RenderedSeconds;

    /// <summary>单行调试输出（包含容量/提交/消费/Skips/欠载）。</summary>
    public string BuildDebugLine() {
        GeneratorProbeMetrics m = _metrics;
        return $"GeneratorProbe running={m.Running} mix={m.MixRate}Hz buf={m.BufferLengthSeconds:0.000}s " +
               $"block={m.BlockFrames} cap={m.CapacityFrames}f queued={m.QueuedFrames}/{m.TargetQueuedFrames} " +
               $"pushed={m.FramesPushed}f consumed~{m.FramesConsumedApprox}f rendered={m.RenderedSeconds:0.000}s " +
               $"skips={m.SkipsTotal}(+{m.SkipsDelta}) resets={m.SkipsResets} underruns={m.UnderrunBlocks} " +
               $"pushFail={m.PushFailures} ready={m.PlaybackReadyMs:0}ms err='{m.LastError}'";
    }

    public override void _ExitTree() {
        Stop();
    }

    private void Pump() {
        AudioStreamGeneratorPlayback? playback = _playback;
        EngineFallbackSynth? synth = _synth;
        if (playback == null || synth == null || !GodotObject.IsInstanceValid(playback)) {
            return;
        }

        int capacity = _metrics.CapacityFrames;
        int target = _metrics.TargetQueuedFrames;
        int blockFrames = _metrics.BlockFrames;
        bool underrunThisFrame = false;

        for (int i = 0; i < MaxBlocksPerFrame; i++) {
            int free = playback.GetFramesAvailable();
            if (free <= 0) {
                break;
            }
            int queued = capacity > 0 ? Math.Max(0, capacity - free) : 0;
            _metrics.QueuedFrames = queued;
            if (!_warmupComplete && queued >= target) {
                _warmupComplete = true;
            }
            if (queued >= target) {
                break;
            }
            if (!underrunThisFrame && _warmupComplete && queued == 0) {
                _metrics.UnderrunBlocks++;
                underrunThisFrame = true;
            }

            int want = Math.Max(1, target - queued);
            int frames = Math.Min(want, Math.Min(blockFrames, free));
            if (frames <= 0) {
                break;
            }

            if (!playback.CanPushBuffer(frames)) {
                _metrics.PushFailures++;
                break;
            }

            Span<float> interleaved = MemoryMarshal.Cast<Vector2, float>(_block.AsSpan(0, frames));
            synth.SetControl(_rpm, _load01);
            synth.Render(interleaved);

            if (!playback.PushBuffer(_block.AsSpan(0, frames))) {
                _metrics.PushFailures++;
                break;
            }
            _metrics.FramesPushed += frames;
            _metrics.BlocksPushed++;
        }

        int freeAfter = Math.Max(0, playback.GetFramesAvailable());
        _metrics.QueuedFrames = capacity > 0 ? Math.Max(0, capacity - freeAfter) : 0;
        if (_metrics.QueuedFrames >= target) {
            _warmupComplete = true;
        }

        int skips = playback.GetSkips();
        if (skips >= _metrics.SkipsTotal) {
            _metrics.SkipsDelta = skips - _metrics.SkipsTotal;
        } else {
            _metrics.SkipsDelta = 0;
            _metrics.SkipsResets++;
        }
        _metrics.SkipsTotal = skips;
    }

    private static int ComputeTargetQueuedFrames(int capacityFrames) {
        if (capacityFrames <= 0) {
            return 0;
        }
        // The design suggests a ~40–80 ms water level; use half the measured capacity, clamped.
        return Math.Clamp(capacityFrames / 2, 256, Math.Max(256, capacityFrames - 256));
    }

    private void Fail(string message) {
        _metrics.LastError = message;
        _metrics.Running = false;
        _running = false;
        SetProcess(false);
        AudioWorld.WarnOnce("probe:" + message, $"GeneratorProbe: {message}");
        try {
            if (_player != null && GodotObject.IsInstanceValid(_player)) {
                _player.Stop();
                _player.Stream = null;
            }
        } catch {
            // Ignore teardown errors: the probe is already failed.
        }
        _playback = null;
    }
}
