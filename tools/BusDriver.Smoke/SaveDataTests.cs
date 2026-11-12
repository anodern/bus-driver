using System;
using System.IO;
using BusDriver.Core;
using BusDriver.Core.Game;

namespace BusDriver.Smoke;

/// <summary>
/// Headless tests for mission-result persistence (original save format):
///  - the original six-slot <c>high_score_data_table</c> shape parses (player_name/time/score);
///  - original insertion rules (descending, equal score before the old row, fixed capacity 6,
///    non-positive / lower-than-all scores are not inserted);
///  - temporary save store round-trip (write → read back), atomic file write and invalid ids;
///  - structural save errors raise <see cref="SaveDataException"/> instead of an empty table;
///  - an airport1 session with only the four arrival bonuses has the original final score 400 and
///    that score is recorded in the save file.
/// </summary>
internal static class SaveDataTests {
    static int _checks;
    static int _failures;

    const string OriginalShapeSample =
        "SiiNunit\r\n{\r\n" +
        "high_score_data_table : _nameless.269A.4620 {\r\n" +
        " data_table: 6\r\n" +
        " data_table[0]: _nameless.2428.3B88\r\n" +
        " data_table[1]: _nameless.2428.3B98\r\n" +
        " data_table[2]: _nameless.2428.3BC0\r\n" +
        " data_table[3]: _nameless.2428.3BE0\r\n" +
        " data_table[4]: _nameless.2428.3C08\r\n" +
        " data_table[5]: _nameless.2428.3C30\r\n" +
        "}\r\n\r\n" +
        "high_score_data : _nameless.2428.3B88 {\r\n" +
        " player_name: anodern\r\n" +
        " time: \"\"\r\n" +
        " score: 2420\r\n" +
        "}\r\n\r\n" +
        "high_score_data : _nameless.2428.3B98 {\r\n" +
        " player_name: \"\"\r\n" +
        " time: \"\"\r\n" +
        " score: 0\r\n" +
        "}\r\n\r\n" +
        "high_score_data : _nameless.2428.3BC0 {\r\n" +
        " player_name: \"\"\r\n" +
        " time: \"\"\r\n" +
        " score: 0\r\n" +
        "}\r\n\r\n" +
        "high_score_data : _nameless.2428.3BE0 {\r\n" +
        " player_name: \"\"\r\n" +
        " time: \"\"\r\n" +
        " score: 0\r\n" +
        "}\r\n\r\n" +
        "high_score_data : _nameless.2428.3C08 {\r\n" +
        " player_name: \"\"\r\n" +
        " time: \"\"\r\n" +
        " score: 0\r\n" +
        "}\r\n\r\n" +
        "high_score_data : _nameless.2428.3C30 {\r\n" +
        " player_name: \"\"\r\n" +
        " time: \"\"\r\n" +
        " score: 0\r\n" +
        "}\r\n\r\n" +
        "}\r\n";

    public static int RunStandalone() {
        GamePaths.MountGameData();
        if (!GamePaths.ValidateBase(out string reason)) {
            Console.Error.WriteLine($"SaveDataTests SKIP: 游戏数据未挂载或无效: {reason}");
            return 1;
        }

        return Run();
    }

    public static int Run() {
        _checks = 0;
        _failures = 0;
        Console.WriteLine("=== SaveDataTests ===");
        Checked("parse original six-slot shape", ParseOriginalShape);
        Checked("insertion order (descending, equal-first)", InsertionOrder);
        Checked("insertion ignores non-positive/lower-than-all", InsertionGuards);
        Checked("save text round-trip", SiiTextRoundTrip);
        Checked("store write/read round-trip", StoreRoundTrip);
        Checked("missing save file = empty table", MissingFileIsEmpty);
        Checked("corrupt save raises SaveDataException", CorruptSaveRaises);
        Checked("invalid mission ids are rejected", InvalidMissionIds);
        Checked("non-positive result does not create a file", NonPositiveScoreDoesNotWrite);
        Checked("airport1 arrival-only session final score 400 is saved", Airport1ScoreRecorded);
        Checked("player name is trimmed and empty falls back to NoName", PlayerNameInput);
        Checked("saved missions list and board summaries", BoardReadsSavedMissions);
        Checked("board row format highlights the saved row", BoardRowFormat);
        Checked("original save variants (LF endings, BOM, extra units)", OriginalSaveVariants);
        Checked("recording preserves original rows and empty time", RecordPreservesOriginalRows);
        Checked("board row shows a saved time value", BoardShowsTime);

        Console.WriteLine($"checks={_checks}, failures={_failures}");
        if (_failures == 0) {
            Console.WriteLine("SaveDataTests PASS");
            return 0;
        }

        Console.WriteLine("SaveDataTests FAIL");
        return 1;
    }

