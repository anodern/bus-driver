using Godot;

namespace BusDriver.World;

/// <summary>Trigger volume for bus stop detection (Phase 3 gameplay).</summary>
public partial class BusStopZone : Area3D {
    [Export] public int StopNum;
    [Export] public uint StopId;

    public override void _Ready() {
        CollisionLayer = WorldPhysicsLayers.Trigger;
        CollisionMask = WorldPhysicsLayers.Vehicle;
        Monitorable = true;
        Monitoring = true;
    }
}
