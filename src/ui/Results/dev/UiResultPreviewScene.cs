using System;
using System.IO;
using System.Threading.Tasks;
using BusDriver.Core.Game;
using BusDriver.Game;
using Godot;

namespace BusDriver.UI.Results.dev;

/// <summary>
/// Dev scene that mounts the scene-independent <see cref="ResultOverlay"/> over a fake gameplay
/// backdrop. Two modes:
///
/// <list type="bullet">
/// <item><c>BUSDRIVER_UI_RESULT_SELFTEST=1</c> — headless self-test (≥25 checks) covering the
/// result view contract, save round-trip (into a temp <c>BUSDRIVER_SAVE_DIR</c>), events,
/// Esc/main-menu routing, idempotent mounting and responsive layout at 1920×1080 / 1280×720.</item>
/// <item><c>BUSDRIVER_UI_CAPTURE=&lt;png&gt;</c> — windowed screenshot, optionally in Chinese
/// (<c>BUSDRIVER_UI_CAPTURE_LOCALE=zh_cn</c>) and after a save (<c>BUSDRIVER_UI_RESULT_VIEW=saved</c>).</item>
/// </list>
/// </summary>
public partial class UiResultPreviewScene : Control {
    public const string SelftestEnv = "BUSDRIVER_UI_RESULT_SELFTEST";
    public const string CaptureEnv = "BUSDRIVER_UI_CAPTURE";
    public const string CaptureFramesEnv = "BUSDRIVER_UI_CAPTURE_FRAMES";
    public const string CaptureLocaleEnv = "BUSDRIVER_UI_CAPTURE_LOCALE";
    public const string CaptureViewEnv = "BUSDRIVER_UI_RESULT_VIEW";

    const string PreviewMissionId = "schoolbus2";
    const int PreviewScore = 1234;
    const int PreviewRank = 2; // 1-based
    const int PreviewPassengers = 42;

    ResultOverlay? _overlay;
    ResultView? _view;
    string _saveDirectory = string.Empty;
    string _savedPath = string.Empty;
    string _savedContent = string.Empty;
    string _lastSavedName = string.Empty;
    string[] _savedRows = [];

    string _originalLocale = string.Empty;
    string _capturePath = string.Empty;
    string _captureView = "result";
    string _sceneChangePath = string.Empty;
    int _sceneChangeCount;
    int _saveRequestedCount;
    int _highScoresRequestedCount;
    int _mainMenuRequestedCount;
    int _checks;
    int _failures;
    bool _finished;

    // ---------------------------------------------------------------- lifecycle

    public override void _Ready() {
        ProcessMode = ProcessModeEnum.Always;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;
        BuildFakeGameplay();

        bool selftest = EnvFlag(SelftestEnv);
        _capturePath = Env(CaptureEnv);
        if (!selftest && string.IsNullOrEmpty(_capturePath)) {
            GD.Print("[ui-result-preview] set BUSDRIVER_UI_RESULT_SELFTEST=1 or BUSDRIVER_UI_CAPTURE=<png>");
            return;
        }

        _ = RunAsync(selftest);
    }

    async Task RunAsync(bool selftest) {
        await NextFramesAsync(3);
        _overlay = ResultOverlay.Ensure();
        if (_overlay == null) {
            GD.PushError("[ui-result-preview] ResultOverlay.Ensure() returned null.");
            Finish(false);
            return;
        }

        _view = _overlay.View;
        if (_view == null) {
            GD.PushError("[ui-result-preview] ResultOverlay has no view.");
            Finish(false);
            return;
        }

        _originalLocale = UiL10n.Locale;
        // Self-test assertions are written against en_us; pin it so the result does not depend on
        // the user's persisted g_lang. Capture keeps the user's locale (or its capture locale env).
        if (selftest) {
            UiL10n.SetLocale("en_us");
        }
        _overlay.SaveRequested += OnSaveRequested;
        _overlay.HighScoresRequested += OnHighScoresRequested;
        _overlay.MainMenuRequested += OnMainMenuRequested;

        if (selftest) {
            await RunSelftestAsync();
        } else {
            await RunCaptureAsync();
        }
    }

