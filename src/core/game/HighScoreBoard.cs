using System;
using System.Collections.Generic;

namespace BusDriver.Core.Game;

/// <summary>Best result of one saved mission, used by the high-score board UI.</summary>
public sealed record MissionHighScoreSummary(string MissionId, int BestScore, string BestPlayerName, int ScoredRows);

/// <summary>
/// Read-side view over the per-mission save files: lists the missions that have a score file and
/// exposes each mission's six-row high-score table for the menu/result leaderboard.
///
/// <para>This mirrors the original high-score menu, which reads
/// <c>/home/save/&lt;mission&gt;.sii</c> documents; the engine-independent layer only knows the save
/// directory supplied by the caller (never the original game's save folder unless explicitly
/// pointed there).</para>
/// </summary>
public sealed class HighScoreBoard {
    /// <summary>Text used for an empty row (the original locks empty slots with a zero score).</summary>
    public const string EmptyPlayerName = "(empty)";

    readonly MissionSaveStore _store;

    public HighScoreBoard(MissionSaveStore store) {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public MissionSaveStore Store => _store;

    /// <summary>Mission ids with a save file, sorted ordinally.</summary>
    public IReadOnlyList<string> SavedMissionIds => _store.ListMissionIds();

    /// <summary>Loads one mission's table (a missing file yields the empty six-row table).</summary>
    public HighScoreTable Load(string missionId) => _store.Load(missionId);

    /// <summary>Best score / top player / scored-row count per saved mission.</summary>
    public IReadOnlyList<MissionHighScoreSummary> Summaries() {
        var summaries = new List<MissionHighScoreSummary>();
        foreach (string missionId in SavedMissionIds) {
            HighScoreTable table = _store.Load(missionId);
            int bestScore = 0;
            string bestPlayer = "";
            int scoredRows = 0;
            foreach (HighScoreEntry entry in table.Entries) {
                if (entry.Score <= 0) {
                    continue;
                }

                scoredRows++;
                if (entry.Score > bestScore) {
                    bestScore = entry.Score;
                    bestPlayer = entry.PlayerName;
                }
            }

            summaries.Add(new MissionHighScoreSummary(missionId, bestScore, bestPlayer, scoredRows));
        }

        return summaries;
    }

    /// <summary>
    /// Formats one table as display lines (menu/result overlay). The row matching
    /// <paramref name="highlightRow"/> is prefixed with <c>&gt;</c> so a freshly saved result can be
    /// pointed out; rows with a zero score show <see cref="EmptyPlayerName"/>.
    /// </summary>
    public static string[] FormatRows(HighScoreTable table, int highlightRow = -1) {
        ArgumentNullException.ThrowIfNull(table);
        var lines = new string[table.Count];
        for (int i = 0; i < table.Count; i++) {
            HighScoreEntry entry = table[i];
            bool scored = entry.Score > 0;
            string player = scored && !string.IsNullOrWhiteSpace(entry.PlayerName) ? entry.PlayerName : EmptyPlayerName;
            string marker = i == highlightRow ? ">" : " ";
            string time = string.IsNullOrEmpty(entry.Time) ? "" : $"  {entry.Time}";
            lines[i] = $"{marker} {i + 1}. {player}  {entry.Score}{time}";
        }

        return lines;
    }

    /// <summary>One-line summary used by the high-score menu list.</summary>
    public static string FormatSummary(MissionHighScoreSummary summary) {
        ArgumentNullException.ThrowIfNull(summary);
        string player = summary.BestScore > 0 && !string.IsNullOrWhiteSpace(summary.BestPlayerName)
            ? summary.BestPlayerName
            : EmptyPlayerName;
        return $"{summary.MissionId}  {summary.BestScore}  {player}  ({summary.ScoredRows}/{HighScoreTable.Capacity})";
    }
}
