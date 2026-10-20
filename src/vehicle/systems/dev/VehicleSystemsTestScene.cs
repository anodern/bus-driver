using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BusDriver.World;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Headless functional regression harness for the vehicle feature layer (task B / B2):
/// service doors, wipers, exterior lighting / indicators, brake lamps and the dashboard snapshot.
///
/// <para>It builds a 400×400 flat pad, spawns the code-built <see cref="VehiclePresetFactory.CityBus2Axle"/>
/// bus (so the test needs no <c>base/</c> game data) and drives it through the public scripted input
/// contract (<see cref="ScriptedInputSource"/> + <see cref="VehicleCommandState"/> edges). Every
/// assertion prints one <c>[S#] ... PASS/FAIL (actual values)</c> line; the suite prints
/// <c>VehicleSystemsTest PASS</c> and exits 0 only when all checks pass, otherwise
/// <c>VehicleSystemsTest FAIL</c> + exit 1.</para>
///
/// <para>Run with (the <c>--fixed-fps 60</c> flag makes the run fast and deterministic):</para>
/// <code>
/// D:\Application\Godot_v4.6.3-stable_mono_win64\Godot_v4.6.3-stable_mono_win64_console.exe ^
///     --path . --headless --fixed-fps 60 scenes/dev/VehicleSystemsTest.tscn
/// </code>
///
/// <para>Test groups:</para>
/// <list type="bullet">
/// <item><b>S1</b> door interlock: denied while moving, opens only when stopped + parking brake,
///   the controller's throttle cut really engages while the doors are not closed, and the bus drives
///   again once they are shut.</item>
/// <item><b>S2</b> wipers: Off → Intermittent → Slow → Fast → Off.</item>
/// <item><b>S3</b> lights: Off → Low → High → Off; left/right indicators replace each other; the
///   ~1.5 Hz blink square wave toggles; hazards toggle.</item>
/// <item><b>S4</b> brake lamps: on with the pedal, off when released.</item>
/// <item><b>S5</b> dashboard: <see cref="VehicleDashboardHud"/> builds and its
///   <see cref="VehicleDashboardHud.Data"/> snapshot matches live vehicle state.</item>
/// </list>
/// </summary>
public partial class VehicleSystemsTestScene : Node3D {
    /// <summary>Flat proving-ground size; the whole test stays well inside it.</summary>
    private const float GroundSize = 400f;

    /// <summary>Wall-clock watchdog in simulated seconds (safety net so a hung await cannot block CI).</summary>
    private const float SuiteTimeoutSeconds = 180f;

    private VehicleController _vehicle = null!;
    private ScriptedInputSource _input = null!;
    private VehicleDashboardHud? _hud;
    private float _dt = 1f / 60f;
    private float _watchdog;
    private bool _finished;
    private int _passed;
    private readonly List<string> _failures = new();

    // ---- lifecycle ---------------------------------------------------------------------------

    public override async void _Ready() {
        try {
            await RunAllAsync();
        } catch (Exception e) {
            RecordFailure("SUITE", "unhandled exception", e.ToString());
            GD.PrintErr($"VehicleSystemsTest: unhandled exception: {e}");
        }

        Finish();
    }

    public override void _Process(double delta) {
        if (_finished) {
            return;
        }

        _watchdog += (float)delta;
        if (_watchdog > SuiteTimeoutSeconds) {
            RecordFailure("SUITE", "watchdog timeout", $"{_watchdog:F1}s simulated");
            Finish();
        }
    }

