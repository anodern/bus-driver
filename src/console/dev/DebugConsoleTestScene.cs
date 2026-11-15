using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BusDriver.ConsoleHosts;
using BusDriver.Core.Terminal;
using Godot;

namespace BusDriver.ConsoleDev;

/// <summary>
/// Dev scene for the ported debug console (original: <c>g_console</c> cvar + <c>grave</c> →
/// <c>ui t console:system_02</c>; see <c>docs/debug-console.md</c> and
/// <c>docs/debug-console-exe-recon.md</c>).
///
/// <para><b>Headless self-test</b> (<c>BUSDRIVER_CONSOLE_SELFTEST=1</c>): asserts the autoload
/// singleton, the <c>g_console</c> gate (including the original
/// <c>[ui] (t) console:system_02 could not be created/found</c> text), open/close and input-lock
/// state, command dispatch (<c>echo</c>/unknown/cvar), a standalone <see cref="ConsoleSession"/> for
/// <c>exec</c>/history/completion/config+history round-trips, the runtime extension API and the
/// <c>vehicle</c> no-host message. Prints <c>DebugConsoleTest PASS/FAIL</c> and quits with 0/1.</para>
///
/// <para><b>Environment</b>:
/// <list type="bullet">
/// <item><c>BUSDRIVER_CONSOLE_SELFTEST=1</c> — run the headless self-test and exit;</item>
/// <item><c>BUSDRIVER_CONSOLE_HOME</c> — user data directory (original <c>/home</c>); the self-test
/// expects callers to point it at a temporary directory so <c>Documents/Bus Driver</c> is never
/// touched. The autoload reads it during its own <c>_Ready</c>, which runs before this scene, so it
/// cannot be set here;</item>
/// <item><c>BUSDRIVER_CONSOLE_OPEN=1</c> — open the console for the visual capture run;</item>
/// <item><c>BUSDRIVER_CONSOLE_CAPTURE=&lt;png&gt;</c> — save a windowed screenshot after
/// <c>BUSDRIVER_CONSOLE_CAPTURE_FRAMES</c> frames (default 30) and quit. Run without
/// <c>--headless</c>.</item>
/// </list></para>
/// </summary>
public partial class DebugConsoleTestScene : Control {
    public const string SelfTestEnv = "BUSDRIVER_CONSOLE_SELFTEST";
    public const string HomeEnv = "BUSDRIVER_CONSOLE_HOME";
    public const string GateEnv = "BUSDRIVER_CONSOLE";
    public const string OpenEnv = "BUSDRIVER_CONSOLE_OPEN";
    public const string CaptureEnv = "BUSDRIVER_CONSOLE_CAPTURE";
    public const string CaptureFramesEnv = "BUSDRIVER_CONSOLE_CAPTURE_FRAMES";

    bool _selfTest;
    int _frames;
    int _captureFrames = 30;
    string? _capturePath;
    int _checks;
    int _failures;

    public override void _Ready() {
        if (GetEnvFlag(SelfTestEnv)) {
            _selfTest = true;
            bool passed = RunSelfTest();
            GD.Print(passed ? "DebugConsoleTest PASS" : "DebugConsoleTest FAIL");
            GetTree().Quit(passed ? 0 : 1);
            return;
        }

        BuildUi();

        _capturePath = OS.GetEnvironment(CaptureEnv).Trim();
        if (_capturePath.Length == 0) {
            _capturePath = null;
            return;
        }
        if (!_capturePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) {
            _capturePath += ".png";
        }
        _captureFrames = Math.Max(1, ParseEnvInt(CaptureFramesEnv, 30));

        DebugConsole? console = DebugConsole.Instance;
        if (console == null) {
            GD.PushError("DebugConsoleTest: DebugConsole autoload instance is missing; add it to project.godot.");
            return;
        }
        if (GetEnvFlag(OpenEnv) || console.IsOpen) {
            console.Open();
        }
    }

