using System;
using System.Threading.Tasks;
using BusDriver.Core.Vehicle.Powertrain;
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
///
/// <para>Stall-at-rest regression: <c>BUSDRIVER_LOAD_TEST_SELFTEST=stall</c> (with an MT SII such as
/// <c>vehicle/driveable/xmq6127mt.sii</c>) holds the brake, selects first and releases the clutch so the
/// engine stalls, then releases everything and checks for 4 s that the dead engine stays put: no tacho
/// jitter, no ASR chattering, no wheel twitch, no torque pump from the speed-bound driveline.</para>
///
/// <para>Visual checks (no <c>--headless</c>): set <c>BUSDRIVER_LOAD_TEST_CAPTURE=&lt;png&gt;</c> (plus
/// optional <c>BUSDRIVER_LOAD_TEST_CAPTURE_FRAMES</c>, default 150) to save a screenshot of the scene
/// with the dashboard; unless the self-test is also running, a scripted pedal hold (clutch 0.65,
/// brake 0.25, throttle 0.55) is applied so the dashboard's clutch/brake/throttle input bars are
/// visible, then the scene quits.</para>
/// </summary>
public partial class VehicleLoadTestScene : Node3D {
    [Export] public string SiiPath = "/vehicle/driveable/XMQ61271.sii";
    [Export] public Vector3 SpawnPosition = new(0f, 0f, 0f);
    [Export] public Vector3 CockpitLocalPosition = new(0.7f, 1.5f, 2.0f);
    [Export] public Vector3 CockpitLocalRotationDegrees = Vector3.Zero;

    private VehicleController _vehicle = null!;
    private ScriptedInputSource? _scripted;
    private bool _selftest;
    private bool _stallSelftest;
    private bool _pedalHold;
    private string? _capturePath;
    private int _captureFrames = 150;
    private int _frames;

    // Stall-at-rest regression state (BUSDRIVER_LOAD_TEST_SELFTEST=stall).
    private int _stallPhase;
    private int _stallSettleFrames;
    private float _stallRpmMin = float.MaxValue;
    private float _stallRpmMax = float.MinValue;
    private float _stallSpeedMax;
    private float _stallWheelOmegaMax;
    private float _stallOutputTorqueMax;
    private int _stallAsrTransitions;
    private int _stallAsrActiveFrames;
    private bool _stallLastAsr;

