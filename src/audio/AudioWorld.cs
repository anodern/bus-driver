using System;
using System.Collections.Generic;
using System.Text;
using BusDriver.Vehicle;
using Godot;

namespace BusDriver.Audio;

/// <summary>
/// 场景级唯一音频服务（P0 简版）：固定共享 buses、VFS 素材缓存、全局声部（voice）预算、
/// 控制器注册表与诊断统计。
///
/// <para><b>放置</b>：测试/场景可用 <see cref="EnsureFor"/> 懒创建；它挂在场景树 root 下，
/// 生命周期长于任何单车。一个场景树只应有一个 AudioWorld（重复的会自禁用）。</para>
///
/// <para><b>开关</b>：<c>BUSDRIVER_AUDIO=0</c> 关闭全部声部分配与播放（物理/加载完全不受影响）；
/// <c>BUSDRIVER_AUDIO_LOG=1</c> 打开一次性诊断日志。</para>
///
/// <para><b>声部语义</b>：P0 以“可听单元”计数（一辆车的发动机主声部 = 1 个声部，喇叭/门瞬态各自
/// 单独申请）。声部满时拒绝并让调用方降级为虚拟化/静音；不做抢占，避免悬空归还。</para>
///
/// <para><b>峰值保护</b>：创建/复用 "Vehicles" 总线时幂等安装一个 <c>AudioEffectHardLimiter</c>
/// （ceiling −1 dBFS、pre-gain 0 dB），作为 P0 混音余量/防削波的最终保护；不修改 Master 或其它总线。</para>
/// </summary>
public partial class AudioWorld : Node {
    /// <summary>车辆分类总线名（P0 只有这一条共享总线，发往 SFX）。</summary>
    public const string VehiclesBusName = "Vehicles";

    private const int DefaultMaxVoices = 24;
    private const int MaxVoiceSlots = 512;

    /// <summary>P0 总线峰值保护 ceiling（dBFS）；pre-gain 固定 0 dB。</summary>
    private const float LimiterCeilingDb = -1f;

    private static AudioWorld? _instance;
    private static bool? _logEnabled;
    private static bool? _disabledByEnvironment;
    private static readonly HashSet<string> _loggedOnce = new(StringComparer.Ordinal);
    private static readonly HashSet<string> _warnedOnce = new(StringComparer.Ordinal);

    private readonly List<VehicleAudioController> _controllers = new();
    private readonly List<ulong> _slotOwnerId = new();
    private readonly List<int> _slotPriority = new();
    private bool _duplicateInstance;
    private int _deniedVoiceRequests;
    private int _voiceSlotHighWater;
    private int _nextEntityId;

    /// <summary>当前场景树中的服务实例（没有则为 null）。</summary>
    public static AudioWorld? Instance {
        get {
            AudioWorld? instance = _instance;
            return instance != null && GodotObject.IsInstanceValid(instance) ? instance : null;
        }
    }

    /// <summary><c>BUSDRIVER_AUDIO_LOG=1</c>：打印一次性诊断日志。</summary>
    public static bool LogEnabled => _logEnabled ??= ReadEnvFlag("BUSDRIVER_AUDIO_LOG");

    /// <summary><c>BUSDRIVER_AUDIO=0</c>：全局禁用声部分配/播放。</summary>
    public static bool AudioDisabledByEnvironment =>
        _disabledByEnvironment ??= ReadEnvDisabled("BUSDRIVER_AUDIO");

    /// <summary>世界纪元；变化即视为世界重建，触发所有控制器的 discontinuity。</summary>
    public int WorldEpoch { get; private set; } = 1;

    /// <summary>共享 VFS 素材缓存。</summary>
    public AudioAssetCache Assets { get; } = new();

    /// <summary>实例级开关（默认遵循环境变量；tests/场景可显式关闭做 A/B）。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>全局声部上限（默认 24；运行时可调，缩小不会立即释放已有租约）。</summary>
    public int MaxActiveVoices { get; set; } = DefaultMaxVoices;

    /// <summary>已发放且未归还的声部数。</summary>
    public int ActiveVoiceCount { get; private set; }

