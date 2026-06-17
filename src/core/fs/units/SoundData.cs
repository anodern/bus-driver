using System.Collections.Generic;

namespace BusDriver.Core.fs.units {
    public class SoundData: Unit {
        public override string ClassName => "sound_data";

        [UnitValue("name")]
        public string Name { get; set; }

        [UnitValue("looped")]
        public bool Looped { get; set; } = false;

        [UnitValue("is_2d")]
        public bool Is2d { get; set; } = false;

        public override void Init(Dictionary<string, Unit> unit) {

        }
    }
}
