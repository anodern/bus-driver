using System;
using System.IO;
using System.Text;

namespace BusDriver.Core.Game;

/// <summary>
/// Engine-independent store for per-mission result save files
/// (<c>&lt;saveDirectory&gt;/&lt;missionId&gt;.sii</c>, the original <c>/home/save/&lt;mission&gt;.sii</c>).
///
/// <para>The save directory is provided by the caller: gameplay code uses a temporary program
/// directory until the format is verified against the original save files; tests use temp dirs.
/// Saving never touches the original game's <c>Documents/Bus Driver/save</c> unless the caller
/// explicitly points the store there.</para>
/// </summary>
public sealed class MissionSaveStore {
    /// <summary>Original save-file extension (<c>/home/save/&lt;mission&gt;.sii</c>).</summary>
    public const string SaveFileExtension = ".sii";

    /// <summary>Name stored when the player leaves the result-screen name field empty (exe default string).</summary>
    public const string DefaultPlayerName = "NoName";

    readonly string _saveDirectory;

    /// <summary>Trims a player-typed name and substitutes the original <c>NoName</c> fallback.</summary>
    public static string NormalizePlayerName(string? playerName) {
        string name = (playerName ?? "").Trim();
        return name.Length == 0 ? DefaultPlayerName : name;
    }

    public MissionSaveStore(string saveDirectory) {
        if (string.IsNullOrWhiteSpace(saveDirectory)) {
            throw new SaveDataException("", "存档目录为空");
        }

        _saveDirectory = Path.GetFullPath(saveDirectory.Trim());
    }

    public string SaveDirectory => _saveDirectory;

    /// <summary>Resolved file path for a mission id; rejects ids that would escape the save directory.</summary>
    public string GetSavePath(string missionId) {
        return Path.Combine(_saveDirectory, ValidateMissionId(missionId) + SaveFileExtension);
    }

    public bool Exists(string missionId) => File.Exists(GetSavePath(missionId));

    /// <summary>
    /// Mission ids that have a save file in the store directory, sorted ordinally. Missing directory
    /// yields an empty list; temporary/foreign files are ignored. Used by the high-score board
    /// (the original lists the per-mission <c>/home/save/&lt;mission&gt;.sii</c> files as well).
    /// </summary>
    public IReadOnlyList<string> ListMissionIds() {
        if (!Directory.Exists(_saveDirectory)) {
            return Array.Empty<string>();
        }

        var ids = new List<string>();
        foreach (string file in Directory.EnumerateFiles(_saveDirectory, "*" + SaveFileExtension)) {
            string name = Path.GetFileNameWithoutExtension(file);
            try {
                if (!string.Equals(ValidateMissionId(name), name, StringComparison.Ordinal)) {
                    continue;
                }
            } catch (SaveDataException) {
                continue; // foreign file that is not a mission id
            }

            ids.Add(name);
        }

        ids.Sort(StringComparer.Ordinal);
        return ids;
    }

    /// <summary>Loads the mission's table; a missing file yields the initial empty six-row table.</summary>
    public HighScoreTable Load(string missionId) {
        string path = GetSavePath(missionId);
        if (!File.Exists(path)) {
            return HighScoreTable.CreateEmpty();
        }

        string text;
        try {
            text = File.ReadAllText(path, Encoding.UTF8);
        } catch (Exception exception) {
            throw new SaveDataException(path, $"读取失败: {exception.Message}", exception);
        }

        return HighScoreTable.Parse(text, path);
    }

    /// <summary>
    /// Loads the current table, applies the original insertion rules and writes it back atomically.
    /// Returns the inserted rank, or <c>-1</c> when the original rules keep the table unchanged
    /// (non-positive score / lower than every existing row); in that case nothing is written.
    /// </summary>
    public int RecordScore(string missionId, string playerName, string time, int score) {
        string path = GetSavePath(missionId);
        HighScoreTable table = Load(missionId);
        int rank = table.Insert(new HighScoreEntry(NormalizePlayerName(playerName), time, score));
        if (rank < 0) {
            return -1;
        }

        Directory.CreateDirectory(_saveDirectory);
        string temporary = path + ".tmp";
        try {
            File.WriteAllText(temporary, table.ToSiiText(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temporary, path, overwrite: true);
        } catch (Exception exception) {
            TryDelete(temporary);
            throw new SaveDataException(path, $"写入失败: {exception.Message}", exception);
        }

        return rank;
    }

    static string ValidateMissionId(string missionId) {
        if (string.IsNullOrWhiteSpace(missionId)) {
            throw new SaveDataException(missionId ?? "", "任务 ID 为空，无法定位存档文件");
        }

        string trimmed = missionId.Trim();
        if (trimmed is "." or "..") {
            throw new SaveDataException(trimmed, "任务 ID 不能是 '.' 或 '..'");
        }

        foreach (char c in trimmed) {
            bool allowed = char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.';
            if (!allowed) {
                throw new SaveDataException(trimmed, $"任务 ID 含非法字符 '{c}'（只允许字母/数字/_-/.)");
            }
        }

        return trimmed;
    }

    static void TryDelete(string path) {
        try {
            if (File.Exists(path)) {
                File.Delete(path);
            }
        } catch {
            // best-effort cleanup of the temporary file
        }
    }
}
