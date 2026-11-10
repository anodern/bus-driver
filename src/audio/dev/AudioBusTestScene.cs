using System;
using BusDriver.Core.Terminal;
using Godot;

namespace BusDriver.Audio.Dev;

/// <summary>
/// M1 音频总线无头自检（<c>BUSDRIVER_AUDIO_BUS_SELFTEST=1</c>）：
/// 断言 <c>res://default_bus_layout.tres</c> 提供 Master/Music/SFX 三条真实 AudioServer 总线、
/// Master 恒 0 dB、<c>s_sfx_*</c>/<c>s_music_*</c> 经 <see cref="AudioBusService"/> 正确映射、
/// Vehicles 总线送 SFX 且不重复衰减、<see cref="MusicPlayer"/> 空转安全。
/// 输出 <c>AudioBusTest PASS/FAIL</c> 并以 0/1 退出。
/// </summary>
public partial class AudioBusTestScene : Node {
    public const string SelfTestEnv = "BUSDRIVER_AUDIO_BUS_SELFTEST";

    private const float ToleranceDb = 0.01f;

    private int _checks;
    private int _failures;

    public override async void _Ready() {
        if (!ReadFlag(SelfTestEnv)) {
            GD.Print("[AudioBusTest] BUSDRIVER_AUDIO_BUS_SELFTEST not set; skip.");
            return;
        }

        bool passed = Run();

        // 让 Godot 在退出前真正释放测试创建的节点/播放实例，避免无意义的退出期泄漏告警。
        if (MusicPlayer.Instance is { } music) {
            music.Free();
        }
        if (AudioWorld.Instance is { } world) {
            world.Free();
        }
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        if (!IsInsideTree()) {
            return;
        }

        GD.Print(passed
            ? $"AudioBusTest PASS ({_checks} checks)"
            : $"AudioBusTest FAIL ({_failures}/{_checks} checks failed)");
        GetTree().Quit(passed ? 0 : 1);
    }

    private bool Run() {
        ConsoleCvarStore? cvars = DebugConsole.Instance?.Session?.Cvars;
        if (cvars == null) {
            Check("console-session", false, "DebugConsole.Instance.Session.Cvars unavailable");
            return false;
        }

        (string Name, string Value)[] snapshot = {
            ("s_sfx_volume", cvars.GetString("s_sfx_volume")),
            ("s_sfx_enabled", cvars.GetString("s_sfx_enabled")),
            ("s_music_volume", cvars.GetString("s_music_volume")),
            ("s_music_enabled", cvars.GetString("s_music_enabled")),
        };

        try {
            CheckLayout();
            CheckService(cvars);
            CheckRuntimeFallback();
            CheckVehiclesBus();
            CheckConsoleRestart(cvars);
            CheckMusicPlayer();
        } catch (Exception e) {
            Check("no-exception", false, $"{e.GetType().Name}: {e.Message}\n{e.StackTrace}");
        } finally {
            RestoreCvars(cvars, snapshot);
        }

        return _failures == 0;
    }

    /// <summary>
    /// 刻意在调用任何 <see cref="AudioBusService"/> 方法之前断言：证明引擎按默认路径
    /// <c>res://default_bus_layout.tres</c> 加载了布局，而不是运行时兜底创建。
    /// </summary>
    private void CheckLayout() {
        int master = AudioServer.GetBusIndex(AudioBusService.MasterBus);
        int music = AudioServer.GetBusIndex(AudioBusService.MusicBus);
        int sfx = AudioServer.GetBusIndex(AudioBusService.SfxBus);

        Check("layout-master", master == 0, $"index={master}");
        Check("layout-music", music >= 0, $"index={music}");
        Check("layout-sfx", sfx >= 0, $"index={sfx}");
        Check("layout-master-volume", master >= 0 && Almost(BusDb(master), 0f), $"db={DbText(master)}");
        Check("layout-music-send-master", SendOf(music) == AudioBusService.MasterBus,
            $"send='{SendOf(music)}'");
        Check("layout-sfx-send-master", SendOf(sfx) == AudioBusService.MasterBus,
            $"send='{SendOf(sfx)}'");
    }

