using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BusDriver.Core.fs.units {
    public class EngineData: Unit {
        public override string ClassName => "engine_data";

        [UnitValue("torque")]
        public float torque;

        [UnitValue("front_wheel_engine")]
        public bool frontWheelEngine;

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
            if (rawData.HasKey("front_wheel_engine")) {
                frontWheelEngine = rawData["front_wheel_engine"].AsBool;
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
