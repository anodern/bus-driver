using System.Collections.Generic;
using System.Xml.Linq;

namespace BusDriver.Core.fs.units.UI {
    public class TextCommon: Ui {
        public override string ClassName => "ui::text_common";
        public int id;
        public int layer;
        public string look_template;
        public Unit parent;
        public string value;

        public override void Init(Dictionary<string, Unit> unit) {
            base.Init(unit);
            id = rawData["id"].AsInt;
            layer = rawData["layer"].AsInt;
            look_template = rawData["look_template"];
            if (rawData.HasKey("my_parent")) {
                unit.TryGetValue(rawData["my_parent"], out parent);
            }
            value = rawData["value"];
        }
    }
}
