using System.Collections.Generic;

namespace BusDriver.Core.fs.units {
    public class BugReport: Unit {
        public override string ClassName => "bug_report_hdl";
        public Unit windowLink;

        public override void Init(Dictionary<string, Unit> unit) {
            if (rawData.HasKey("window_link")) {
                unit.TryGetValue(rawData["window_link"], out windowLink);
            }
        }
    }
}
