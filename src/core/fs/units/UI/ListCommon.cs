using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BusDriver.Core.fs.units.UI {
    public class ListCommon: Ui {
        public override string ClassName => "ui::list_common";
        public int layer;
        public string lookTemplate;
        public Unit parent;
        public Unit myChindren;

        public override void Init(Dictionary<string, Unit> unit) {
            base.Init(unit);
            layer = rawData["layer"].AsInt;
            lookTemplate = rawData["look_template"];

            if (rawData.HasKey("my_parent")) {
                unit.TryGetValue(rawData["my_parent"], out parent);
            }
        }
    }
}
