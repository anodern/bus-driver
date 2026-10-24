using System.Collections.Generic;

namespace BusDriver.Core.fs.units {
    /// <summary>
    /// Original <c>high_score_data_table</c> unit: the save file's fixed six-slot table. Every
    /// <c>data_table[i]</c> points at one <see cref="HighScoreData"/> unit name.
    /// </summary>
    public class HighScoreDataTable : Unit {
        public override string ClassName => "high_score_data_table";

        public string[] DataTable = [];

        public override void Init(Dictionary<string, Unit> unit) {
            DataTable = GetStringArray("data_table");
        }
    }
}
