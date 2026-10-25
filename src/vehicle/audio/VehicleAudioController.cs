using System;
using System.Collections.Generic;
using System.Text;
using BusDriver.Audio;
using BusDriver.Core;
using BusDriver.Core.Audio;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// 一辆可发声车辆的声音组合器（P0）：读取 <see cref="PlayerVehicleAudioSource"/> 的步末快照，
/// 推进 <see cref="EngineAudioModel"/>，驱动发动机分层循环、喇叭持续声、开关门一次性声，并负责
/// Profile/素材/Voice 预算/暂停/销毁生命周期。
///
/// <para><b>状态机</b>：Unbound → Loading → Priming → Audible ↔ Virtualized → Releasing → Disposed。
/// 虚拟化时停止播放、释放主声部但仍低频跟踪当前状态；恢复时以当前状态淡入，不补播旧瞬态。</para>
///
/// <para><b>降级</b>：任何素材缺失/解码失败/voice 被拒都只让对应声部静音（记录在 debug 报告），
/// 绝不抛给车辆加载或物理。所有挂点/素材均为 P0 近似，不代表已验证车型声纹。</para>
/// </summary>
public partial class VehicleAudioController : Node3D {
    /// <summary>内部播放状态（对外用 <see cref="StateName"/> 字符串）。</summary>
    private enum PlaybackState {
        Unbound = 0,
        Loading = 1,
        Priming = 2,
        Audible = 3,
        Virtualized = 4,
        Releasing = 5,
        Disposed = 6,
    }

    private const int PrimaryVoicePriority = 20;
    private const int HornVoicePriority = 10;
    private const int DoorVoicePriority = 8;
    private const float VoiceRetrySeconds = 0.5f;
    private const float EngineStopGain = 0.002f;
    private const float HornFadeSeconds = 0.05f;
    private const float FastFadeSeconds = 0.04f;
    private const int MaxDegradeReasons = 10;

    // P0 mount approximations on the vehicle-local frame (+Z forward, -X right). No verified locators
    // exist for these yet, so they are deliberately generic and documented in the debug report.
    private static readonly Vector3 EngineMountLocal = new(0f, 0.8f, -1.2f);
    private static readonly Vector3 HornMountLocal = new(0f, 0.95f, 2.4f);
    private static readonly Vector3 DoorMountLocal = new(-1.2f, 0.9f, 1.0f);

    private sealed class EngineLayerVoice {
        public CompiledEngineAudioLayer Config = null!;
        public AudioStreamPlayer3D Player = null!;
        public AudioStream? Stream;
        public float CurrentGain;
        public float CurrentPitch = 1f;

        public bool Available => Stream != null;
    }

    private VehicleController? _vehicle;
    private AudioWorld? _world;
    private AudioWorld? _worldOverride;

    /// <summary>The world if it is still a valid Godot object (null during scene teardown).</summary>
    private AudioWorld? LiveWorld =>
        _world != null && GodotObject.IsInstanceValid(_world) ? _world : null;
    private CompiledVehicleAudioProfile? _profileOverride;
    private CompiledVehicleAudioProfile? _profile;
    private PlayerVehicleAudioSource? _source;
    private EngineAudioModel? _engineModel;

    private readonly List<EngineLayerVoice> _layers = new();
    private readonly List<string> _degradeReasons = new();
    private Node3D? _engineRoot;
    private AudioStreamPlayer3D? _hornPlayer;
    private AudioStream? _hornStream;
    private AudioStreamPlayer3D? _doorOpenPlayer;
    private AudioStreamPlayer3D? _doorClosePlayer;
    private AudioStream? _doorOpenStream;
    private AudioStream? _doorCloseStream;
    private EngineGeneratorVoice? _generatorVoice;

    private AudioVoiceTicket _primaryTicket;
    private AudioVoiceTicket _hornTicket;
    private AudioVoiceTicket _doorOpenTicket;
    private AudioVoiceTicket _doorCloseTicket;

    private PlaybackState _state = PlaybackState.Unbound;
    private string _stateReason = "";
    private VehicleAudioProfileLoadStatus _profileStatus;
    private string _profileMessage = "";
    private VehicleAudioFrame _frame;
    private bool _hasFrame;
    private bool _initialized;
    private bool _disposed;
    private bool _muted;
    private bool _paused;
    private bool _pendingDiscontinuity;
    private float _hornGain;
    private float _hornHeldSeconds;
    private float _generatorGain;
    private float _voiceRetryTimer;
    private int _doorEventCount;
    private int _gearChangeEvents;
    private double _processSeconds;

    // ---------------------------------------------------------------- public API

    /// <summary>本车声音输入采集器（未初始化时为 null）。</summary>
    public PlayerVehicleAudioSource? Source => _source;

    /// <summary>当前编译后的声音配置（加载失败时仍是可用的内置回退配置）。</summary>
    public CompiledVehicleAudioProfile? Profile => _profile;

    /// <summary>配置来源状态。</summary>
    public VehicleAudioProfileLoadStatus ProfileStatus => _profileStatus;

    /// <summary>配置来源的一次性诊断文本。</summary>
    public string ProfileMessage => _profileMessage;

    /// <summary>本车当前是否处于可听状态（headless 下不代表真的可听）。</summary>
    public bool IsAudible { get; private set; }

    /// <summary>状态机名称：Unbound/Loading/Priming/Audible/Virtualized/Releasing/Disposed。</summary>
    public string StateName => _state.ToString();

    /// <summary>当前状态的补充原因（空 = 正常）。</summary>
    public string StateReason => _stateReason;

