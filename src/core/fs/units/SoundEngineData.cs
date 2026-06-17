using System.Collections.Generic;

namespace BusDriver.Core.fs.units {
    public class SoundEngineData: SoundData {
        public override string ClassName => "sound_engine_data";

        [UnitValue("min_frequency")]
        public float MinFrequency { get; set; }

        [UnitValue("maxFrequency")]
        public float MaxFrequency { get; set; }

        [UnitValue("min_rpm")]
        public float MinRpm { get; set; }

        [UnitValue("max_rpm")]
        public float MaxRpm { get; set; }

        public override void Init(Dictionary<string, Unit> unit) {

        }
    }
}