    /// <summary><see cref="VehiclesBusName"/> 在 AudioServer 中的索引（失败 = -1）。</summary>
    public int VehiclesBusIndex { get; private set; } = -1;

    /// <summary>已注册的车辆声音控制器数量。</summary>
    public int RegisteredControllerCount => _controllers.Count;

    /// <summary>因预算不足被拒绝的声部申请次数（诊断）。</summary>
    public int DeniedVoiceRequestCount => _deniedVoiceRequests;

    /// <summary>实际使用过的最大声部槽数（诊断；用于确认上限行为）。</summary>
    public int VoiceSlotHighWater => _voiceSlotHighWater;

    /// <summary>
    /// 找到/创建场景级音频服务。重复调用幂等；<paramref name="worldEpoch"/> 变化会触发世界重建语义
    /// （清空素材缓存并向已注册控制器广播 discontinuity）。
    /// </summary>
    public static AudioWorld EnsureFor(Node? context, int worldEpoch = 1) {
        AudioWorld? existing = Instance;
        if (existing == null) {
            existing = FindWorldInTree(context);
        }

        if (existing == null) {
            var created = new AudioWorld {
                Name = "AudioWorld",
                WorldEpoch = worldEpoch,
            };
            _instance = created;
            Node? parent = ResolveParent(context);
            if (parent != null) {
                AddChildSafely(parent, created);
            }
            return created;
        }

        if (existing.WorldEpoch != worldEpoch) {
            existing.SetWorldEpoch(worldEpoch);
        }
        if (!existing.IsInsideTree()) {
            Node? parent = ResolveParent(context);
            if (parent != null) {
                AddChildSafely(parent, existing);
            }
        }
        return existing;
    }

    /// <summary>更换世界纪元：清空素材缓存、广播 discontinuity，但不销毁服务本身。</summary>
    public void SetWorldEpoch(int worldEpoch) {
        if (worldEpoch == WorldEpoch) {
            return;
        }
        int previous = WorldEpoch;
        WorldEpoch = worldEpoch;
        Assets.Clear();
        // Snapshot: controller notification may unregister/re-enter.
        var snapshot = _controllers.ToArray();
        foreach (VehicleAudioController controller in snapshot) {
            if (GodotObject.IsInstanceValid(controller)) {
                controller.OnWorldEpochChanged(worldEpoch);
            }
        }
        if (LogEnabled) {
            GD.Print($"[VehicleAudio] world epoch {previous} -> {worldEpoch}; assets cleared");
        }
    }

    public override void _EnterTree() {
        if (_instance != null && _instance != this && GodotObject.IsInstanceValid(_instance)) {
            // A scene can contain a hand-placed AudioWorld while EnsureFor already created one.
            // Keep the first service and make this duplicate inert instead of fighting over buses.
            _duplicateInstance = true;
            Enabled = false;
            SetProcess(false);
            WarnOnce("aw-duplicate", "duplicate AudioWorld node found; keeping the existing service");
            return;
        }
        _instance = this;
        ProcessMode = ProcessModeEnum.Always;
    }

    public override void _Ready() {
        if (_duplicateInstance) {
            return;
        }
        if (AudioDisabledByEnvironment) {
            Enabled = false;
        }
        EnsureVehiclesBus();
        if (LogEnabled) {
            GD.Print($"[VehicleAudio] AudioWorld ready: epoch={WorldEpoch} mixRate={AudioServer.GetMixRate()} " +
                     $"bus={VehiclesBusName}#{VehiclesBusIndex} enabled={Enabled} maxVoices={MaxActiveVoices}");
        }
    }

    public override void _ExitTree() {
        if (_duplicateInstance) {
            return;
        }
        // Emergency teardown: release every slot, drop strong references, stop tracking controllers.
        for (int i = 0; i < _slotOwnerId.Count; i++) {
            _slotOwnerId[i] = 0;
            _slotPriority[i] = 0;
        }
        _controllers.Clear();
        ActiveVoiceCount = 0;
        Assets.Clear();
        if (_instance == this) {
            _instance = null;
        }
        if (LogEnabled) {
            GD.Print("[VehicleAudio] AudioWorld exited");
        }
    }