    /// <summary>本控制器当前持有的声部数。</summary>
    public int ActiveVoiceCount {
        get {
            int count = 0;
            if (_primaryTicket.IsValid) {
                count++;
            }
            if (_hornTicket.IsValid) {
                count++;
            }
            if (_doorOpenTicket.IsValid) {
                count++;
            }
            if (_doorCloseTicket.IsValid) {
                count++;
            }
            return count;
        }
    }

    /// <summary>模型平滑后的发动机转速（rpm）。</summary>
    public float EngineRpm { get; private set; }

    /// <summary>燃烧负载代理 0..1。</summary>
    public float CombustionLoad01 { get; private set; }

    /// <summary>发动机层最大线性增益（0..1，含淡入淡出）。</summary>
    public float LastEngineGain { get; private set; }

    /// <summary>发动机层音高倍率（1 = 原始）。</summary>
    public float LastEnginePitch { get; private set; } = 1f;

    /// <summary>喇叭循环当前是否在播放。</summary>
    public bool IsHornPlaying { get; private set; }

    /// <summary>已消费的开关门事件数。</summary>
    public int DoorEventCount => _doorEventCount;

    /// <summary>已采集的物理步数（来自 source）。</summary>
    public int CaptureCount => _source != null ? (int)Math.Min(_source.CaptureCount, int.MaxValue) : 0;

    /// <summary>已消费的挡位变化事件数。</summary>
    public int GearChangeEventCount => _gearChangeEvents;

    /// <summary>发动机声音层数量（Profile 中的层数，含缺素材的层）。</summary>
    public int EngineLayerCount => _layers.Count;

    /// <summary>第 <paramref name="index"/> 层的配置 Id（越界返回空串）。</summary>
    public string GetEngineLayerId(int index) =>
        index >= 0 && index < _layers.Count ? _layers[index].Config.Id : "";

    /// <summary>第 <paramref name="index"/> 层当前线性增益（含播放层淡入淡出；越界 = 0）。</summary>
    public float GetEngineLayerGain(int index) =>
        index >= 0 && index < _layers.Count ? _layers[index].CurrentGain : 0f;

    /// <summary>第 <paramref name="index"/> 层当前播放音高倍率（越界 = 1）。</summary>
    public float GetEngineLayerPitch(int index) =>
        index >= 0 && index < _layers.Count ? _layers[index].CurrentPitch : 1f;

    /// <summary>第 <paramref name="index"/> 层素材是否可用（VFS 中存在且解码成功）。</summary>
    public bool IsEngineLayerAvailable(int index) =>
        index >= 0 && index < _layers.Count && _layers[index].Available;

    /// <summary>第 <paramref name="index"/> 层播放器当前是否在播放。</summary>
    public bool IsEngineLayerPlaying(int index) =>
        index >= 0 && index < _layers.Count
        && _layers[index].Player != null
        && GodotObject.IsInstanceValid(_layers[index].Player)
        && _layers[index].Player.Playing;

    /// <summary>发动机各层单行状态（值与 <see cref="BuildDebugReport"/> 的 engineLayers 段一致）。</summary>
    public string BuildLayerDebugLine() {
        var sb = new StringBuilder(160);
        for (int i = 0; i < _layers.Count; i++) {
            EngineLayerVoice voice = _layers[i];
            if (i > 0) {
                sb.Append(" | ");
            }
            sb.Append(voice.Config.Id.Length > 0 ? voice.Config.Id : $"layer{i}")
              .Append('(').Append(voice.Config.Kind).Append(')')
              .Append(voice.Available ? " ok" : " missing")
              .Append(" gain=").Append(voice.CurrentGain.ToString("0.000"))
              .Append(" pitch=").Append(voice.CurrentPitch.ToString("0.000"))
              .Append(IsEngineLayerPlaying(i) ? " PLAY" : " stop");
        }
        return sb.ToString();
    }

    /// <summary>
    /// 为一辆车创建并挂接声音控制器（幂等：已有则返回现有实例）。仅应在非挂车、有发动机的车辆上调用；
    /// 任何失败都由 <see cref="VehicleLoader"/> 外层 try/catch 兜底，不影响车辆加载。
    /// </summary>
    public static VehicleAudioController? Attach(
        VehicleController vehicle,
        AudioWorld? world = null,
        CompiledVehicleAudioProfile? profileOverride = null) {
        if (vehicle == null || !GodotObject.IsInstanceValid(vehicle)) {
            return null;
        }
        VehicleAudioController? existing = Find(vehicle);
        if (existing != null) {
            if (world != null && existing._worldOverride == null) {
                existing._worldOverride = world;
            }
            return existing;
        }
        var controller = new VehicleAudioController {
            Name = "VehicleAudio",
            _vehicle = vehicle,
            _worldOverride = world,
            _profileOverride = profileOverride,
        };
        vehicle.AddChild(controller);
        return controller;
    }

    /// <summary>查找某车辆上的声音控制器。</summary>
    public static VehicleAudioController? Find(VehicleController vehicle) {
        if (vehicle == null || !GodotObject.IsInstanceValid(vehicle)) {
            return null;
        }
        foreach (Node child in vehicle.GetChildren()) {
            if (child is VehicleAudioController controller) {
                return controller;
            }
        }
        return null;
    }

