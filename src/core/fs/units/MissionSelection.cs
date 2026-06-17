using System.Collections.Generic;

namespace BusDriver.Core.fs.units {
    public class MissionSelection: Unit {
        public override string ClassName => "mission_selection";
        public Unit windowLink;

        public override void Init(Dictionary<string, Unit> unit) {
            if (rawData.HasKey("window_link")) {
                unit.TryGetValue(rawData["window_link"], out windowLink);
            }
        }
    }
}
