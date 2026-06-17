using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BusDriver.Core.fs.units {
    public class EditorHelpHdl: Unit {
        public override string ClassName => "editor_help_hdl";
        public Unit windowLink;

        public override void Init(Dictionary<string, Unit> unit) {
            if (rawData.HasKey("window_link")) {
                unit.TryGetValue(rawData["window_link"], out windowLink);
            }
        }
    }
}