    static void Checked(string name, Action test) {
        int before = _failures;
        try {
            test();
        } catch (Exception exception) {
            _failures++;
            Console.Error.WriteLine($"  [FAIL] {name}: unexpected {exception.GetType().Name}: {exception.Message}");
        }

        if (_failures == before) {
            Console.WriteLine($"  [ok] {name}");
        } else {
            Console.Error.WriteLine($"  [FAIL] {name}");
        }
    }

    static void Assert(bool condition, string message) {
        _checks++;
        if (!condition) {
            _failures++;
            Console.Error.WriteLine($"    assertion failed: {message}");
        }
    }

    static void ParseOriginalShape() {
        HighScoreTable table = HighScoreTable.Parse(OriginalShapeSample, "<sample>");
        Assert(table.Count == HighScoreTable.Capacity, $"capacity {table.Count} == 6");
        Assert(table[0].PlayerName == "anodern", $"row0 player '{table[0].PlayerName}'");
        Assert(table[0].Time == "", $"row0 time '{table[0].Time}' empty");
        Assert(table[0].Score == 2420, $"row0 score {table[0].Score} == 2420");
        for (int i = 1; i < 6; i++) {
            Assert(table[i].PlayerName == "" && table[i].Score == 0, $"row{i} is empty");
        }
    }

    static void InsertionOrder() {
        HighScoreTable table = HighScoreTable.CreateEmpty();
        Assert(table.Insert(new HighScoreEntry("a", "", 100)) == 0, "100 -> rank 0");
        Assert(table.Insert(new HighScoreEntry("b", "", 200)) == 0, "200 -> rank 0");
        Assert(table.Insert(new HighScoreEntry("c", "", 150)) == 1, "150 -> rank 1");
        Assert(table[0].Score == 200 && table[1].Score == 150 && table[2].Score == 100, "descending rows");
        Assert(table.Insert(new HighScoreEntry("d", "", 150)) == 1, "equal 150 -> before old row 1");
        Assert(table[1].PlayerName == "d", "equal score inserts in front");
        Assert(table[2].PlayerName == "c", "old equal row shifted down");
    }

    static void InsertionGuards() {
        HighScoreTable table = HighScoreTable.CreateEmpty();
        for (int i = 0; i < 6; i++) {
            table.Insert(new HighScoreEntry($"p{i}", "", 10_000 - i * 1_000));
        }

        Assert(table.Insert(new HighScoreEntry("zero", "", 0)) == -1, "score 0 not inserted");
        Assert(table.Insert(new HighScoreEntry("negative", "", -5)) == -1, "negative score not inserted");
        Assert(table.Insert(new HighScoreEntry("low", "", 1)) == -1, "below all six rows not inserted");

        // 9500 fits between 10000 and 9000, drops the former last row (5000).
        Assert(table.Insert(new HighScoreEntry("mid", "", 9_500)) == 1, "9500 -> rank 1");
        Assert(table.Count == 6, "capacity stays 6");
        Assert(table[5].Score == 6000, $"last row dropped, got {table[5].Score}");
        Assert(table[1].PlayerName == "mid", "new middle row in place");
    }

    static void SiiTextRoundTrip() {
        HighScoreTable table = HighScoreTable.CreateEmpty();
        table.Insert(new HighScoreEntry("anodern", "", 2420));
        table.Insert(new HighScoreEntry("name with space", "12:34", 120));
        string text = table.ToSiiText();
        Assert(text.Contains("SiiNunit"), "text has SiiNunit header");
        Assert(text.Contains("\r\n"), "text uses CRLF");
        Assert(text.Contains("data_table: 6"), "text declares six slots");
        HighScoreTable parsed = HighScoreTable.Parse(text, "<roundtrip>");
        Assert(parsed[0].PlayerName == "anodern" && parsed[0].Score == 2420, "row0 round-trips");
        Assert(parsed[1].PlayerName == "name with space" && parsed[1].Time == "12:34" && parsed[1].Score == 120,
            "row1 round-trips (quoted fields)");
    }