    private async Task RunAllAsync() {
        _dt = 1f / Mathf.Max(Engine.PhysicsTicksPerSecond, 1);

        GD.Print("==================================================");
        GD.Print("VehicleSystemsTest: headless functional regression");
        BuildWorld();
        CreateVehicle();
        await Frames(MaxFrames(1f)); // settle on the pad for 60 physics frames

        VehiclePreset preset = _vehicle.Preset;
        GD.Print($"VehicleSystemsTest: preset=\"{preset.DisplayName}\" mass={preset.Mass:F0}kg "
                 + $"wheels={_vehicle.GetWheels().Count} physics=1/{Engine.PhysicsTicksPerSecond}s "
                 + $"ground={GroundSize:F0}m animations={( _vehicle.Animations == null ? "none" : "bound")}");
        GD.Print("==================================================");

        await RunS1DoorsAsync();
        await RunS2WipersAsync();
        await RunS3LightsAsync();
        await RunS4BrakeLightsAsync();
        await RunS5DashboardAsync();
    }

    // ---- world / vehicle ---------------------------------------------------------------------

    private void BuildWorld() {
        // Flat 400 m pad on physics layer 1 (Road), which is part of the wheels' ground mask.
        var ground = new StaticBody3D {
            Name = "Ground",
            CollisionLayer = WorldPhysicsLayers.Road,
            CollisionMask = 0,
        };
        AddChild(ground);
        ground.AddChild(new CollisionShape3D {
            Name = "GroundShape",
            Shape = new BoxShape3D { Size = new Vector3(GroundSize, 1f, GroundSize) },
            Position = new Vector3(0f, -0.5f, 0f),
        });
    }

    private void CreateVehicle() {
        _input = new ScriptedInputSource();
        _vehicle = new VehicleController {
            Name = "SystemsBus",
            Preset = VehiclePresetFactory.CityBus2Axle(),
            ReadPlayerInput = true,
            AutoBuild = true,
            InputSource = _input,
        };
        AddChild(_vehicle);

        _vehicle.GlobalTransform = new Transform3D(Basis.Identity, Vector3.Zero);
        _vehicle.LinearVelocity = Vector3.Zero;
        _vehicle.AngularVelocity = Vector3.Zero;
        _vehicle.Sleeping = false;
        VehicleSpawnHelper.PlaceAtRest(_vehicle, 0f);
    }

    // ---- S1: service doors ----------------------------------------------------------------