    /// <summary>
    /// 世界纪元变化（世界重建/切换）：重建 source 实体键并标记不连续。由
    /// <see cref="AudioWorld.SetWorldEpoch"/> 广播，外部一般不需要直接调用。
    /// </summary>
    internal void OnWorldEpochChanged(int worldEpoch) {
        if (_disposed) {
            return;
        }
        try {
            if (_vehicle != null && GodotObject.IsInstanceValid(_vehicle) && _world != null) {
                _source?.Dispose();
                _source = new PlayerVehicleAudioSource(
                    _vehicle,
                    new AudioEntityKey(VehicleAudioSourceKind.PlayerVehicle, worldEpoch,
                        _world.AllocateEntityId(), 0));
            }
        } catch (Exception e) {
            AudioWorld.WarnOnce("ctrl-epoch:" + GetInstanceId(), $"audio source re-key failed: {e.Message}");
        }
        MarkDiscontinuity($"world epoch {worldEpoch}");
    }

    /// <summary>标记不连续（传送/重生/世界重建）：重建平滑基准、丢弃待播瞬态、按当前状态重定喇叭。</summary>
    public void MarkDiscontinuity(string reason) {
        if (_disposed) {
            return;
        }
        _pendingDiscontinuity = true;
        try {
            _source?.MarkDiscontinuity(reason);
        } catch (Exception e) {
            AudioWorld.WarnOnce("ctrl-disc:" + GetInstanceId(), $"MarkDiscontinuity failed: {e.Message}");
        }
    }

    /// <summary>静音/取消静音（与暂停独立；静音时释放播放并虚拟化）。</summary>
    public void SetMuted(bool muted) {
        if (_muted == muted) {
            return;
        }
        _muted = muted;
        if (muted) {
            IsAudible = false;
            SetState(PlaybackState.Virtualized, "muted");
            // Muting means silence: do not let a door one-shot keep sounding.
            StopDoorPlayback(true);
        } else {
            SetState(PlaybackState.Priming, "unmuted");
        }
    }

    /// <summary>多行调试报告：状态、profile、模型、各层播放器、喇叭/门/生成器、降级原因。</summary>
    public string BuildDebugReport() {
        var sb = new StringBuilder(384);
        string vehicleName = _vehicle != null && GodotObject.IsInstanceValid(_vehicle) ? _vehicle.Name : "<freed>";
        sb.Append("VehicleAudio[").Append(vehicleName).Append("] state=").Append(StateName);
        if (_stateReason.Length > 0) {
            sb.Append(" reason='").Append(_stateReason).Append('\'');
        }
        sb.Append(" audible=").Append(IsAudible)
          .Append(" muted=").Append(_muted)
          .Append(" paused=").Append(_paused)
          .Append(" voices=").Append(ActiveVoiceCount)
          .Append(" captures=").Append(CaptureCount)
          .Append(" doorEvents=").Append(_doorEventCount)
          .Append(" gearEvents=").Append(_gearChangeEvents)
          .Append(" t=").Append(_processSeconds.ToString("0.0")).Append('s')
          .AppendLine();

        CompiledVehicleAudioProfile? profile = _profile;
        if (profile != null) {
            sb.Append("  profile=").Append(profile.ProfileId)
              .Append(" status=").Append(_profileStatus)
              .Append(" fidelity=").Append(profile.Fidelity)
              .Append(" layers=").Append(profile.Engine.Layers.Count)
              .Append(" fallback=").Append(profile.AllowGenericEngineFallback)
              .Append(" msg='").Append(_profileMessage).Append('\'').AppendLine();
        }

        sb.Append("  model: rpm=").Append(EngineRpm.ToString("0"))
          .Append(" load=").Append(CombustionLoad01.ToString("0.000"))
          .Append(" overrun=").Append(_engineModel?.OverrunLoad01.ToString("0.000") ?? "-")
          .Append(" exhaust=").Append(_engineModel?.ExhaustBrakeLoad01.ToString("0.000") ?? "-")
          .Append(" shaftW=").Append(_engineModel?.ShaftPowerW.ToString("0") ?? "-")
          .Append(" gain=").Append(LastEngineGain.ToString("0.000"))
          .Append(" pitch=").Append(LastEnginePitch.ToString("0.000")).AppendLine();

        sb.Append("  engineLayers: ");
        if (_layers.Count == 0) {
            sb.Append("(none)");
        }
        for (int i = 0; i < _layers.Count; i++) {
            EngineLayerVoice voice = _layers[i];
            if (i > 0) {
                sb.Append(" | ");
            }
            sb.Append(voice.Config.Id.Length > 0 ? voice.Config.Id : $"layer{i}")
                 .Append('(').Append(voice.Config.Kind).Append(')')
                 .Append(voice.Available ? " ok" : " missing")
                 .Append(" gain=").Append(voice.CurrentGain.ToString("0.000"))
                 .Append(" pitch=").Append(voice.CurrentPitch.ToString("0.000"))
                 .Append(voice.Player.Playing ? " PLAY" : " stop");
        }
        sb.AppendLine();

        sb.Append("  horn=").Append(IsHornPlaying)
          .Append(" held=").Append(_frame.HornHeld)
          .Append(" gain=").Append(_hornGain.ToString("0.000"))
          .Append(" stream=").Append(_hornStream != null ? "ok" : "missing")
          .Append(" holdTimer=").Append(_hornHeldSeconds.ToString("0.00"))
          .AppendLine();
        sb.Append("  doors: openEvents=").Append(_doorEventCount)
          .Append(" openStream=").Append(_doorOpenStream != null ? "ok" : "missing")
          .Append(" closeStream=").Append(_doorCloseStream != null ? "ok" : "missing")
          .Append(" openPlaying=").Append(_doorOpenPlayer?.Playing == true)
          .Append(" closePlaying=").Append(_doorClosePlayer?.Playing == true)
          .AppendLine();
        if (_generatorVoice != null) {
            sb.Append("  ").Append(_generatorVoice.BuildDebugLine()).AppendLine();
        }
        if (_degradeReasons.Count > 0) {
            sb.Append("  degraded: ").Append(string.Join("; ", _degradeReasons)).AppendLine();
        }
        sb.AppendLine("  limits: headless Dummy driver has no physical audio output (captured-PCM/mixing and " +
                      "continuous consumption were observed in this environment; real-device " +
                      "audibility/latency are unverified); 3D players need a current Camera3D listener " +
                      "(AudioListener3D-only produced silence); mount points are generic P0 approximations " +
                      "(engine/horn/door), not verified locators.");
        return sb.ToString();
    }

