using System;
using System.Runtime.InteropServices;
using BusDriver.Core.Audio;
using Godot;

namespace BusDriver.Audio;

/// <summary>
/// 缺素材时的通用合成发动机声部（明确标 generic）：<see cref="AudioStreamGenerator"/> +
/// <see cref="AudioStreamPlayer3D"/> + <see cref="EngineFallbackSynth"/>。
///
/// <para>由 <c>VehicleAudioController</c> 在 Profile 明确允许回退且主循环素材全部缺失时启用；
/// 不是电驱/实车声纹。生成器自身 <c>PitchScale</c> 保持 1（转速已进入 DSP），多普勒交给空间层。</para>
///
/// <para>每渲染帧 <see cref="Tick"/> 一次，按真实容量闭环补水；停止时清空缓冲并释放 playback。
/// 首次 playback 就绪前安静等待，不做每帧轮询日志。</para>
/// </summary>
internal sealed class EngineGeneratorVoice {
    private const int MaxBlocksPerTick = 4;

    private readonly Node3D _parent;
    private readonly string _bus;
    private readonly Vector3 _localPosition;
    private AudioStreamPlayer3D? _player;
    private AudioStreamGenerator? _generator;
    private AudioStreamGeneratorPlayback? _playback;
    private EngineFallbackSynth? _synth;
    private Vector2[] _block = Array.Empty<Vector2>();
    private int _capacityFrames;
    private int _targetQueuedFrames;
    private int _mixRate;
    private long _framesPushed;
    private double _renderedSeconds;

    public EngineGeneratorVoice(Node3D parent, string bus, Vector3 localPosition = default) {
        _parent = parent ?? throw new ArgumentNullException(nameof(parent));
        _bus = string.IsNullOrWhiteSpace(bus) ? "Master" : bus;
        _localPosition = localPosition;
    }

    /// <summary>播放器节点（控制器用于设置音量/挂点；未创建时为 null）。</summary>
    public AudioStreamPlayer3D? Player => _player;

    public bool IsStarted { get; private set; }

    public bool IsPlaying => _player != null && GodotObject.IsInstanceValid(_player) && _player.Playing;

    public int CapacityFrames => _capacityFrames;

    public int QueuedFrames { get; private set; }

    public long FramesPushed => _framesPushed;

    public double RenderedSeconds => _renderedSeconds;

    public string LastError { get; private set; } = "";

    /// <summary>创建生成器并开始播放。失败返回 false（原因见 <see cref="LastError"/>）。</summary>
    public bool Start(int mixRate, float bufferSeconds = 0.12f, int blockFrames = 512) {
        Stop();
        try {
            int rate = mixRate > 0 ? mixRate : 48000;
            rate = Math.Clamp(rate, 8000, 192000);
            int block = Math.Clamp(blockFrames, 64, 8192);

            _generator = new AudioStreamGenerator {
                MixRateMode = AudioStreamGenerator.AudioStreamGeneratorMixRate.Custom,
                MixRate = rate,
                BufferLength = float.IsFinite(bufferSeconds)
                    ? Math.Clamp(bufferSeconds, 0.05f, 0.5f)
                    : 0.12f,
            };
            _synth = new EngineFallbackSynth(rate);
            _mixRate = rate;
            _block = new Vector2[block];

            _player ??= new AudioStreamPlayer3D {
                Name = "GeneratorEngine",
                Position = _localPosition,
                Bus = _bus,
                MaxPolyphony = 1,
                DopplerTracking = AudioStreamPlayer3D.DopplerTrackingEnum.Disabled,
                UnitSize = 8f,
                MaxDistance = 120f,
                VolumeDb = -80f,
            };
            if (!_player.IsInsideTree()) {
                _parent.AddChild(_player);
            }

            _player.Stop();
            _player.Stream = _generator;
            _playback = null;
            _capacityFrames = 0;
            _targetQueuedFrames = 0;
            IsStarted = true;
            LastError = "";
            _player.Play();
            return true;
        } catch (Exception e) {
            LastError = $"{e.GetType().Name}: {e.Message}";
            AudioWorld.WarnOnce("genvoice-start:" + LastError, $"generic engine generator failed to start: {LastError}");
            Stop();
            return false;
        }
    }

