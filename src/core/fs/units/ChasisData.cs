using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BusDriver.Core.fs.units {
    public class ChasisData: Unit {
        public override string ClassName => "chasis_data";

        [UnitValue("cdrag")]
        public float cdrag;

        [UnitValue("ccr")]
        public float ccr;

        [UnitValue("frontal_area")]
        public float frontalArea;

        [UnitValue("cfm")]
        public float cfm;

        [UnitValue("erp")]
        public float erp;

        [UnitValue("uplift")]
        public float uplift;

        public override void Init(Dictionary<string, Unit> unit) {
            cdrag = rawData["cdrag"].AsFloat;
            ccr = rawData["ccr"].AsFloat;
            frontalArea = rawData["frontal_area"].AsFloat;
            cfm = rawData["cfm"].AsFloat;
            erp = rawData["erp"].AsFloat;
            uplift = rawData["uplift"].AsFloat;
        }

    }
}
