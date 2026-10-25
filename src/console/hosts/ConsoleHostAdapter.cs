using System;
using System.Globalization;
using System.IO;
using System.Runtime;
using System.Text;
using BusDriver.Audio;
using BusDriver.Core;
using BusDriver.Core.Terminal;
using Godot;

namespace BusDriver.ConsoleHosts;

/// <summary>
/// Godot implementation of the core <see cref="IConsoleHost"/> service surface.
///
/// <para>The classic command set <c>quit</c>, <c>pause</c>, <c>screenshot</c>, <c>mm_*</c>,
/// <c>s_restart</c>, <c>phys_info</c>, <c>g_info</c>, <c>g_set_sun</c>/<c>g_set_sky</c>,
/// <c>g_bus_stop_dump</c>/<c>g_find_stop</c>, <c>g_mode</c>, <c>g_msaa</c> and <c>g_ui_recache</c> is
/// implemented here against the running engine; the scene-specific world/stop data is delegated to
/// the registered <see cref="IWorldConsoleHost"/> (see <see cref="WorldHost"/>).</para>
///
/// <para>Owned by the <c>DebugConsole</c> autoload and constructed with that node; the session (for
/// cvar-driven operations such as <c>s_restart</c>) is looked up lazily so construction order does
/// not matter.</para>
/// </summary>
public sealed class ConsoleHostAdapter : IConsoleHost {
    const string HeadlessDisplayName = "headless";
    const string ScreenshotExtension = ".png";
    const int ScreenshotLimit = 99999;

    readonly Node _owner;

    public ConsoleHostAdapter(Node owner) {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        WorldHost = ConsoleHostRegistry.WorldHost;
    }

    /// <summary>World/route data provider for the <c>g_*</c> debug commands (set by the autoload
    /// when a scene registers itself; null outside such scenes).</summary>
    public IWorldConsoleHost? WorldHost { get; set; }

    ConsoleSession? Session => DebugConsole.Instance?.Session;

    // ------------------------------------------------------------------ basic engine services

    public string VersionString {
        get {
            string version = "0.1";
            try {
                Variant setting = ProjectSettings.GetSetting("application/config/version", "0.1");
                if (setting.VariantType == Variant.Type.String) {
                    string text = setting.AsString().Trim();
                    if (text.Length > 0) {
                        version = text;
                    }
                }
            } catch (Exception) {
                // Project settings are always available in Godot; keep the fallback anyway.
            }
            return version + " (godot-4.8)";
        }
    }

    public string DataDirectory => GamePaths.DataPath;

    public bool Headless => DisplayServer.GetName().Equals(HeadlessDisplayName, StringComparison.OrdinalIgnoreCase);

    public bool Paused => _owner.GetTree()?.Paused ?? false;

    public void Quit() {
        _owner.GetTree()?.Quit(0);
    }

    public bool TogglePause(out bool paused) {
        SceneTree? tree = _owner.GetTree();
        if (tree == null) {
            paused = false;
            return false;
        }
        tree.Paused = !tree.Paused;
        paused = tree.Paused;
        return true;
    }

    // ------------------------------------------------------------------ screenshot

    public bool TryScreenshot(out string message) {
        if (Headless) {
            message = "screenshot: not available in headless mode";
            return false;
        }

        try {
            string directory = Path.Combine(DataDirectory, "screenshot");
            Directory.CreateDirectory(directory);
            string path = NextScreenshotPath(directory);
            if (path.Length == 0) {
                message = $"screenshot: refusing to create more images ({ScreenshotLimit} limit exceeded)";
                return false;
            }

            Image image = _owner.GetViewport().GetTexture().GetImage();
            if (image == null || image.IsEmpty()) {
                message = "screenshot: viewport image is empty";
                return false;
            }
            Error error = image.SavePng(path);
            if (error != Error.Ok) {
                message = $"screenshot: could not save '{path}' ({error})";
                return false;
            }

            message = $"screenshot: saved {path}";
            return true;
        } catch (Exception e) {
            message = $"screenshot: {e.Message}";
            return false;
        }
    }

