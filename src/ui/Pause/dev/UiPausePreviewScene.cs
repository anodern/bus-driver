using System;
using System.Threading.Tasks;
using BusDriver.ConsoleHosts;
using BusDriver.UI.Pause;
using Godot;

namespace BusDriver.UI.Pause.dev;

/// <summary>
/// Dev preview / self-test host for <see cref="PauseMenuOverlay"/> (M3, docs/ui-development-plan.md §5).
///
/// <para>The scene draws a flat stand-in for a gameplay frame, mounts the overlay through
/// <see cref="PauseMenuOverlay.Ensure"/> and then either</para>
/// <list type="bullet">
///   <item><description>runs the headless self-test (<c>BUSDRIVER_UI_PAUSE_SELFTEST=1</c>): pause state,
///   button/tab structure, Esc handling, embedded options pages, quit-through-override and pause-state
///   restoration — prints <c>UiPausePreview PASS (N checks)</c> and exits 0/1; or</description></item>
///   <item><description>saves a screenshot (<c>BUSDRIVER_UI_CAPTURE=&lt;png&gt;</c>, optionally
///   <c>BUSDRIVER_UI_CAPTURE_LOCALE</c> and <c>BUSDRIVER_UI_PAUSE_CAPTURE_STATE=paused|options|audio|language</c>)
///   without running the self-test.</description></item>
/// </list>
///
/// <para>No RouteDriveTest dependency: the checks operate on the overlay and its own nodes only.</para>
/// </summary>
public partial class UiPausePreviewScene : Control {
    const string SelftestEnv = "BUSDRIVER_UI_PAUSE_SELFTEST";
    const string CaptureEnv = "BUSDRIVER_UI_CAPTURE";
    const string CaptureFramesEnv = "BUSDRIVER_UI_CAPTURE_FRAMES";
    const string CaptureLocaleEnv = "BUSDRIVER_UI_CAPTURE_LOCALE";
    const string CaptureStateEnv = "BUSDRIVER_UI_PAUSE_CAPTURE_STATE";

    PauseMenuOverlay? _overlay;
    string _originalLocale = string.Empty;
    int _resumedCount;
    int _checks;
    int _failures;
    bool _finished;

    public override void _Ready() {
        ProcessMode = ProcessModeEnum.Always;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;
        BuildFakeGameplay();

        bool selftest = EnvFlag(SelftestEnv);
        string capturePath = Env(CaptureEnv);
        if (!selftest && string.IsNullOrEmpty(capturePath)) {
            return;
        }
        _ = RunAsync(selftest, capturePath);
    }

    // ---------------------------------------------------------------- fake gameplay backdrop

    void BuildFakeGameplay() {
        var background = new ColorRect {
            Name = "PreviewGameplay",
            Color = new Color(0.23f, 0.18f, 0.14f),
            MouseFilter = MouseFilterEnum.Ignore,
        };
        background.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(background);

        var bottomBar = new ColorRect {
            Name = "PreviewHudBar",
            Color = new Color(0.14f, 0.10f, 0.08f),
            MouseFilter = MouseFilterEnum.Ignore,
        };
        bottomBar.AnchorLeft = 0f;
        bottomBar.AnchorTop = 1f;
        bottomBar.AnchorRight = 1f;
        bottomBar.AnchorBottom = 1f;
        bottomBar.OffsetTop = -132f;
        AddChild(bottomBar);

        var fakePlate = new ColorRect {
            Name = "PreviewHudPlate",
            Color = new Color(0.93f, 0.89f, 0.78f),
            MouseFilter = MouseFilterEnum.Ignore,
        };
        fakePlate.AnchorLeft = 1f;
        fakePlate.AnchorTop = 0f;
        fakePlate.AnchorRight = 1f;
        fakePlate.AnchorBottom = 0f;
        fakePlate.OffsetLeft = -420f;
        fakePlate.OffsetTop = 36f;
        fakePlate.OffsetRight = -36f;
        fakePlate.OffsetBottom = 196f;
        AddChild(fakePlate);

        var fakeGoldBar = new ColorRect {
            Name = "PreviewHudGold",
            Color = new Color(0.95f, 0.79f, 0.30f),
            MouseFilter = MouseFilterEnum.Ignore,
        };
        fakeGoldBar.AnchorLeft = 0f;
        fakeGoldBar.AnchorTop = 1f;
        fakeGoldBar.AnchorRight = 0f;
        fakeGoldBar.AnchorBottom = 1f;
        fakeGoldBar.OffsetLeft = 40f;
        fakeGoldBar.OffsetTop = -96f;
        fakeGoldBar.OffsetRight = 360f;
        fakeGoldBar.OffsetBottom = -84f;
        AddChild(fakeGoldBar);
    }

