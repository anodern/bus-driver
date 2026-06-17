using System.Collections.Generic;

namespace BusDriver.Core.fs.units.UI {
    public class Group: Ui {
        public override string ClassName => "ui::group";
        public bool fitting;
        public int id;
        public int layer;
        public Unit[] children;
        public Unit parent;
        public string name;

        public override void Init(Dictionary<string, Unit> unit) {
            base.Init(unit);
            fitting = rawData["fitting"].AsBool;
            id = rawData["id"].AsInt;
            layer = rawData["layer"].AsInt;
            children=GetMyChildren(unit);
            if (rawData.HasKey("my_parent")) {
                unit.TryGetValue(rawData["my_parent"], out parent);
            }
            name = rawData["name"];
        }
    }
}