    // ---------------------------------------------------------------- lifecycle

    public override void _Ready() {
        ProcessMode = ProcessModeEnum.Always;
        Initialize();
    }

    public override void _Process(double delta) {
        if (_disposed || _state is PlaybackState.Disposed or PlaybackState.Releasing) {
            return;
        }
        float dt = (float)Math.Clamp(delta, 0.0005, 0.1);
        _processSeconds += dt;
        try {
            UpdatePause(dt);
            if (LiveWorld == null) {
                _world = _worldOverride ?? AudioWorld.EnsureFor(this);
            }
            DrainEvents();
            CaptureFrame();
            if (_state == PlaybackState.Loading) {
                return;
            }
            UpdateEngineModel(dt);
            UpdatePlaybackState(dt);
            bool allow = IsAudible && !_paused && !_muted && LiveWorld is { } liveWorld && liveWorld.IsUsable();
            UpdateEnginePlayers(dt, allow);
            UpdateHorn(dt, allow);
            UpdateGenerator(dt, allow);
            MaybeReleasePrimaryVoice();
        } catch (Exception e) {
            AudioWorld.WarnOnce("ctrl-process:" + GetInstanceId(), $"audio controller process failed (vehicle muted): {e.Message}");
            IsAudible = false;
            SetState(PlaybackState.Virtualized, "process error");
            StopAllPlayback(true);
        }
    }

    public override void _ExitTree() {
        if (_disposed) {
            return;
        }
        _disposed = true;
        _state = PlaybackState.Releasing;
        try {
            StopAllPlayback(true);
            _source?.Dispose();
            _source = null;
            if (LiveWorld is { } world) {
                world.UnregisterController(this);
                world.ReleaseVoicesForOwner(this);
            }
            _world = null;
            _engineModel = null;
            _layers.Clear();
            _state = PlaybackState.Disposed;
        } catch (Exception e) {
            AudioWorld.WarnOnce("ctrl-exit:" + GetInstanceId(), $"audio controller teardown failed: {e.Message}");
            _state = PlaybackState.Disposed;
        }
    }

    private void Initialize() {
        if (_initialized) {
            return;
        }
        _initialized = true;
        try {
            _state = PlaybackState.Loading;
            _vehicle ??= GetParent() as VehicleController;
            if (_vehicle == null) {
                SetState(PlaybackState.Unbound, "not attached to a VehicleController");
                return;
            }

            _world = _worldOverride ?? AudioWorld.EnsureFor(this);
            _world.RegisterController(this);
            ProcessMode = ProcessModeEnum.Always;

            VehicleAudioProfileLoadResult result = LoadProfile();
            _profile = result.Profile;
            _profileStatus = result.Status;
            _profileMessage = result.Message;
            _source = new PlayerVehicleAudioSource(
                _vehicle,
                new AudioEntityKey(VehicleAudioSourceKind.PlayerVehicle, _world.WorldEpoch,
                    _world.AllocateEntityId(), 0));

            BuildVoices();
            SetState(PlaybackState.Priming, "");
            if (AudioWorld.LogEnabled) {
                GD.Print($"[VehicleAudio] {_vehicle.Name}: profile={_profile.ProfileId} status={_profileStatus} " +
                         $"layers={_layers.Count} audibleCapable={HasPlayableEngineSource()} msg='{_profileMessage}'");
            }
        } catch (Exception e) {
            AudioWorld.WarnOnce("ctrl-init:" + GetInstanceId(), $"audio controller init failed (vehicle keeps loading): {e.Message}");
            SetState(PlaybackState.Virtualized, "init failed");
        }
    }

    private VehicleAudioProfileLoadResult LoadProfile() {
        if (_profileOverride != null) {
            return new VehicleAudioProfileLoadResult {
                Profile = _profileOverride,
                Status = VehicleAudioProfileLoadStatus.LoadedFromVfs,
                Message = "profile override supplied by caller",
                VfsPath = "",
            };
        }
        string? profileId = null;
        try {
            string? env = System.Environment.GetEnvironmentVariable("BUSDRIVER_AUDIO_PROFILE");
            if (!string.IsNullOrWhiteSpace(env)) {
                profileId = env.Trim();
            }
        } catch {
            profileId = null;
        }
        return VehicleAudioProfile.Load(GamePaths.Vfs, profileId);
    }