    // ---------------------------------------------------------------- capture

    async Task RunCaptureAsync() {
        if (DisplayServer.GetName() == "headless") {
            GD.PushWarning("[ui-result-preview] capture skipped: cannot render in a headless display server.");
            Finish(true);
            return;
        }

        _captureView = Env(CaptureViewEnv).ToLowerInvariant();
        bool savedView = _captureView == "saved";
        PrepareTemporarySaveDirectory("capture");

        string locale = Env(CaptureLocaleEnv);
        if (!string.IsNullOrEmpty(locale)) {
            UiL10n.SetLocale(locale);
        }

        ShowSample(awaitingName: !savedView);
        await NextFramesAsync(2);

        if (savedView) {
            SaveWithName("player");
            await NextFramesAsync(3);
        }

        await NextFramesAsync(EnvInt(CaptureFramesEnv, 30));
        CaptureScreenshot(_capturePath);
        Finish(true);
    }

    // ---------------------------------------------------------------- self-test

    async Task RunSelftestAsync() {
        ResultOverlay.SceneChangeOverride = path => {
            _sceneChangeCount++;
            _sceneChangePath = path;
        };
        PrepareTemporarySaveDirectory("selftest");

        // --- mounting / identity -------------------------------------------------
        Check(_overlay != null, "ResultOverlay.Ensure() returns an overlay");
        Check(ResultOverlay.Ensure() == _overlay, "Ensure() is idempotent (same instance)");
        Check(_overlay!.GetParent() == GetTree().Root, "overlay is mounted under SceneTree.Root");
        Check(_overlay.Layer == ResultOverlay.OverlayLayer, "overlay uses canvas layer 140");
        Check(_overlay.ProcessMode == ProcessModeEnum.Always, "overlay keeps processing");
        Check(!_overlay.IsOpen, "overlay starts hidden");
        Check(_view != null && _view.IsBuilt, "result view is built");
        Check(_view!.Theme != null, "result view carries its own theme");
        Check(!_view.Visible, "result view starts hidden");

        // --- preview data (rank 2) ----------------------------------------------
        ShowSample(awaitingName: true);
        await NextFramesAsync(1);

        Check(_overlay.IsOpen, "ShowPreview() opens the overlay");
        Check(_view.Visible, "view becomes visible");
        Check(_view.TitleText == UiL10n.Tr("ui_result_finished", "MISSION FINISHED"),
            "title resolves ui_result_finished");
        Check(!string.IsNullOrEmpty(_view.TitleText) && _view.TitleText != "ui_result_finished",
            "title is not the raw key");
        Check(_view.MissionText.Contains(PreviewMissionId, StringComparison.Ordinal) &&
              _view.MissionText.Contains(UiL10n.Tr("ui_result_mission", "Mission"), StringComparison.Ordinal),
            "mission line shows id + localized label");
        Check(_view.DebriefingLineCount >= 5, "debriefing has at least five lines");
        Check(_view.DebriefingText.Contains($"Passengers transported: {PreviewPassengers}",
                StringComparison.Ordinal),
            "debriefing text contains the synthesized lines");
        Check(_view.ScoreText.Contains("1234", StringComparison.Ordinal), "score line shows 1234");
        Check(_view.ScoreText.Contains(UiL10n.Tr("ui_result_score", "Score"), StringComparison.Ordinal),
            "score line uses ui_result_score");
        Check(_view.RankText == string.Format(System.Globalization.CultureInfo.InvariantCulture,
                UiL10n.Tr("ui_result_rank", "Rank #{0}"), PreviewRank),
            "rank line uses ui_result_rank with the placeholder");
        Check(_view.RankText != UiL10n.Tr("ui_result_not_ranked", "Not on the high-score board"),
            "ranked view does not show the not-ranked text");

        Check(_view.NameInput != null, "name input exists");
        Check(_view.NameInput!.Text.Length == 0, "name input starts empty");
        Check(_view.NameInput.MaxLength == 24, "name input enforces MaxLength 24");
        Check(_view.NameInput.PlaceholderText == UiL10n.Tr("ui_result_name_placeholder",
                "player name (default NoName)"),
            "name input carries the localized placeholder");
        Check(_view.NameInput.Visible, "name input is visible while awaiting a name");
        Check(_view.SaveButton != null && _view.SaveButton.Text == UiL10n.Tr("ui_result_save", "Save score"),
            "SAVE button uses ui_result_save");
        Check(_view.HighScoresButton != null &&
              _view.HighScoresButton.Text == UiL10n.Tr("ui_result_high_scores", "High scores"),
            "HIGH SCORES button uses ui_result_high_scores");
        Check(_view.MainMenuButton != null &&
              _view.MainMenuButton.Text == UiL10n.Tr("ui_result_main_menu", "Main menu"),
            "MAIN MENU button uses ui_result_main_menu");
        Check(!string.IsNullOrEmpty(_view.EscHintText) && _view.EscHintText != "ui_result_esc_hint",
            "Esc hint is localized and not the raw key");
        Check(_view.SaveStatusText.Length == 0, "status line is empty before saving");
        Check(_view.HighScoreRows.Length == 6, "preview shows six high-score rows");

        // --- M5: structured, localized debriefing lines ---------------------------
        string[] expectedDiesel = DebriefingText.BuildLines(CreateDebriefing());
        Check(expectedDiesel.Length == DebriefingText.DieselLineCount,
            $"diesel debriefing builder emits five lines (got {expectedDiesel.Length})");
        Check(_view.DebriefingLineCount == DebriefingText.DieselLineCount,
            $"diesel result shows five localized lines (got {_view.DebriefingLineCount})");
        Check(_view.DebriefingText == string.Join("\n", expectedDiesel),
            "debriefing block is rebuilt from the structured fields (not legacy Lines)");
        Check(_view.DebriefingText.Contains("Punctuality: 97% (970 points)", StringComparison.Ordinal),
            "debriefing carries the punctuality row (percent + points)");
        Check(_view.DebriefingText.Contains("Total score:", StringComparison.Ordinal),
            "debriefing carries the total-score row");
        Check(expectedDiesel[^1].Contains(
                CreateDebriefing().TotalScore.ToString(System.Globalization.CultureInfo.InvariantCulture),
                StringComparison.Ordinal),
            "debriefing total matches the observed component formula");

        string[] expectedBreakdown = DebriefingText.BuildBreakdownLines(CreateDebriefing());
        Check(expectedBreakdown.Length == DebriefingText.BreakdownLineCount,
            $"breakdown builder emits seven rows (got {expectedBreakdown.Length})");
        Check(_view.BreakdownLineCount == DebriefingText.BreakdownLineCount,
            $"result shows seven breakdown rows (got {_view.BreakdownLineCount})");
        Check(_view.BreakdownText == string.Join("\n", expectedBreakdown),
            "breakdown block is rebuilt from the structured fields");
        Check(_view.BreakdownText.Contains("Collisions: 1 (-100)", StringComparison.Ordinal),
            "breakdown carries the collision row");
        Check(_view.BreakdownText.Contains("Wrong stops: 1 (-100)", StringComparison.Ordinal),
            "breakdown carries the wrong-stop row");
        Check(_view.BreakdownText.Contains("Skipped stops: 1, left behind: 3 (-720)", StringComparison.Ordinal),
            "breakdown carries the skipped-stop / left-behind row");
        Check(_view.BreakdownText.Contains("Time limit: +970", StringComparison.Ordinal),
            "breakdown carries the time-limit row");

        ShowElectrifiedSample();
        await NextFramesAsync(1);
        Check(_view.DebriefingLineCount == DebriefingText.ElectrifiedLineCount,
            $"electrified result shows seven lines (got {_view.DebriefingLineCount})");
        Check(_view.DebriefingText.Contains("kWh", StringComparison.Ordinal),
            "electrified debriefing carries the energy lines");

        // --- not-ranked variant ---------------------------------------------------
        ShowSample(awaitingName: false, rank: 0, rows: []);
        await NextFramesAsync(1);
        Check(_view.RankText == UiL10n.Tr("ui_result_not_ranked", "Not on the high-score board"),
            "rank 0 shows ui_result_not_ranked");

        // --- name validation + save round-trip -----------------------------------
        ShowSample(awaitingName: true);
        await NextFramesAsync(1);
        SaveWithName("  Alice  ");
        await NextFramesAsync(2);

        Check(_saveRequestedCount == 1, "SAVE raised SaveRequested once");
        Check(_lastSavedName == "Alice", "SaveRequested receives the trimmed name");
        Check(File.Exists(_savedPath), "save wrote a result file");
        _savedContent = TryReadText(_savedPath);
        Check(_savedContent.Contains("Alice", StringComparison.Ordinal), "result file contains the player name");
        Check(!string.IsNullOrEmpty(_view.SaveStatusText), "status line is filled after saving");
        Check(_view.SaveStatusText != UiL10n.Tr("ui_result_save_failed", "Score not recorded (save failed)"),
            "status line is not the failure message");
        Check(!_view.NameInput!.Visible, "name row is hidden after saving");
        Check(_view.HighScoreRows.Length == 6, "saved state reloads six high-score rows");
        Check(Array.Exists(_view.HighScoreRows, row => row.StartsWith(">", StringComparison.Ordinal)),
            "a high-score row is highlighted");

        // Failure status is also covered (MarkSaveFailed).
        _view.MarkSaveFailed();
        await NextFramesAsync(1);
        Check(_view.SaveStatusText == UiL10n.Tr("ui_result_save_failed", "Score not recorded (save failed)"),
            "MarkSaveFailed() shows ui_result_save_failed");

        // --- empty name normalizes to NoName -------------------------------------
        ShowSample(awaitingName: true);
        await NextFramesAsync(1);
        SaveWithName(string.Empty);
        await NextFramesAsync(2);
        Check(_saveRequestedCount == 2, "second SAVE raised SaveRequested");
        Check(_lastSavedName.Length == 0, "empty name is forwarded as an empty string");
        _savedContent = TryReadText(_savedPath);
        Check(_savedContent.Contains(MissionResultStore.DefaultPlayerName, StringComparison.Ordinal),
            "empty name is stored as NoName");
        Check(_savedContent.Contains("Alice", StringComparison.Ordinal),
            "the result file keeps both recorded scores");

        // --- events ---------------------------------------------------------------
        Press(_view.HighScoresButton);
        await NextFramesAsync(1);
        Check(_highScoresRequestedCount == 1, "HIGH SCORES raises HighScoresRequested");

        Press(_view.MainMenuButton);
        await NextFramesAsync(1);
        Check(_mainMenuRequestedCount == 1, "MAIN MENU raises MainMenuRequested");
        Check(_sceneChangeCount == 1 && _sceneChangePath == ResultOverlay.MainMenuScenePath,
            "MAIN MENU routes through SceneChangeOverride");
        Check(!_overlay.IsOpen, "MAIN MENU hides the overlay");

        // --- Esc leaves for the main menu -----------------------------------------
        ShowSample(awaitingName: false);
        await NextFramesAsync(1);
        _view._UnhandledKeyInput(CancelEvent());
        await NextFramesAsync(1);
        Check(_mainMenuRequestedCount == 2, "Esc raises MainMenuRequested");
        Check(_sceneChangeCount == 2, "Esc routes to the main menu too");
        Check(!_overlay.IsOpen, "Esc hides the overlay");

        // --- static Show/Hide -----------------------------------------------------
        ResultOverlay.Show();
        Check(_overlay.IsOpen, "static Show() reopens the overlay");
        ResultOverlay.Hide();
        Check(!_overlay.IsOpen, "static Hide() closes the overlay");

        // --- idempotent mounting ---------------------------------------------------
        Check(CountOverlayNodes() == 1, "only one ResultOverlay node exists");
        ShowSample(awaitingName: false);
        await NextFramesAsync(1);
        Check(_overlay.GetChildCount() == 1 && CountAll<ResultView>(_overlay) == 1,
            "repeated Show does not duplicate the result view");
        _view.Refresh();
        Check(true, "Refresh() without a controller does not throw");

        // --- responsive layout ------------------------------------------------------
        _view.ApplyViewportSize(new Vector2(1920, 1080));
        await NextFramesAsync(2);
        Vector2 min1920 = _view.ResultPanel!.GetCombinedMinimumSize();
        Check(min1920.X <= 1920 && min1920.Y <= 1080, $"panel fits 1920x1080 (min {min1920})");
        Check(Math.Abs(_view.Metrics.Scale - 1f) < 0.001f, $"scale is 1.0 at 1080p (got {_view.Metrics.Scale})");

        _view.ApplyViewportSize(new Vector2(1280, 720));
        await NextFramesAsync(2);
        Vector2 min720 = _view.ResultPanel!.GetCombinedMinimumSize();
        Check(min720.X <= 1280 && min720.Y <= 720, $"panel fits 1280x720 (min {min720})");
        Check(Math.Abs(_view.Metrics.Scale - 0.75f) < 0.001f, $"scale clamps to 0.75 at 720p (got {_view.Metrics.Scale})");

        ShowElectrifiedSample();
        await NextFramesAsync(1);
        _view.ApplyViewportSize(new Vector2(1024, 768));
        await NextFramesAsync(2);
        Vector2 min768 = _view.ResultPanel!.GetCombinedMinimumSize();
        Check(min768.X <= 1024 && min768.Y <= 768,
            $"eight-line panel fits 1024x768 (min {min768})");
        Check(Math.Abs(_view.Metrics.Scale - 0.75f) < 0.001f,
            $"scale stays clamped at 0.75 at 768p (got {_view.Metrics.Scale})");

        _view.ApplyViewportSize(new Vector2(1920, 1080));
        await NextFramesAsync(2);
        ShowSample(awaitingName: false);

        // --- locale switch ----------------------------------------------------------
        if (UiL10n.Ready) {
            bool switched = UiL10n.SetLocale("zh_cn");
            Check(switched && string.Equals(UiL10n.Locale, "zh_cn", StringComparison.OrdinalIgnoreCase),
                "self-test can switch to zh_cn");
            await NextFramesAsync(1);
            Check(_view.TitleText == UiL10n.Tr("ui_result_finished", "MISSION FINISHED"),
                "title re-localizes after the locale switch");
            Check(_view.SaveButton!.Text == UiL10n.Tr("ui_result_save", "Save score"),
                "buttons re-localize after the locale switch");
            string[] expectedZh = DebriefingText.BuildLines(CreateDebriefing());
            Check(_view.DebriefingText == string.Join("\n", expectedZh),
                "debriefing re-localizes after the locale switch");
            bool translated = UiL10n.Tr(DebriefingText.KeyPassengers, DebriefingText.FallbackPassengers) !=
                              DebriefingText.FallbackPassengers;
            string expectedPassengers = string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                UiL10n.Tr(DebriefingText.KeyPassengers, DebriefingText.FallbackPassengers),
                PreviewPassengers,
                PreviewPassengers * 50);
            Check(!translated || _view.DebriefingText.Contains(expectedPassengers, StringComparison.Ordinal),
                "zh debriefing contains the translated passengers line");
            Check(!translated || HasNonAscii(_view.DebriefingText),
                "zh debriefing renders CJK text (no English-only block)");
        } else {
            Check(UiL10n.Tr("ui_result_finished", "MISSION FINISHED") == "MISSION FINISHED",
                "without L10n the English fallback is used");
        }

