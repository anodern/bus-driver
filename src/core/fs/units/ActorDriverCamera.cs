using System.Collections.Generic;
using BusDriver.Core.fs;

namespace BusDriver.Core.fs.units;

public class ActorDriverCamera : Unit {
    public override string ClassName => "actor_driver_camera";

    public string driverPos;
    public SiiPlacement? Placement;

    public override void Init(Dictionary<string, Unit> unit) {
        if (rawData == null || (!rawData.HasKey("driver_pos") && !rawData.HasKey("driverPos"))) {
            return;
        }

        driverPos = rawData.HasKey("driver_pos") ? rawData["driver_pos"] : rawData["driverPos"];
        if (SiiPlacementParser.TryParse(driverPos, out SiiPlacement placement)) {
            Placement = placement;
        }
    }
}
