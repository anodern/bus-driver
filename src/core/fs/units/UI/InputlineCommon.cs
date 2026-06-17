using System.Collections.Generic;

namespace BusDriver.Core.fs.units.UI {
    public class InputlineCommon: Ui {
        public override string ClassName => "ui::inputline_common";

        [UnitValue("id")]
        public int Id { get; set; }

        [UnitValue("layer")]
        public int Layer { get; set; }

        [UnitValue("my_parent")]
        public string MyParent { get; set; }

        [UnitValue("name")]
        public string Name { get; set; }

        [UnitValue("look_template")]
        public string LookTemplate { get; set; }

        public override void Init(Dictionary<string, Unit> unit) {
            base.Init(unit);

        }

    }
}