        Finish(_failures == 0);
    }

    // ---------------------------------------------------------------- save / show helpers

    void OnSaveRequested(string playerName) {
        _saveRequestedCount++;
        _lastSavedName = playerName;
        if (_overlay?.View == null) {
            return;
        }

        string normalized = MissionResultStore.NormalizePlayerName(playerName);
        bool saved = MissionResultStore.TryRecordRouteResult(PreviewMissionId, normalized, PreviewScore,
            out string savePath, out int rank);
        if (!saved) {
            _overlay.View.MarkSaveFailed();
            return;
        }

        _savedPath = savePath;
        _savedRows = LoadSavedRows(rank);
        _overlay.View.ApplySaveOutcome(true, rank + 1, _savedRows);
    }

    void OnHighScoresRequested() {
        _highScoresRequestedCount++;
    }

    void OnMainMenuRequested() {
        _mainMenuRequestedCount++;
    }

    void SaveWithName(string name) {
        if (_view?.NameInput == null) {
            return;
        }
        _view.NameInput.Text = name;
        Press(_view.SaveButton);
    }

    void ShowSample(bool awaitingName, int rank = PreviewRank, string[]? rows = null) {
        _overlay?.ShowPreview(PreviewMissionId, CreateDebriefing(), PreviewScore, rank,
            rows ?? CreateHighScoreRows(), awaitingName);
        _view = _overlay?.View;
    }

    void ShowElectrifiedSample() {
        _overlay?.ShowPreview(PreviewMissionId, CreateElectrifiedDebriefing(), PreviewScore, PreviewRank,
            CreateHighScoreRows(), awaitingName: false);
        _view = _overlay?.View;
    }

    string[] LoadSavedRows(int highlightRow) {
        try {
            var store = new MissionSaveStore(MissionResultStore.ResolveSaveDirectory());
            HighScoreTable? board = store.Load(PreviewMissionId);
            return board == null ? [] : HighScoreBoard.FormatRows(board, highlightRow);
        } catch (Exception e) {
            GD.PushWarning($"[ui-result-preview] high-score reload failed: {e.Message}");
            return [];
        }
    }

    static RouteDebriefing CreateDebriefing() => new() {
        MissionId = PreviewMissionId,
        TimetableAvailable = true,
        PassengersTransported = PreviewPassengers,
        PassengersPoints = PreviewPassengers * 50,
        PunctualityScore = 97,
        PunctualityPoints = 970,
        MissionTimeSeconds = 612.5f,
        DrivingBonusPoints = 760,
        DrivingPenaltyPoints = 120,
        DrivingBonusCount = 7,
        DrivingPenaltyCount = 2,
        TimeLimitBonus = 97,
        TotalScore = PreviewPassengers * 50 + 970 + 760 - 120,
        DisplayedScore = PreviewScore,
        DisplayedScorePercent = 82,
        ArrivedStops = 4,
        LateSegments = 0,
        MileageBonusCount = 2,
        CollisionCount = 1,
        CollisionPoints = -100,
        ViolationCount = 2,
        ViolationPoints = -350,
        WrongStopCount = 1,
        WrongStopPoints = -100,
        SkippedStopCount = 1,
        SkippedStopPoints = -450,
        LeftBehindPassengers = 3,
        LeftBehindPoints = -270,
        LateSegmentPoints = 0,
        MileageBonusPoints = 340,
        Lines = [
            $"Route: {PreviewMissionId} (4 stops)",
            $"Passengers transported: {PreviewPassengers} ({PreviewPassengers * 50} points)",
            "Punctuality: 97% (970 points)",
            "Driving bonus: 7 (760 points)",
            "Driving penalty: 2 (120)",
            $"Total score: {PreviewPassengers * 50 + 970 + 760 - 120}",
        ],
    };

    static RouteDebriefing CreateElectrifiedDebriefing() {
        RouteDebriefing debriefing = CreateDebriefing();
        debriefing.Electrified = true;
        debriefing.EnergyStartSoc = 0.92f;
        debriefing.EnergyEndSoc = 0.41f;
        debriefing.EnergyConsumedKwh = 38.4f;
        debriefing.EnergyRegenKwh = 6.2f;
        debriefing.EnergyChargedKwh = 44.6f;
        debriefing.EnergyDistanceKm = 24.3f;
        debriefing.EnergyKwhPerKm = 1.58f;
        return debriefing;
    }

    static bool HasNonAscii(string text) {
        foreach (char c in text) {
            if (c > '\u007F') {
                return true;
            }
        }

        return false;
    }

    static string[] CreateHighScoreRows() => [
        " 1. ALICE   1500   01:20",
        "> 2. BOB     1400   01:12",
        " 3. CAROL   1300   01:05",
        " 4. DAVE    1200   00:58",
        " 5. EVE     1100   00:50",
        " 6. FRANK   1000   00:45",
    ];

    // ---------------------------------------------------------------- helpers

    void PrepareTemporarySaveDirectory(string tag) {
        string directory = Path.Combine(Path.GetTempPath(),
            $"busdriver-ui-result-{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        _saveDirectory = directory;
        OS.SetEnvironment(MissionResultStore.SaveDirectoryEnv, directory);
    }

    void CleanupTemporarySaveDirectory() {
        if (string.IsNullOrEmpty(_saveDirectory)) {
            return;
        }

        try {
            if (Directory.Exists(_saveDirectory)) {
                Directory.Delete(_saveDirectory, true);
            }
        } catch (Exception e) {
            GD.PushWarning($"[ui-result-preview] could not delete temp dir: {e.Message}");
        }

        OS.SetEnvironment(MissionResultStore.SaveDirectoryEnv, string.Empty);
        _saveDirectory = string.Empty;
    }

    static string TryReadText(string path) {
        try {
            return File.Exists(path) ? File.ReadAllText(path) : string.Empty;
        } catch (Exception e) {
            GD.PushWarning($"[ui-result-preview] could not read '{path}': {e.Message}");
            return string.Empty;
        }
    }

    void CaptureScreenshot(string path) {
        try {
            Image image = GetViewport().GetTexture().GetImage();
            Error error = image.SavePng(path);
            if (error == Error.Ok) {
                GD.Print($"[ui-result-preview] capture saved: {path} ({image.GetWidth()}x{image.GetHeight()})");
            } else {
                GD.PushWarning($"[ui-result-preview] saving screenshot failed: {error}");
            }
        } catch (Exception e) {
            GD.PushWarning($"[ui-result-preview] screenshot failed: {e.Message}");
        }
    }

    void BuildFakeGameplay() {
        var backdrop = new ColorRect {
            Name = "FakeGameplay",
            Color = new Color(0.12f, 0.16f, 0.20f),
            MouseFilter = MouseFilterEnum.Ignore,
        };
        AddChild(backdrop);
        backdrop.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        var label = new Label {
            Name = "FakeGameplayHint",
            Text = "route drive preview (stand-in for the gameplay scene)",
            Position = new Vector2(24, 20),
            Modulate = new Color(1f, 1f, 1f, 0.35f),
            MouseFilter = MouseFilterEnum.Ignore,
        };
        AddChild(label);
    }

    int CountOverlayNodes() {
        Node? root = GetTree()?.Root;
        if (root == null) {
            return 0;
        }

        int count = 0;
        foreach (Node child in root.GetChildren()) {
            if (child is ResultOverlay) {
                count++;
            }
        }

        return count;
    }

    void Check(bool condition, string message) {
        _checks++;
        if (condition) {
            GD.Print($"[ui-result-preview] ok: {message}");
            return;
        }

        _failures++;
        GD.PrintErr($"[ui-result-preview] FAIL: {message}");
    }

    void Finish(bool passed) {
        if (_finished) {
            return;
        }

        _finished = true;
        RestoreLocale();
        ResultOverlay.SceneChangeOverride = null;
        _overlay?.HideResult();
        CleanupTemporarySaveDirectory();

        if (passed) {
            GD.Print($"UiResultPreview PASS ({_checks} checks)");
        } else {
            GD.PrintErr($"UiResultPreview FAIL ({_failures} failure(s), {_checks} checks)");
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

    static void Press(Button? button) {
        button?.EmitSignal(BaseButton.SignalName.Pressed);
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
