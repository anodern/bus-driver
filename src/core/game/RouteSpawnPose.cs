using BusDriver.Core;

namespace BusDriver.Core.Game;

/// <summary>
/// Where the bus is placed when the mission starts. The original route/timetable SII contains no
/// spawn/start/pose field: the only authored spatial data are the per-stop cameras and the ordered
/// stop list. The spawn used here is therefore derived from data: the first resolved stop's MBD node
/// position plus that node's direction (the authored stand facing), and <see cref="Evidence"/>
/// records why no "nearest stop" or "next stop direction" guess was used.
/// </summary>
public sealed class RouteSpawnPose {
    public Vec3 Position;
    /// <summary>Normalised direction of the spawn node (vehicle's authored facing).</summary>
    public Vec3 Forward;
    /// <summary>atan2(forward.x, forward.z) in degrees; 0° = +Z, 90° = +X (model forward is +Z).</summary>
    public float HeadingDegrees;
    public uint MbdNodeIndex;
    public string Evidence = "";
}