    private void BuildVoices() {
        if (_profile == null || _world == null) {
            return;
        }
        CompiledVehicleAudioProfile profile = _profile;
        string bus = AudioWorld.VehiclesBusName;

        _engineModel = new EngineAudioModel(profile.Engine);
        _engineRoot = new Node3D { Name = "EngineMount", Position = EngineMountLocal };
        AddChild(_engineRoot);

        for (int i = 0; i < profile.Engine.Layers.Count; i++) {
            CompiledEngineAudioLayer layer = profile.Engine.Layers[i];
            AudioStream? stream = ResolveSampleStream(layer.SampleId, null, $"engine layer {layer.Id}");
            _engineModel.SetLayerAvailable(i, stream != null);
            var player = new AudioStreamPlayer3D {
                Name = $"EngineLayer{i}",
                Bus = bus,
                Stream = stream,
                VolumeDb = -80f,
                PitchScale = 1f,
                MaxPolyphony = 1,
                DopplerTracking = AudioStreamPlayer3D.DopplerTrackingEnum.Disabled,
                UnitSize = 10f,
                MaxDistance = 150f,
            };
            _engineRoot.AddChild(player);
            _layers.Add(new EngineLayerVoice { Config = layer, Player = player, Stream = stream });
        }

        // Horn sustain loop.
        if (!string.IsNullOrEmpty(profile.Horn.SampleId)) {
            _hornStream = ResolveSampleStream(profile.Horn.SampleId, true, "horn");
            if (_hornStream != null) {
                _hornPlayer = new AudioStreamPlayer3D {
                    Name = "Horn",
                    Position = HornMountLocal,
                    Bus = bus,
                    Stream = _hornStream,
                    VolumeDb = -80f,
                    PitchScale = 1f,
                    MaxPolyphony = 1,
                    DopplerTracking = AudioStreamPlayer3D.DopplerTrackingEnum.Disabled,
                    UnitSize = 12f,
                    MaxDistance = 200f,
                };
                AddChild(_hornPlayer);
            }
        }
        if (_hornStream == null) {
            AddDegradeReason("horn sample unavailable -> horn silent");
        }

        // Door one-shots (open/close).
        (_doorOpenStream, _doorOpenPlayer) = CreateDoorVoice(profile.Door.OpenSampleId, "DoorOpen");
        (_doorCloseStream, _doorClosePlayer) = CreateDoorVoice(profile.Door.CloseSampleId, "DoorClose");

        // Optional generic synth fallback when every engine loop sample is missing.
        bool anyEngineLayer = false;
        foreach (EngineLayerVoice voice in _layers) {
            anyEngineLayer |= voice.Stream != null;
        }
        if (!anyEngineLayer) {
            if (profile.AllowGenericEngineFallback) {
                _generatorVoice = new EngineGeneratorVoice(this, bus, EngineMountLocal);
                AddDegradeReason("no engine loop samples -> generic synth fallback (not a real engine voice)");
            } else if (_layers.Count > 0) {
                AddDegradeReason("all engine loop samples missing -> engine silent");
            }
        }
    }

    private (AudioStream? Stream, AudioStreamPlayer3D? Player) CreateDoorVoice(string sampleId, string name) {
        if (string.IsNullOrEmpty(sampleId) || _profile == null || _world == null) {
            AddDegradeReason($"{name} sample id missing in profile");
            return (null, null);
        }
        AudioStream? stream = ResolveSampleStream(sampleId, false, name);
        if (stream == null) {
            return (null, null);
        }
        var player = new AudioStreamPlayer3D {
            Name = name,
            Position = DoorMountLocal,
            Bus = AudioWorld.VehiclesBusName,
            Stream = stream,
            VolumeDb = -80f,
            PitchScale = 1f,
            MaxPolyphony = 1,
            DopplerTracking = AudioStreamPlayer3D.DopplerTrackingEnum.Disabled,
            UnitSize = 8f,
            MaxDistance = 120f,
        };
        player.Finished += name == "DoorOpen" ? OnDoorOpenFinished : OnDoorCloseFinished;
        AddChild(player);
        return (stream, player);
    }

    private AudioStream? ResolveSampleStream(string sampleId, bool? looped, string context) {
        if (_profile == null || _world == null) {
            return null;
        }
        CompiledAudioSample? sample = _profile.FindSample(sampleId);
        if (sample == null) {
            AddDegradeReason($"{context}: sample id '{sampleId}' not in profile");
            return null;
        }
        if (!sample.Available) {
            AddDegradeReason($"{context}: sample missing in VFS ({sample.VfsPath})");
            return null;
        }
        bool useLoop = looped ?? sample.Looped;
        AudioStream? stream = _world.Assets.TryGet(sample.VfsPath, useLoop, out string error);
        if (stream == null) {
            AddDegradeReason($"{context}: {error}");
        }
        return stream;
    }

    // ---------------------------------------------------------------- per-frame

    private void UpdatePause(float dt) {
        bool paused = false;
        try {
            SceneTree? tree = GetTree();
            paused = tree != null && tree.Paused;
        } catch {
            paused = false;
        }
        if (paused == _paused) {
            return;
        }
        _paused = paused;
        if (paused) {
            IsAudible = false;
            SetState(PlaybackState.Virtualized, "paused");
            // Short one-shots must not keep playing while the simulation is paused.
            StopDoorPlayback(true);
        } else {
            SetState(PlaybackState.Priming, "unpaused");
        }
        if (AudioWorld.LogEnabled) {
            AudioWorld.LogOnce("pause:" + GetInstanceId() + paused,
                $"{_vehicle?.Name} audio {(paused ? "paused" : "resumed")}");
        }
    }

    private void CaptureFrame() {
        if (_source == null) {
            return;
        }
        VehicleAudioFrame frame = _frame;
        if (_source.TryCapture(ref frame)) {
            _frame = frame;
            _hasFrame = true;
        }
    }

    private void DrainEvents() {
        if (_source == null) {
            return;
        }
        Span<VehicleAudioEvent> buffer = stackalloc VehicleAudioEvent[16];
        while (true) {
            int drained = _source.DrainEvents(buffer);
            for (int i = 0; i < drained; i++) {
                HandleEvent(buffer[i]);
            }
            if (drained < buffer.Length) {
                return;
            }
        }
    }