    static void StoreRoundTrip() {
        using var scope = new TempDirectory();
        var store = new MissionSaveStore(scope.Path);
        string path = store.GetSavePath("airport1");
        Assert(path.EndsWith("airport1.sii", StringComparison.Ordinal), $"save path {path}");

        int rank = store.RecordScore("airport1", "tester", "", 400);
        Assert(rank == 0, $"first score inserted at rank 0, got {rank}");
        Assert(File.Exists(path), "save file written");
        string raw = File.ReadAllText(path);
        Assert(raw.Contains("SiiNunit") && raw.Contains("data_table: 6"), "file uses original SII shape");

        var reopened = new MissionSaveStore(scope.Path);
        HighScoreTable loaded = reopened.Load("airport1");
        Assert(loaded[0].PlayerName == "tester" && loaded[0].Score == 400, "score readable after reopen");

        Assert(reopened.RecordScore("airport1", "second", "", 250) == 1, "lower score -> rank 1");
        loaded = reopened.Load("airport1");
        Assert(loaded[0].Score == 400 && loaded[1].Score == 250, "rows stay descending");
    }

    static void PlayerNameInput() {
        Assert(MissionSaveStore.NormalizePlayerName(null) == MissionSaveStore.DefaultPlayerName,
            "null name falls back to NoName");
        Assert(MissionSaveStore.NormalizePlayerName("   ") == MissionSaveStore.DefaultPlayerName,
            "blank name falls back to NoName");
        Assert(MissionSaveStore.NormalizePlayerName("  anodern  ") == "anodern", "name is trimmed");

        using var scope = new TempDirectory();
        var store = new MissionSaveStore(scope.Path);
        Assert(store.RecordScore("airport1", "   ", "", 300) == 0, "blank-name score inserted");
        HighScoreTable table = store.Load("airport1");
        Assert(table[0].PlayerName == MissionSaveStore.DefaultPlayerName && table[0].Score == 300,
            "blank name stored as NoName");
        Assert(store.RecordScore("airport1", "  typed name  ", "", 200) == 1, "typed-name score inserted");
        table = store.Load("airport1");
        Assert(table[1].PlayerName == "typed name" && table[1].Score == 200, "typed name stored trimmed");
    }

    static void BoardReadsSavedMissions() {
        using var scope = new TempDirectory();
        var store = new MissionSaveStore(scope.Path);
        Assert(store.RecordScore("airport1", "alice", "", 2420) == 0, "airport1 alice recorded");
        Assert(store.RecordScore("airport1", "bob", "", 1800) == 1, "airport1 bob recorded");
        Assert(store.RecordScore("city1", "carol", "", 123) == 0, "city1 carol recorded");
        File.WriteAllText(Path.Combine(scope.Path, "notes.sii.tmp"), "temporary garbage");
        File.WriteAllText(Path.Combine(scope.Path, "notes.txt"), "not a save");

        var board = new HighScoreBoard(store);
        IReadOnlyList<string> ids = board.SavedMissionIds;
        Assert(ids.Count == 2, $"saved mission count {ids.Count} == 2 (tmp/foreign files ignored)");
        Assert(ids[0] == "airport1" && ids[1] == "city1", $"mission ids sorted: {string.Join(",", ids)}");

        IReadOnlyList<MissionHighScoreSummary> summaries = board.Summaries();
        Assert(summaries.Count == 2, $"summary count {summaries.Count} == 2");
        Assert(summaries[0].MissionId == "airport1" && summaries[0].BestScore == 2420 &&
               summaries[0].BestPlayerName == "alice" && summaries[0].ScoredRows == 2,
            $"airport1 summary {summaries[0]}");
        Assert(summaries[1].MissionId == "city1" && summaries[1].BestScore == 123 &&
               summaries[1].BestPlayerName == "carol" && summaries[1].ScoredRows == 1,
            $"city1 summary {summaries[1]}");
        Assert(HighScoreBoard.FormatSummary(summaries[0]).Contains("airport1") &&
               HighScoreBoard.FormatSummary(summaries[0]).Contains("2420"),
            "summary line contains mission id and best score");

        var emptyBoard = new HighScoreBoard(new MissionSaveStore(Path.Combine(scope.Path, "missing")));
        Assert(emptyBoard.SavedMissionIds.Count == 0, "missing save directory -> no saved missions");
        Assert(emptyBoard.Summaries().Count == 0, "missing save directory -> no summaries");
    }

