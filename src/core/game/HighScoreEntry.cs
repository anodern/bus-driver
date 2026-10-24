namespace BusDriver.Core.Game;

/// <summary>
/// One high-score row of a mission save file, mirroring the original
/// <c>high_score_data</c> unit fields (<c>player_name</c> / <c>time</c> / <c>score</c>).
/// </summary>
public sealed class HighScoreEntry {
    public string PlayerName = "";
    public string Time = "";
    public int Score;

    public HighScoreEntry() {
    }

    public HighScoreEntry(string playerName, string time, int score) {
        PlayerName = playerName ?? "";
        Time = time ?? "";
        Score = score;
    }

    public HighScoreEntry Clone() => new(PlayerName, Time, Score);

    public override string ToString() => $"{PlayerName} / \"{Time}\" / {Score}";
}
