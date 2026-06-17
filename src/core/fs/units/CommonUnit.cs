using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BusDriver.Core.fs.units {
    public class CommonUnit: Unit {


        public override void Init(Dictionary<string, Unit> unit) {
            //System.Diagnostics.Debug.WriteLine("未知类");
            throw new Exception("Unknown class:" + ClassName + "|" + UnitName);
        }
    }
}
