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

        }
    }
}