    private void CheckService(ConsoleCvarStore cvars) {
        int master = AudioServer.GetBusIndex(AudioBusService.MasterBus);
        int music = AudioServer.GetBusIndex(AudioBusService.MusicBus);
        int sfx = AudioServer.GetBusIndex(AudioBusService.SfxBus);

        // 反例：先把 Master 拉低，Apply 必须把它拉回 0 dB（参考电平，不得承担音量）。
        if (master >= 0) {
            AudioServer.SetBusVolumeDb(master, -12f);
        }

        Set(cvars, "s_sfx_volume", "0.5");
        Set(cvars, "s_sfx_enabled", "1");
        Set(cvars, "s_music_volume", "0.8");
        Set(cvars, "s_music_enabled", "1");
        AudioBusService.ApplyFromCvars();

        float expectedSfx = AudioBusService.VolumeToDb(0.5f);
        float expectedMusic = AudioBusService.VolumeToDb(0.8f);

        Check("apply-master-unity", master >= 0 && Almost(BusDb(master), 0f), $"db={DbText(master)}");
        Check("apply-sfx-0.5", sfx >= 0 && Almost(BusDb(sfx), expectedSfx),
            $"db={DbText(sfx)} expected={expectedSfx:F4}");
        Check("apply-music-0.8", music >= 0 && Almost(BusDb(music), expectedMusic),
            $"db={DbText(music)} expected={expectedMusic:F4}");
        Check("api-getter",
            Almost(AudioBusService.GetBusVolumeDb(AudioBusService.SfxBus), expectedSfx),
            $"get={AudioBusService.GetBusVolumeDb(AudioBusService.SfxBus):F4}");
        Check("api-exists",
            AudioBusService.BusExists(AudioBusService.MasterBus)
            && AudioBusService.BusExists(AudioBusService.MusicBus)
            && AudioBusService.BusExists(AudioBusService.SfxBus)
            && !AudioBusService.BusExists("NoSuchBus"),
            "Master/Music/SFX present, NoSuchBus absent");
        Check("volume-to-db-reference",
            Almost(AudioBusService.VolumeToDb(1f), 0f)
            && Almost(AudioBusService.VolumeToDb(0f), AudioBusService.SilenceDb),
            $"1->{AudioBusService.VolumeToDb(1f):F4} 0->{AudioBusService.VolumeToDb(0f):F4}");

        // enabled=0 必须真正静音（-80 dB），且另一条总线不受影响。
        Set(cvars, "s_sfx_enabled", "0");
        AudioBusService.ApplyFromCvars();
        Check("sfx-disabled-mute", sfx >= 0 && Almost(BusDb(sfx), AudioBusService.SilenceDb),
            $"db={DbText(sfx)}");
        Check("sfx-disabled-music-intact", music >= 0 && Almost(BusDb(music), expectedMusic),
            $"db={DbText(music)} expected={expectedMusic:F4}");

        Set(cvars, "s_sfx_enabled", "1");
        Set(cvars, "s_music_volume", "0.5");
        AudioBusService.ApplyFromCvars();
        float expectedMusicHalf = AudioBusService.VolumeToDb(0.5f);
        Check("music-maps-0.5", music >= 0 && Almost(BusDb(music), expectedMusicHalf),
            $"db={DbText(music)} expected={expectedMusicHalf:F4}");

        Set(cvars, "s_music_enabled", "0");
        AudioBusService.ApplyFromCvars();
        Check("music-disabled-mute", music >= 0 && Almost(BusDb(music), AudioBusService.SilenceDb),
            $"db={DbText(music)}");
        Check("music-disabled-sfx-intact", sfx >= 0 && Almost(BusDb(sfx), expectedSfx),
            $"db={DbText(sfx)} expected={expectedSfx:F4}");

        // 回到基线：SFX 0.5 / Music 0.8。
        Set(cvars, "s_music_enabled", "1");
        Set(cvars, "s_music_volume", "0.8");
        AudioBusService.ApplyFromCvars();
        Check("apply-restored", sfx >= 0 && Almost(BusDb(sfx), expectedSfx), $"db={DbText(sfx)}");
    }