    // ---------------------------------------------------------------- async driver

    async Task RunAsync(bool selftest, string capturePath) {
        await NextFramesAsync(3);
        _overlay = PauseMenuOverlay.Ensure();
        if (string.IsNullOrEmpty(capturePath)) {
            await RunSelftestAsync();
        } else {
            await RunCaptureAsync(capturePath);
        }
    }

    async Task RunCaptureAsync(string path) {
        if (_overlay == null) {
            GD.PushError("[ui-pause-preview] PauseMenuOverlay.Ensure() returned null.");
            Finish(false);
            return;
        }
        _originalLocale = UiL10n.Locale;
        string locale = Env(CaptureLocaleEnv);
        if (!string.IsNullOrEmpty(locale)) {
            UiL10n.SetLocale(locale);
        }
        PauseMenuOverlay.Show();
        string state = Env(CaptureStateEnv);
        if (string.Equals(state, "options", StringComparison.OrdinalIgnoreCase)) {
            _overlay.OpenOptions();
        } else if (string.Equals(state, "audio", StringComparison.OrdinalIgnoreCase)) {
            _overlay.OpenOptions();
            _overlay.SelectTab(PauseMenuOverlay.PauseOptionsTab.Audio);
        } else if (string.Equals(state, "language", StringComparison.OrdinalIgnoreCase)) {
            _overlay.OpenOptions();
            _overlay.SelectTab(PauseMenuOverlay.PauseOptionsTab.Language);
        } else if (string.Equals(state, "controls", StringComparison.OrdinalIgnoreCase)) {
            _overlay.OpenOptions();
            _overlay.SelectTab(PauseMenuOverlay.PauseOptionsTab.Controls);
        }
        await NextFramesAsync(EnvInt(CaptureFramesEnv, 20));

        try {
            Image image = GetViewport().GetTexture().GetImage();
            Error error = image.SavePng(path);
            if (error == Error.Ok) {
                GD.Print($"[ui-pause-preview] capture saved: {path} ({image.GetWidth()}x{image.GetHeight()})");
            } else {
                GD.PushWarning($"[ui-pause-preview] saving screenshot failed: {error}");
            }
        } catch (Exception e) {
            GD.PushWarning($"[ui-pause-preview] screenshot failed: {e.Message}");
        }

        // Restore the review locale only after the PNG was written so the capture keeps its language.
        RestoreLocale();
        Finish(true);
    }

