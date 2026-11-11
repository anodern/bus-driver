using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using BusDriver.Core.Game;
using BusDriver.UI.Results;
using Godot;

namespace BusDriver.UI.Results.dev;

/// <summary>
/// Dev preview / self-test host for <see cref="HighScoreOverlay"/> and <see cref="HighScoreView"/>
/// (M4, docs/ui-development-plan.md §5).
///
/// <para>The scene draws a flat stand-in for a gameplay frame, points its own temporary
/// <c>BUSDRIVER_SAVE_DIR</c> at a seeded save directory and then either</para>
/// <list type="bullet">
///   <item><description>runs the headless self-test (<c>BUSDRIVER_UI_HIGHSCORE_SELFTEST=1</c>): mission
///   list, six-row table, highlighted row, keyboard/click switching, empty save directory, repeated
///   Show, back handling and the 1280×720 layout — prints <c>UiHighScorePreview PASS (N checks)</c> and
///   exits 0/1; or</description></item>
///   <item><description>saves a screenshot (<c>BUSDRIVER_UI_CAPTURE=&lt;png&gt;</c>, optionally
///   <c>BUSDRIVER_UI_CAPTURE_LOCALE</c> and <c>BUSDRIVER_UI_CAPTURE_FRAMES</c>) without running the
///   self-test. When <c>BUSDRIVER_SAVE_DIR</c> is not already set, demo scores are written to a
///   temporary directory so the capture shows a populated board.</description></item>
/// </list>
///
/// <para>The board itself is read-only: the only writes are the seed save files inside the temporary
/// directory (deleted again on exit) and the high-score view never records a score.</para>
/// </summary>
public partial class UiHighScorePreviewScene : Control {
    const string SelftestEnv = "BUSDRIVER_UI_HIGHSCORE_SELFTEST";
    const string CaptureEnv = "BUSDRIVER_UI_CAPTURE";
    const string CaptureFramesEnv = "BUSDRIVER_UI_CAPTURE_FRAMES";
    const string CaptureLocaleEnv = "BUSDRIVER_UI_CAPTURE_LOCALE";
    const string SaveDirectoryEnv = "BUSDRIVER_SAVE_DIR";

    HighScoreOverlay? _overlay;
    string _originalLocale = string.Empty;
    string? _originalSaveDirectory;
    string _tempRoot = string.Empty;
    string _seededDirectory = string.Empty;
    string _emptyDirectory = string.Empty;
    int _checks;
    int _failures;
    int _backRequests;
    bool _finished;

