using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Dev harness: dynamically loads a bus from SII (PMG body + PMC collider + physics preset).
/// </summary>
public partial class VehicleLoadTestScene : Node3D {
    [Export] public string SiiPath = "/vehicle/driveable/XMQ61271.sii";
    [Export] public Vector3 SpawnPosition = new(0f, 0f, 0f);
    [Export] public Vector3 CockpitLocalPosition = new(0.7f, 1.5f, 2.0f);
    [Export] public Vector3 CockpitLocalRotationDegrees = Vector3.Zero;

    public override void _Ready() {
        VehicleTestWorld.BuildEnvironment(this);

        VehicleController vehicle = VehicleLoader.LoadFromSii(
            SiiPath,
            this,
            groundY: SpawnPosition.Y,
            readPlayerInput: true);
        vehicle.Position = new Vector3(SpawnPosition.X, vehicle.Position.Y, SpawnPosition.Z);

        var cam = new VehicleMultiViewCamera {
            Name = "MultiViewCamera",
            Target = vehicle,
            Profile = vehicle.CameraProfile,
            CockpitLocalPosition = CockpitLocalPosition,
            CockpitLocalRotationDegrees = CockpitLocalRotationDegrees,
            Current = true,
        };
        AddChild(cam);

        var dash = new VehicleDashboardHud {
            Name = "Dashboard",
            Target = vehicle,
        };
        AddChild(dash);

        if (System.Environment.GetEnvironmentVariable("BUSDRIVER_DEBUG_HUD") == "1") {
            var hud = new VehicleDebugHud {
                Name = "Hud",
                Target = vehicle,
                Camera = cam,
            };
            AddChild(hud);
        }
    }
}
