using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BusDriver.Core.fs.units {
    public class BusLineData: Unit {
        public override string ClassName => "bus_line_data";

        [UnitValue("node_index")]
        public int nodeIndex;

        public override void Init(Dictionary<string, Unit> unit) {

        }
        
    }
}
