using System.Collections.Generic;

namespace BusDriver.Core.fs.units.UI {
    public class Window: Ui {
        public override string ClassName => "ui::window";
        public Unit[] children;
        public string name;
        public Unit window_handler;

        public override void Init(Dictionary<string, Unit> unit) {
            base.Init(unit);
            children = GetMyChildren(unit);
            name = rawData["name"];
            if (rawData.HasKey("window_handler")) {
                unit.TryGetValue(rawData["window_handler"], out window_handler);
            }
        }
    }
}
