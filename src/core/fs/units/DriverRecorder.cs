using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BusDriver.Core.fs.units {
    public class DriverRecorder: Unit {
        public override string ClassName => "driver_recorder";
        //public List<string> entries;
        public string[] entries;
        public string initialPlacement;

        public override void Init(Dictionary<string, Unit> unit) {

        }
    }
}