    static void BoardRowFormat() {
        HighScoreTable table = HighScoreTable.CreateEmpty();
        Assert(table.Insert(new HighScoreEntry("selftest driver", "", 400)) == 0, "insert 400 at rank 0");
        string[] lines = HighScoreBoard.FormatRows(table, highlightRow: 0);
        Assert(lines.Length == HighScoreTable.Capacity, $"row count {lines.Length} == 6");
        Assert(lines[0].StartsWith("> 1. selftest driver  400"), $"highlighted row: '{lines[0]}'");
        Assert(lines[1].StartsWith("  2. " + HighScoreBoard.EmptyPlayerName + "  0"), $"empty row: '{lines[1]}'");
        string[] unhighlighted = HighScoreBoard.FormatRows(table);
        Assert(unhighlighted[0].StartsWith("  1. selftest driver  400"), $"no highlight: '{unhighlighted[0]}'");
    }

    static void BoardShowsTime() {
        HighScoreTable table = HighScoreTable.CreateEmpty();
        Assert(table.Insert(new HighScoreEntry("timed", "12:34", 300)) == 0, "insert timed row at rank 0");
        string[] lines = HighScoreBoard.FormatRows(table);
        Assert(lines[0].Contains("12:34", StringComparison.Ordinal), $"time column: '{lines[0]}'");
        Assert(HighScoreBoard.FormatRows(table, highlightRow: 0)[0].StartsWith("> 1. timed  300  12:34"),
            "time follows the score column");
    }

    /// <summary>
    /// Compatibility with real save files: the original sample is CRLF-shaped, but the parser must
    /// also take LF-only text (editors, older tools), a UTF-8 BOM (Windows tools) and unknown extra
    /// units (a later game version may add units next to the score table; they must not break the
    /// six-row parse).
    /// </summary>
    static void OriginalSaveVariants() {
        HighScoreTable lf = HighScoreTable.Parse(OriginalShapeSample.Replace("\r\n", "\n"), "<lf>");
        Assert(lf.Count == HighScoreTable.Capacity && lf[0].Score == 2420, "LF endings parse six rows");

        HighScoreTable bom = HighScoreTable.Parse("\uFEFF" + OriginalShapeSample, "<bom>");
        Assert(bom[0].PlayerName == "anodern" && bom[0].Score == 2420, "UTF-8 BOM parses");

        string withExtraUnit = OriginalShapeSample.Replace(
            "}\r\n\r\nhigh_score_data : _nameless.2428.3B88",
            "}\r\n\r\nmission_debriefing : _nameless.0000.0001 {\r\n score: 123\r\n}\r\n\r\n" +
            "high_score_data : _nameless.2428.3B88");
        HighScoreTable extra = HighScoreTable.Parse(withExtraUnit, "<extra>");
        Assert(extra.Count == HighScoreTable.Capacity && extra[0].Score == 2420,
            "unknown extra unit is ignored");
    }

    /// <summary>
    /// A save written by the original game (row 0: <c>anodern</c> / <c>time: ""</c> / 2420) stays
    /// readable after our store inserts a new result: existing rows keep their player name and empty
    /// time, and the new row also keeps the observed original empty <c>time</c>.
    /// </summary>
    static void RecordPreservesOriginalRows() {
        using var scope = new TempDirectory();
        File.WriteAllText(Path.Combine(scope.Path, "schoolbus2.sii"), OriginalShapeSample);
        var store = new MissionSaveStore(scope.Path);

        Assert(store.RecordScore("schoolbus2", "tester", "", 500) == 1, "500 inserts below 2420 at rank 1");
        HighScoreTable table = store.Load("schoolbus2");
        Assert(table[0].PlayerName == "anodern" && table[0].Score == 2420 && table[0].Time == "",
            "original row 0 preserved");
        Assert(table[1].PlayerName == "tester" && table[1].Score == 500 && table[1].Time == "",
            "new row keeps observed empty time");
        Assert(table.Count == HighScoreTable.Capacity, "capacity stays six");

        Assert(store.RecordScore("schoolbus2", "winner", "", 5000) == 0, "5000 inserts at rank 0");
        table = store.Load("schoolbus2");
        Assert(table[0].PlayerName == "winner" && table[1].PlayerName == "anodern" && table[1].Score == 2420,
            "old row shifts down and survives the rewrite");
    }

