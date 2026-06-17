using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BusDriver.Core.fs.units {
    [UnitValue("city_data")]
    public class CityData: Unit {
        public override string ClassName => "city_data";

        [UnitValue("city_name")]
        public string cityName;

        [UnitValue("shadow_map")]
        public string shadowMap;

        public override void Init(Dictionary<string, Unit> unit) {
            //throw new NotImplementedException();
        }
    }
}
