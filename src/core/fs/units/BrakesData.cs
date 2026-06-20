using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BusDriver.Core.fs.units {
    public class BrakesData: Unit {
        public override string ClassName => "brakes_data";

        [UnitValue("torque")]
        public float torque;

        [UnitValue("balance")]
        public float balance;

        [UnitValue("game_points")]
        public float gamePoints;

        [UnitValue("price")]
        public float price;

        public override void Init(Dictionary<string, Unit> unit) {
            if (rawData == null) {
                return;
            }
            if (rawData.HasKey("torque")) {
                torque = rawData["torque"].AsFloat;
            }
            if (rawData.HasKey("balance")) {
                balance = rawData["balance"].AsFloat;
            }
            if (rawData.HasKey("game_points")) {
                gamePoints = rawData["game_points"].AsFloat;
            }
            if (rawData.HasKey("price")) {
                price = rawData["price"].AsFloat;
            }
        }
    }
}
