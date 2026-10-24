using System;
using System.Collections.Generic;
using System.IO;
using BusDriver.Core.Game;
using Godot;

namespace BusDriver.Game;

/// <summary>
/// Dev scene for the high-score menu (read side of task-result persistence): lists the missions that
/// have a saved score file and shows the selected mission's six-row leaderboard, mirroring the
/// original per-mission <c>/home/save/&lt;mission&gt;.sii</c> high-score table.
///
/// <para><b>Environment</b>:
/// <list type="bullet">
/// <item><c>BUSDRIVER_SAVE_DIR</c> — save directory (default <c>res://save</c>; never the original
/// game's Documents folder unless explicitly set);</item>
/// <item><c>BUSDRIVER_HIGHSCORE_MISSION</c> — mission id whose table is shown (default first saved);</item>
/// <item><c>BUSDRIVER_HIGHSCORE_SELFTEST=1</c> — headless self-test: seeds a temporary save directory,
/// reads it back through <see cref="HighScoreBoard"/>, prints <c>HighScoreBoardTest PASS/FAIL</c> and
/// exits 0/1;</item>
/// <item><c>BUSDRIVER_HIGHSCORE_CAPTURE</c> + <c>BUSDRIVER_HIGHSCORE_CAPTURE_FRAMES</c> — save a
/// windowed screenshot after N frames and quit.</item>
/// </list></para>
/// </summary>
public partial class HighScoreBoardScene : Control {
    public const string SaveDirectoryEnv = "BUSDRIVER_SAVE_DIR";
    public const string MissionEnv = "BUSDRIVER_HIGHSCORE_MISSION";
    public const string SelfTestEnv = "BUSDRIVER_HIGHSCORE_SELFTEST";
    public const string CaptureEnv = "BUSDRIVER_HIGHSCORE_CAPTURE";
    public const string CaptureFramesEnv = "BUSDRIVER_HIGHSCORE_CAPTURE_FRAMES";

    Label _status = null!;
    Label _missionsTitle = null!;
    Label _rowsTitle = null!;
    VBoxContainer _missions = null!;
    VBoxContainer _rows = null!;

    bool _selfTest;
    int _frames;
    int _captureFrames = 10;
    string? _capturePath;

    public override void _Ready() {
        if (GetEnvFlag(SelfTestEnv)) {
            _selfTest = true;
            bool passed = RunSelfTest();
            GD.Print(passed ? "HighScoreBoardTest PASS" : "HighScoreBoardTest FAIL");
            GetTree().Quit(passed ? 0 : 1);
            return;
        }

        BuildUi();
        Reload();
        _capturePath = OS.GetEnvironment(CaptureEnv);
        if (!string.IsNullOrWhiteSpace(_capturePath)) {
            _captureFrames = ParseEnvInt(CaptureFramesEnv, 10);
        }
    }

    public override void _Process(double delta) {
        if (_selfTest) {
            return;
        }

        _frames++;
        if (_capturePath != null && _frames >= _captureFrames) {
            Image image = GetViewport().GetTexture().GetImage();
            Error error = image.SavePng(_capturePath);
            GD.Print($"HighScoreBoard capture: path={_capturePath} error={error} " +
                     $"size={image.GetWidth()}x{image.GetHeight()}");
            GetTree().Quit(error == Error.Ok ? 0 : 1);
        }
    }

