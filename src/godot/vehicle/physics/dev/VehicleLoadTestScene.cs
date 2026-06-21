using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Dev harness: dynamically loads a bus from SII (PMG body + PMC collider + physics preset).
/// </summary>
public partial class VehicleLoadTestScene : Node3D {
    [Export] public string SiiPath = "/vehicle/driveable/XMQ61271.sii";
    [Export] public Vector3 SpawnPosition = new(0f, 0f, 0f);

    public override void _Ready() {
        VehicleTestWorld.BuildEnvironment(this);

        VehicleController vehicle = VehicleLoader.LoadFromSii(
            SiiPath,
            this,
            groundY: SpawnPosition.Y,
            readPlayerInput: true);
        vehicle.Position = new Vector3(SpawnPosition.X, vehicle.Position.Y, SpawnPosition.Z);

        var cam = new ChaseCamera { Name = "ChaseCamera", Target = vehicle, Current = true };
        AddChild(cam);

        var hud = new VehicleDebugHud { Name = "Hud", Target = vehicle };
        AddChild(hud);
    }
}