    private void HandleEvent(in VehicleAudioEvent item) {
        switch (item.Kind) {
            case VehicleAudioEventKind.DoorOpening:
                _doorEventCount++;
                TryPlayDoor(_doorOpenPlayer, _doorOpenStream, ref _doorOpenTicket);
                break;
            case VehicleAudioEventKind.DoorClosing:
                _doorEventCount++;
                TryPlayDoor(_doorClosePlayer, _doorCloseStream, ref _doorCloseTicket);
                break;
            case VehicleAudioEventKind.GearChanged:
                _gearChangeEvents++;
                break;
            case VehicleAudioEventKind.Discontinuity:
                _pendingDiscontinuity = true;
                break;
            case VehicleAudioEventKind.HornStart:
            case VehicleAudioEventKind.HornEnd:
            default:
                // Horn level is authoritative from the snapshot; edges only improve timing.
                break;
        }
    }

    private void UpdateEngineModel(float dt) {
        if (_engineModel == null || !_hasFrame) {
            return;
        }
        if (_pendingDiscontinuity) {
            _pendingDiscontinuity = false;
            _engineModel.UpdateDiscontinuous(_frame.Engine, dt);
            HandleDiscontinuitySideEffects();
        } else {
            _engineModel.Update(_frame.Engine, dt);
        }
        EngineRpm = _engineModel.SmoothedRpm;
        CombustionLoad01 = _engineModel.CombustionLoad01;
    }

    private void HandleDiscontinuitySideEffects() {
        // Transients must not survive a teleport/respawn: no door ghost, no held horn ghost.
        StopDoorPlayback(true);
        _hornHeldSeconds = 0f;
        if (!_frame.HornHeld) {
            _hornGain = 0f;
            StopHornPlayback(true);
        }
        _generatorVoice?.ResetDsp();
    }

    private void UpdatePlaybackState(float dt) {
        if (_disposed || _state is PlaybackState.Disposed or PlaybackState.Releasing) {
            return;
        }
        AudioWorld? world = LiveWorld;
        if (world == null) {
            SetState(PlaybackState.Virtualized, "no AudioWorld");
            return;
        }
        if (_source == null) {
            SetState(PlaybackState.Virtualized, "no capture source");
            return;
        }
        if (!world.IsUsable()) {
            SetState(PlaybackState.Virtualized, _muted ? "muted" : "audio disabled");
            return;
        }
        if (_paused) {
            SetState(PlaybackState.Virtualized, "paused");
            return;
        }
        if (_muted) {
            SetState(PlaybackState.Virtualized, "muted");
            return;
        }
        if (!HasPlayableEngineSource()) {
            SetState(PlaybackState.Virtualized, "no playable engine samples");
            return;
        }

        switch (_state) {
            case PlaybackState.Priming:
                if (_source.CaptureCount == 0) {
                    return;
                }
                if (AcquirePrimaryVoice()) {
                    SetState(PlaybackState.Audible, "");
                } else {
                    _voiceRetryTimer = VoiceRetrySeconds;
                    SetState(PlaybackState.Virtualized, "voice budget full");
                }
                break;
            case PlaybackState.Virtualized:
                _voiceRetryTimer -= dt;
                if (_voiceRetryTimer > 0f) {
                    return;
                }
                if (AcquirePrimaryVoice()) {
                    SetState(PlaybackState.Audible, "");
                } else {
                    _voiceRetryTimer = VoiceRetrySeconds;
                }
                break;
            case PlaybackState.Audible:
                if (!_primaryTicket.IsValid) {
                    SetState(PlaybackState.Priming, "primary voice released");
                }
                break;
        }
    }

    private void UpdateEnginePlayers(float dt, bool allow) {
        float fade = _profile != null ? MathF.Max(_profile.Mix.LayerFadeSeconds, 0.02f) : 0.12f;
        if (_paused || _muted) {
            // Pause/mute must actually stop playback, so use a fast fade instead of the mix fade.
            fade = MathF.Min(fade, FastFadeSeconds);
        }
        float engineGainDb = _profile?.Mix.EngineGainDb ?? 0f;
        float masterGainDb = _profile?.Mix.MasterGainDb ?? 0f;
        float maxGain = 0f;
        float pitch = 1f;

        for (int i = 0; i < _layers.Count; i++) {
            EngineLayerVoice voice = _layers[i];
            EngineAudioLayerOutput output = _engineModel?.GetLayerOutput(i) ?? default;
            bool available = voice.Available && output.Available;
            float target = allow && available ? EngineAudioDerivation.Clamp01(output.Gain01) : 0f;
            voice.CurrentGain = AudioSmoothing.Toward(voice.CurrentGain, target, dt, fade);
            voice.CurrentPitch = available ? AudioSmoothing.ClampPitch(output.PitchScale) : 1f;

            float db = AudioSmoothing.LinearToDbClamped(voice.CurrentGain) + engineGainDb + masterGainDb;
            voice.Player.VolumeDb = Math.Clamp(db, -80f, 6f);
            voice.Player.PitchScale = voice.CurrentPitch;

            bool shouldPlay = allow
                              && available
                              && _primaryTicket.IsValid
                              && voice.CurrentGain > MathF.Max(EngineStopGain, voice.Config.AudibleThreshold * 0.5f);
            if (shouldPlay) {
                if (!voice.Player.Playing) {
                    voice.Player.Play();
                }
            } else if (voice.Player.Playing && voice.CurrentGain <= EngineStopGain) {
                // Not audible any more: keep sounding while the gain fades, stop below the threshold.
                voice.Player.VolumeDb = -80f;
                voice.Player.Stop();
            }

            if (voice.CurrentGain > maxGain) {
                maxGain = voice.CurrentGain;
                pitch = voice.CurrentPitch;
            }
        }

        LastEngineGain = maxGain;
        LastEnginePitch = pitch;
        if (_engineModel != null) {
            EngineRpm = _engineModel.SmoothedRpm;
            CombustionLoad01 = _engineModel.CombustionLoad01;
        }
    }