    async Task RunSelftestAsync() {
        if (_overlay == null) {
            GD.PushError("[ui-pause-preview] PauseMenuOverlay.Ensure() returned null.");
            Finish(false);
            return;
        }
        SceneTree tree = GetTree();
        _originalLocale = UiL10n.Locale;
        tree.Paused = false;
        _overlay.Resumed += OnResumed;

        Check(_overlay.GetParent() == tree.Root, "overlay is mounted under SceneTree.Root");
        Check(_overlay.Layer == PauseMenuOverlay.OverlayLayer, "overlay uses the high pause canvas layer");
        Check(_overlay.ProcessMode == ProcessModeEnum.Always, "overlay keeps processing while paused");
        Check(_overlay.Metrics.Scale > 0f, "overlay has responsive metrics");
        Check(_overlay.Root?.Theme != null, "overlay root carries the UI theme");
        Check(!_overlay.IsOpen, "overlay starts hidden");
        Check(!tree.Paused, "tree starts unpaused");

        // --- open / structure -------------------------------------------------
        PauseMenuOverlay.Show();
        Check(_overlay.IsOpen, "Show() opens the overlay");
        Check(tree.Paused, "Show() pauses the scene tree");
        Check(_overlay.Root?.Visible == true, "overlay root becomes visible");
        Check(!_overlay.IsOptionsOpen, "pause buttons are shown first");
        Check(_overlay.ResumeButton != null && _overlay.OptionsButton != null && _overlay.QuitButton != null,
            "pause panel has Resume/Options/Quit buttons");
        Check(!string.IsNullOrEmpty(_overlay.TitleText), "pause title is localized and non-empty");
        Check(_overlay.TitleText == UiL10n.Tr("ui_pause_title", "PAUSED"),
            "pause title resolves the ui_pause_title key");
        Check(FindLabel(_overlay, "PauseHint") != null, "pause panel shows the Esc hint");
        Check(_overlay.Root?.FindChild("PauseBackdrop", true, false) is ColorRect,
            "overlay dims the gameplay with a backdrop");

        // --- repeated open is idempotent ---------------------------------------
        PauseMenuOverlay.Show();
        Check(tree.Paused && _overlay.IsOpen && _resumedCount == 0, "repeated Show() is a no-op");

        // --- Esc handling ------------------------------------------------------
        InputEventAction cancel = CancelEvent();
        _overlay._UnhandledInput(cancel);
        Check(!_overlay.IsOpen, "Esc closes the pause menu");
        Check(!tree.Paused, "Esc restores the unpaused state");
        Check(_resumedCount == 1, "Resume raised exactly one Resumed event");

        ConsoleInputLock.Active = true;
        _overlay._UnhandledInput(CancelEvent());
        Check(!_overlay.IsOpen, "Esc is ignored while the console owns the input lock");
        ConsoleInputLock.Active = false;

        _overlay._UnhandledInput(CancelEvent());
        Check(_overlay.IsOpen && tree.Paused, "Esc opens the pause menu from gameplay");

        // --- embedded options --------------------------------------------------
        _overlay.OpenOptions();
        Check(_overlay.IsOptionsOpen, "Options opens the embedded options panel");
        Check(tree.Paused, "opening options keeps the tree paused");
        Check(FindControl(_overlay, "PausePanel")?.Visible == false, "pause buttons are hidden behind options");
        Check(FindControl(_overlay, "PauseOptionsPanel")?.Visible == true, "options panel becomes visible");
        Check(FindControl(_overlay, "PauseTabDisplay") != null &&
              FindControl(_overlay, "PauseTabAudio") != null &&
              FindControl(_overlay, "PauseTabLanguage") != null &&
              FindControl(_overlay, "PauseTabControls") != null,
            "options panel has the four M1 tabs");
        Check(_overlay.OptionsContent != null && _overlay.OptionsContent.GetChildCount() >= 7,
            "display page lists the read-only display values");
        Check(CountAll<HSlider>(_overlay.OptionsContent) == 0, "display page is read-only (no sliders)");

        _overlay.SelectTab(PauseMenuOverlay.PauseOptionsTab.Audio);
        await NextFramesAsync(1);
        Check(_overlay.ActiveTab == PauseMenuOverlay.PauseOptionsTab.Audio, "audio tab becomes active");
        Check(CountAll<HSlider>(_overlay.OptionsContent) == 2, "audio page has two volume sliders");
        Check(CountAll<Button>(_overlay.OptionsContent) == 2, "audio page has two mute toggles");

        float previousMusic = UiSettings.GetFloat("s_music_volume", 0.8f);
        float probe = Math.Abs(previousMusic - 0.42f) < 0.001f ? 0.37f : 0.42f;
        bool wroteMusic = UiSettings.SetFloat("s_music_volume", probe);
        Check(wroteMusic && Math.Abs(UiSettings.GetFloat("s_music_volume") - probe) < 0.001f,
            "audio page writes the s_music_volume cvar");
        UiSettings.SetFloat("s_music_volume", previousMusic);
        Check(UiSettings.ApplyAudioFromCvars(), "audio cvars reach AudioBusService.ApplyFromCvars");

        _overlay.SelectTab(PauseMenuOverlay.PauseOptionsTab.Language);
        await NextFramesAsync(1);
        Check(CountPrefixed<Button>(_overlay.OptionsContent, "PauseLocale_") == 12,
            "language page lists all twelve interface languages");
        string beforeLocale = UiL10n.Locale;
        bool switched = UiL10n.SetLocale("zh_cn");
        Check(switched, "language page can switch to zh_cn");
        Check(string.Equals(UiL10n.Locale, "zh_cn", StringComparison.OrdinalIgnoreCase),
            "UiL10n reports zh_cn after the switch");
        Check(string.Equals(UiSettings.GetString("g_lang", string.Empty), "zh_cn", StringComparison.OrdinalIgnoreCase),
            "g_lang cvar follows the language switch");
        Check(_overlay.TitleText == UiL10n.Tr("ui_pause_title", "PAUSED"),
            "pause title re-localizes after the language switch");
        Check(CountPrefixed<Button>(FindControl(_overlay, "PauseOptionsPanel"), "PauseLocale_") == 12,
            "language page rebuilds after the locale change");
        UiL10n.SetLocale(beforeLocale);
        Check(string.Equals(UiL10n.Locale, beforeLocale, StringComparison.OrdinalIgnoreCase),
            "original locale restored");

        _overlay.SelectTab(PauseMenuOverlay.PauseOptionsTab.Controls);
        await NextFramesAsync(1);
        Check(_overlay.OptionsContent != null && _overlay.OptionsContent.GetChildCount() >= 21,
            "controls page lists the read-only bindings");

        _overlay.CloseOptions();
        Check(!_overlay.IsOptionsOpen, "Back closes the embedded options page");
        Check(tree.Paused, "the tree is still paused after closing options");

        // --- quit through the override ----------------------------------------
        string? capturedPath = null;
        int resumedBeforeQuit = _resumedCount;
        PauseMenuOverlay.SceneChangeOverride = path => capturedPath = path;
        _overlay.QuitToMainMenu();
        PauseMenuOverlay.SceneChangeOverride = null;
        Check(capturedPath == PauseMenuOverlay.MainMenuScenePath, "Quit goes through SceneChangeOverride");
        Check(!_overlay.IsOpen, "Quit closes the overlay");
        Check(!tree.Paused, "Quit restores the unpaused state");
        Check(_resumedCount == resumedBeforeQuit, "Quit does not raise Resumed");

        // --- pause-state restoration ------------------------------------------
        tree.Paused = true;
        PauseMenuOverlay.Show();
        Check(_overlay.IsOpen && tree.Paused, "Show() keeps a pre-paused tree paused");
        PauseMenuOverlay.Hide();
        Check(!_overlay.IsOpen && tree.Paused, "Hide() restores the pre-existing paused state");
        tree.Paused = false;

        PauseMenuOverlay.Hide();
        Check(!_overlay.IsOpen && !tree.Paused, "Hide() on a closed overlay is a no-op");

        // --- Esc order: options first, then resume -----------------------------
        PauseMenuOverlay.Show();
        _overlay.OpenOptions();
        _overlay._UnhandledInput(CancelEvent());
        Check(_overlay.IsOpen && !_overlay.IsOptionsOpen, "Esc closes the options page before resuming");
        _overlay._UnhandledInput(CancelEvent());
        Check(!_overlay.IsOpen && !tree.Paused, "the second Esc resumes the game");

        _overlay.Resumed -= OnResumed;
        RestoreLocale();
        Finish(_failures == 0);
    }

