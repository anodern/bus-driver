using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BusDriver.Core.fs.units {
    public class IntroMenu: Unit {
        public override string ClassName => "intro_menu";
        public Unit windowLink;

        public override void Init(Dictionary<string, Unit> unit) {
            if (rawData.HasKey("window_link")) {
                unit.TryGetValue(rawData["window_link"], out windowLink);
            }
        }
    }
}