    private void CheckRuntimeFallback() {
        int before = AudioServer.BusCount;
        AudioBusService.EnsureRuntimeBuses();
        AudioBusService.EnsureRuntimeBuses();
        Check("ensure-idempotent", AudioServer.BusCount == before,
            $"busCount={AudioServer.BusCount} before={before}");

        int sfx = AudioServer.GetBusIndex(AudioBusService.SfxBus);
        if (sfx < 0) {
            Check("runtime-recreate", false, "SFX bus missing before fallback check");
            return;
        }

        AudioServer.RemoveBus(sfx);
        Check("runtime-removed", AudioServer.GetBusIndex(AudioBusService.SfxBus) < 0, "removed SFX bus");

        AudioBusService.EnsureRuntimeBuses();
        int recreated = AudioServer.GetBusIndex(AudioBusService.SfxBus);
        Check("runtime-recreate", recreated >= 0 && SendOf(recreated) == AudioBusService.MasterBus,
            $"index={recreated} send='{SendOf(recreated)}'");

        AudioBusService.ApplyFromCvars();
        float db = recreated >= 0 ? BusDb(recreated) : 0f;
        Check("runtime-recreate-volume",
            recreated >= 0 && Almost(db, AudioBusService.VolumeToDb(0.5f)), $"db={db:F4}");
    }

    private void CheckVehiclesBus() {
        AudioWorld world = AudioWorld.EnsureFor(this);
        Check("vehicles-instance", ReferenceEquals(AudioWorld.Instance, world), $"name='{world.Name}'");

        int vehicles = world.VehiclesBusIndex;
        Check("vehicles-bus-created", vehicles >= 0 && vehicles < AudioServer.BusCount, $"index={vehicles}");
        Check("vehicles-send-sfx", SendOf(vehicles) == AudioBusService.SfxBus,
            $"send='{SendOf(vehicles)}'");
        // 车辆总线本身不得再乘一次 s_sfx_volume（旧实现 Master+Vehicles 双重衰减）。
        Check("vehicles-volume-unity", vehicles >= 0 && Almost(BusDb(vehicles), 0f),
            $"db={DbText(vehicles)}");

        int limiters = 0;
        for (int i = 0; vehicles >= 0 && i < AudioServer.GetBusEffectCount(vehicles); i++) {
            if (AudioServer.GetBusEffect(vehicles, i) is AudioEffectHardLimiter) {
                limiters++;
            }
        }
        Check("vehicles-limiter", limiters == 1, $"hardLimiters={limiters}");

        AudioBusService.ApplyFromCvars();
        Check("vehicles-apply-keeps-route",
            vehicles >= 0 && SendOf(vehicles) == AudioBusService.SfxBus && Almost(BusDb(vehicles), 0f),
            $"send='{SendOf(vehicles)}' db={DbText(vehicles)}");

        AudioWorld again = AudioWorld.EnsureFor(this);
        Check("vehicles-idempotent",
            ReferenceEquals(again, world) && again.VehiclesBusIndex == vehicles, $"index={again.VehiclesBusIndex}");
    }

    /// <summary>
    /// 控制台 <c>s_restart</c> 必须经 ConsoleHostAdapter.RestartAudio 委托
    /// <see cref="AudioBusService.ApplyFromCvars"/>：改 cvar 后执行命令立即生效，Master 仍为 0 dB。
    /// </summary>
    private void CheckConsoleRestart(ConsoleCvarStore cvars) {
        DebugConsole? console = DebugConsole.Instance;
        if (console == null) {
            Check("console-restart-command", false, "DebugConsole.Instance unavailable");
            return;
        }

        Set(cvars, "s_sfx_volume", "0.25");
        Set(cvars, "s_sfx_enabled", "1");
        int code = console.Execute("s_restart");
        Check("console-restart-command", code == -2, $"code={code}");

        float expected = AudioBusService.VolumeToDb(0.25f);
        Check("console-restart-sfx-db",
            Almost(AudioBusService.GetBusVolumeDb(AudioBusService.SfxBus), expected),
            $"db={AudioBusService.GetBusVolumeDb(AudioBusService.SfxBus):F4} expected={expected:F4}");
        Check("console-restart-master-unity",
            Almost(AudioBusService.GetBusVolumeDb(AudioBusService.MasterBus), 0f),
            $"db={AudioBusService.GetBusVolumeDb(AudioBusService.MasterBus):F4}");
    }

