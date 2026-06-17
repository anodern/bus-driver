using System.Collections.Generic;

namespace BusDriver.Core.fs.units {
    public class OptionsMenu: Unit {
        public override string ClassName => "options_menu";
        public Unit windowLink;

        public override void Init(Dictionary<string, Unit> unit) {
            if (rawData.HasKey("window_link")) {
                unit.TryGetValue(rawData["window_link"], out windowLink);
            }
        }
    }
}
