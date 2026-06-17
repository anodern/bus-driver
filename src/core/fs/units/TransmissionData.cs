using System.Collections.Generic;

namespace BusDriver.Core.fs.units {
    public class TransmissionData: Unit {
        public override string ClassName => "transmission_data";

        [UnitValue("differential_ratio")]
        public float DifferentialRatio { get; set; }

        [UnitValue("rpm_limit")]
        public float RpmLimit { get; set; }

        [UnitValue("ratios")]
        public float[] Ratios { get; set; }

        [UnitValue("game_points")]
        public float GamePoints { get; set; }

        [UnitValue("price")]
        public float Price { get; set; }

        public override void Init(Dictionary<string, Unit> unit) {

            DifferentialRatio = rawData["differential_ratio"].AsFloat;
            RpmLimit = rawData["rpm_limit"].AsFloat;

            int ratioCount = rawData["ratios"].Count;
            Ratios = new float[ratioCount];
            for (int i = 0; i < ratioCount; i++) {
                Ratios[i] = rawData["ratios"][i].AsFloat;
            }

            GamePoints = rawData["game_points"].AsFloat;
            Price = rawData["price"].AsFloat;

        }
    }
}