    public override void _Ready() {
        ProcessMode = ProcessModeEnum.Always;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;
        BuildFakeGameplay();

        bool selftest = EnvFlag(SelftestEnv);
        string capturePath = Env(CaptureEnv);
        if (!selftest && capturePath.Length == 0) {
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
        if (capturePath.Length > 0) {
            await RunCaptureAsync(capturePath);
        } else {
            await RunSelftestAsync();
        }
    }

    async Task RunSelftestAsync() {
        _originalLocale = UiL10n.Locale;
        _originalSaveDirectory = System.Environment.GetEnvironmentVariable(SaveDirectoryEnv);

        _tempRoot = Path.Combine(Path.GetTempPath(), $"busdriver-ui-highscore-{System.Environment.ProcessId}");
        _seededDirectory = Path.Combine(_tempRoot, "seeded");
        _emptyDirectory = Path.Combine(_tempRoot, "empty");
        Directory.CreateDirectory(_seededDirectory);
        Directory.CreateDirectory(_emptyDirectory);

        var store = new MissionSaveStore(_seededDirectory);
        int rankAirport = store.RecordScore("airport1", "selftest", "", 400);
        int rankSecond = store.RecordScore("airport1", "second", "", 250);
        int rankCity = store.RecordScore("city1", "other", "", 123);
        Check(rankAirport == 0 && rankSecond == 1 && rankCity == 0,
            "seed two missions with two scores each (ranks 0/1/0)");

        SetSaveDirectory(_seededDirectory);
        _overlay = HighScoreOverlay.Ensure();
        Check(_overlay != null, "HighScoreOverlay.Ensure() returns the overlay");
        if (_overlay == null) {
            Finish(false);
            return;
        }

        SceneTree tree = GetTree();
        Check(_overlay.GetParent() == tree.Root, "overlay is mounted under SceneTree.Root");
        Check(_overlay.Layer == HighScoreOverlay.OverlayLayer && HighScoreOverlay.OverlayLayer == 150,
            "overlay uses canvas layer 150");
        Check(_overlay.ProcessMode == ProcessModeEnum.Always, "overlay keeps processing while paused");
        Check(_overlay.View != null, "overlay hosts a HighScoreView");
        Check(!_overlay.IsOpen, "overlay starts hidden");

        _overlay.BackRequested += OnBackRequested;
        HighScoreOverlay.Show("airport1", 0);
        await NextFramesAsync(2);
        HighScoreView view = _overlay.View!;

        // --- structure -------------------------------------------------------
        Check(_overlay.IsOpen && _overlay.Root?.Visible == true, "Show() opens the overlay");
        Check(view.Visible, "board view is visible");
        Check(view.RowCount == 2, $"mission list shows the two saved missions (rows={view.RowCount})");
        Check(view.SelectedMissionId == "airport1", "the requested mission is selected");
        Check(view.TableLineCount == HighScoreTable.Capacity, "table shows six lines");
        Check(view.MissionButtonCount == 2, "one list entry per saved mission");
        Check(view.TitleText.Length > 0 && view.TitleText == UiL10n.Tr(HighScoreView.TitleKey, HighScoreView.TitleFallback),
            "title resolves ui_highscore_title");
        Check(view.HintText.Length > 0 && view.HintText == UiL10n.Tr(HighScoreView.HintKey, HighScoreView.HintFallback),
            "hint resolves ui_highscore_hint");
        Check(!view.EmptyStateVisible, "empty-state text is hidden when saves exist");

        // --- table + highlight ----------------------------------------------
        IReadOnlyList<string> lines = view.TableLines;
        Check(lines[0].StartsWith("> 1. ", StringComparison.Ordinal), "highlighted row is prefixed with '>'");
        Check(lines[0].Contains("400", StringComparison.Ordinal), "highlighted row shows the best score");
        Check(lines[1].Contains("250", StringComparison.Ordinal), "second row shows the next score");
        Check(lines[2].Contains(HighScoreBoard.EmptyPlayerName, StringComparison.Ordinal),
            "unscored rows show the empty marker");
        Check(view.HighlightRow == 0, "the highlighted row index is kept");

        // --- keyboard / click switching -------------------------------------
        view._UnhandledInput(ActionEvent("ui_down"));
        await NextFramesAsync(1);
        Check(view.SelectedMissionId == "city1", "ui_down moves to the next mission");
        Check(!view.TableLines[0].StartsWith(">", StringComparison.Ordinal), "switching missions clears the highlight");
        view._UnhandledInput(ActionEvent("ui_up"));
        Check(view.SelectedMissionId == "airport1", "ui_up moves back to the previous mission");
        Check(view.SelectMissionAt(1) && view.SelectedMissionId == "city1", "clicking a mission selects it");

        // --- repeated Show ---------------------------------------------------
        HighScoreOverlay? first = HighScoreOverlay.Instance;
        HighScoreOverlay.Show("airport1", 0);
        await NextFramesAsync(1);
        Check(ReferenceEquals(first, HighScoreOverlay.Instance), "repeated Show() reuses the overlay instance");
        Check(CountAll<HighScoreView>(_overlay) == 1, "repeated Show() does not duplicate the view");

        // --- 1280x720 layout checks -----------------------------------------
        view.ApplyViewportSize(new Vector2(1280f, 720f));
        await NextFramesAsync(2);
        Check(Mathf.Abs(view.LayoutScale - 0.75f) < 0.01f,
            $"1280x720 clamps the UI scale to 0.75 (got {view.LayoutScale:0.###})");
        Check(view.PanelSize.X <= 1281f && view.PanelSize.Y <= 721f,
            $"board panel fits 1280x720 ({view.PanelSize.X:0}x{view.PanelSize.Y:0})");
        view.ApplyViewportSize(new Vector2(1920f, 1080f));
        await NextFramesAsync(2);
        Check(Mathf.Abs(view.LayoutScale - 1f) < 0.01f, "1920x1080 restores the 1.0 scale");

        // --- empty save directory -------------------------------------------
        SetSaveDirectory(_emptyDirectory);
        HighScoreOverlay.Show(null, -1);
        await NextFramesAsync(2);
        Check(view.RowCount == 0 && view.IsEmpty, "an empty save directory shows no missions");
        Check(view.EmptyStateVisible, "empty-state label is visible");
        Check(view.EmptyStateText == UiL10n.Tr(HighScoreView.EmptyKey, HighScoreView.EmptyFallback),
            "empty state resolves ui_highscore_empty");
        Check(view.TableLineCount == HighScoreTable.Capacity, "empty state still keeps six table lines");
        Check(view.SelectedMissionId == null, "empty state has no selected mission");
        Check(view.MissionButtonCount == 0, "empty state renders no mission buttons");

        // --- locale switch ---------------------------------------------------
        SetSaveDirectory(_seededDirectory);
        bool switched = UiL10n.SetLocale("zh_cn");
        Check(switched, "switch to zh_cn");
        await NextFramesAsync(1);
        HighScoreOverlay.Show("airport1", 0);
        await NextFramesAsync(2);
        Check(view.TitleText == UiL10n.Tr(HighScoreView.TitleKey, HighScoreView.TitleFallback) &&
              view.TitleText.Contains('高'), "title follows the language switch");
        Check(view.HintText == UiL10n.Tr(HighScoreView.HintKey, HighScoreView.HintFallback),
            "hint follows the language switch");
        Check(view.TableLines[0].StartsWith("> 1. ", StringComparison.Ordinal), "highlight survives the locale rebuild");
        UiL10n.SetLocale(_originalLocale);
        await NextFramesAsync(1);
        Check(view.TitleText == UiL10n.Tr(HighScoreView.TitleKey, HighScoreView.TitleFallback),
            "title follows the language switch back");

        // --- back handling ---------------------------------------------------
        view._UnhandledInput(ActionEvent("ui_cancel"));
        Check(_backRequests == 1, "Esc raises BackRequested once");
        Check(!_overlay.IsOpen, "Esc closes the overlay");
        view._UnhandledInput(ActionEvent("ui_cancel"));
        Check(_backRequests == 1, "a hidden overlay ignores Esc");

        Finish(_failures == 0);
    }

    async Task RunCaptureAsync(string path) {
        _originalLocale = UiL10n.Locale;
        _originalSaveDirectory = System.Environment.GetEnvironmentVariable(SaveDirectoryEnv);

        string locale = Env(CaptureLocaleEnv);
        if (locale.Length > 0) {
            UiL10n.SetLocale(locale);
        }

        if (string.IsNullOrEmpty(Env(SaveDirectoryEnv))) {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"busdriver-ui-highscore-capture-{System.Environment.ProcessId}");
            _seededDirectory = Path.Combine(_tempRoot, "capture");
            Directory.CreateDirectory(_seededDirectory);
            var store = new MissionSaveStore(_seededDirectory);
            store.RecordScore("schoolbus2", "Elias", "", 812);
            store.RecordScore("schoolbus2", "Mara", "", 756);
            store.RecordScore("schoolbus2", "Jonas", "", 690);
            store.RecordScore("schoolbus2", "Klara", "", 515);
            store.RecordScore("city1", "Mara", "", 540);
            store.RecordScore("city1", "Elias", "", 420);
            SetSaveDirectory(_seededDirectory);
        }

        _overlay = HighScoreOverlay.Ensure();
        if (_overlay == null) {
            GD.PushError("[ui-highscore-preview] HighScoreOverlay.Ensure() returned null.");
            Finish(false);
            return;
        }

        HighScoreOverlay.Show("schoolbus2", 0);
        await NextFramesAsync(EnvInt(CaptureFramesEnv, 30));

        try {
            Image image = GetViewport().GetTexture().GetImage();
            Error error = image.SavePng(path);
            if (error == Error.Ok) {
                GD.Print($"[ui-highscore-preview] capture saved: {path} ({image.GetWidth()}x{image.GetHeight()})");
            } else {
                GD.PushWarning($"[ui-highscore-preview] saving screenshot failed: {error}");
            }
        } catch (Exception e) {
            GD.PushWarning($"[ui-highscore-preview] screenshot failed: {e.Message}");
        }

        // Restore the review locale only after the PNG was written so the capture keeps its language.
        RestoreLocale();
        Finish(true);
    }

