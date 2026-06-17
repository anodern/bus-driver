using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BusDriver.Core.fs.units {
    public class AdvertMsg: Unit {
        public override string ClassName => "advert_msg";

        [UnitValue("scale_msg")]
        public string[] ScaleMsg { get; set; }

        [UnitValue("scroll_msg")]
        public string[] ScrollMsg { get; set; }

        public override void Init(Dictionary<string, Unit> unit) {

        }
    }
}
