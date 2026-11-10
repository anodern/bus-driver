using BusDriver.Core.Terminal;
using Godot;

namespace BusDriver.Audio;

/// <summary>
/// 一次读取、可复用的混音设置快照。控制器（如控制台 <c>snd restart</c>）在需要同时
/// 应用并打印设置值时用它避免两次读取 cvar 之间出现不一致。
/// </summary>
public readonly struct AudioBusSettings {
    public AudioBusSettings(float sfxVolume, bool sfxEnabled, float musicVolume, bool musicEnabled) {
        SfxVolume = sfxVolume;
        SfxEnabled = sfxEnabled;
        MusicVolume = musicVolume;
        MusicEnabled = musicEnabled;
    }

    /// <summary>线性音量 0..1（未做 enabled 门控）。</summary>
    public float SfxVolume { get; }

    /// <summary>线性音量 0..1（未做 enabled 门控）。</summary>
    public float MusicVolume { get; }

    public bool SfxEnabled { get; }
    public bool MusicEnabled { get; }

    /// <summary>SFX 总线实际应写入的 dB（禁用时 <see cref="AudioBusService.SilenceDb"/>）。</summary>
    public float SfxDb => AudioBusService.VolumeToDb(SfxEnabled ? SfxVolume : 0f);

    /// <summary>Music 总线实际应写入的 dB（禁用时 <see cref="AudioBusService.SilenceDb"/>）。</summary>
    public float MusicDb => AudioBusService.VolumeToDb(MusicEnabled ? MusicVolume : 0f);

    /// <summary>
    /// 从调试控制台 cvar 读取（<c>s_sfx_volume</c>/<c>s_sfx_enabled</c>/<c>s_music_volume</c>/
    /// <c>s_music_enabled</c>）。主机或控制台尚未装配时回落到默认值。
    /// </summary>
    public static AudioBusSettings FromCvars() {
        ConsoleCvarStore? cvars = DebugConsole.Instance?.Session?.Cvars;
        return new AudioBusSettings(
            cvars?.GetFloat("s_sfx_volume") ?? AudioBusService.DefaultSfxVolume,
            cvars == null || cvars.GetInt("s_sfx_enabled") != 0,
            cvars?.GetFloat("s_music_volume") ?? AudioBusService.DefaultMusicVolume,
            cvars == null || cvars.GetInt("s_music_enabled") != 0);
    }
}

/// <summary>
/// 真实音频总线（<see cref="AudioServer"/>）的唯一权威入口：Master / Music / SFX。
///
/// 布局在 <c>res://default_bus_layout.tres</c>（引擎默认加载路径）中声明；本服务只负责
/// 运行时兜底创建（无布局文件时也不至于静音）、把 cvar 映射到总线音量，并保证
/// Master 恒为 0 dB——衰减只发生一次（在 SFX/Music 上），避免旧实现里
/// Master + Vehicles 双重衰减的问题。
/// </summary>
public static class AudioBusService {
    public const string MasterBus = "Master";
    public const string MusicBus = "Music";
    public const string SfxBus = "SFX";

    /// <summary>低于该线性值视为静音（与旧 <c>ConsoleHostAdapter.VolumeDb</c> 约定一致）。</summary>
    public const float SilenceDb = -80f;

    public const float DefaultSfxVolume = 1.0f;
    public const float DefaultMusicVolume = 0.8f;

    private const float SilenceLinearThreshold = 0.0001f;

    /// <summary>线性音量（0..1）→ 总线 dB。0（或近 0）映射为 <see cref="SilenceDb"/>。</summary>
    public static float VolumeToDb(float linear) {
        if (linear <= SilenceLinearThreshold) {
            return SilenceDb;
        }
        return Mathf.LinearToDb(Mathf.Min(linear, 1f));
    }

    /// <summary>从控制台 cvar 读取并应用（<c>snd restart</c>/设置界面的统一入口）。</summary>
    public static void ApplyFromCvars() {
        Apply(AudioBusSettings.FromCvars());
    }

    /// <summary>用已读取的快照应用混音设置。</summary>
    public static void Apply(in AudioBusSettings settings) {
        EnsureRuntimeBuses();

        // Master 是总线树的参考电平：必须恒为 0 dB，音量全部由下游 SFX/Music 承担。
        int master = AudioServer.GetBusIndex(MasterBus);
        if (master >= 0) {
            AudioServer.SetBusVolumeDb(master, 0f);
        }

        int sfx = AudioServer.GetBusIndex(SfxBus);
        if (sfx >= 0) {
            AudioServer.SetBusVolumeDb(sfx, settings.SfxDb);
        }

        int music = AudioServer.GetBusIndex(MusicBus);
        if (music >= 0) {
            AudioServer.SetBusVolumeDb(music, settings.MusicDb);
        }
    }

    /// <summary>
    /// 幂等保证 Master/Music/SFX 三条总线存在：布局文件缺失或被移除时按引擎默认约定
    /// 追加（Music/SFX 送 Master，音量 0 dB）。
    /// </summary>
    public static void EnsureRuntimeBuses() {
        if (AudioServer.GetBusIndex(MasterBus) < 0) {
            EnsureBus(MasterBus, sendTo: string.Empty);
        }
        EnsureBus(MusicBus, MasterBus);
        EnsureBus(SfxBus, MasterBus);
    }

    /// <summary>总线上的 dB 值；总线不存在时返回 0（参考电平），避免静默失败。</summary>
    public static float GetBusVolumeDb(string bus) {
        int index = AudioServer.GetBusIndex(bus);
        return index >= 0 ? AudioServer.GetBusVolumeDb(index) : 0f;
    }

    public static bool BusExists(string bus) => AudioServer.GetBusIndex(bus) >= 0;

    /// <summary>总线名（按索引）；越界时返回空串。</summary>
    public static string GetBusName(int index) {
        return index >= 0 && index < AudioServer.BusCount ? AudioServer.GetBusName(index) : string.Empty;
    }

    /// <summary>把 <paramref name="busName"/> 接到 <paramref name="sendTo"/>（空串 = 不再送）。</summary>
    public static void SetBusSend(string busName, string sendTo) {
        int index = AudioServer.GetBusIndex(busName);
        if (index >= 0) {
            AudioServer.SetBusSend(index, sendTo);
        }
    }

    private static void EnsureBus(string busName, string sendTo) {
        if (AudioServer.GetBusIndex(busName) >= 0) {
            return;
        }

        int insertAt = AudioServer.BusCount;
        AudioServer.AddBus(insertAt);
        int index = Math.Min(insertAt, AudioServer.BusCount - 1);
        AudioServer.SetBusName(index, busName);
        AudioServer.SetBusSend(index, sendTo);
        AudioServer.SetBusVolumeDb(index, 0f);
    }
}
