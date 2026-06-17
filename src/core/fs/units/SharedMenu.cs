using System.Collections.Generic;

namespace BusDriver.Core.fs.units {
    public class SharedMenu: Unit {
        public override string ClassName => "shared_menu";
        public Unit windowLink;

        public override void Init(Dictionary<string, Unit> unit) {
            if (rawData.HasKey("window_link")) {
                unit.TryGetValue(rawData["window_link"], out windowLink);
            }
        }
    }
}
