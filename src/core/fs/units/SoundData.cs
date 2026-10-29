using System.Collections.Generic;
using BusDriver.Core;

namespace BusDriver.Core.fs.units {
    /// <summary>
    /// Base SII <c>sound_data</c> unit. The original game stores game-relative OGG paths here
    /// (<c>name</c>, usually with a leading slash), plus playback flags. Units are filled by
    /// <see cref="Init"/>; the engine does not auto-bind <c>[UnitValue]</c> attributes.
    /// </summary>
    public class SoundData: Unit {
        public override string ClassName => "sound_data";

        [UnitValue("name")]
        public string Name { get; set; }

        [UnitValue("looped")]
        public bool Looped { get; set; } = false;

        [UnitValue("is_2d")]
        public bool Is2d { get; set; } = false;

        public override void Init(Dictionary<string, Unit> unit) {
            if (rawData == null) {
                return;
            }
            if (rawData.HasKey("name")) {
                // Normalize to the VFS convention: no leading slash, forward slashes, no quotes.
                Name = GamePaths.NormalizeRelativePath(rawData["name"]);
            }
            if (rawData.HasKey("looped")) {
                Looped = rawData["looped"].AsBool;
            }
            if (rawData.HasKey("is_2d")) {
                Is2d = rawData["is_2d"].AsBool;
            }
        }
    }
}