    // ---------------------------------------------------------------- events / cleanup

    void OnBackRequested() {
        _backRequests++;
    }

    void Finish(bool passed) {
        if (_finished) {
            return;
        }

        _finished = true;
        RestoreLocale();
        if (_overlay != null) {
            _overlay.BackRequested -= OnBackRequested;
            HighScoreOverlay.Hide();
        }

        RestoreSaveDirectory();
        CleanupTempDirectory();

        if (passed) {
            GD.Print($"UiHighScorePreview PASS ({_checks} checks)");
        } else {
            GD.PrintErr($"UiHighScorePreview FAIL ({_failures} failure(s), {_checks} checks)");
        }

        GetTree().Quit(passed ? 0 : 1);
    }

    void RestoreLocale() {
        if (string.IsNullOrEmpty(_originalLocale)) {
            return;
        }

        if (!string.Equals(UiL10n.Locale, _originalLocale, StringComparison.OrdinalIgnoreCase)) {
            UiL10n.SetLocale(_originalLocale);
        }
    }

    void SetSaveDirectory(string? directory) {
        System.Environment.SetEnvironmentVariable(SaveDirectoryEnv, string.IsNullOrEmpty(directory) ? null : directory);
    }

    void RestoreSaveDirectory() {
        System.Environment.SetEnvironmentVariable(SaveDirectoryEnv, _originalSaveDirectory);
    }

    void CleanupTempDirectory() {
        if (string.IsNullOrEmpty(_tempRoot)) {
            return;
        }

        try {
            if (Directory.Exists(_tempRoot)) {
                Directory.Delete(_tempRoot, recursive: true);
            }
        } catch {
            // best-effort cleanup of the self-test fixtures
        }
    }

    // ---------------------------------------------------------------- checks / helpers

    void Check(bool condition, string message) {
        _checks++;
        if (condition) {
            GD.Print($"[ui-highscore-preview] ok: {message}");
            return;
        }

        _failures++;
        GD.PrintErr($"[ui-highscore-preview] FAIL: {message}");
    }

    static InputEventAction ActionEvent(string action) => new() { Action = action, Pressed = true };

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
}
