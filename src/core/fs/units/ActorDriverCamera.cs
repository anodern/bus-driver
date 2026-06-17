using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BusDriver.Core.fs.units {
    public class ActorDriverCamera: Unit {
        public override string ClassName => "actor_driver_camera";
        public string driverPos;

        public override void Init(Dictionary<string, Unit> unit) {
            //throw new NotImplementedException();
        }
    }
}
