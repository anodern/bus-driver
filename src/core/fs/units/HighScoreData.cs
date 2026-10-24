using System;
using System.Collections.Generic;

namespace BusDriver.Core.fs.units {
    /// <summary>
    /// One entry of the original high-score table (persisted per mission in
    /// <c>/home/save/&lt;mission&gt;.sii</c>). Entry layout follows the original
    /// <c>high_score_data</c> unit: <c>player_name</c>, <c>time</c> and <c>score</c>.
    /// </summary>
    public class HighScoreData : Unit {
        public override string ClassName => "high_score_data";

        public string PlayerName = "";
        public string Time = "";
        public int Score;

        public override void Init(Dictionary<string, Unit> unit) {
            PlayerName = Unquote(GetOptionalString("player_name"));
            Time = Unquote(GetOptionalString("time"));
            Score = GetOptionalInt("score") ?? 0;
        }

        /// <summary>Removes the optional SII value quotes/whitespace (empty values are written as <c>""</c>).</summary>
        public static string Unquote(string? raw) {
            if (string.IsNullOrEmpty(raw)) {
                return "";
            }

            string text = raw.Trim();
            if (text.Length >= 2 && text[0] == '"' && text[^1] == '"') {
                text = text[1..^1];
            }

            return text;
        }
    }
}