    public override void _Process(double delta) {
        if (_selfTest || _capturePath == null) {
            return;
        }
        _frames++;
        if (_frames < _captureFrames) {
            return;
        }

        string path = _capturePath;
        _capturePath = null;
        Image image = GetViewport().GetTexture().GetImage();
        Error error = image.SavePng(path);
        GD.Print($"DebugConsole capture: path={path} error={error} " +
                 $"size={image.GetWidth()}x{image.GetHeight()}");
        GetTree().Quit(error == Error.Ok ? 0 : 1);
    }

    // ------------------------------------------------------------------ self-test

    bool RunSelfTest() {
        _checks = 0;
        _failures = 0;
        GD.Print("=== DebugConsoleTest ===");

        string? home = System.Environment.GetEnvironmentVariable(HomeEnv);
        if (string.IsNullOrWhiteSpace(home)) {
            GD.PushWarning($"{SelfTestEnv}: {HomeEnv} is not set; the autoload was initialised with " +
                           $"{BusDriver.Core.GamePaths.DataPath}. Set {HomeEnv} to a temporary directory " +
                           "to avoid writing Documents/Bus Driver.");
        } else {
            GD.Print($"  home: {home}");
        }

        string tempRoot = Path.Combine(Path.GetTempPath(),
            "busdriver-console-selftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try {
            RunAutoloadChecks();
            RunStandaloneChecks(tempRoot);
        } catch (Exception e) {
            GD.PushError($"DebugConsoleTest: unexpected {e.GetType().Name}: {e.Message}");
            Check(false, "no unexpected exception");
        } finally {
            try {
                Directory.Delete(tempRoot, recursive: true);
            } catch (Exception) {
                // best effort
            }
        }

        GD.Print(_failures == 0
            ? $"DebugConsoleTest: {_checks} checks, all passed"
            : $"DebugConsoleTest: {_checks} checks, {_failures} failed");
        return _failures == 0;
    }