    public override void _Ready() {
        string? overridePath = System.Environment.GetEnvironmentVariable("BUSDRIVER_VEHICLE_SII");
        if (!string.IsNullOrWhiteSpace(overridePath)) {
            SiiPath = overridePath.Trim();
        }
        string selftestMode = System.Environment.GetEnvironmentVariable("BUSDRIVER_LOAD_TEST_SELFTEST") ?? "";
        _selftest = selftestMode == "1";
        _stallSelftest = selftestMode == "stall";
        bool scriptedRun = _selftest || _stallSelftest;

        string? capturePath = System.Environment.GetEnvironmentVariable("BUSDRIVER_LOAD_TEST_CAPTURE");
        if (!string.IsNullOrWhiteSpace(capturePath)) {
            _capturePath = capturePath.Trim();
            _captureFrames = ParseEnvInt("BUSDRIVER_LOAD_TEST_CAPTURE_FRAMES", 150);
        }

        VehicleTestWorld.BuildEnvironment(this);

        _vehicle = VehicleLoader.LoadFromSii(
            SiiPath,
            this,
            groundY: SpawnPosition.Y,
            readPlayerInput: !scriptedRun);
        _vehicle.Position = new Vector3(SpawnPosition.X, _vehicle.Position.Y, SpawnPosition.Z);
        if (scriptedRun) {
            _scripted = new ScriptedInputSource { AnalogSteering = true };
            _vehicle.InputSource = _scripted;
            _vehicle.ReadPlayerInput = true;
            _scripted.QueueShift(1); // N -> D (the MT variant still needs the clutch to engage).
        } else if (_capturePath != null) {
            // Keep a scripted pedal hold so a captured dashboard shows all three input bars filled.
            _scripted = new ScriptedInputSource { AnalogSteering = true };
            _vehicle.InputSource = _scripted;
            _vehicle.ReadPlayerInput = true;
            _scripted.QueueShift(1);
            _pedalHold = true;
            GD.Print($"[VehicleLoadTest] capture pedal hold: clutch=0.65 brake=0.25 throttle=0.55 -> {_capturePath}");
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

        if (_capturePath != null) {
            if (DisplayServer.GetName() == "headless") {
                GD.Print("[VehicleLoadTest] capture skipped: headless rendering is unavailable "
                         + "(run without --headless to capture)");
                // Without this the headless scene would idle forever: capture is the only quit path.
                if (!_selftest && !_stallSelftest) {
                    GetTree().Quit(0);
                }
            } else {
                _ = CaptureAsync(_capturePath);
            }
        }
    }

    public override void _PhysicsProcess(double delta) {
        if (_stallSelftest) {
            RunStallSelftest();
            return;
        }
        if (_pedalHold && _scripted != null) {
            _frames++;
            _scripted.Clutch = 0.65f;
            _scripted.Brake = 0.25f;
            _scripted.Throttle = 0.55f;
            return;
        }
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

    /// <summary>
    /// Waits for <c>BUSDRIVER_LOAD_TEST_CAPTURE_FRAMES</c> rendered frames, saves the viewport and quits
    /// (0 on a successful save). Mirrors the capture hooks of the other development scenes.
    /// </summary>
    private async Task CaptureAsync(string capturePath) {
        for (int i = 0; i < _captureFrames; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        Image image = GetViewport().GetTexture().GetImage();
        Error error = image.SavePng(capturePath);
        GD.Print($"LOAD_CAPTURE path={capturePath} error={error} frames={_captureFrames} "
                 + $"speed={_vehicle.SpeedKmh:0.0}km/h throttle={_vehicle.Input.Throttle:0.00} "
                 + $"brake={_vehicle.Input.Brake:0.00} clutch={_vehicle.Input.Clutch:0.00}");
        GetTree().Quit(error == Error.Ok ? 0 : 1);
    }

    private static int ParseEnvInt(string name, int fallback) {
        string? value = System.Environment.GetEnvironmentVariable(name);
        return int.TryParse(value, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out int parsed) ? parsed : fallback;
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

    /// <summary>
    /// Reproduces the reported stall-at-rest bug: brake held, first gear selected, clutch released so
    /// the engine stalls, then every input released and the vehicle sampled at a standstill. A
    /// speed-bound driveline that pumps torque (or an ASR without a standstill guard) shows up as tacho
    /// jitter, ASR chatter and twitching wheels here.
    /// </summary>
    private void RunStallSelftest() {
        if (_scripted == null) {
            return;
        }
        _frames++;
        switch (_stallPhase) {
            case 0:
                _scripted.Clutch = 1f;
                _scripted.Brake = 1f;
                _scripted.Throttle = 0f;
                if (_frames == 3) {
                    _scripted.QueueShift(1);
                }
                if (_frames > 90) {
                    _stallPhase = 1;
                }
                return;
            case 1:
                _scripted.Brake = 1f;
                _scripted.Throttle = 0f;
                _scripted.Clutch = Mathf.MoveToward(_scripted.Clutch, 0f, 0.02f);
                if (_vehicle.Powertrain?.EngineState == EngineRunState.Stalled) {
                    _stallPhase = 2;
                    _stallSettleFrames = 0;
                    return;
                }
                if (_frames > 900) {
                    FinishStallSelftest("engine never stalled against the held brake");
                }
                return;
            case 2:
                _scripted.Brake = 0f;
                _scripted.Throttle = 0f;
                _scripted.Clutch = 0f;
                SampleStallAtRest();
                _stallSettleFrames++;
                if (_stallSettleFrames >= 240) {
                    FinishStallSelftest(null);
                }
                return;
        }
    }

    private void SampleStallAtRest() {
        TransmissionStepResult? result = _vehicle.Powertrain?.TransmissionResult;
        float rpm = result?.EngineRpm ?? 0f;
        _stallRpmMin = Mathf.Min(_stallRpmMin, rpm);
        _stallRpmMax = Mathf.Max(_stallRpmMax, rpm);
        _stallSpeedMax = Mathf.Max(_stallSpeedMax, Mathf.Abs(_vehicle.ForwardSpeed));
        _stallOutputTorqueMax = Mathf.Max(_stallOutputTorqueMax, Mathf.Abs(result?.OutputTorqueNm ?? 0f));
        foreach (VehicleAxle axle in _vehicle.Axles) {
            _stallWheelOmegaMax = Mathf.Max(_stallWheelOmegaMax, Mathf.Abs(axle.Left.AngularVelocity));
            _stallWheelOmegaMax = Mathf.Max(_stallWheelOmegaMax, Mathf.Abs(axle.Right.AngularVelocity));
        }

        bool asrActive = _vehicle.Aids.TractionControlActive;
        if (asrActive) {
            _stallAsrActiveFrames++;
        }
        if (asrActive != _stallLastAsr) {
            _stallAsrTransitions++;
            _stallLastAsr = asrActive;
        }
    }

    private void FinishStallSelftest(string? blockedReason) {
        TransmissionStepResult? result = _vehicle.Powertrain?.TransmissionResult;
        EngineRunState state = _vehicle.Powertrain?.EngineState ?? EngineRunState.Off;
        float speed = _vehicle.ForwardSpeed;
        float endRpm = result?.EngineRpm ?? 0f;
        bool finite = result != null
                      && float.IsFinite(endRpm)
                      && float.IsFinite(result.OutputTorqueNm);
        // Real diesel behaviour: the engine stays dead at rest, so the tacho sits at zero, the ASR
        // never fires (no drive request, no spin) and the wheels do not twitch.
        bool pass = blockedReason == null
                    && finite
                    && state == EngineRunState.Stalled
                    && Mathf.Abs(speed) <= 0.05f
                    && _stallSpeedMax <= 0.10f
                    && _stallRpmMax <= 40f
                    && Mathf.Abs(endRpm) <= 5f
                    && _stallWheelOmegaMax <= 1.5f
                    && _stallAsrActiveFrames == 0
                    && _stallAsrTransitions == 0;
        GD.Print($"[VehicleLoadTest] stall path={SiiPath} blocked={blockedReason ?? "none"} state={state} "
                 + $"samples={_stallSettleFrames} rpm_end={endRpm:0.0} rpm_min={_stallRpmMin:0.0} "
                 + $"rpm_max={_stallRpmMax:0.0} speed_end={speed:0.000} speed_max={_stallSpeedMax:0.000} "
                 + $"wheel_omega_max={_stallWheelOmegaMax:0.000} "
                 + $"output_torque_max={_stallOutputTorqueMax:0}Nm "
                 + $"asr_frames={_stallAsrActiveFrames} asr_transitions={_stallAsrTransitions} finite={finite}");
        GD.Print(pass ? "VehicleLoadTest stall PASS" : "VehicleLoadTest stall FAIL");
        GetTree().Quit(pass ? 0 : 1);
    }
}
