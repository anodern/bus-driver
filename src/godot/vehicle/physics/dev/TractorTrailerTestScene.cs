using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Phase 3 dev harness: a 6x4 tractor coupled to a tri-axle semi-trailer via a fifth-wheel hitch.
/// The trailer is positioned so its kingpin aligns with the tractor's coupling and is auto-attached.
/// Press the trailer attach/detach input (rapid_action) to uncouple / recouple.
/// </summary>
public partial class TractorTrailerTestScene : Node3D {
    [Export] public Vector3 SpawnPosition = new(0f, 0f, 0f);

    public override void _Ready() {
        VehicleTestWorld.BuildEnvironment(this);

        VehiclePreset tractorPreset = VehiclePresetFactory.Tractor6x4();
        var tractor = new VehicleController {
            Name = "Tractor",
            Preset = tractorPreset,
            ReadPlayerInput = true,
            Position = SpawnPosition,
        };
        AddChild(tractor);
        VehicleSpawnHelper.PlaceAtRest(tractor, SpawnPosition.Y);

        VehiclePreset trailerPreset = VehiclePresetFactory.SemiTrailer();
        var trailer = new VehicleController {
            Name = "Trailer",
            Preset = trailerPreset,
            ReadPlayerInput = false,
            Position = SpawnPosition + new Vector3(0f, 0f, -8.0f),
        };
        AddChild(trailer);
        VehicleSpawnHelper.PlaceAtRest(trailer, SpawnPosition.Y);

        var trailerModule = new TrailerModule { Name = "TrailerModule", KingpinOffset = new Vector3(0f, 1.05f, 5.5f) };
        trailer.AddChild(trailerModule);

        var hitch = new TrailerHitchModule {
            Name = "TrailerHitch",
            AttachmentOffset = new Vector3(0f, 1.05f, -2.5f),
            AttachOnReady = true,
        };
        tractor.AddChild(hitch);
        hitch.CoupleTo(trailerModule);

        var cam = new ChaseCamera { Name = "ChaseCamera", Target = tractor, Offset = new Vector3(0f, 8f, -18f), Current = true };
        AddChild(cam);

        var hud = new VehicleDebugHud { Name = "Hud", Target = tractor };
        AddChild(hud);
    }
}