    void RunAutoloadChecks() {
        DebugConsole? console = DebugConsole.Instance;
        if (!Check(console != null, "DebugConsole autoload instance present")) {
            return;
        }

        ConsoleSession session = console!.Session;
        if (!Check(session != null, "DebugConsole.Session available")) {
            return;
        }

        // 1/2 — gate value. A dev scene becomes g_console=1 only in the autoload's deferred startup,
        // which runs after this scene's _Ready; an env override (BUSDRIVER_CONSOLE) is applied during
        // the autoload's _Ready. Record whichever value is current.
        int gate = session.Cvars.GetInt("g_console");
        string? envGate = System.Environment.GetEnvironmentVariable(GateEnv);
        Check(gate is 0 or 1, $"g_console = {gate} (env {GateEnv}='{envGate ?? "<unset>"}', " +
                              $"data dir '{session.DataDirectory}')");

        // 3 — at g_console=0 toggling must not open and must log the original missing-window text.
        bool hadWindow = console.ConsoleWindowCreated;
        if (gate == 0 && !hadWindow) {
            int before = session.Log.Count;
            console.Toggle();
            bool loggedMissing = NewLines(session, before).Any(l =>
                l.Text.Contains(DebugConsole.ConsoleMissingText, StringComparison.Ordinal));
            Check(!console.IsOpen && loggedMissing,
                $"g_console=0: Toggle() stays closed and logs '{DebugConsole.ConsoleMissingText}'");
        } else {
            GD.Print($"  [skip] g_console=0 gate check: gate={gate} windowCreated={hadWindow} " +
                     "(autoload override or dev-scene default already applied)");
            Check(true, "g_console=0 gate check skipped (gate already enabled)");
        }

        // 4 — enable the gate through the cvar store (runtime only, does not dirty config.cfg),
        // then open through the public API.
        session.Cvars.SetString("g_console", "1", out string gateError);
        Check(string.IsNullOrEmpty(gateError) && console.IsConsoleEnabled(),
            "set g_console=1 via cvar store");
        Check(console.ConsoleWindowCreated, "console window created when g_console=1");
        if (console.IsOpen) {
            console.Close();
        }
        console.Toggle();
        Check(console.IsOpen, "Toggle() opens the console when g_console=1");

        // 5 — input lock while open.
        Check(console.InputLocked, "InputLocked=true while the console is open");

        // 6 — echo execution.
        int echoBefore = session.Log.Count;
        int echoCode = console.Execute("echo hello");
        Check(echoCode == -2 && NewLines(session, echoBefore).Any(l => l.Text == "hello"),
            "Execute(\"echo hello\") logs 'hello'");

        // 7 — unknown command text.
        int unknownBefore = session.Log.Count;
        int unknownCode = console.Execute("nosuchcmd");
        Check(unknownCode == -3 && NewLines(session, unknownBefore).Any(l =>
                l.Text == "[cmd] 'nosuchcmd' - unknown command"),
            "unknown command logs the original text");

        // 8/9/10/11/16 — isolated session with a fake host and a temporary data directory.
        // (Run after the autoload checks; see RunStandaloneChecks below.)

        // 13 — runtime extension command.
        console.RegisterCommand("testext",
            context => {
                context.Session.Log.Add("testext-extension-ok");
                return -2;
            },
            help: "Self-test extension", usage: "testext");
        int extBefore = session.Log.Count;
        int extCode = console.Execute("testext");
        Check(extCode == -2 && NewLines(session, extBefore).Any(l => l.Text == "testext-extension-ok"),
            "RegisterCommand extension executes and logs");

        // 14 — vehicle command without a host (this scene registers none).
        int vehicleBefore = session.Log.Count;
        console.Execute("vehicle");
        List<ConsoleLine> vehicleLines = NewLines(session, vehicleBefore);
        Check(vehicleLines.Any(l => l.Text.Contains("vehicle", StringComparison.OrdinalIgnoreCase)),
            "vehicle command reports a clear message without a provider" +
            (vehicleLines.Count > 0 ? $": '{vehicleLines[^1].Text}'" : ""));

        // 14a — no-argument `vehicle` uses the injectable selection launcher; the text list and the
        // parameterized switch keep their existing behavior.
        IVehicleSelectionLauncher? previousVehicleLauncher = VehicleSelectionLauncher.Instance;
        var selectionLauncher = new FakeVehicleSelectionLauncher();
        VehicleSelectionLauncher.Instance = selectionLauncher;
        var vehicleConsoleHost = new FakeVehicleConsoleHost("vehicle/driveable/remark1.sii");
        console.RegisterVehicleHost(vehicleConsoleHost);

        int openBefore = session.Log.Count;
        int openCode = console.Execute("vehicle");
        Check(openCode == -2 && selectionLauncher.OpenCount == 1 && !console.IsOpen &&
              NewLines(session, openBefore).Any(l => l.Text.Contains("fake selection", StringComparison.OrdinalIgnoreCase)),
            "vehicle without arguments opens the selection window through the launcher");

        int listBefore = session.Log.Count;
        int listCode = console.Execute("vehicle list");
        Check(listCode == -2 &&
              NewLines(session, listBefore).Any(l => l.Text.Contains("remark1", StringComparison.OrdinalIgnoreCase)),
            "vehicle list keeps the text listing with the current-vehicle marker");

        int switchBefore = session.Log.Count;
        int switchCode = console.Execute("vehicle schoolbus1");
        Check(switchCode == -2 && vehicleConsoleHost.LastArgument == "schoolbus1" &&
              NewLines(session, switchBefore).Any(l => l.Text.Contains("schoolbus1", StringComparison.OrdinalIgnoreCase)),
            "vehicle <name> keeps the direct switch path");

        console.UnregisterVehicleHost(vehicleConsoleHost);
        VehicleSelectionLauncher.Instance = previousVehicleLauncher;

        // 14b — route command without a host (this scene registers none).
        int routeBefore = session.Log.Count;
        console.Execute("route");
        List<ConsoleLine> routeLines = NewLines(session, routeBefore);
        Check(routeLines.Any(l => l.Text.Contains("route", StringComparison.OrdinalIgnoreCase)) &&
              routeLines.Any(l => l.Text.Contains("host", StringComparison.OrdinalIgnoreCase)),
            "route command reports a clear message without a provider" +
            (routeLines.Count > 0 ? $": '{routeLines[^1].Text}'" : ""));

        // 14c/14d/14e — `edit` without an editor host uses the global launcher (scene switch in the game);
        // this scene has no editor host, so a fake launcher stands in for the Godot scene switch.
        IMapEditorLauncher? previousLauncher = MapEditorLauncherBridge.Current;
        var editLauncher = new FakeEditorLauncher();
        MapEditorLauncherBridge.Current = editLauncher;
        int editBefore = session.Log.Count;
        int editCode = console.Execute("edit bus1");
        Check(editCode == -2 && editLauncher.LastMap == "bus1" &&
              NewLines(session, editBefore).Any(l => l.Text == "fake editor: bus1"),
            "edit without an editor host delegates to the global launcher");

        editLauncher.Accept = false;
        editLauncher.FailWithMessage = true;
        int editFailBefore = session.Log.Count;
        int editFailCode = console.Execute("edit bus1");
        Check(editFailCode == -3 &&
              NewLines(session, editFailBefore).Any(l => l.Text == "fake editor failure"),
            "edit launcher failure logs the error and returns -3");

        editLauncher.FailWithMessage = false;
        int editDeclinedBefore = session.Log.Count;
        int editDeclinedCode = console.Execute("edit bus1");
        Check(editDeclinedCode == -2 &&
              NewLines(session, editDeclinedBefore).Any(l => l.Text == "edit: not implemented in this port"),
            "declining launcher keeps the legacy not-implemented line");
        MapEditorLauncherBridge.Current = previousLauncher;

        // 12 — g_minicon strip while the console is closed (public MiniBarVisible API).
        console.Close();
        session.Cvars.SetString("g_minicon", "1", out _);
        Check(console.MiniBarVisible,
            $"g_minicon=1 shows the minibar while the console is closed " +
            $"(windowCreated={console.ConsoleWindowCreated})");
        session.Cvars.SetString("g_minicon", "0", out _);

        // 15 — closing releases the input lock.
        console.Close();
        Check(!console.IsOpen && !console.InputLocked,
            "Close() sets IsOpen=false and releases InputLocked");
    }

