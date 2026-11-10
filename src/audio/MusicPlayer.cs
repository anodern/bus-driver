using Godot;

namespace BusDriver.Audio;

/// <summary>
/// 音乐播放占位（M1）：一条固定送到 <see cref="AudioBusService.MusicBus"/> 总线的
/// <see cref="AudioStreamPlayer"/>，音量由 <c>s_music_*</c> cvar 经
/// <see cref="AudioBusService"/> 控制。
///
/// 约定：
/// - 不自动播放——<see cref="SetMusic"/> 之前保持空转（M5 才提供真实素材）；
/// - 之后由场景/自动加载通过 <see cref="EnsureFor"/> 取得唯一实例，重复创建返回既有实例；
/// - 无素材时所有方法安全 no-op。
/// </summary>
public partial class MusicPlayer : Node {
    public const string NodeName = "MusicPlayer";
    public const string PlayerName = "MusicStream";
    public const float DefaultFadeSeconds = 0.6f;

    /// <summary>当前进程内的唯一实例（由 <see cref="EnsureFor"/> 创建/复用）。</summary>
    public static MusicPlayer? Instance { get; private set; }

    private AudioStreamPlayer? _player;
    private Tween? _fade;
    private bool _fading;
    private bool _pendingPlay;
    private bool _active;
    private float _volumeDb;

    /// <summary>底部音频播放器所用的总线名（恒为 Music）。</summary>
    public StringName Bus {
        get {
            EnsurePlayer();
            return _player?.Bus ?? new StringName(AudioBusService.MusicBus);
        }
    }

    /// <summary>该播放器确实路由到 Music 总线（自检钩子）。</summary>
    public bool UsesMusicBus => Bus.ToString() == AudioBusService.MusicBus;

    public bool IsPlaying => _player?.Playing ?? false;

    public AudioStream? Stream => _player?.Stream;

    /// <summary>目标音量（dB）。设置时立即写入播放器（除非正在淡入淡出）。</summary>
    public float VolumeDb {
        get => _volumeDb;
        set {
            _volumeDb = value;
            if (!_fading && _player != null) {
                _player.VolumeDb = value;
            }
        }
    }

    public override void _EnterTree() {
        if (Instance == null) {
            Instance = this;
            _active = true;
            return;
        }

        // 场景里已经有一个 MusicPlayer（或自动加载已建）：多余实例保持惰性，不抢 Instance。
        _active = false;
        GD.PushWarning($"[Audio] duplicate MusicPlayer '{Name}' ignored; already using '{Instance.Name}'.");
    }

    public override void _Ready() {
        if (!_active) {
            return;
        }

        AudioBusService.EnsureRuntimeBuses();
        EnsurePlayer();

        if (_pendingPlay && _player?.Stream != null) {
            _pendingPlay = false;
            _player.Play();
        }
    }

    public override void _ExitTree() {
        if (_active && ReferenceEquals(Instance, this)) {
            Instance = null;
        }
    }

    /// <summary>
    /// 幂等取得唯一的 <see cref="MusicPlayer"/>：已有实例直接返回，否则挂到
    /// <paramref name="context"/> 下（缺省挂到当前 <see cref="SceneTree"/> 根）。
    /// </summary>
    public static MusicPlayer EnsureFor(Node? context = null) {
        MusicPlayer? existing = Instance;
        if (existing != null && GodotObject.IsInstanceValid(existing)) {
            return existing;
        }

        Node? parent = context;
        if (parent == null || !GodotObject.IsInstanceValid(parent)) {
            parent = (Engine.GetMainLoop() as SceneTree)?.Root;
        }

        MusicPlayer created = new() { Name = NodeName };
        if (parent != null) {
            parent.AddChild(created);
        } else {
            GD.PushWarning("[Audio] MusicPlayer.EnsureFor: no SceneTree root; player is not inside the tree.");
        }
        return created;
    }

