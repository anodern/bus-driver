using System;
using BusDriver.Core.Vehicle.Transmission;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Dev harness: dynamically loads a bus from SII (PMG body + PMC collider + physics preset).
///
/// <para>Headless checks: set <c>BUSDRIVER_VEHICLE_SII=vehicle/driveable/xmq6127amt.sii</c> to load a
/// variant and <c>BUSDRIVER_LOAD_TEST_SELFTEST=1</c> to run a scripted pull-away (select D, press the
/// clutch for the manual variants, apply throttle, release the clutch), assert that a physical
/// transmission model was assembled, the vehicle actually moves and the HUD snapshot is published,
/// then exit with 0/1.</para>
/// </summary>
public partial class VehicleLoadTestScene : Node3D {
    [Export] public string SiiPath = "/vehicle/driveable/XMQ61271.sii";
    [Export] public Vector3 SpawnPosition = new(0f, 0f, 0f);
    [Export] public Vector3 CockpitLocalPosition = new(0.7f, 1.5f, 2.0f);
    [Export] public Vector3 CockpitLocalRotationDegrees = Vector3.Zero;

    private VehicleController _vehicle = null!;
    private ScriptedInputSource? _scripted;
    private bool _selftest;
    private int _frames;

    public override void _Ready() {
        string? overridePath = System.Environment.GetEnvironmentVariable("BUSDRIVER_VEHICLE_SII");
        if (!string.IsNullOrWhiteSpace(overridePath)) {
            SiiPath = overridePath.Trim();
        }
        _selftest = System.Environment.GetEnvironmentVariable("BUSDRIVER_LOAD_TEST_SELFTEST") == "1";

        VehicleTestWorld.BuildEnvironment(this);

        _vehicle = VehicleLoader.LoadFromSii(
            SiiPath,
            this,
            groundY: SpawnPosition.Y,
            readPlayerInput: !_selftest);
        _vehicle.Position = new Vector3(SpawnPosition.X, _vehicle.Position.Y, SpawnPosition.Z);
        if (_selftest) {
            _scripted = new ScriptedInputSource { AnalogSteering = true };
            _vehicle.InputSource = _scripted;
            _vehicle.ReadPlayerInput = true;
            _scripted.QueueShift(1); // N -> D (the MT variant still needs the clutch to engage).
        }

        var cam = new VehicleMultiViewCamera {
            Name = "MultiViewCamera",
            Target = _vehicle,
            Profile = _vehicle.CameraProfile,
            CockpitLocalPosition = CockpitLocalPosition,
            CockpitLocalRotationDegrees = CockpitLocalRotationDegrees,
            Current = true,
        };
        AddChild(cam);

        var dash = new VehicleDashboardHud {
            Name = "Dashboard",
            Target = _vehicle,
        };
        AddChild(dash);

        if (VehicleDebugHud.ShouldAutoShow(_vehicle)) {
            var hud = new VehicleDebugHud {
                Name = "Hud",
                Target = _vehicle,
                Camera = cam,
            };
            AddChild(hud);
        }
    }

    public override void _PhysicsProcess(double delta) {
        if (!_selftest || _scripted == null) {
            return;
        }
        _frames++;

        // Scripted pull-away: hold the clutch down for everybody (AT/CVT/DCT ignore it), apply
        // throttle from frame 25, release the clutch from frame 45. By frame 180 the bus must move.
        _scripted.Clutch = _frames < 45 ? 1f : Mathf.Clamp(1f - (_frames - 45) / 25f, 0f, 1f);
        _scripted.Throttle = _frames >= 25 ? 0.5f : 0f;
        if (_frames >= 180) {
            FinishSelftest();
        }
    }

    private void FinishSelftest() {
        TransmissionStepResult? result = _vehicle.Powertrain?.TransmissionResult
                                         ?? _vehicle.Electric?.TransmissionResult
                                         ?? _vehicle.Hybrid?.TransmissionResult;
        TransmissionDefinition? definition = _vehicle.Powertrain?.TransmissionDefinition
                                             ?? _vehicle.Electric?.TransmissionDefinition
                                             ?? _vehicle.Hybrid?.TransmissionDefinition;
        bool hudPublished = TransmissionDisplay.TryGet(_vehicle, out TransmissionDisplayState display);
        bool finite = result != null
                      && float.IsFinite(result.EngineRpm)
                      && float.IsFinite(result.OutputTorqueNm)
                      && float.IsFinite(result.InputShaftRpm);
        float speed = _vehicle.ForwardSpeed;
        bool moved = speed > 0.5f;
        bool pass = result != null && definition != null && finite && hudPublished && moved;
        string label = hudPublished ? display.GearLabel() : "n/a";
        GD.Print($"[VehicleLoadTest] path={SiiPath} definition={definition?.Id ?? "none"} " +
                 $"kind={(definition != null ? TransmissionKindIds.ToId(definition.Kind) : "none")} " +
                 $"gear={result?.EngagedGear ?? -99} rpm={result?.EngineRpm ?? float.NaN:0} " +
                 $"speed={speed:0.000}m/s moved={moved} hud='{label}' finite={finite} " +
                 $"result={result != null} hudPublished={hudPublished}");
        GD.Print(pass ? "VehicleLoadTest PASS" : "VehicleLoadTest FAIL");
        GetTree().Quit(pass ? 0 : 1);
    }
}