    /// <summary>推进一个渲染帧：等待 playback 就绪并按水位补水，同时应用 rpm/负载控制。</summary>
    public void Tick(float rpm, float load01) {
        if (!IsStarted || _synth == null || _player == null || !GodotObject.IsInstanceValid(_player)) {
            return;
        }
        try {
            if (_playback == null) {
                if (!_player.HasStreamPlayback()) {
                    if (!_player.Playing) {
                        LastError = "player stopped before playback was ready";
                        Stop();
                    }
                    return;
                }
                if (_player.GetStreamPlayback() is not AudioStreamGeneratorPlayback playback) {
                    LastError = "stream playback is not AudioStreamGeneratorPlayback";
                    Stop();
                    return;
                }
                _playback = playback;
                _capacityFrames = Math.Max(0, playback.GetFramesAvailable());
                _targetQueuedFrames = Math.Max(256, _capacityFrames / 2);
            }

            AudioStreamGeneratorPlayback? pb = _playback;
            if (pb == null || !GodotObject.IsInstanceValid(pb)) {
                return;
            }

            _synth.SetControl(rpm, load01);
            int capacity = _capacityFrames;
            int target = _targetQueuedFrames;
            int blockFrames = _block.Length;

            for (int i = 0; i < MaxBlocksPerTick; i++) {
                int free = pb.GetFramesAvailable();
                if (free <= 0) {
                    return;
                }
                int queued = capacity > 0 ? Math.Max(0, capacity - free) : 0;
                QueuedFrames = queued;
                if (queued >= target) {
                    return;
                }
                int frames = Math.Min(Math.Max(1, target - queued), Math.Min(blockFrames, free));
                if (frames <= 0) {
                    return;
                }
                if (!pb.CanPushBuffer(frames)) {
                    return;
                }
                Span<float> interleaved = MemoryMarshal.Cast<Vector2, float>(_block.AsSpan(0, frames));
                _synth.Render(interleaved);
                if (!pb.PushBuffer(_block.AsSpan(0, frames))) {
                    return;
                }
                _framesPushed += frames;
                if (_mixRate > 0) {
                    _renderedSeconds += frames / (double)_mixRate;
                }
                QueuedFrames = capacity - Math.Max(0, pb.GetFramesAvailable());
            }
        } catch (Exception e) {
            LastError = $"{e.GetType().Name}: {e.Message}";
            AudioWorld.WarnOnce("genvoice-tick:" + LastError, $"generic engine generator tick failed: {LastError}");
            Stop();
        }
    }

    /// <summary>停止、断开生成器流并丢弃 playback；可再次 Start。不抛异常。</summary>
    public void Stop() {
        IsStarted = false;
        // Stop + detach; clear_buffer() asserts while the playback is still active.
        try {
            if (_player != null && GodotObject.IsInstanceValid(_player)) {
                _player.Stop();
                _player.Stream = null;
            }
        } catch {
            // best effort teardown
        }
        _playback = null;
        _generator = null;
        _synth = null;
        QueuedFrames = 0;
        _capacityFrames = 0;
        _targetQueuedFrames = 0;
    }

    /// <summary>清空合成器相位/滤波/噪声状态（重生/恢复播放/传送后调用）。不停止播放。</summary>
    public void ResetDsp() {
        _synth?.Reset();
        _renderedSeconds = 0.0;
    }

    /// <summary>单行诊断。</summary>
    public string BuildDebugLine() {
        double secondsPerSecond = _capacityFrames > 0 ? (double)QueuedFrames / _capacityFrames : 0.0;
        return $"genericEngine started={IsStarted} playing={IsPlaying} cap={_capacityFrames}f queued={QueuedFrames}" +
               $" ({(int)(secondsPerSecond * 100)}% full) pushed={_framesPushed}f rendered={_renderedSeconds:0.00}s" +
               $" err='{LastError}'";
    }
}