    private async Task RunS1DoorsAsync() {
        GD.Print("---- S1: service door interlock ----");

        // (a) The request must be rejected while the bus is rolling.
        _input.Handbrake = 0f;
        _input.Brake = 0f;
        _input.Steer = 0f;
        _input.Throttle = 1f;
        await WaitUntil(() => _vehicle.SpeedKmh > 3.6f, MaxFrames(10f));
        Check("S1", "bus is moving (>1 m/s) for the interlock test", _vehicle.SpeedKmh > 3.6f,
            $"speed={_vehicle.SpeedKmh:F1}km/h");

        _input.QueueCommand(c => c.DoorToggle = true);
        await Frames(MaxFrames(0.1f));
        Check("S1", "door request denied while moving",
            _vehicle.Doors.State == DoorState.Closed && _vehicle.Doors.LastDeniedReason.Length > 0,
            $"state={_vehicle.Doors.State} reason=\"{_vehicle.Doors.LastDeniedReason}\" "
            + $"speed={_vehicle.SpeedKmh:F1}km/h canOpen={_vehicle.Doors.CanOpen}");

        // (b) Stop, apply the parking brake, then the same request must be accepted and completed.
        _input.Throttle = 0f;
        _input.Brake = 1f;
        await WaitUntil(() => _vehicle.SpeedKmh < 0.2f, MaxFrames(15f));
        _input.Brake = 0f;
        _input.Handbrake = 1f;
        await Frames(MaxFrames(0.5f)); // 30 frames with the parking brake applied

        Check("S1", "bus is stopped with the parking brake for the open test",
            _vehicle.SpeedKmh < 0.5f && _vehicle.Doors.CanOpen,
            $"speed={_vehicle.SpeedKmh:F2}km/h canOpen={_vehicle.Doors.CanOpen}");

        _input.QueueCommand(c => c.DoorToggle = true);
        await Frames(MaxFrames(1.5f)); // 90 frames; the fallback door ramp is 1.0 s
        Check("S1", "doors open when stopped + parking brake",
            _vehicle.Doors.State == DoorState.Open && _vehicle.Doors.OpenFraction > 0.99f,
            $"state={_vehicle.Doors.State} fraction={_vehicle.Doors.OpenFraction:F3} "
            + $"duration={_vehicle.Doors.DurationSeconds:F2}s animation={_vehicle.Doors.IsAnimationDriven}");
        Check("S1", "open doors block driving away", !_vehicle.Doors.CanDriveAway && _vehicle.Doors.IsOpenOrMoving,
            $"canDriveAway={_vehicle.Doors.CanDriveAway} isOpenOrMoving={_vehicle.Doors.IsOpenOrMoving}");

        // (c) With the doors open, the controller must cut the throttle and the bus must not pull away.
        _input.Handbrake = 0f;
        float openStartSpeed = _vehicle.SpeedKmh;
        _input.Throttle = 1f;
        await Frames(10);
        Check("S1", "throttle cut while doors are open", _vehicle.Input.Throttle <= 0.01f,
            $"Input.Throttle={_vehicle.Input.Throttle:F2} (scripted=1.00) doors={_vehicle.Doors.State}");

        await Frames(MaxFrames(1f));
        float openEndSpeed = _vehicle.SpeedKmh;
        Check("S1", "no pull-away with doors open", openEndSpeed - openStartSpeed < 5f,
            $"speed {openStartSpeed:F2}->{openEndSpeed:F2}km/h over ~1s (delta {openEndSpeed - openStartSpeed:F2})");

        // (d) Close again, then the vehicle must accelerate normally.
        _input.Throttle = 0f;
        _input.QueueCommand(c => c.DoorToggle = true);
        await Frames(MaxFrames(1.5f));
        Check("S1", "doors close again",
            _vehicle.Doors.State == DoorState.Closed && _vehicle.Doors.OpenFraction < 0.01f,
            $"state={_vehicle.Doors.State} fraction={_vehicle.Doors.OpenFraction:F3}");

        float closedStartSpeed = _vehicle.SpeedKmh;
        _input.Throttle = 1f;
        bool drove = await WaitUntil(() => _vehicle.SpeedKmh > closedStartSpeed + 3f, MaxFrames(3f));
        Check("S1", "bus drives again once doors are closed", drove,
            $"speed {closedStartSpeed:F2}->{_vehicle.SpeedKmh:F2}km/h");
        Check("S1", "door interlock released", _vehicle.Doors.CanDriveAway && _vehicle.Doors.State == DoorState.Closed,
            $"canDriveAway={_vehicle.Doors.CanDriveAway} state={_vehicle.Doors.State}");

        // Stop and neutralise the analog input for the remaining groups.
        _input.Throttle = 0f;
        _input.Brake = 1f;
        await WaitUntil(() => _vehicle.SpeedKmh < 0.2f, MaxFrames(15f));
        _input.Brake = 0f;
        _input.Handbrake = 0f;
        await Frames(MaxFrames(0.3f));
    }

    // ---- S2: wipers -----------------------------------------------------------------------

    private async Task RunS2WipersAsync() {
        GD.Print("---- S2: wipers ----");
        WiperMode[] expected = { WiperMode.Intermittent, WiperMode.Slow, WiperMode.Fast, WiperMode.Off };
        for (int i = 0; i < expected.Length; i++) {
            _input.QueueCommand(c => c.WiperCycle = true);
            await Frames(5);
            WiperMode actual = _vehicle.Wipers.Mode;
            Check("S2", $"WiperCycle #{i + 1} -> {expected[i]}", actual == expected[i],
                $"mode={actual} speedFactor={_vehicle.Wipers.SpeedFactor:F2} "
                + $"status=\"{_vehicle.Wipers.StatusLine}\" wiping={_vehicle.Wipers.IsWiping}");
        }
    }