    // ---------------------------------------------------------------- voice leasing

    /// <summary>
    /// 申请一个声部。未启用/无预算时返回未授权租约（<see cref="AudioVoiceTicket.IsValid"/> = false）。
    /// </summary>
    public AudioVoiceTicket AcquireVoice(Node? owner, int priority) {
        if (!IsUsable() || owner == null || !GodotObject.IsInstanceValid(owner)) {
            return new AudioVoiceTicket(false, -1, priority);
        }

        int limit = Math.Clamp(MaxActiveVoices, 1, MaxVoiceSlots);
        EnsureSlotCapacity(limit);
        for (int i = 0; i < limit; i++) {
            if (_slotOwnerId[i] != 0) {
                continue;
            }
            _slotOwnerId[i] = owner.GetInstanceId();
            _slotPriority[i] = priority;
            ActiveVoiceCount++;
            if (i + 1 > _voiceSlotHighWater) {
                _voiceSlotHighWater = i + 1;
            }
            if (LogEnabled) {
                LogOnce("voice-grant:" + i, $"granted voice slot {i} to {owner.Name} priority {priority}");
            }
            return new AudioVoiceTicket(true, i, priority);
        }

        _deniedVoiceRequests++;
        if (LogEnabled) {
            LogOnce("voice-full", $"voice budget full ({MaxActiveVoices}); request from {owner.Name} denied");
        }
        return new AudioVoiceTicket(false, -1, priority);
    }

    /// <summary>归还一个声部租约。无效/重复归还返回 false，不会误释放其他持有者。</summary>
    public bool ReleaseVoice(in AudioVoiceTicket ticket) {
        if (!ticket.IsValid || ticket.Slot >= _slotOwnerId.Count) {
            return false;
        }
        int slot = ticket.Slot;
        if (_slotOwnerId[slot] == 0) {
            return false;
        }
        _slotOwnerId[slot] = 0;
        _slotPriority[slot] = 0;
        ActiveVoiceCount = Math.Max(0, ActiveVoiceCount - 1);
        return true;
    }

    /// <summary>安全网：控制器销毁时按 owner 归还全部遗留声部。</summary>
    internal void ReleaseVoicesForOwner(Node owner) {
        if (owner == null || !GodotObject.IsInstanceValid(owner)) {
            return;
        }
        ulong ownerId = owner.GetInstanceId();
        for (int i = 0; i < _slotOwnerId.Count; i++) {
            if (_slotOwnerId[i] != ownerId) {
                continue;
            }
            _slotOwnerId[i] = 0;
            _slotPriority[i] = 0;
            ActiveVoiceCount = Math.Max(0, ActiveVoiceCount - 1);
        }
    }

    /// <summary>是否允许发声（服务在树内 + 实例开关 + 环境开关）。</summary>
    public bool IsUsable() =>
        Enabled && !AudioDisabledByEnvironment && IsInsideTree() && !_duplicateInstance;

    // ---------------------------------------------------------------- controller registry

    /// <summary>为本世界分配一个稳定声音实体 ID（单调递增，不复用）。</summary>
    internal int AllocateEntityId() {
        _nextEntityId++;
        if (_nextEntityId <= 0) {
            _nextEntityId = 1;
        }
        return _nextEntityId;
    }

    public void RegisterController(VehicleAudioController controller) {
        if (controller != null && !_controllers.Contains(controller)) {
            _controllers.Add(controller);
        }
    }

    public void UnregisterController(VehicleAudioController controller) {
        if (controller != null) {
            _controllers.Remove(controller);
            ReleaseVoicesForOwner(controller);
        }
    }

    // ---------------------------------------------------------------- diagnostics

