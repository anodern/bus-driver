using System.Collections.Generic;

namespace BusDriver.Core.fs.units;

/// <summary>Reserved SII unit for future cockpit camera definitions (not wired yet).</summary>
public class ActorCockpitCamera : Unit {
    public override string ClassName => "actor_cockpit_camera";

    public string cockpitPos;

    public override void Init(Dictionary<string, Unit> unit) {
        if (rawData != null && rawData.HasKey("cockpit_pos")) {
            cockpitPos = rawData["cockpit_pos"];
        }
    }
}
