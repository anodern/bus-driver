using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BusDriver.Core.fs.units.UI {
    public class Tooltip: Ui {
        public override string ClassName => "ui::tooltip";

        [UnitValue("id")]
        public int Id { get; set; }

        [UnitValue("layer")]
        public int Layer { get; set; }

        [UnitValue("my_parent")]
        public string MyParent { get; set; }

        public override void Init(Dictionary<string, Unit> unit) {
            base.Init(unit);

        }
    }
}