    static string NextScreenshotPath(string directory) {
        for (int index = 1; index <= ScreenshotLimit; index++) {
            string candidate = Path.Combine(directory, "bus_" + index.ToString("D5", CultureInfo.InvariantCulture) + ScreenshotExtension);
            if (!File.Exists(candidate)) {
                return candidate;
            }
        }
        return "";
    }

    // ------------------------------------------------------------------ memory counters (mm_*)

    public bool TryGetMemoryStats(out ConsoleMemoryStats stats) {
        long staticBytes = 0;
        try {
            staticBytes = (long)OS.GetStaticMemoryUsage();
        } catch (Exception) {
            // Not available on every platform; the managed counters below still work.
        }

        long managedBytes = GC.GetTotalMemory(false);
        int objects = ToInt(Performance.GetMonitor(Performance.Monitor.ObjectCount));
        int resources = ToInt(Performance.GetMonitor(Performance.Monitor.ObjectResourceCount));
        int nodes = ToInt(Performance.GetMonitor(Performance.Monitor.ObjectNodeCount));
        stats = new ConsoleMemoryStats(
            staticBytes,
            managedBytes,
            objects,
            resources,
            nodes,
            $"managed heap: {FormatBytes(managedBytes)}  committed: {FormatBytes(GC.GetGCMemoryInfo().TotalCommittedBytes)}" +
            $"  gc gen0/1/2: {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}");
        return true;
    }

    public bool TryFlushMemory(out string message) {
        long before = GC.GetTotalMemory(false);
        RunFullCollection();
        long after = GC.GetTotalMemory(false);
        message = $"mm_flush: {FormatBytes(before)} -> {FormatBytes(after)}";
        return true;
    }

    public bool TryDefragmentMemory(out string message) {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        long before = GC.GetTotalMemory(false);
        RunFullCollection();
        long after = GC.GetTotalMemory(false);
        message = $"mm_defrag: large object heap compacted ({FormatBytes(before)} -> {FormatBytes(after)})";
        return true;
    }

    public bool TryCheckMemory(out string message) {
        GCMemoryInfo info = GC.GetGCMemoryInfo();
        message = $"mm_check: managed heap {FormatBytes(info.HeapSizeBytes)} of " +
                  $"{FormatBytes(info.TotalAvailableMemoryBytes)} available, " +
                  $"fragmented {FormatBytes(info.FragmentedBytes)}, pending={info.FinalizationPendingCount}";
        return true;
    }

