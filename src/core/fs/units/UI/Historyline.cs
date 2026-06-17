using System.Collections.Generic;

namespace BusDriver.Core.fs.units.UI {
    public class Historyline: Ui {
        public override string ClassName => "ui::historyline";

        [UnitValue("p2p_pml")]
        public bool P2pPml { get; set; }

        [UnitValue("id")]
        public int Id { get; set; }

        [UnitValue("layer")]
        public int Layer { get; set; }

        [UnitValue("my_parent")]
        public string MyParent { get; set; }

        public override void Init(Dictionary<string, Unit> unit) {
            base.Init(unit);

        }
    }
}
