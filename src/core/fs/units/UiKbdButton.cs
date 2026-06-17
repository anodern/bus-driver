using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BusDriver.Core.fs.units {
    public class UiKbdButton: UI.Button {
        public override string ClassName => "ui_kbd_button";
        public string value;
        public string lookTemplate;

        public override void Init(Dictionary<string, Unit> unit) {
            base.Init(unit);
            value = rawData["value"];
            lookTemplate = rawData["look_template"];
        }

    }
}

/*
ui_kbd_button : _nameless.1CCE.1130 {
 value: "@@ui_yes@@"
 value2: ""
 look_template: btn.1
 n_pml: ""
 s_pml: ""
 s2_pml: ""
 d_pml: ""
 p_pml: ""
 button_type: normal
 name: ""
 coords_l: 230
 coords_r: 512
 coords_t: 632
 coords_b: 568
 area_l: &ff7d87d7
 area_r: &ff7d87d7
 area_t: &ff7d87d7
 area_b: &ff7d87d7
 id: 310
 layer: 7
 tab: -1
 p2p_pml: false
 tooltip: ""
 pointer: -1
 my_parent: _nameless.1CCE.1030
}
*/