    static void RunFullCollection() {
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    // ------------------------------------------------------------------ audio / physics

    /// <summary>
    /// Port approximation of the original sound-device restart: the Godot audio device is not
    /// recreated, but the current <c>s_*_volume</c>/<c>s_*_enabled</c> cvars are re-applied to the
    /// AudioServer buses so a cvar change (or a lost bus) is picked up immediately.
    /// </summary>
    public void RestartAudio() {
        ConsoleSession? session = Session;
        float sfxVolume = session?.Cvars.GetFloat("s_sfx_volume") ?? 1f;
        float musicVolume = session?.Cvars.GetFloat("s_music_volume") ?? 0.8f;
        bool sfxEnabled = (session?.Cvars.GetInt("s_sfx_enabled") ?? 1) != 0;
        bool musicEnabled = (session?.Cvars.GetInt("s_music_enabled") ?? 1) != 0;

        float sfxDb = VolumeDb(sfxEnabled ? sfxVolume : 0f);
        int master = AudioServer.GetBusIndex("Master");
        if (master >= 0) {
            AudioServer.SetBusVolumeDb(master, sfxDb);
        }
        int vehicles = AudioServer.GetBusIndex(AudioWorld.VehiclesBusName);
        if (vehicles >= 0) {
            AudioServer.SetBusVolumeDb(vehicles, sfxDb);
        }
        int music = AudioServer.GetBusIndex("Music");
        if (music >= 0) {
            AudioServer.SetBusVolumeDb(music, VolumeDb(musicEnabled ? musicVolume : 0f));
        }

        GD.Print($"[snd] restart: sfx={sfxVolume:F2} ({(sfxEnabled ? "on" : "off")}) " +
                 $"music={musicVolume:F2} ({(musicEnabled ? "on" : "off")})");
    }

    public bool TryGetPhysicsInfo(out string message) {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture,
            $"engine: physics_frames={Engine.GetPhysicsFrames()} tick_rate={Engine.PhysicsTicksPerSecond} " +
            $"process_fps={Engine.GetFramesPerSecond():F1}");
        try {
            text.Append(CultureInfo.InvariantCulture,
                $" active_objects={ToInt(PhysicsServer3D.GetProcessInfo(PhysicsServer3D.ProcessInfo.ActiveObjects))}" +
                $" collision_pairs={ToInt(PhysicsServer3D.GetProcessInfo(PhysicsServer3D.ProcessInfo.CollisionPairs))}" +
                $" islands={ToInt(PhysicsServer3D.GetProcessInfo(PhysicsServer3D.ProcessInfo.IslandCount))}");
        } catch (Exception) {
            text.Append(" physics_server=unavailable");
        }

        IVehicleConsoleHost? vehicleHost = ActiveVehicleHost();
        if (vehicleHost != null) {
            string current = vehicleHost.CurrentVehicle;
            text.Append(" vehicle=").Append(string.IsNullOrWhiteSpace(current) ? "<none>" : current);
            string pose = vehicleHost.CurrentVehiclePose;
            if (!string.IsNullOrWhiteSpace(pose)) {
                text.Append(" pose=").Append(pose);
            }
        }

        message = text.ToString();
        return true;
    }

    // ------------------------------------------------------------------ world / environment (g_*)

    public bool TryGetWorldStats(out string message) {
        IWorldConsoleHost? host = ActiveWorldHost();
        if (host == null) {
            message = "g_info: no world provider";
            return false;
        }
        message = host.GetWorldStats();
        return true;
    }

    public bool TryApplySun(string argument, out string message) {
        if (!TryParseIndex("g_set_sun", argument, out int index, out message)) {
            return false;
        }
        IWorldConsoleHost? host = ActiveWorldHost();
        if (host == null) {
            message = "g_set_sun: no environment provider";
            return false;
        }
        return host.ApplySun(index, out message);
    }

    public bool TryApplySky(string argument, out string message) {
        if (!TryParseIndex("g_set_sky", argument, out int index, out message)) {
            return false;
        }
        IWorldConsoleHost? host = ActiveWorldHost();
        if (host == null) {
            message = "g_set_sky: no environment provider";
            return false;
        }
        return host.ApplySky(index, out message);
    }

    public bool TryDumpBusStops(out string message) {
        IWorldConsoleHost? host = ActiveWorldHost();
        if (host == null) {
            message = "g_bus_stop_dump: no route/world provider";
            return false;
        }
        message = host.DumpBusStops();
        return true;
    }

    public bool TryFindStop(string argument, out string message) {
        IWorldConsoleHost? host = ActiveWorldHost();
        if (host == null) {
            message = "g_find_stop: no route/world provider";
            return false;
        }
        message = host.FindStop(argument);
        return true;
    }

    // ------------------------------------------------------------------ display (g_mode / g_msaa / g_ui_recache)

    public bool TrySetWindowMode(out string message) {
        if (Headless) {
            message = "g_mode: not available in headless mode";
            return false;
        }

        DisplayServer.WindowMode current = DisplayServer.WindowGetMode();
        bool fullscreen = current is DisplayServer.WindowMode.Fullscreen or DisplayServer.WindowMode.ExclusiveFullscreen;
        DisplayServer.WindowMode next = fullscreen
            ? DisplayServer.WindowMode.Windowed
            : DisplayServer.WindowMode.Fullscreen;
        DisplayServer.WindowSetMode(next);
        message = next == DisplayServer.WindowMode.Fullscreen ? "g_mode: fullscreen" : "g_mode: windowed";
        return true;
    }