    /// <summary>
    /// 切换曲目。传 <c>null</c> 等价于停止并卸载曲目（<see cref="StopMusic"/> 只停止、保留
    /// <see cref="Stream"/>）；<paramref name="fade"/> 为 false 时立即生效。无素材时安全 no-op。
    /// </summary>
    public void SetMusic(AudioStream? stream, bool fade = true) {
        if (!_active) {
            return;
        }

        EnsurePlayer();
        if (_player == null) {
            return;
        }

        if (stream == null) {
            ClearMusic(fade);
            return;
        }

        if (ReferenceEquals(_player.Stream, stream) && _player.Playing) {
            return; // 同一曲目已在播放：不重启。
        }

        KillFade();
        _player.Stream = stream;

        if (!fade || !IsInsideTree()) {
            _player.VolumeDb = _volumeDb;
            PlayIfPossible();
            return;
        }

        _player.VolumeDb = AudioBusService.SilenceDb;
        PlayIfPossible();
        FadeTo(_volumeDb, DefaultFadeSeconds, null);
    }

    /// <summary>停止音乐；<paramref name="fade"/> 为 false 时立即停。</summary>
    public void StopMusic(bool fade = true) {
        if (!_active) {
            return;
        }

        EnsurePlayer();
        if (_player == null) {
            return;
        }

        if (!_player.Playing) {
            KillFade();
            _player.VolumeDb = _volumeDb;
            return;
        }

        if (!fade || !IsInsideTree()) {
            KillFade();
            _player.Stop();
            _player.VolumeDb = _volumeDb;
            return;
        }

        FadeTo(AudioBusService.SilenceDb, DefaultFadeSeconds, () => {
            if (_player == null) {
                return;
            }
            _player.Stop();
            _player.VolumeDb = _volumeDb;
        });
    }

    /// <summary><see cref="SetMusic"/> 传 null 的语义：停止并卸载曲目。</summary>
    private void ClearMusic(bool fade) {
        if (_player == null) {
            return;
        }

        if (!_player.Playing || !fade || !IsInsideTree()) {
            KillFade();
            _player.Stop();
            _player.Stream = null;
            _player.VolumeDb = _volumeDb;
            return;
        }

        FadeTo(AudioBusService.SilenceDb, DefaultFadeSeconds, () => {
            if (_player == null) {
                return;
            }
            _player.Stop();
            _player.Stream = null;
            _player.VolumeDb = _volumeDb;
        });
    }

    private void EnsurePlayer() {
        if (_player != null && GodotObject.IsInstanceValid(_player)) {
            return;
        }

        AudioBusService.EnsureRuntimeBuses();
        _player = new AudioStreamPlayer {
            Name = PlayerName,
            Bus = AudioBusService.MusicBus,
            VolumeDb = _volumeDb,
            ProcessMode = ProcessModeEnum.Always,
        };
        AddChild(_player);
    }

    private void PlayIfPossible() {
        if (_player == null) {
            return;
        }

        if (IsInsideTree()) {
            _pendingPlay = false;
            _player.Play();
        } else {
            _pendingPlay = true;
        }
    }

    private void FadeTo(float targetDb, float seconds, System.Action? onFinished) {
        if (_player == null) {
            onFinished?.Invoke();
            return;
        }

        KillFade();

        if (!IsInsideTree() || seconds <= 0f) {
            _player.VolumeDb = targetDb;
            onFinished?.Invoke();
            return;
        }

        _fading = true;
        _fade = CreateTween();
        _fade.TweenProperty(_player, "volume_db", targetDb, seconds);
        _fade.TweenCallback(Callable.From(() => {
            _fading = false;
            _fade = null;
            onFinished?.Invoke();
        }));
    }

    private void KillFade() {
        if (_fade != null) {
            if (GodotObject.IsInstanceValid(_fade)) {
                _fade.Kill();
            }
            _fade = null;
        }
        _fading = false;
    }
}