    void RunStandaloneChecks(string tempRoot) {
        var host = new FakeHost { DataDirectory = tempRoot };
        var session = new ConsoleSession(host);
        session.Load(tempRoot, "");

        // 2 — fresh session keeps the original g_console default of 0.
        Check(session.Cvars.GetInt("g_console") == 0 && session.Cvars.GetInt("g_minicon") == 0,
            "fresh session: g_console/g_minicon default 0");

        // 8 — uset creates a cvar and the bare name prints the original value line.
        session.Execute("uset testcvar 7", ConsoleSource.Console);
        session.Execute("testcvar", ConsoleSource.Console);
        Check(session.Log.Snapshot().Any(l => l.Text == "\"testcvar\" is:\"7\""),
            "uset testcvar 7 + bare testcvar prints '\"testcvar\" is:\"7\"'");

        // 9 — exec a command file with a comment and a nested echo.
        string execPath = Path.Combine(tempRoot, "selftest.cfg").Replace('\\', '/');
        File.WriteAllText(Path.Combine(tempRoot, "selftest.cfg"),
            "# self-test comment\necho nested\n");
        int execBefore = session.Log.Count;
        int execCode = session.Execute($"exec {execPath}", ConsoleSource.Console);
        List<ConsoleLine> execLines = NewLines(session, execBefore);
        Check(execCode == -2 &&
              execLines.Any(l => l.Text == "nested") &&
              execLines.Any(l => l.Text.StartsWith("[sys] Executing", StringComparison.Ordinal)),
            "exec temp file: '# comment' skipped, 'echo nested' executed");

        // 10 — history capacity 25 with add-30 (drop oldest, no dedup).
        for (int i = 0; i < 30; i++) {
            session.History.Add("cmd" + i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        Check(session.History.Count == 25 &&
              session.History.Items[0] == "cmd5" &&
              session.History.Items[^1] == "cmd29",
            $"history add 30 -> {session.History.Count} entries, oldest dropped");

        // 11 — previous/next recall with boundary clamping.
        var history = new ConsoleHistory(25);
        history.Add("a");
        history.Add("b");
        bool recallOk = history.TryPrevious(out string previous1) && previous1 == "b";
        recallOk &= history.TryPrevious(out string previous2) && previous2 == "a";
        recallOk &= history.TryPrevious(out string previous3) && previous3 == "a";
        recallOk &= history.TryNext(out string next1) && next1 == "b";
        recallOk &= !history.TryNext(out _);
        Check(recallOk, "history TryPrevious/TryNext recall and clamp at the boundaries");

        // 11b — Tab completion: unique candidate and common-prefix case.
        ConsoleCompletionResult unique = ConsoleCompletion.Complete("ech", session.Commands.Names());
        ConsoleCompletionResult common = ConsoleCompletion.Complete("g_", session.Commands.Names());
        Check(unique.HasSingleCandidate && unique.Replacement == "echo" &&
              common.Candidates.Count > 1 && common.Replacement == "g_",
            $"completion: unique '{unique.Replacement}', common '{common.Replacement}' " +
            $"({common.Candidates.Count} matches)");

        // 16 — config.cfg + .history.sii round-trip in the temporary home.
        session.Execute("uset g_console 1", ConsoleSource.Console);
        Check(session.SaveConfig(), "SaveConfig writes <home>/config.cfg");
        Check(session.SaveHistory(), "SaveHistory writes <home>/.history.sii");
        Check(File.Exists(Path.Combine(tempRoot, "config.cfg")) &&
              File.Exists(Path.Combine(tempRoot, ".history.sii")),
            "config.cfg and .history.sii exist in the temporary home");

        var host2 = new FakeHost { DataDirectory = tempRoot };
        var reloaded = new ConsoleSession(host2);
        reloaded.Load(tempRoot, "");
        Check(reloaded.Cvars.GetInt("g_console") == 1 &&
              reloaded.Cvars.Find("testcvar")?.Value == "7" &&
              reloaded.History.Count == 25 &&
              reloaded.History.Items[^1] == "cmd29",
            "config/history reload: g_console=1, testcvar=7, 25 history entries");
    }

    // ------------------------------------------------------------------ capture UI

    void BuildUi() {
        var background = new ColorRect {
            Name = "Background",
            Color = new Color(0.05f, 0.06f, 0.08f),
        };
        background.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(background);

        var title = new Label {
            Name = "Title",
            Text = "DEBUG CONSOLE TEST",
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        title.AddThemeFontSizeOverride("font_size", 32);
        title.SetAnchorsAndOffsetsPreset(LayoutPreset.CenterTop);
        title.OffsetTop = 30;
        title.OffsetBottom = 78;
        title.OffsetLeft = -320;
        title.OffsetRight = 320;
        AddChild(title);

        var hint = new Label {
            Name = "Hint",
            Text =
                "Headless self-test:  BUSDRIVER_CONSOLE_SELFTEST=1  +  --headless --fixed-fps 60\n" +
                "Visual capture:      BUSDRIVER_CONSOLE=1  BUSDRIVER_CONSOLE_OPEN=1  " +
                "BUSDRIVER_CONSOLE_CAPTURE=<png>  (no --headless)\n" +
                "User data directory: BUSDRIVER_CONSOLE_HOME=<dir>\n\n" +
                "The console itself is the ported Prism3D panel (grave toggles it when g_console=1).",
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        hint.AddThemeFontSizeOverride("font_size", 16);
        hint.AddThemeColorOverride("font_color", new Color(0.72f, 0.76f, 0.82f));
        hint.SetAnchorsAndOffsetsPreset(LayoutPreset.Center);
        hint.OffsetLeft = -560;
        hint.OffsetRight = 560;
        hint.OffsetTop = -80;
        hint.OffsetBottom = 80;
        AddChild(hint);
    }

    // ------------------------------------------------------------------ helpers

    sealed class FakeHost : IConsoleHost {
        public string VersionString => "0.1 (selftest)";
        public string DataDirectory { get; set; } = "";
    }

    /// <summary>Records no-argument `vehicle` requests without creating a Control/window.</summary>
    sealed class FakeVehicleSelectionLauncher : IVehicleSelectionLauncher {
        public int OpenCount { get; private set; }
        public bool IsOpen { get; private set; }

        public bool TryOpen(IVehicleConsoleHost host, out string message) {
            OpenCount++;
            IsOpen = true;
            message = "fake selection: opened";
            return true;
        }
    }

    /// <summary>Minimal vehicle host: one listing row and a recording switch.</summary>
    sealed class FakeVehicleConsoleHost : IVehicleConsoleHost {
        public FakeVehicleConsoleHost(string path) {
            CurrentVehiclePath = path;
        }

        public string CurrentVehicle => VehicleSiiLibrary.Stem(CurrentVehiclePath);

        public string CurrentVehiclePath { get; private set; }

        public string LastArgument { get; private set; } = "";

        public IReadOnlyList<string> ListVehicles() => new[] { CurrentVehiclePath };

        public bool SwitchVehicle(string argument, out string message) {
            LastArgument = argument;
            CurrentVehiclePath = argument;
            message = $"fake vehicle switch: {argument}";
            return true;
        }

        public bool Unstuck(out string message) {
            message = "fake vehicle unstuck";
            return true;
        }
    }

    /// <summary>Stands in for the Godot scene-switch launcher in the headless console self-test.</summary>
    sealed class FakeEditorLauncher : IMapEditorLauncher {
        public bool Accept { get; set; } = true;
        public bool FailWithMessage { get; set; }
        public string? LastMap { get; private set; }

        public bool TryOpenEditor(string mapArgument, out string message) {
            LastMap = mapArgument;
            if (Accept) {
                message = $"fake editor: {mapArgument}";
                return true;
            }
            message = FailWithMessage ? "fake editor failure" : "";
            return false;
        }
    }

    static List<ConsoleLine> NewLines(ConsoleSession session, int fromIndex) {
        List<ConsoleLine> snapshot = session.Log.Snapshot();
        return fromIndex >= snapshot.Count ? new List<ConsoleLine>() : snapshot.GetRange(fromIndex, snapshot.Count - fromIndex);
    }

    bool Check(bool condition, string message) {
        _checks++;
        if (condition) {
            GD.Print($"  [ok] {message}");
            return true;
        }
        _failures++;
        GD.PushError($"  [FAIL] {message}");
        return false;
    }

    static bool GetEnvFlag(string name) {
        string value = OS.GetEnvironment(name).Trim();
        return value is "1" or "true" or "TRUE" or "yes" or "on";
    }

    static int ParseEnvInt(string name, int fallback) {
        string value = OS.GetEnvironment(name).Trim();
        return int.TryParse(value, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out int parsed) && parsed > 0
            ? parsed
            : fallback;
    }
}
