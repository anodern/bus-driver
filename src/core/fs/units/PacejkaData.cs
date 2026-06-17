using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BusDriver.Core.fs.units {
    public class PacejkaData: Unit {
        public override string ClassName => "pacejka_data";

        [UnitValue("a")]
        public float[] a;

        public override void Init(Dictionary<string, Unit> unit) {
            int count = rawData["a"].Count;
            a = new float[count];
            for (int i = 0; i < count; i++) {
                a[i] = rawData["a"][i].AsFloat;
            }
        }
    }
}
