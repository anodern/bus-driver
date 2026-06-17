using System.Collections.Generic;

namespace BusDriver.Core.fs.units {
    public class WheelData: Unit {
        public override string ClassName => "wheel_data";

        [UnitValue("pacejka_longitudinal")]
        public PacejkaData PacejkaLongitudinal { get; set; }

        [UnitValue("pacejka_lateral")]
        public PacejkaData PacejkaLateral { get; set; }

        [UnitValue("game_points")]
        public float GamePoints { get; set; }

        [UnitValue("price")]
        public float Price { get; set; }

        public override void Init(Dictionary<string, Unit> unit) {

        }
    }
}