    void BuildUi() {
        var background = new ColorRect {
            Name = "Background",
            Color = new Color(0.05f, 0.06f, 0.08f),
        };
        background.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(background);

        var title = new Label {
            Name = "Title",
            Text = "HIGH SCORES",
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        title.AddThemeFontSizeOverride("font_size", 34);
        title.SetAnchorsAndOffsetsPreset(LayoutPreset.CenterTop);
        title.OffsetTop = 30;
        title.OffsetBottom = 80;
        title.OffsetLeft = -300;
        title.OffsetRight = 300;
        AddChild(title);

        _status = new Label { Name = "Status" };
        _status.AddThemeFontSizeOverride("font_size", 16);
        _status.SetAnchorsAndOffsetsPreset(LayoutPreset.CenterTop);
        _status.OffsetTop = 84;
        _status.OffsetBottom = 120;
        _status.OffsetLeft = -700;
        _status.OffsetRight = 700;
        AddChild(_status);

        _missionsTitle = new Label {
            Name = "MissionsTitle",
            Text = "SAVED MISSIONS",
        };
        _missionsTitle.AddThemeFontSizeOverride("font_size", 20);
        _missionsTitle.SetAnchorsAndOffsetsPreset(LayoutPreset.TopLeft);
        _missionsTitle.OffsetLeft = 60;
        _missionsTitle.OffsetTop = 140;
        AddChild(_missionsTitle);

        _missions = new VBoxContainer {
            Name = "Missions",
            Position = new Vector2(60, 176),
        };
        _missions.AddThemeConstantOverride("separation", 6);
        AddChild(_missions);

        _rowsTitle = new Label {
            Name = "RowsTitle",
            Text = "LEADERBOARD",
        };
        _rowsTitle.AddThemeFontSizeOverride("font_size", 20);
        _rowsTitle.SetAnchorsAndOffsetsPreset(LayoutPreset.TopLeft);
        _rowsTitle.OffsetLeft = 720;
        _rowsTitle.OffsetTop = 140;
        AddChild(_rowsTitle);

        _rows = new VBoxContainer {
            Name = "Rows",
            Position = new Vector2(720, 176),
        };
        _rows.AddThemeConstantOverride("separation", 6);
        AddChild(_rows);

        var hint = new Label {
            Name = "Hint",
            Text = "Reads the same per-mission save files the result screen writes. " +
                   "BUSDRIVER_HIGHSCORE_MISSION selects the mission; BUSDRIVER_SAVE_DIR overrides the directory.",
            AutowrapMode = TextServer.AutowrapMode.Word,
        };
        hint.AddThemeFontSizeOverride("font_size", 14);
        hint.AddThemeColorOverride("font_color", new Color(0.65f, 0.68f, 0.72f));
        hint.SetAnchorsAndOffsetsPreset(LayoutPreset.BottomWide);
        hint.OffsetTop = -90;
        hint.OffsetLeft = 60;
        hint.OffsetRight = -60;
        AddChild(hint);
    }

    void Reload() {
        foreach (Node child in _missions.GetChildren()) {
            child.QueueFree();
        }

        foreach (Node child in _rows.GetChildren()) {
            child.QueueFree();
        }

        string directory = ResolveSaveDirectory();
        try {
            var board = new HighScoreBoard(new MissionSaveStore(directory));
            IReadOnlyList<string> ids = board.SavedMissionIds;
            IReadOnlyList<MissionHighScoreSummary> summaries = board.Summaries();
            _status.Text = $"Save directory: {directory}    saved missions: {ids.Count}";
            foreach (MissionHighScoreSummary summary in summaries) {
                _missions.AddChild(CreateRow(HighScoreBoard.FormatSummary(summary), 18));
            }

            if (summaries.Count == 0) {
                _missions.AddChild(CreateRow("(no saved missions yet)", 16, new Color(0.7f, 0.72f, 0.76f)));
            }

            string mission = OS.GetEnvironment(MissionEnv).Trim();
            if (mission.Length == 0 && ids.Count > 0) {
                mission = ids[0];
            }

            if (mission.Length == 0) {
                _rowsTitle.Text = "LEADERBOARD";
                _rows.AddChild(CreateRow("(no mission selected)", 16, new Color(0.7f, 0.72f, 0.76f)));
                return;
            }

            HighScoreTable table = board.Load(mission);
            _rowsTitle.Text = $"LEADERBOARD — {mission}";
            foreach (string line in HighScoreBoard.FormatRows(table)) {
                _rows.AddChild(CreateRow(line, 18));
            }
        } catch (SaveDataException exception) {
            _status.Text = $"High-score error: {exception.Message}";
            _status.AddThemeColorOverride("font_color", new Color(1f, 0.45f, 0.45f));
            GD.PushError($"HighScoreBoardScene: {exception.Message}");
        }
    }

    static Label CreateRow(string text, int fontSize, Color? color = null) {
        var label = new Label { Text = text };
        label.AddThemeFontSizeOverride("font_size", fontSize);
        if (color.HasValue) {
            label.AddThemeColorOverride("font_color", color.Value);
        }

        return label;
    }

    string ResolveSaveDirectory() {
        string fromEnv = OS.GetEnvironment(SaveDirectoryEnv).Trim();
        if (fromEnv.Length > 0) {
            return fromEnv;
        }

        return Path.Combine(ProjectSettings.GlobalizePath("res://"), "save");
    }

    bool RunSelfTest() {
        string directory = Path.Combine(ProjectSettings.GlobalizePath("res://"), "save", "board-selftest");
        try {
            if (Directory.Exists(directory)) {
                Directory.Delete(directory, recursive: true);
            }
        } catch (Exception exception) {
            GD.PushWarning($"HighScoreBoardTest: cannot clear '{directory}': {exception.Message}");
        }

        try {
            var store = new MissionSaveStore(directory);
            bool passed = Check(store.RecordScore("airport1", "selftest", "", 400) == 0,
                "seed airport1 400 at rank 0");
            passed &= Check(store.RecordScore("airport1", "second", "", 250) == 1,
                "seed airport1 250 at rank 1");
            passed &= Check(store.RecordScore("city1", "other", "", 123) == 0,
                "seed city1 123 at rank 0");
            File.WriteAllText(Path.Combine(directory, "notes.sii.tmp"), "temporary");

            var board = new HighScoreBoard(store);
            IReadOnlyList<string> ids = board.SavedMissionIds;
            passed &= Check(ids.Count == 2, $"saved mission count {ids.Count} == 2");
            passed &= Check(ids.Count == 2 && ids[0] == "airport1" && ids[1] == "city1",
                $"mission ids sorted: {string.Join(",", ids)}");

            IReadOnlyList<MissionHighScoreSummary> summaries = board.Summaries();
            passed &= Check(summaries.Count == 2, $"summary count {summaries.Count} == 2");
            passed &= Check(summaries.Count == 2 &&
                            summaries[0].MissionId == "airport1" &&
                            summaries[0].BestScore == 400 &&
                            summaries[0].BestPlayerName == "selftest" &&
                            summaries[0].ScoredRows == 2,
                summaries.Count > 0 ? $"airport1 summary {HighScoreBoard.FormatSummary(summaries[0])}" : "missing airport1 summary");
            passed &= Check(summaries.Count == 2 && summaries[1].BestScore == 123,
                summaries.Count > 1 ? $"city1 summary {HighScoreBoard.FormatSummary(summaries[1])}" : "missing city1 summary");

            HighScoreTable table = board.Load("airport1");
            string[] lines = HighScoreBoard.FormatRows(table, highlightRow: 0);
            passed &= Check(lines.Length == HighScoreTable.Capacity, $"row count {lines.Length} == 6");
            passed &= Check(lines[0].StartsWith("> 1. selftest  400"), $"highlighted row: '{lines[0]}'");
            passed &= Check(lines[1].StartsWith("  2. second  250"), $"second row: '{lines[1]}'");
            passed &= Check(lines[2].StartsWith("  3. " + HighScoreBoard.EmptyPlayerName + "  0"),
                $"empty row: '{lines[2]}'");

            HighScoreTable missing = board.Load("missing_mission");
            bool missingEmpty = missing.Count == HighScoreTable.Capacity;
            for (int i = 0; i < missing.Count; i++) {
                missingEmpty &= missing[i].Score == 0;
            }

            passed &= Check(missingEmpty, "missing mission save reads as an empty six-row table");
            GD.Print($"HighScoreBoardTest self-test: directory='{directory}' missions={ids.Count} " +
                     $"best='{summaries[0].BestScore}' rows={lines.Length}");
            return passed;
        } catch (Exception exception) {
            GD.PushError($"HighScoreBoardTest: unexpected {exception.GetType().Name}: {exception.Message}");
            return false;
        }
    }

    static bool Check(bool condition, string message) {
        if (condition) {
            GD.Print($"  [ok] {message}");
            return true;
        }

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
