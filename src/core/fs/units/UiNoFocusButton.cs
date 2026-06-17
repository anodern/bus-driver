using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BusDriver.Core.fs.units {
    public class UiNoFocusButton: UI.Button {
        public override string ClassName => "ui_no_focus_button";
        public string value;
        public string lookTemplate;

        public override void Init(Dictionary<string, Unit> unit) {
            base.Init(unit);
            value = rawData["value"];
            lookTemplate = rawData["look_template"];
        }
    }
}