    private void UpdateHorn(float dt, bool allow) {
        if (_hornPlayer == null || _hornStream == null || _profile == null) {
            IsHornPlaying = false;
            return;
        }

        if (_frame.HornHeld) {
            _hornHeldSeconds += dt;
        } else {
            _hornHeldSeconds = 0f;
        }

        bool wanted = allow && _frame.HornHeld;
        float maxHold = _profile.Horn.MaxHoldSeconds;
        if (wanted && maxHold > 0f && _hornHeldSeconds > maxHold) {
            wanted = false;
            AudioWorld.LogOnce("horn-hold:" + GetInstanceId(),
                $"{_vehicle?.Name} horn hold limit {maxHold:0.0}s reached; stopping until released");
        }

        float hornLinear = AudioSmoothing.Finite(
            EngineAudioDerivation.DbToLinear(_profile.Horn.GainDb + _profile.Mix.MasterGainDb), 0.1f);
        float hornFade = _paused || _muted ? MathF.Min(HornFadeSeconds, FastFadeSeconds) : HornFadeSeconds;
        _hornGain = AudioSmoothing.Toward(_hornGain, wanted ? hornLinear : 0f, dt, hornFade);

        if (_hornGain > EngineStopGain && (wanted || _hornPlayer.Playing)) {
            if (!_hornTicket.IsValid && wanted && LiveWorld is { } hornWorld) {
                _hornTicket = hornWorld.AcquireVoice(this, HornVoicePriority);
                if (!_hornTicket.IsValid) {
                    AddDegradeReasonOnce("horn voice denied by global budget");
                }
            }
            if (wanted && _hornTicket.IsValid) {
                if (!_hornPlayer.Playing) {
                    _hornPlayer.Play();
                }
                _hornPlayer.VolumeDb = Math.Clamp(
                    AudioSmoothing.LinearToDbClamped(_hornGain), -80f, 6f);
            } else {
                // Releasing: fade current loop down, stop when inaudible.
                _hornPlayer.VolumeDb = Math.Clamp(
                    AudioSmoothing.LinearToDbClamped(_hornGain), -80f, 6f);
            }
        }

        if (!wanted && _hornGain <= EngineStopGain) {
            if (_hornPlayer.Playing) {
                _hornPlayer.Stop();
            }
            ReleaseHornVoice();
        }

        IsHornPlaying = _hornPlayer.Playing;
    }

    private void UpdateGenerator(float dt, bool allow) {
        if (_generatorVoice == null || _profile == null) {
            return;
        }
        float fade = MathF.Max(_profile.Mix.LayerFadeSeconds, 0.02f);
        float engineGainDb = _profile.Mix.EngineGainDb;
        float masterGainDb = _profile.Mix.MasterGainDb;
        bool wantRunning = allow && IsAudible;

        if (wantRunning) {
            if (!_generatorVoice.IsStarted) {
                int rate = (int)MathF.Round(AudioServer.GetMixRate());
                if (!_generatorVoice.Start(rate > 0 ? rate : 48000)) {
                    AddDegradeReasonOnce($"generic engine fallback failed: {_generatorVoice.LastError}");
                    return;
                }
                _generatorGain = 0f;
            }
            _generatorGain = AudioSmoothing.Toward(_generatorGain, 1f, dt, fade);
            _generatorVoice.Tick(EngineRpm, CombustionLoad01);
            AudioStreamPlayer3D? player = _generatorVoice.Player;
            if (player != null && GodotObject.IsInstanceValid(player)) {
                player.VolumeDb = Math.Clamp(
                    AudioSmoothing.LinearToDbClamped(_generatorGain) + engineGainDb + masterGainDb,
                    -80f, 6f);
            }
        } else {
            _generatorGain = AudioSmoothing.Toward(_generatorGain, 0f, dt, fade);
            AudioStreamPlayer3D? player = _generatorVoice.Player;
            if (player != null && GodotObject.IsInstanceValid(player)) {
                player.VolumeDb = Math.Clamp(
                    AudioSmoothing.LinearToDbClamped(_generatorGain) + engineGainDb + masterGainDb,
                    -80f, 6f);
            }
            if (_generatorGain <= EngineStopGain && _generatorVoice.IsStarted) {
                _generatorVoice.Stop();
            }
        }
    }

    private void MaybeReleasePrimaryVoice() {
        if (!_primaryTicket.IsValid || _state == PlaybackState.Audible) {
            return;
        }
        if (AnyEngineGainAbove(EngineStopGain) || _generatorVoice is { IsStarted: true }) {
            return;
        }
        ReleasePrimaryVoice();
    }

    // ---------------------------------------------------------------- helpers

    private bool HasPlayableEngineSource() {
        if (_generatorVoice != null) {
            return true;
        }
        foreach (EngineLayerVoice voice in _layers) {
            if (voice.Stream != null) {
                return true;
            }
        }
        return false;
    }

    private bool AnyEngineGainAbove(float threshold) {
        foreach (EngineLayerVoice voice in _layers) {
            if (voice.CurrentGain > threshold) {
                return true;
            }
        }
        return false;
    }

