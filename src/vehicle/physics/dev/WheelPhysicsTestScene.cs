using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Phase 1/2 dev harness: spawns a single 6x4 tractor on a test ground with a chase camera and
/// telemetry HUD. Drive with throttle/brake/steer/clutch and gear_up/gear_down inputs.
/// </summary>
public partial class WheelPhysicsTestScene : Node3D {
    [Export] public Vector3 SpawnPosition = new(0f, 0f, 0f);

    public override void _Ready() {
        VehicleTestWorld.BuildEnvironment(this);

        var tractor = new VehicleController {
            Name = "Tractor",
            Preset = VehiclePresetFactory.Tractor6x4(),
            ReadPlayerInput = true,
            Position = SpawnPosition,
        };
        AddChild(tractor);
        VehicleSpawnHelper.PlaceAtRest(tractor, SpawnPosition.Y);

        var cam = new ChaseCamera { Name = "ChaseCamera", Target = tractor, Current = true };
        AddChild(cam);

        var dash = new VehicleDashboardHud { Name = "Dashboard", Target = tractor };
        AddChild(dash);

        if (System.Environment.GetEnvironmentVariable("BUSDRIVER_DEBUG_HUD") == "1") {
            var hud = new VehicleDebugHud { Name = "Hud", Target = tractor };
            AddChild(hud);
        }
    }
}
