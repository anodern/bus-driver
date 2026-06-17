using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BusDriver.Core.fs.units {
    public class BusLineDataTable: Unit {
        public override string ClassName => "bus_line_data_table";

        [UnitValue("data_table")]
        public string[] dataTable;

        public override void Init(Dictionary<string, Unit> unit) {

        }

    }
}
