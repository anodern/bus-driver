using System.Collections.Generic;

namespace BusDriver.Core.fs.units.UI {
    public class Consolehdl: Ui {
        public override string ClassName => "ui::consolehdl";

        [UnitValue("window_link")]
        public string WindowLink { get; set; }

        public override void Init(Dictionary<string, Unit> unit) {
            base.Init(unit);

        }
    }
}
