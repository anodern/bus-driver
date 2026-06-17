using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BusDriver.Core.fs.units {
    public class Maudiohdl: Unit {
        public override string ClassName => "maudiohdl";
        public Unit windowLink;

        public override void Init(Dictionary<string, Unit> unit) {
            if (rawData.HasKey("window_link")) {
                unit.TryGetValue(rawData["window_link"], out windowLink);
            }
        }
    }
}
