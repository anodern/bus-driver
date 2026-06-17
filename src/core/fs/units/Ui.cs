using System;
using System.Collections.Generic;

namespace BusDriver.Core.fs.units {
    public abstract class Ui: Unit {

        [UnitValue("coords_b")]
        public int coordsB { get; set; }

        [UnitValue("coords_l")]
        public int coordsL { get; set; }

        [UnitValue("coords_r")]
        public int coordsR { get; set; }

        [UnitValue("coords_t")]
        public int coordsT { get; set; }

        public int coords_b;
        public int coords_l;
        public int coords_r;
        public int coords_t;
        public override void Init(Dictionary<string, Unit> unit) {
            if (rawData.HasKey("coords_b")) {
                coords_b = Util.HexToInt(rawData["coords_b"]);
            }
            if (rawData.HasKey("coords_l")) {
                coords_l = Util.HexToInt(rawData["coords_l"]);
            }
            if (rawData.HasKey("coords_r")) {
                coords_r = Util.HexToInt(rawData["coords_r"]);
            }
            if (rawData.HasKey("coords_t")) {
                coords_t = Util.HexToInt(rawData["coords_t"]);
            }
        }

        protected Unit[] GetMyChildren(Dictionary<string, Unit> unit) {
            List<Unit> myChildren = new List<Unit>();
            int i = 0;
            while (rawData.HasKey("my_children["+i+"]")) {
                string temp = rawData["my_children["+i+"]"];
                if (unit.TryGetValue(temp, out Unit aa)) {
                    myChildren.Add(aa);
                } else {
                    //System.Diagnostics.Debug.WriteLine("缺失unit");
                    throw new Exception("Missing unit");
                }
                i++;
            }
            return myChildren.ToArray();
        }
    }
}