    // ---- S3: headlights / indicators / hazards --------------------------------------------

    private async Task RunS3LightsAsync() {
        GD.Print("---- S3: lights / indicators ----");

        HeadlightMode[] expected = { HeadlightMode.LowBeam, HeadlightMode.HighBeam, HeadlightMode.Off };
        for (int i = 0; i < expected.Length; i++) {
            _input.QueueCommand(c => c.LightsCycle = true);
            await Frames(5);
            Check("S3", $"LightsCycle #{i + 1} -> {expected[i]}", _vehicle.Lights.Mode == expected[i],
                $"mode={_vehicle.Lights.Mode} status=\"{_vehicle.Lights.StatusLine}\"");
        }

        _input.QueueCommand(c => c.IndicatorLeft = true);
        await Frames(5);
        Check("S3", "left indicator selected", _vehicle.Lights.IndicatorLeft && !_vehicle.Lights.IndicatorRight,
            $"left={_vehicle.Lights.IndicatorLeft} right={_vehicle.Lights.IndicatorRight} "
            + $"blinking={_vehicle.Lights.IsBlinking}");

        bool initialBlink = _vehicle.Lights.BlinkOn;
        bool blinked = await WaitUntil(() => _vehicle.Lights.BlinkOn != initialBlink, MaxFrames(2f));
        Check("S3", "indicator blink toggles within 2 s", blinked,
            $"initialBlinkOn={initialBlink} now={_vehicle.Lights.BlinkOn} "
            + $"phase={_vehicle.Lights.IndicatorPhase:F0} freq={VehicleLightSystem.BlinkFrequencyHz:F1}Hz");

        _input.QueueCommand(c => c.IndicatorRight = true);
        await Frames(5);
        Check("S3", "right indicator replaces left",
            _vehicle.Lights.IndicatorRight && !_vehicle.Lights.IndicatorLeft,
            $"left={_vehicle.Lights.IndicatorLeft} right={_vehicle.Lights.IndicatorRight}");

        _input.QueueCommand(c => c.HazardToggle = true);
        await Frames(5);
        Check("S3", "hazard lights on", _vehicle.Lights.Hazard && _vehicle.Lights.IsBlinking,
            $"hazard={_vehicle.Lights.Hazard} blinking={_vehicle.Lights.IsBlinking}");

        _input.QueueCommand(c => c.HazardToggle = true);
        await Frames(5);
        Check("S3", "hazard lights off", !_vehicle.Lights.Hazard && !_vehicle.Lights.IsBlinking,
            $"hazard={_vehicle.Lights.Hazard} blinking={_vehicle.Lights.IsBlinking}");
    }

    // ---- S4: brake lamps ------------------------------------------------------------------

    private async Task RunS4BrakeLightsAsync() {
        GD.Print("---- S4: brake lights ----");

        _input.Brake = 0f;
        _input.Handbrake = 0f;
        await Frames(10);
        Check("S4", "brake lamps off with pedal released", !_vehicle.Lights.BrakeLightOn,
            $"brakeLightOn={_vehicle.Lights.BrakeLightOn} brake={_vehicle.Input.Brake:F2} "
            + $"handbrake={_vehicle.Input.Handbrake:F2}");

        _input.Brake = 0.8f;
        await Frames(10);
        Check("S4", "brake lamps on at 80% pedal", _vehicle.Lights.BrakeLightOn,
            $"brakeLightOn={_vehicle.Lights.BrakeLightOn} brake={_vehicle.Input.Brake:F2}");

        _input.Brake = 0f;
        await Frames(10);
        Check("S4", "brake lamps off after release", !_vehicle.Lights.BrakeLightOn,
            $"brakeLightOn={_vehicle.Lights.BrakeLightOn} brake={_vehicle.Input.Brake:F2}");
    }