    private void CheckMusicPlayer() {
        MusicPlayer player = MusicPlayer.EnsureFor(this);
        Check("music-instance", ReferenceEquals(MusicPlayer.Instance, player) && IsInstanceValid(player),
            $"name='{player.Name}'");
        Check("music-bus", player.UsesMusicBus, $"bus='{player.Bus}'");
        Check("music-no-autoplay", !player.IsPlaying && player.Stream == null,
            $"playing={player.IsPlaying} stream={(player.Stream == null ? "<null>" : "set")}");

        player.SetMusic(null);
        Check("music-null-stream", !player.IsPlaying && player.Stream == null,
            $"playing={player.IsPlaying}");

        AudioStreamWav wav = CreateSilentWav();
        player.SetMusic(wav, fade: false);
        bool sameStream = player.Stream != null
            && (ReferenceEquals(player.Stream, wav) || player.Stream.GetInstanceId() == wav.GetInstanceId());
        Check("music-set-stream", sameStream, $"stream={(sameStream ? "match" : "mismatch")}");
        Check("music-playing", player.IsPlaying, $"playing={player.IsPlaying}");

        player.StopMusic(fade: false);
        Check("music-stopped", !player.IsPlaying, $"playing={player.IsPlaying}");
        Check("music-stop-keeps-stream", player.Stream != null, $"stream={(player.Stream == null ? "<null>" : "set")}");

        // 同一曲目在停止后可再次 Play（不被“同 stream 已装载”短路吞掉）。
        player.SetMusic(wav, fade: false);
        Check("music-restart-same-stream", player.IsPlaying, $"playing={player.IsPlaying}");

        player.VolumeDb = -6f;
        Check("music-volume-set", Almost(player.VolumeDb, -6f), $"db={player.VolumeDb:F2}");

        player.SetMusic(null, fade: false);
        Check("music-clear-after-play", !player.IsPlaying && player.Stream == null,
            $"playing={player.IsPlaying} stream={(player.Stream == null ? "<null>" : "set")}");
        wav.Dispose();
    }

    private static AudioStreamWav CreateSilentWav() {
        const int frames = 4410; // 0.2 s @ 22050 Hz
        return new AudioStreamWav {
            Data = new byte[frames * 2],
            Format = AudioStreamWav.FormatEnum.Format16Bits,
            MixRate = 22050,
            Stereo = false,
        };
    }

    private static void RestoreCvars(ConsoleCvarStore cvars, (string Name, string Value)[] snapshot) {
        foreach ((string name, string value) in snapshot) {
            cvars.SetString(name, value, out _);
        }
        try {
            AudioBusService.ApplyFromCvars();
        } catch (Exception e) {
            GD.PushWarning($"[AudioBusTest] failed to re-apply buses after restoring cvars: {e.Message}");
        }
    }

    private void Check(string name, bool condition, string detail) {
        _checks++;
        if (condition) {
            GD.Print($"[AudioBusTest] OK   {name}: {detail}");
            return;
        }
        _failures++;
        string line = $"[AudioBusTest] FAIL {name}: {detail}";
        GD.Print(line);
        GD.PrintErr(line);
    }

    private static void Set(ConsoleCvarStore cvars, string name, string value) {
        if (!cvars.SetString(name, value, out string error)) {
            GD.PushWarning($"[AudioBusTest] could not set cvar '{name}': {error}");
        }
    }

    private static string SendOf(int bus) =>
        bus >= 0 && bus < AudioServer.BusCount ? AudioServer.GetBusSend(bus).ToString() : "<missing>";

    private static float BusDb(int bus) =>
        bus >= 0 && bus < AudioServer.BusCount ? AudioServer.GetBusVolumeDb(bus) : 0f;

    private static string DbText(int bus) =>
        bus >= 0 && bus < AudioServer.BusCount ? BusDb(bus).ToString("F4") : "<missing>";

    private static bool Almost(float actual, float expected, float tolerance = ToleranceDb) =>
        Math.Abs(actual - expected) <= tolerance;

    private static bool ReadFlag(string name) {
        string value = OS.GetEnvironment(name).Trim();
        return value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase);
    }
}
