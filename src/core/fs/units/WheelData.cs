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
            if (rawData == null) {
                return;
            }
            PacejkaLongitudinal = ResolvePacejka("pacejka_longitudinal", unit);
            PacejkaLateral = ResolvePacejka("pacejka_lateral", unit);
            if (rawData.HasKey("game_points")) {
                GamePoints = rawData["game_points"].AsFloat;
            }
            if (rawData.HasKey("price")) {
                Price = rawData["price"].AsFloat;
            }
        }

        private PacejkaData ResolvePacejka(string key, Dictionary<string, Unit> unit) {
            if (!rawData.HasKey(key)) {
                return null;
            }
            string name = rawData[key];
            if (string.IsNullOrWhiteSpace(name)) {
                return null;
            }
            name = name.Trim().Trim('"');
            return unit != null && unit.TryGetValue(name, out Unit u) ? u as PacejkaData : null;
        }
    }
}