    private bool AcquirePrimaryVoice() {
        if (_primaryTicket.IsValid) {
            return true;
        }
        AudioWorld? world = LiveWorld;
        if (world == null || !world.IsUsable()) {
            return false;
        }
        _primaryTicket = world.AcquireVoice(this, PrimaryVoicePriority);
        if (!_primaryTicket.IsValid) {
            AddDegradeReasonOnce("primary engine voice denied by global budget");
        }
        return _primaryTicket.IsValid;
    }

    private void ReleasePrimaryVoice() {
        if (_primaryTicket.IsValid) {
            LiveWorld?.ReleaseVoice(_primaryTicket);
            _primaryTicket = default;
        }
    }

    private void SetState(PlaybackState next, string reason) {
        if (_disposed && next != PlaybackState.Disposed && next != PlaybackState.Releasing) {
            return;
        }
        PlaybackState previous = _state;
        bool changed = previous != next;
        _state = next;
        if (reason.Length > 0) {
            _stateReason = reason;
        } else if (changed) {
            _stateReason = "";
        }
        IsAudible = next == PlaybackState.Audible;
        if (changed && AudioWorld.LogEnabled) {
            AudioWorld.LogOnce("state:" + GetInstanceId() + ':' + next,
                $"{_vehicle?.Name} audio {previous} -> {next}" +
                (reason.Length > 0 ? $" ({reason})" : ""));
        }
        if (next != PlaybackState.Audible) {
            // Generator voice only runs while audible; engine/horn players fade then stop.
            if (_generatorVoice is { IsStarted: true } && next is PlaybackState.Disposed or PlaybackState.Releasing) {
                _generatorVoice.Stop();
            }
        }
    }

    private void TryPlayDoor(AudioStreamPlayer3D? player, AudioStream? stream, ref AudioVoiceTicket ticket) {
        AudioWorld? world = LiveWorld;
        if (player == null || stream == null || world == null || !world.IsUsable()) {
            return;
        }
        if (_paused || _muted || _state != PlaybackState.Audible) {
            return;
        }
        if (ticket.IsValid) {
            world.ReleaseVoice(ticket);
            ticket = default;
        }
        if (player.Playing) {
            player.Stop();
        }
        ticket = world.AcquireVoice(this, DoorVoicePriority);
        if (!ticket.IsValid) {
            AddDegradeReasonOnce("door voice denied by global budget");
            return;
        }
        if (_profile != null) {
            player.VolumeDb = Math.Clamp(
                _profile.Door.GainDb + _profile.Mix.MasterGainDb, -80f, 6f);
        }
        player.Play();
    }

    private void OnDoorOpenFinished() {
        if (LiveWorld is { } world && _doorOpenTicket.IsValid) {
            world.ReleaseVoice(_doorOpenTicket);
        }
        _doorOpenTicket = default;
    }

    private void OnDoorCloseFinished() {
        if (LiveWorld is { } world && _doorCloseTicket.IsValid) {
            world.ReleaseVoice(_doorCloseTicket);
        }
        _doorCloseTicket = default;
    }

    private void ReleaseHornVoice() {
        if (_hornTicket.IsValid) {
            LiveWorld?.ReleaseVoice(_hornTicket);
            _hornTicket = default;
        }
    }

    private void StopHornPlayback(bool releaseVoice) {
        if (_hornPlayer != null && GodotObject.IsInstanceValid(_hornPlayer) && _hornPlayer.Playing) {
            _hornPlayer.VolumeDb = -80f;
            _hornPlayer.Stop();
        }
        IsHornPlaying = false;
        if (releaseVoice) {
            ReleaseHornVoice();
        }
    }

    private void StopDoorPlayback(bool releaseVoices) {
        if (_doorOpenPlayer != null && GodotObject.IsInstanceValid(_doorOpenPlayer) && _doorOpenPlayer.Playing) {
            _doorOpenPlayer.Stop();
        }
        if (_doorClosePlayer != null && GodotObject.IsInstanceValid(_doorClosePlayer) && _doorClosePlayer.Playing) {
            _doorClosePlayer.Stop();
        }
        if (releaseVoices) {
            AudioWorld? world = LiveWorld;
            if (world != null) {
                world.ReleaseVoice(_doorOpenTicket);
                world.ReleaseVoice(_doorCloseTicket);
            }
            _doorOpenTicket = default;
            _doorCloseTicket = default;
        }
    }

    private void StopAllPlayback(bool releaseVoices) {
        if (_engineRoot != null && GodotObject.IsInstanceValid(_engineRoot)) {
            foreach (EngineLayerVoice voice in _layers) {
                if (voice.Player != null && GodotObject.IsInstanceValid(voice.Player)) {
                    voice.Player.Stop();
                }
                voice.CurrentGain = 0f;
            }
        }
        StopHornPlayback(releaseVoices);
        StopDoorPlayback(releaseVoices);
        _generatorVoice?.Stop();
        if (releaseVoices) {
            ReleasePrimaryVoice();
        }
        IsAudible = false;
    }

    private void AddDegradeReason(string reason) {
        if (string.IsNullOrEmpty(reason) || _degradeReasons.Contains(reason)) {
            return;
        }
        if (_degradeReasons.Count >= MaxDegradeReasons) {
            return;
        }
        _degradeReasons.Add(reason);
        AudioWorld.WarnOnce("degrade:" + _profile?.ProfileId + ':' + reason,
            $"{_vehicle?.Name} audio degraded: {reason}");
    }

    private void AddDegradeReasonOnce(string reason) => AddDegradeReason(reason);
}