    public bool TrySetMsaa(string argument, out string message) {
        Viewport? viewport = _owner.GetViewport();
        if (viewport == null) {
            message = "g_msaa: no viewport";
            return false;
        }

        if (string.IsNullOrWhiteSpace(argument)) {
            message = $"g_msaa: current {DescribeMsaa(viewport.Msaa3D)}";
            return true;
        }
        if (!int.TryParse(argument.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int samples)) {
            message = $"g_msaa: invalid value '{argument}' (expected 0, 2, 4 or 8)";
            return false;
        }

        Viewport.Msaa msaa;
        switch (samples) {
            case 0:
                msaa = Viewport.Msaa.Disabled;
                break;
            case 2:
                msaa = Viewport.Msaa.Msaa2X;
                break;
            case 4:
                msaa = Viewport.Msaa.Msaa4X;
                break;
            case 8:
                msaa = Viewport.Msaa.Msaa8X;
                break;
            default:
                message = $"g_msaa: invalid value '{argument}' (expected 0, 2, 4 or 8)";
                return false;
        }

        viewport.Msaa3D = msaa;
        Session?.Cvars.SetString("r_msaa", samples.ToString(CultureInfo.InvariantCulture), out _);
        message = $"g_msaa: {DescribeMsaa(msaa)}";
        return true;
    }

    public void RebuildConsoleUi() {
        DebugConsole.Instance?.RebuildUi();
    }

    // ------------------------------------------------------------------ helpers

    IVehicleConsoleHost? ActiveVehicleHost() =>
        ConsoleHostRegistry.VehicleHost ?? DebugConsole.Instance?.VehicleHost;

    IWorldConsoleHost? ActiveWorldHost() =>
        WorldHost ?? ConsoleHostRegistry.WorldHost ?? DebugConsole.Instance?.WorldHost;

    static bool TryParseIndex(string command, string argument, out int index, out string message) {
        index = 0;
        if (string.IsNullOrWhiteSpace(argument)) {
            message = $"{command}: missing index";
            return false;
        }
        if (!int.TryParse(argument.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out index)) {
            message = $"{command}: invalid index '{argument}'";
            return false;
        }
        if (index < 0) {
            message = $"{command}: invalid index '{argument}'";
            return false;
        }
        message = "";
        return true;
    }

    static string DescribeMsaa(Viewport.Msaa msaa) => msaa switch {
        Viewport.Msaa.Disabled => "off",
        Viewport.Msaa.Msaa2X => "MSAA 2x",
        Viewport.Msaa.Msaa4X => "MSAA 4x",
        Viewport.Msaa.Msaa8X => "MSAA 8x",
        _ => msaa.ToString(),
    };

    /// <summary>Converts a linear 0..1 volume to bus dB; 0 maps to silence (-80 dB).</summary>
    static float VolumeDb(float linear) {
        if (linear <= 0.0001f) {
            return -80f;
        }
        return Mathf.LinearToDb(Mathf.Min(linear, 1f));
    }

    static int ToInt(double value) =>
        value >= int.MaxValue ? int.MaxValue : value <= int.MinValue ? int.MinValue : (int)value;

    static string FormatBytes(long bytes) {
        if (bytes < 1024L) {
            return bytes.ToString(CultureInfo.InvariantCulture) + " B";
        }
        double value = bytes;
        string[] units = { "KiB", "MiB", "GiB", "TiB" };
        int unit = -1;
        do {
            value /= 1024.0;
            unit++;
        } while (value >= 1024.0 && unit < units.Length - 1);
        return value.ToString("F2", CultureInfo.InvariantCulture) + " " + units[unit];
    }
}
