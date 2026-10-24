using System;
using System.Collections.Generic;
using System.Text;
using BusDriver.Core.fs;
using BusDriver.Core.fs.units;

namespace BusDriver.Core.Game;

/// <summary>
/// Engine-independent high-score table of one mission, mirroring the original
/// <c>high_score_data_table</c> + six <c>high_score_data</c> units stored in
/// <c>/home/save/&lt;mission&gt;.sii</c>.
///
/// <para><b>Original insertion rules</b> (recon: <c>FUN_0049c110</c>):
/// <list type="bullet">
/// <item>only a strictly positive result score is inserted; a non-positive score leaves the table
/// untouched (the original does <c>cmp [result+0x2c], 0; jle skip</c>);</item>
/// <item>the table has a fixed capacity of six rows ordered by descending score;</item>
/// <item>the new row is inserted before the first row whose score is <c>&lt;=</c> the new score
/// (an equal score places the new record in front of the old one); the former last row is
/// dropped;</item>
/// <item>when the new score is lower than every row's score it is not inserted at all.</item>
/// </list>
/// The row fields are <c>player_name</c> (+0x8), <c>time</c> (+0x14) and <c>score</c> (+0x20).</para>
/// </summary>
public sealed class HighScoreTable {
    /// <summary>Original fixed table capacity (six <c>data_table[i]</c> pointers).</summary>
    public const int Capacity = 6;

    readonly List<HighScoreEntry> _entries = new(Capacity);

    public int Count => _entries.Count;

    public HighScoreEntry this[int index] => _entries[index];

    public IReadOnlyList<HighScoreEntry> Entries => _entries;

    HighScoreTable() {
        for (int i = 0; i < Capacity; i++) {
            _entries.Add(new HighScoreEntry());
        }
    }

    /// <summary>An empty six-row table (the state a mission save starts from).</summary>
    public static HighScoreTable CreateEmpty() => new();

    /// <summary>
    /// Parses a save document. Structural problems (missing table unit, wrong slot count,
    /// unresolved <c>data_table[i]</c> pointer) throw <see cref="SaveDataException"/> instead of
    /// returning a silently empty table.
    /// </summary>
    public static HighScoreTable Parse(string text, string sourcePath) {
        SiiNunit document;
        try {
            document = SiiNunit.ParseText(text, CoreUnitFactory.Instance);
        } catch (Exception exception) {
            throw new SaveDataException(sourcePath, $"SII 解析失败: {exception.Message}", exception);
        }

        HighScoreDataTable? table = null;
        foreach (Unit unit in document.unitMap.Values) {
            if (unit is HighScoreDataTable found) {
                table = found;
                break;
            }
        }

        if (table == null) {
            throw new SaveDataException(sourcePath, "缺少 high_score_data_table 单元");
        }

        if (table.DataTable.Length != Capacity) {
            throw new SaveDataException(sourcePath,
                $"data_table 声明/条目数 {table.DataTable.Length}，期望固定 {Capacity}");
        }

        var result = new HighScoreTable();
        for (int i = 0; i < Capacity; i++) {
            string pointer = HighScoreData.Unquote(table.DataTable[i]);
            if (pointer.Length == 0) {
                continue; // empty slot: the original writes an all-zero row
            }

            if (!document.unitMap.TryGetValue(pointer, out Unit? unit) || unit is not HighScoreData data) {
                throw new SaveDataException(sourcePath,
                    $"data_table[{i}] 引用的单元 '{pointer}' 未找到或不是 high_score_data");
            }

            result._entries[i] = new HighScoreEntry(data.PlayerName, data.Time, data.Score);
        }

        return result;
    }

    /// <summary>
    /// Inserts one result following the original rules. Returns the inserted rank (0-based) or
    /// <c>-1</c> when the table was left unchanged (non-positive score or lower than every row).
    /// </summary>
    public int Insert(HighScoreEntry entry) {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Score <= 0) {
            return -1;
        }

        int rank = -1;
        for (int i = 0; i < Capacity; i++) {
            if (entry.Score >= _entries[i].Score) {
                rank = i;
                break;
            }
        }

        if (rank < 0) {
            return -1;
        }

        for (int i = Capacity - 1; i > rank; i--) {
            _entries[i] = _entries[i - 1];
        }

        _entries[rank] = new HighScoreEntry(entry.PlayerName, entry.Time, entry.Score);
        return rank;
    }

    /// <summary>
    /// Serializes the table as an original-shaped SII document (CRLF, one table unit followed by
    /// its six rows). Unit names are generated deterministically from the table content so tests
    /// and re-saves are stable; the original uses opaque <c>_nameless.XXXXXXXX.XXXXXXXX</c> names
    /// as well.
    /// </summary>
    public string ToSiiText() {
        uint seed = 2166136261u;
        foreach (HighScoreEntry entry in _entries) {
            seed = (seed ^ (uint)entry.Score) * 16777619u;
            foreach (char c in entry.PlayerName) {
                seed = (seed ^ c) * 16777619u;
            }
            foreach (char c in entry.Time) {
                seed = (seed ^ c) * 16777619u;
            }
        }

        string tableName = UnitName(seed ^ 0x9E3779B9u);
        var rowNames = new string[Capacity];
        for (int i = 0; i < Capacity; i++) {
            rowNames[i] = UnitName(seed ^ ((uint)(i + 1) * 2654435761u));
        }

        var builder = new StringBuilder();
        builder.Append("SiiNunit\r\n{\r\n");

        var tableLines = new List<string> { $"data_table: {Capacity}" };
        for (int i = 0; i < Capacity; i++) {
            tableLines.Add($"data_table[{i}]: {rowNames[i]}");
        }
        AppendUnit(builder, "high_score_data_table", tableName, tableLines);

        for (int i = 0; i < Capacity; i++) {
            HighScoreEntry entry = _entries[i];
            AppendUnit(builder, "high_score_data", rowNames[i], [
                $"player_name: {FormatValue(entry.PlayerName)}",
                $"time: {FormatValue(entry.Time)}",
                $"score: {entry.Score.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
            ]);
        }

        builder.Append("}\r\n");
        return builder.ToString();
    }

    static void AppendUnit(StringBuilder builder, string className, string unitName, IEnumerable<string> bodyLines) {
        builder.Append(className).Append(" : ").Append(unitName).Append(" {\r\n");
        foreach (string line in bodyLines) {
            builder.Append(' ').Append(line).Append("\r\n");
        }
        builder.Append("}\r\n\r\n");
    }

    static string UnitName(uint seed) {
        return $"_nameless.{((seed >> 16) & 0xFFFF):X4}.{(seed & 0xFFFF):X4}";
    }

    /// <summary>Empty strings are stored as <c>""</c> (as in the original save); values that need
    /// quoting (whitespace / punctuation that would break the SII key-value grammar) are quoted.</summary>
    static string FormatValue(string? value) {
        string text = (value ?? "").Replace("\r", "").Replace("\n", "");
        if (text.Length == 0) {
            return "\"\"";
        }

        bool needsQuotes = text.Contains(' ') || text.Contains(':') || text.Contains('"') || text.Contains('#');
        return needsQuotes ? $"\"{text.Replace("\"", "'")}\"" : text;
    }
}
