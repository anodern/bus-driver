using System.Collections.Generic;

namespace BusDriver.Core.fs.units {
    public class UiBlinkingButton: UI.Button {
        public override string ClassName => "ui_blinking_button";
        public string value;
        public string lookTemplate;

        public override void Init(Dictionary<string, Unit> unit) {
            base.Init(unit);
            value = rawData["value"];
            lookTemplate = rawData["look_template"];
        }
    }
}