    static void MissingFileIsEmpty() {
        using var scope = new TempDirectory();
        var store = new MissionSaveStore(scope.Path);
        HighScoreTable table = store.Load("missing_mission");
        Assert(!store.Exists("missing_mission"), "no file created by load");
        Assert(table.Count == 6, "empty table has six rows");
        Assert(table[0].Score == 0 && table[0].PlayerName == "", "empty rows are zero");
    }

    static void CorruptSaveRaises() {
        using var scope = new TempDirectory();
        var store = new MissionSaveStore(scope.Path);
        string path = store.GetSavePath("broken");
        File.WriteAllText(path, "this is not a sii document");
        AssertThrowsSaveData(() => store.Load("broken"), "not-a-sii");

        File.WriteAllText(path, "SiiNunit\r\n{\r\n}\r\n");
        AssertThrowsSaveData(() => store.Load("broken"), "missing table");

        File.WriteAllText(path,
            "SiiNunit\r\n{\r\nhigh_score_data_table : _nameless.0001.0002 {\r\n data_table: 6\r\n" +
            " data_table[0]: _nameless.9999.9999\r\n data_table[1]: \"\"\r\n data_table[2]: \"\"\r\n" +
            " data_table[3]: \"\"\r\n data_table[4]: \"\"\r\n data_table[5]: \"\"\r\n}\r\n}\r\n");
        AssertThrowsSaveData(() => store.Load("broken"), "unresolved pointer");
    }

    static void InvalidMissionIds() {
        using var scope = new TempDirectory();
        var store = new MissionSaveStore(scope.Path);
        foreach (string id in new[] { "..", ".", "a/b", "a\\b", "a b", "" }) {
            bool threw = false;
            try {
                _ = store.GetSavePath(id);
            } catch (SaveDataException) {
                threw = true;
            }
            Assert(threw, $"mission id '{id}' rejected");
        }
    }

    static void NonPositiveScoreDoesNotWrite() {
        using var scope = new TempDirectory();
        var store = new MissionSaveStore(scope.Path);
        Assert(store.RecordScore("airport1", "tester", "", 0) == -1, "score 0 not recorded");
        Assert(store.RecordScore("airport1", "tester", "", -10) == -1, "negative score not recorded");
        Assert(!store.Exists("airport1"), "no file created for non-positive score");
    }

    static void Airport1ScoreRecorded() {
        RouteDefinition route = RouteAssembler.LoadRoute("airport1");
        var session = new RouteSession(route);
        session.Start();
        for (int stop = 1; stop < route.StopCount; stop++) {
            StopArrivalResult arrival = session.ArriveAtStop(stop);
            Assert(arrival.Accepted, $"arrival at stop {stop} accepted");
            session.CompleteStop();
        }

        Assert(session.Score.BonusPoints == 400, $"arrival bonuses {session.Score.BonusPoints} == 400");
        Assert(session.Score.PenaltyPoints == 0, $"penalties {session.Score.PenaltyPoints} == 0");
        Assert(session.Score.FinalScore == 400, $"final score {session.Score.FinalScore} == 400");

        using var scope = new TempDirectory();
        var store = new MissionSaveStore(scope.Path);
        Assert(store.RecordScore(route.MissionId, "tester", "", session.Score.FinalScore) == 0,
            "airport1 final score recorded at rank 0");
        HighScoreTable table = store.Load(route.MissionId);
        Assert(table[0].Score == 400 && table[0].PlayerName == "tester", "saved airport1 row readable");
    }

    static void AssertThrowsSaveData(Action action, string reason) {
        bool threw = false;
        try {
            action();
        } catch (SaveDataException) {
            threw = true;
        }
        Assert(threw, $"SaveDataException expected ({reason})");
    }

    sealed class TempDirectory : IDisposable {
        public string Path { get; }

        public TempDirectory() {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "busdriver-savedata-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public void Dispose() {
            try {
                if (Directory.Exists(Path)) {
                    Directory.Delete(Path, recursive: true);
                }
            } catch {
                // best-effort cleanup
            }
        }
    }
}
