using System.Collections.Generic;

namespace BusDriver.Core.fs.units.UI {
    public class ButtonCommon: Ui {
        public override string ClassName => "ui::button_common";
        public int id;
        public int layer;
        public Unit parent;
        public string name;

        public override void Init(Dictionary<string, Unit> unit) {
            base.Init(unit);
            id = rawData["id"].AsInt;
            layer = rawData["layer"].AsInt;
            if (rawData.HasKey("my_parent")) {
                unit.TryGetValue(rawData["my_parent"], out parent);
            }
            name = rawData["name"];
        }
    }
}