    /// <summary>多行调试报告：总线、时钟、声部、素材缓存、控制器清单。</summary>
    public string BuildDebugReport() {
        var sb = new StringBuilder(512);
        sb.Append("AudioWorld: enabled=").Append(IsUsable())
          .Append(" instanceEnabled=").Append(Enabled)
          .Append(" envDisabled=").Append(AudioDisabledByEnvironment)
          .Append(" epoch=").Append(WorldEpoch)
          .Append(" inTree=").Append(IsInsideTree())
          .AppendLine();
        sb.Append("  clock: mixRate=").Append(AudioServer.GetMixRate()).Append("Hz")
          .Append(" bus=").Append(VehiclesBusName).Append('#').Append(VehiclesBusIndex)
          .AppendLine();
        sb.Append("  voices: active=").Append(ActiveVoiceCount)
          .Append('/').Append(MaxActiveVoices)
          .Append(" highWater=").Append(_voiceSlotHighWater)
          .Append(" denied=").Append(_deniedVoiceRequests)
          .AppendLine();
        sb.Append("  controllers: ").Append(_controllers.Count).AppendLine();
        sb.Append("  ").Append(Assets.BuildDebugReport()).AppendLine();
        sb.AppendLine("  limits: headless Dummy driver has no physical audio output; the captured-PCM/mixing " +
                      "path and continuous generator consumption were observed in this environment, but " +
                      "real-device audibility/latency are not verified headless; 3D players need a current " +
                      "Camera3D listener (AudioListener3D-only listeners produced silence); shared Ogg " +
                      "streams may leave a benign exit-time ObjectDB leak warning.");

        var snapshot = _controllers.ToArray();
        for (int i = 0; i < snapshot.Length; i++) {
            VehicleAudioController controller = snapshot[i];
            if (!GodotObject.IsInstanceValid(controller)) {
                continue;
            }
            sb.Append("  [").Append(i).Append("] ").Append(controller.BuildDebugReport()).AppendLine();
        }
        return sb.ToString();
    }

    // ---------------------------------------------------------------- logging helpers

    /// <summary>一次性信息日志（受 <see cref="LogEnabled"/> 控制）。</summary>
    internal static void LogOnce(string key, string message) {
        if (!LogEnabled) {
            return;
        }
        lock (_loggedOnce) {
            if (!_loggedOnce.Add(key)) {
                return;
            }
        }
        GD.Print($"[VehicleAudio] {message}");
    }

    /// <summary>一次性警告（不受开关影响；每个 key 只报一次，避免每帧/每车刷屏）。</summary>
    internal static void WarnOnce(string key, string message) {
        lock (_warnedOnce) {
            if (!_warnedOnce.Add(key)) {
                return;
            }
        }
        GD.PushWarning($"[VehicleAudio] {message}");
    }

    // ---------------------------------------------------------------- internals

    private void EnsureVehiclesBus() {
        try {
            int existing = AudioServer.GetBusIndex(VehiclesBusName);
            if (existing >= 0) {
                VehiclesBusIndex = existing;
                EnsureVehiclesLimiter(existing);
                if (LogEnabled) {
                    GD.Print($"[VehicleAudio] reusing existing bus '{VehiclesBusName}' at {existing}");
                }
                return;
            }

            int insertAt = AudioServer.BusCount;
            AudioServer.AddBus(insertAt);
            int index = Math.Min(insertAt, AudioServer.BusCount - 1);
            AudioServer.SetBusName(index, VehiclesBusName);
            // 车辆声部归入 SFX 分类总线（由 default_bus_layout 提供，音量由 s_sfx_* 控制）。
            AudioServer.SetBusSend(index, AudioBusService.SfxBus);
            VehiclesBusIndex = index;
            EnsureVehiclesLimiter(index);
            if (LogEnabled) {
                GD.Print($"[VehicleAudio] created bus '{VehiclesBusName}' at {index} -> SFX");
            }
        } catch (Exception e) {
            VehiclesBusIndex = -1;
            WarnOnce("bus:" + e.Message, $"failed to create audio bus '{VehiclesBusName}': {e.Message}");
        }
    }

