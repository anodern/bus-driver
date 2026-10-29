using System.Collections.Generic;

namespace BusDriver.Core.fs.units {
    /// <summary>
    /// SII <c>sound_engine_data</c> unit: one engine loop sample plus the legacy playback window
    /// (<c>min_frequency..max_frequency</c> pitch/rate and <c>min_rpm..max_rpm</c> rpm window).
    /// These are playback-configuration values, not measured acoustic parameters.
    /// </summary>
    public class SoundEngineData: SoundData {
        public override string ClassName => "sound_engine_data";

        [UnitValue("min_frequency")]
        public float MinFrequency { get; set; }

        [UnitValue("max_frequency")]
        public float MaxFrequency { get; set; }

        [UnitValue("min_rpm")]
        public float MinRpm { get; set; }

        [UnitValue("max_rpm")]
        public float MaxRpm { get; set; }

        public override void Init(Dictionary<string, Unit> unit) {
            base.Init(unit);
            if (rawData == null) {
                return;
            }
            if (rawData.HasKey("min_frequency")) {
                MinFrequency = rawData["min_frequency"].AsFloat;
            }
            if (rawData.HasKey("max_frequency")) {
                MaxFrequency = rawData["max_frequency"].AsFloat;
            }
            if (rawData.HasKey("min_rpm")) {
                MinRpm = rawData["min_rpm"].AsFloat;
            }
            if (rawData.HasKey("max_rpm")) {
                MaxRpm = rawData["max_rpm"].AsFloat;
            }
        }
    }
}
