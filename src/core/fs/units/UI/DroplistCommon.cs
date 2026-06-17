using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BusDriver.Core.fs.units.UI {
    public class DroplistCommon: Ui {
        public override string ClassName => "ui::droplist_common";
        public int layer;
        public string lookTemplate;
        public Unit parent;
        public Unit myChindren;

        public override void Init(Dictionary<string, Unit> unit) {
            base.Init(unit);
            layer = rawData["layer"];
            lookTemplate = rawData["look_template"];

            if (rawData.HasKey("my_parent")) {
                unit.TryGetValue(rawData["my_parent"], out parent);
            }
        }
    }
}