    /// <summary>
    /// P0 峰值保护：在 "Vehicles" 总线上幂等安装 <see cref="AudioEffectHardLimiter"/>（ceiling -1 dBFS，
    /// pre-gain 0 dB），只动这一条共享车辆总线，不触碰 Master 或项目其它总线。
    ///
    /// <para>已有总线时按效果类扫描：已存在 limiter 则只校正参数、不重复添加；否则追加一次。测试/场景
    /// 之后追加的 <see cref="AudioEffectCapture"/> 会排在 limiter 之后，所以捕获到的是限幅后的总线信号。</para>
    /// </summary>
    private static void EnsureVehiclesLimiter(int busIndex) {
        if (busIndex < 0) {
            return;
        }
        try {
            int effectCount = AudioServer.GetBusEffectCount(busIndex);
            for (int i = 0; i < effectCount; i++) {
                if (AudioServer.GetBusEffect(busIndex, i) is not AudioEffectHardLimiter existing) {
                    continue;
                }
                // Keep exactly one limiter, but normalise its parameters (other systems may have
                // created/reused the bus with different settings).
                existing.CeilingDb = LimiterCeilingDb;
                existing.PreGainDb = 0f;
                return;
            }

            var limiter = new AudioEffectHardLimiter {
                CeilingDb = LimiterCeilingDb,
                PreGainDb = 0f,
            };
            AudioServer.AddBusEffect(busIndex, limiter, -1);
            if (LogEnabled) {
                GD.Print($"[VehicleAudio] added AudioEffectHardLimiter (ceiling {LimiterCeilingDb} dBFS) " +
                         $"to bus '{VehiclesBusName}'#{busIndex}");
            }
        } catch (Exception e) {
            WarnOnce("limiter:" + e.Message, $"failed to install '{VehiclesBusName}' bus limiter: {e.Message}");
        }
    }

    private void EnsureSlotCapacity(int limit) {
        while (_slotOwnerId.Count < limit) {
            _slotOwnerId.Add(0);
            _slotPriority.Add(0);
        }
    }

    private static bool ReadEnvFlag(string name) {
        try {
            string? value = System.Environment.GetEnvironmentVariable(name);
            return !string.IsNullOrWhiteSpace(value)
                   && (value.Trim() == "1" || value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase));
        } catch {
            return false;
        }
    }

    /// <summary>显式关闭开关：变量存在且为 0/false/off 才算关闭（缺省 = 启用）。</summary>
    private static bool ReadEnvDisabled(string name) {
        try {
            string? value = System.Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrWhiteSpace(value)) {
                return false;
            }
            string trimmed = value.Trim();
            return trimmed == "0"
                   || trimmed.Equals("false", StringComparison.OrdinalIgnoreCase)
                   || trimmed.Equals("off", StringComparison.OrdinalIgnoreCase);
        } catch {
            return false;
        }
    }

    private static Node? ResolveParent(Node? context) {
        if (context == null) {
            return null;
        }
        if (!context.IsInsideTree()) {
            // Not in the tree yet: parenting under the caller is correct and conflict-free; the
            // service enters the tree together with the caller.
            return context;
        }
        // Prefer the top-most node below the tree root (the loaded scene) instead of the tree root
        // itself: during scene setup the root is "busy setting up children", so adding the service
        // there would fail. Adding a child to the scene node from inside its own _Ready is allowed.
        SceneTree tree = context.GetTree();
        Node root = tree.Root;
        Node node = context;
        while (node != null && node != root && node.GetParent() != root) {
            node = node.GetParent();
        }
        return node ?? root;
    }

    /// <summary>Add the service without triggering Godot's "parent is busy setting up children" error.</summary>
    private static void AddChildSafely(Node parent, Node child) {
        if (!parent.IsInsideTree()) {
            parent.AddChild(child);
            return;
        }
        bool rootParent = parent == parent.GetTree().Root;
        if (rootParent) {
            // Root is busy while the startup scene is being added; deferred add is the documented fix.
            parent.CallDeferred(Node.MethodName.AddChild, child);
            return;
        }
        parent.AddChild(child);
    }

    private static AudioWorld? FindWorldInTree(Node? context) {
        if (context == null || !context.IsInsideTree()) {
            return null;
        }
        return FindWorldRecursive(context.GetTree().Root);
    }

    private static AudioWorld? FindWorldRecursive(Node node) {
        if (node is AudioWorld world) {
            return world;
        }
        foreach (Node child in node.GetChildren()) {
            AudioWorld? found = FindWorldRecursive(child);
            if (found != null) {
                return found;
            }
        }
        return null;
    }
}
