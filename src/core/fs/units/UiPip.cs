using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BusDriver.Core.fs.units {
    public class UiPip: Ui {
        public override string ClassName => "ui_pip";
        public string value;
        public string lookTemplate;

        public override void Init(Dictionary<string, Unit> unit) {
            base.Init(unit);
            value = rawData["value"];
            lookTemplate = rawData["look_template"];
        }
    }
}