    void OnResumed() {
        _resumedCount++;
    }

    // ---------------------------------------------------------------- checks / helpers

    void Check(bool condition, string message) {
        _checks++;
        if (condition) {
            GD.Print($"[ui-pause-preview] ok: {message}");
            return;
        }
        _failures++;
        GD.PrintErr($"[ui-pause-preview] FAIL: {message}");
    }

    void Finish(bool passed) {
        if (_finished) {
            return;
        }
        _finished = true;
        RestoreLocale();
        PauseMenuOverlay.Hide();
        RestorePause();
        if (passed) {
            GD.Print($"UiPausePreview PASS ({_checks} checks)");
        } else {
            GD.PrintErr($"UiPausePreview FAIL ({_failures} failure(s), {_checks} checks)");
        }
        GetTree().Quit(passed ? 0 : 1);
    }

    void RestorePause() {
        SceneTree? tree = GetTree();
        if (tree != null && tree.Paused) {
            tree.Paused = false;
        }
    }

    void RestoreLocale() {
        if (string.IsNullOrEmpty(_originalLocale)) {
            return;
        }
        if (!string.Equals(UiL10n.Locale, _originalLocale, StringComparison.OrdinalIgnoreCase)) {
            UiL10n.SetLocale(_originalLocale);
        }
    }

    static InputEventAction CancelEvent() => new() { Action = "ui_cancel", Pressed = true };

    async Task NextFramesAsync(int frames) {
        SceneTree? tree = GetTree();
        if (tree == null) {
            return;
        }
        for (int i = 0; i < Math.Max(1, frames); i++) {
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }
    }

    static string Env(string name) => System.Environment.GetEnvironmentVariable(name)?.Trim() ?? string.Empty;

    static bool EnvFlag(string name) {
        string value = Env(name);
        return value == "1" || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
    }

    static int EnvInt(string name, int fallback) =>
        int.TryParse(Env(name), System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out int value) && value > 0
            ? value
            : fallback;

    static Label? FindLabel(Node? root, string name) => root?.FindChild(name, true, false) as Label;

    static Control? FindControl(Node? root, string name) => root?.FindChild(name, true, false) as Control;

    static int CountAll<T>(Node? root) where T : Node {
        if (root == null) {
            return 0;
        }
        int count = 0;
        foreach (Node child in root.GetChildren()) {
            if (child is T) {
                count++;
            }
            count += CountAll<T>(child);
        }
        return count;
    }

    static int CountPrefixed<T>(Node? root, string prefix) where T : Node {
        if (root == null) {
            return 0;
        }
        int count = 0;
        foreach (Node child in root.GetChildren()) {
            if (child is T && child.Name.ToString().StartsWith(prefix, StringComparison.Ordinal)) {
                count++;
            }
            count += CountPrefixed<T>(child, prefix);
        }
        return count;
    }
}
