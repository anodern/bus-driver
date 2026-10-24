using System;
using System.IO;
using BusDriver.Core.Game;

namespace BusDriver.Smoke;

/// <summary>
/// Read-side high-score command used by the headless smoke project:
///   --dump-highscores [mission-id]
/// It reads the same per-mission <c>&lt;mission&gt;.sii</c> documents the game writes and prints the
/// saved-mission list plus one mission's six-row table. The save directory comes from
/// <c>BUSDRIVER_SAVE_DIR</c> or <c>&lt;cwd&gt;/save</c> (never the original game's Documents folder).
/// </summary>
internal static class HighScoreCommands {
    public const string SaveDirectoryEnv = "BUSDRIVER_SAVE_DIR";

    public static int RunDumpHighScores(string[] args) {
        string? missionId = args.Length > 1 ? args[1] : null;
        string saveDirectory = ResolveSaveDirectory();
        try {
            var store = new MissionSaveStore(saveDirectory);
            var board = new HighScoreBoard(store);
            Console.WriteLine($"Save directory: {store.SaveDirectory}");
            IReadOnlyList<string> ids = board.SavedMissionIds;
            Console.WriteLine($"Saved missions: {ids.Count}");
            if (missionId != null) {
                HighScoreTable table = board.Load(missionId);
                Console.WriteLine($"High scores for '{missionId}':");
                foreach (string line in HighScoreBoard.FormatRows(table)) {
                    Console.WriteLine(line);
                }

                Console.WriteLine();
            }

            Console.WriteLine("HIGH SCORE BOARD");
            IReadOnlyList<MissionHighScoreSummary> summaries = board.Summaries();
            foreach (MissionHighScoreSummary summary in summaries) {
                Console.WriteLine(HighScoreBoard.FormatSummary(summary));
            }

            if (summaries.Count == 0) {
                Console.WriteLine("(no saved missions yet)");
            }

            return 0;
        } catch (SaveDataException exception) {
            Console.Error.WriteLine($"HIGH SCORE ERROR: {exception.Message}");
            return 1;
        }
    }

    /// <summary>Save directory resolution shared with tests; never points at the original game folder.</summary>
    public static string ResolveSaveDirectory() {
        string? overrideDirectory = Environment.GetEnvironmentVariable(SaveDirectoryEnv);
        if (!string.IsNullOrWhiteSpace(overrideDirectory)) {
            return overrideDirectory.Trim();
        }

        return Path.Combine(Environment.CurrentDirectory, "save");
    }
}