    // ---- S5: dashboard snapshot -----------------------------------------------------------

    private async Task RunS5DashboardAsync() {
        GD.Print("---- S5: dashboard data ----");

        _hud = new VehicleDashboardHud { Name = "Dashboard", Target = _vehicle };
        AddChild(_hud);
        await ProcessFrames(MaxFrames(0.5f)); // 30 frames so _Process has refreshed the snapshot

        VehicleDashboardData data = _hud.Data;
        Check("S5", "HUD built its control tree", _hud.GetNodeOrNull("DashboardRoot") is Control,
            $"children={_hud.GetChildCount()}");

        Check("S5", "HUD speed matches vehicle", Mathf.Abs(data.SpeedKmh - _vehicle.SpeedKmh) <= 2f,
            $"hud={data.SpeedKmh:F2} vehicle={_vehicle.SpeedKmh:F2}km/h");
        Check("S5", "HUD doors match door system", data.Doors == _vehicle.Doors.State,
            $"hud={data.Doors} vehicle={_vehicle.Doors.State} fraction={data.DoorOpenFraction:F2}");
        Check("S5", "HUD headlights match light system", data.Headlights == _vehicle.Lights.Mode,
            $"hud={data.Headlights} vehicle={_vehicle.Lights.Mode}");
        Check("S5", "HUD wipers match wiper system", data.Wipers == _vehicle.Wipers.Mode,
            $"hud={data.Wipers} vehicle={_vehicle.Wipers.Mode}");

        bool saneTelemetry = data.GearLabel.Length > 0
            && data.EngineMaxRpm > 100f
            && float.IsFinite(data.EngineRpm)
            && float.IsFinite(data.SpeedKmh);
        Check("S5", "HUD drivetrain telemetry sane", saneTelemetry,
            $"name=\"{data.VehicleName}\" gear={data.GearLabel} rpm={data.EngineRpm:F0} "
            + $"maxRpm={data.EngineMaxRpm:F0} engineBrake={data.EngineBrakeActive}");
    }

    // ---- frame helpers --------------------------------------------------------------------

    private int MaxFrames(float seconds) => Mathf.Max(1, Mathf.CeilToInt(seconds / _dt));

    private async Task Frames(int count) {
        for (int i = 0; i < count; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
        }
    }

    private async Task ProcessFrames(int count) {
        for (int i = 0; i < count; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
    }

    private async Task<bool> WaitUntil(Func<bool> condition, int maxFrames) {
        for (int i = 0; i < maxFrames; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            if (condition()) {
                return true;
            }
        }

        return false;
    }

    // ---- result bookkeeping ---------------------------------------------------------------

    private void Check(string id, string name, bool ok, string detail) {
        if (ok) {
            _passed++;
            GD.Print($"[{id}] {name}: PASS ({detail})");
        } else {
            RecordFailure(id, name, detail);
        }
    }

    private void RecordFailure(string id, string name, string detail) {
        _failures.Add($"[{id}] {name}: {detail}");
        GD.PrintErr($"[{id}] {name}: FAIL ({detail})");
    }

    private void Finish() {
        if (_finished) {
            return;
        }

        _finished = true;
        GD.Print("--------------------------------------------------");
        if (_failures.Count == 0) {
            GD.Print($"VehicleSystemsTest PASS ({_passed} checks)");
        } else {
            GD.PrintErr($"VehicleSystemsTest FAIL ({_failures.Count} failed / {_passed + _failures.Count} checks)");
            foreach (string failure in _failures) {
                GD.PrintErr($"  FAILED {failure}");
            }
        }

        // Quitting while native Godot.Collections finalizers are still pending can crash the
        // process on shutdown and corrupt the exit code, so force a GC first (as in the other tests).
        System.GC.Collect();
        System.GC.WaitForPendingFinalizers();
        GetTree().Quit(_failures.Count == 0 ? 0 : 1);
    }
}
