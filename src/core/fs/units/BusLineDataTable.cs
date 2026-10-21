using System.Collections.Generic;

namespace BusDriver.Core.fs.units {
    public class BusLineDataTable: Unit {
        public override string ClassName => "bus_line_data_table";

        /// <summary>按站序排列的 bus_line_data 单元名（SII 中 `data_table[i]` 指针）。</summary>
        public string[] dataTable = [];

        public override void Init(Dictionary<string, Unit> unit) {
            dataTable = GetStringArray("data_table");
        }
    }
}
