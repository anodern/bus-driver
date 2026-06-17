using System.Collections.Generic;

namespace BusDriver.Core.fs.units.UI {
    public class Text: Ui {
        public override string ClassName => "ui::text";
        public int layer;
        public Unit parent;
        public string name;
        public string text;

        public override void Init(Dictionary<string, Unit> unit) {
            base.Init(unit);
            layer = rawData["layer"].AsInt;
            if (rawData.HasKey("my_parent")) {
                unit.TryGetValue(rawData["my_parent"], out parent);
            }
            name = rawData["name"];
            text = rawData["text"];
        }
    }
}
