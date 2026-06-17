using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BusDriver.Core.fs.units {
    public class DriverRecorderEntry: Unit {
        public override string ClassName => "driver_recorder_entry";

        [UnitValue("linear_velocity")]
        public string linearVelocity;

        [UnitValue("angular_velocity")]
        public string angularVelocity;

        [UnitValue("throttle")]
        public string throttle;

        [UnitValue("brake")]
        public string brake;

        [UnitValue("steering")]
        public string steering;

        [UnitValue("gear")]
        public string gear;

        [UnitValue("flags")]
        public string flags;

        public override void Init(Dictionary<string, Unit> unit) {

        }

    }
}
