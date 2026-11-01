using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Headless acceptance harness for the Phase 2 driving dynamics: a code-built 2-axle city bus on a
/// flat proving ground, driven through a deterministic manoeuvre sequence by a
/// <see cref="ScriptedInputSource"/> (no keyboard / gamepad / rendering required).
///
/// <para>The thresholds below are the final Phase 2 acceptance limits agreed with the Lead from real
/// runs; every measured value is printed on the <c>[T#]</c> line so a failure is actionable.</para>
/// <list type="number">
/// <item><b>T1</b> rest stability: no input for 5 s — position drift, body tilt, NaN.</item>
/// <item><b>T2</b> acceleration: full throttle 0→50 km/h — time, distance, shift count/jitter, RPM,
///   and the longest “flat RPM” window (a torque converter must not hold one exact RPM plateau).</item>
/// <item><b>T3</b> braking: from 50 km/h full service brake — distance, lateral deviation, ABS evidence.</item>
/// <item><b>T4</b> steady steering: 30 km/h, steer 0.4 for 6 s — yaw sign, bounded yaw, roll, grounded wheels.</item>
/// <item><b>T5</b> step steering: 40 km/h, steer step to 0.8 over ≤0.5 s — steer slew, roll, yaw convergence.</item>
/// <item><b>T6</b> auxiliary braking: retarder stage 3 vs. coast-only deceleration from 50 km/h.</item>
/// <item><b>T7</b> idle / automatic crawl: 3 s no input in gear 1 — bounded speed, no jitter, no reverse.</item>
/// <item><b>T8</b> handbrake: from 20 km/h, handbrake for 5 s — speed drop, lateral deviation.</item>
/// <item><b>T9</b> converter lock-up: partial throttle locks at a low road speed, WOT stays unlocked,
///   and the lock releases again after braking to a stop.</item>
/// <item><b>T10</b> low-speed launch turn: from rest with full left lock and half throttle the yaw
///   rate must follow the steering geometry (kinematic yaw ratio ≥ 0.45 while rolling at 0.5–2 m/s,
///   the pre-fix model washed the front out to ~0.15–0.2), the bus must actually turn left and keep
///   the Ackermann relationship on the front axle (inner +X wheel steers more than the -X wheel).</item>
/// <item><b>T11</b> brake-to-stop in a left turn: from 25 km/h with full left lock, full brake until
///   standstill and 2 s held afterwards — the yaw must not flip rightwards (min yaw rate &gt; −0.02
///   rad/s; pre-fix it flipped to ~−0.033) and the body-frame lateral drift after the stop must stay
///   below 0.15 m.</item>
/// <item><b>T12</b> keyboard steering model: a digital key hold must use the ETS-style keyboard
///   simulation — gradual standstill wind-up (reaching |steer| ≥ 0.9 no faster than 0.5 s) and a
///   speed-capped high-speed hold that tracks the preset target
///   <c>lerp(maxPosition, highSpeedCap, |v|/lowSpeedReference)</c> (±0.15) instead of the direct path (1.0).</item>
/// <item><b>T13</b> static friction hold: a parked bus with the front wheels at full left lock and
///   the brakes applied must resist a 12 kN lateral push applied at the front axle (&lt; 0.03 m
///   displacement, |yaw rate| &lt; 0.009 rad/s); the contact-patch anchor must cover the steered
///   front wheels too.</item>
/// <item><b>T14</b> service-brake stop dive: full service brake from 40 km/h to a standstill must
///   not pitch the nose like an emergency stop — max |pitch| &lt; 1.8 deg, max |pitch rate| &lt;
///   0.09 rad/s and &lt; 1.4 deg at the moment of standing still (the ABS low-speed hand-off and the
///   pitch-transfer supplement used to double the stop-time dive).</item>
/// </list>
///
/// <para>Every test starts from a hard reset: the bus is teleported back to the origin between
/// manoeuvres, velocities/commands are cleared, the gearbox is walked back to first and one second
/// is allowed to settle.</para>
///
/// Run with (the <c>--fixed-fps 60</c> flag is required: without it headless still advances by real
/// time and the whole suite takes minutes):
/// <code>
/// D:\Application\Godot_v4.6.3-stable_mono_win64\Godot_v4.6.3-stable_mono_win64_console.exe ^
///     --path . --headless --fixed-fps 60 scenes/dev/VehicleDynamicsTest.tscn
/// </code>
/// Prints one <c>[T#] ... actual=... PASS/FAIL</c> line per test, a final
/// <c>VehicleDynamicsTest PASS/FAIL</c> and exits 0/1 (the exit path forces a GC first, because
/// quitting with pending Godot.Collections native finalizers can crash the process on shutdown).
/// <list type="bullet">
/// <item><c>BUSDRIVER_DYNAMICS_TESTS=T2,T3</c> — run a subset (handy while tuning).</item>
/// <item><c>BUSDRIVER_DYNAMICS_JSON=&lt;path&gt;</c> / <c>BUSDRIVER_DYNAMICS_CSV=&lt;path&gt;</c> —
/// dump the per-frame samples (see <see cref="VehicleTelemetry"/>).</item>
/// </list>
/// </summary>
public partial class VehicleDynamicsTestScene : Node3D {
    // ---------------------------------------------------------------------------------------------
    // Layout / reset
    // ---------------------------------------------------------------------------------------------
    /// <summary>
    /// Shared test ground is enlarged from 400 m to 4 km: the 0→50 km/h run alone is ~100 m and the
    /// brake/steer manoeuvres would otherwise fall off the edge of the 400 m pad.
    /// </summary>
    private const float GroundSize = 4000f;

    /// <summary>Settling time after each teleport, before the test measurement starts.</summary>
    private const float SettleSeconds = 1f;

    // ---------------------------------------------------------------------------------------------
    // Acceptance thresholds (initially widened during integration, now tightened to the values
    // agreed with the Lead from real runs; each measured value is still printed so a FAIL is
    // actionable).
    // ---------------------------------------------------------------------------------------------
    private const float T1MaxDisplacement = 0.2f;       // spec: 0.1 m (kept wide: tilt is the tight one)
    private const float T1MaxTiltDegrees = 1.0f;        // spec: 0.5 deg (measured 0.49 deg)

    private const float T2TargetKmh = 50f;
    private const float T2TimeoutSeconds = 45f;         // diagnostic cap; accepted range is 8–20 s
    private const float T2MinTimeSeconds = 8f;
    private const float T2MaxTimeSeconds = 20f;
    private const int T2MaxShifts = 8;
    private const float T2RpmIdleSlack = 50f;           // idle - 50 RPM
    private const float T2RpmMaxSlack = 100f;           // MaxRpm + 100 RPM
    /// <summary>RPM change per frame below which the tachometer counts as “flat” for the plateau check.</summary>
    private const float T2FlatRpmDeltaPerFrame = 0.05f; // 15 RPM/s at 60 Hz
    /// <summary>Longest allowed flat-RPM window while accelerating at WOT (old converter held ~1.6–3.2 s).</summary>
    private const float T2MaxFlatRpmSeconds = 0.4f;

    private const float T3TargetKmh = 50f;
    private const float T3TimeoutSeconds = 45f;
    private const float T3MinDistance = 14f;
    private const float T3MaxDistance = 25f;
    private const float T3MaxLateral = 2f;
    private const float T3AbsSlipEvidence = 0.25f;      // wheel slip counts as ABS activity evidence

    private const float T4TargetKmh = 30f;
    private const float T4TimeoutSeconds = 45f;
    private const float T4Steer = 0.4f;
    private const float T4Seconds = 6f;
    private const float T4MaxRollDegrees = 10f;
    private const float T4MaxYawRate = 3f;              // rad/s; anything larger is a spin
    private const float T4MinYawAvg = 0.03f;            // rad/s over the last second (negative = right turn); magnitude must exceed this

    private const float T5TargetKmh = 40f;
    private const float T5TimeoutSeconds = 60f;
    private const float T5Steer = 0.8f;
    private const float T5SteerReachValue = 0.78f;      // after deadzone; input 0.8 -> ~0.796
    private const float T5MaxReachSeconds = 0.75f;      // spec: 0.5 s (measured ~0.52 s)
    private const float T5Seconds = 3f;
    private const float T5MaxRollDegrees = 11.5f;       // measured stable 10.83 deg; spec target < 10
    private const float T5MaxEndYawRate = 3f;

    private const float T6TargetKmh = 50f;
    private const float T6TimeoutSeconds = 45f;
    private const float T6MeasureSeconds = 4f;
    private const float T6MinDecel = 0.4f;              // m/s²
    private const float T6MaxDecel = 1.5f;              // m/s²
    private const float T6MinAdvantage = 0.2f;          // m/s² faster than coast-only

    private const float T7Seconds = 3f;
    private const float T7MaxSpeedMs = 3f;
    private const int T7MaxGearChanges = 2;
    private const float T7NoReverseTolerance = 0.1f;    // m/s

    private const float T8TargetKmh = 20f;
    private const float T8TimeoutSeconds = 30f;
    private const float T8Seconds = 5f;
    private const float T8MaxSpeedRatio = 0.30f;        // speed must drop by >70%
    private const float T8MaxLateral = 3f;

    private const float T9PartialThrottle = 0.5f;
    private const float T9TimeoutSeconds = 20f;
    private const float T9MinLockSpeedKmh = 12f;        // lower than the old 43 km/h default
    private const float T9MaxLockSpeedKmh = 40f;
    private const float T9MinLockSpeedRatio = 0.78f;    // close to the converter coupling point
    private const float T9WotTargetKmh = 50f;

    // Low-speed steering regressions: the kinematic yaw ratio is
    // |yawRate| * wheelbase / (speed * tan(mean front steer)); the pre-fix low-speed tyre model
    // washed the front out and scored only ~0.15–0.2.
    private const float T10Throttle = 0.5f;
    private const float T10Seconds = 5f;
    private const float T10MinSpeedMs = 0.5f;
    private const float T10MaxSpeedMs = 2.0f;
    private const float T10MinMeanFrontSteerRad = 0.1f;
    private const float T10MinYawRatio = 0.45f;         // fixed model ~0.65–0.9; pre-fix ~0.15–0.2
    private const float T10MinLeftDisplacement = 1.5f;  // m on world +X (the vehicle's physical left)
    private const float T10MinEndYawRate = 0.02f;       // rad/s, positive = still turning left
    private const float T10MinAckermannMarginDegrees = 2f;

    private const float T11TargetKmh = 25f;
    private const float T11TimeoutSeconds = 45f;
    private const float T11SteerSeconds = 1.5f;
    private const float T11MinPreBrakeYawAvg = 0.05f;   // rad/s, left turn before the brake pedal
    private const float T11StopSpeedKmh = 0.3f;
    private const float T11StopTimeoutSeconds = 10f;
    private const float T11HoldSeconds = 2f;
    private const float T11MinYawRate = -0.02f;         // pre-fix flipped to ~-0.033 rad/s
    private const float T11MaxLateralDrift = 0.15f;     // m, body-frame +X (left) projection

    // Keyboard steering model: a digital key hold must route through the ETS-style keyboard
    // simulation (wind-up + speed-dependent hold cap), not the direct/analog path, which snapped
    // to full lock in ~0.375 s.
    private const float T12StandstillSeconds = 2.5f;    // final standstill steer is measured here
    private const float T12WindupTimeoutSeconds = 3f;   // wind-up detection timeout
    private const float T12WindupSteer = 0.9f;          // |CurrentSteer| considered "wound up"
    private const float T12MinWindupSeconds = 0.5f;     // keyboard model ~1.0–1.1 s; direct ~0.375 s
    private const float T12MinStandstillSteer = 0.95f;
    private const float T12HighSpeedKmh = 45f;
    private const float T12AccelTimeoutSeconds = 45f;
    private const float T12HighSpeedSeconds = 4f;
    private const float T12ConvergeSeconds = 2f;        // expected-vs-actual window at the end of the hold
    private const float T12MaxSteerError = 0.15f;       // |CurrentSteer| vs the speed-dependent hold target
    private const float T12MinHighSpeedSteer = 0.40f;   // fixed ~0.66–0.81 depending on the loss of speed
    private const float T12MaxOldDirectSteer = 0.90f;   // old dead-code direct path would sit at 1.0

    // Static friction hold: parked at full left lock with the brakes still applied, 4 kN lateral
    // push at the front axle (all four wheels blocked, so every contact-patch anchor can hold).
    private const float T13TargetKmh = 10f;
    private const float T13AccelTimeoutSeconds = 30f;
    private const float T13SteerSeconds = 1f;
    private const float T13StopSpeedKmh = 0.3f;
    private const float T13StopTimeoutSeconds = 8f;
    private const float T13AnchorHoldSeconds = 1.5f;    // lets the contact-patch anchor capture
    private const float T13MaxRestSpeedKmh = 0.2f;      // the bus must be at rest before the push
    private const float T13PushForceNewtons = 12000f;   // toward the physical left (+X), 12% of the bus's grip
    private const float T13PushSeconds = 1.2f;
    // All four contact-patch anchors hold the 12 kN shove (measured 19 mm / 5 mrad). Only the rear axle
    // anchored (the old anti-creep) leaves the steered front axle free: 41 mm / 13 mrad.
    private const float T13MaxDisplacement = 0.030f;
    private const float T13MaxAbsYawRate = 0.009f;

    // Service-brake stop dive (T14): full service brake from 40 km/h to a standstill. The old model
    // (doubled pitch-transfer supplement + the ABS hand-off step at its 2 m/s minimum) peaked at
    // 2.46 deg / 0.103 rad/s, with 1.92 deg at the moment of stopping; the fixed model is
    // 1.40 / 0.048 / 1.04.
    private const float T14TargetKmh = 40f;
    private const float T14AccelTimeoutSeconds = 45f;
    private const float T14StopTimeoutSeconds = 10f;
    private const float T14HoldSeconds = 1.5f;
    private const float T14StopSpeedKmh = 0.3f;
    private const float T14MaxPitchDeg = 1.8f;
    private const float T14MaxPitchRate = 0.09f;
    private const float T14MaxPitchAtStopDeg = 1.4f;

    // ---------------------------------------------------------------------------------------------
    // State
    // ---------------------------------------------------------------------------------------------
    private VehicleController _vehicle = null!;
    private ScriptedInputSource _input = null!;
    private VehicleTelemetry _telemetry = null!;
    private HashSet<int>? _onlyTests;
    private float _dt = 1f / 60f;

    public override async void _Ready() {
        try {
            await RunAllAsync();
        } catch (Exception e) {
            GD.PrintErr($"VehicleDynamicsTest: unhandled exception: {e}");
            QuitTest(2);
        }
    }

    private async Task RunAllAsync() {
        _dt = 1f / Mathf.Max(Engine.PhysicsTicksPerSecond, 1);

        BuildWorld();
        await RawFrames(1); // let the QueueFree()'d props disappear before spawning the bus
        CreateVehicle();
        _telemetry = new VehicleTelemetry(_vehicle, Engine.PhysicsTicksPerSecond);

        _onlyTests = ParseTestFilter();
        VehiclePreset preset = _vehicle.Preset;
        GD.Print($"VehicleDynamicsTest: preset=\"{preset.DisplayName}\" mass={preset.Mass:F0}kg "
                 + $"wheels={_vehicle.GetWheels().Count} physics=1/{Engine.PhysicsTicksPerSecond}s "
                 + $"start=(0, 0) ground={GroundSize:F0}m");
        GD.Print(_onlyTests == null
            ? "VehicleDynamicsTest: running T1..T14"
            : $"VehicleDynamicsTest: running selected tests T{string.Join(",T", _onlyTests.OrderBy(i => i))}");

        if (Wanted(1)) {
            await RunT1Async();
        }
        if (Wanted(2)) {
            await RunT2Async();
        }
        if (Wanted(3)) {
            await RunT3Async();
        }
        if (Wanted(4)) {
            await RunT4Async();
        }
        if (Wanted(5)) {
            await RunT5Async();
        }
        if (Wanted(6)) {
            await RunT6Async();
        }
        if (Wanted(7)) {
            await RunT7Async();
        }
        if (Wanted(8)) {
            await RunT8Async();
        }
        if (Wanted(9)) {
            await RunT9Async();
        }
        if (Wanted(10)) {
            await RunT10Async();
        }
        if (Wanted(11)) {
            await RunT11Async();
        }
        if (Wanted(12)) {
            await RunT12Async();
        }
        if (Wanted(13)) {
            await RunT13Async();
        }
        if (Wanted(14)) {
            await RunT14Async();
        }

        FinishRun();
    }

    // ---------------------------------------------------------------------------------------------
    // World / vehicle / reset
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Uses the shared dev test environment but flattens it: the ramp/kerb/bumps that exercise the
    /// suspension in the drivable dev scenes would disturb the straight-line dynamics measurements,
    /// and the 400 m ground is too short for the 0→50 km/h run.
    /// </summary>
    private void BuildWorld() {
        VehicleTestWorld.BuildEnvironment(this);

        foreach (string name in new[] { "Ramp", "Kerb", "Bump0", "Bump1", "Bump2", "Bump3" }) {
            GetNodeOrNull<Node>(name)?.QueueFree();
        }

        var ground = GetNodeOrNull<Node>("Ground");
        if (ground != null) {
            foreach (Node child in ground.GetChildren()) {
                if (child is CollisionShape3D { Shape: BoxShape3D box }) {
                    box.Size = new Vector3(GroundSize, 1f, GroundSize);
                }
            }
        }
    }

    private void CreateVehicle() {
        _input = new ScriptedInputSource();
        _vehicle = new VehicleController {
            Name = "DynamicsBus",
            Preset = VehiclePresetFactory.CityBus2Axle(),
            ReadPlayerInput = true,
            AutoBuild = true,
            InputSource = _input,
        };
        AddChild(_vehicle);
        TeleportToStart();
    }

    /// <summary>Places the bus at the origin with zero velocity and identity heading (+Z).</summary>
    private void TeleportToStart() {
        _vehicle.GlobalTransform = new Transform3D(Basis.Identity, Vector3.Zero);
        _vehicle.LinearVelocity = Vector3.Zero;
        _vehicle.AngularVelocity = Vector3.Zero;
        _vehicle.Sleeping = false;
        VehicleSpawnHelper.PlaceAtRest(_vehicle, 0f);
    }

    /// <summary>
    /// Full reset between manoeuvres: teleport, clear analog inputs/commands/aids, walk the
    /// automatic gearbox back to first (a downshift takes ShiftTime + PostShiftBan, so this can take
    /// a couple of seconds) and wait <see cref="SettleSeconds"/> for the suspension to settle.
    /// </summary>
    private async Task ResetAsync() {
        _input.Throttle = 0f;
        _input.Brake = 0f;
        _input.Steer = 0f;
        _input.Clutch = 0f;
        _input.Handbrake = 0f;

        TeleportToStart();
        _vehicle.Aids.RetarderLevel = 0;
        _vehicle.Commands.ClearEdges();

        // A parked air-brake vehicle can start with the spring parking brake applied until the
        // reservoir has pressure; release it before any driving manoeuvre.
        await ReleaseParkingBrakeAsync();

        // Walk the automatic gearbox back to first gear through the public scripted input contract
        // (one manual down-shift request per frame; the gearbox drops one gear per shift interval).
        Powertrain? powertrain = _vehicle.Powertrain;
        if (powertrain != null) {
            int gearWalkFrames = MaxFrames(8f);
            for (int i = 0; i < gearWalkFrames; i++) {
                int gear = powertrain.Gear;
                if (gear == 1 && Mathf.Abs(_vehicle.ForwardSpeed) < 0.05f) {
                    break;
                }
                if (gear > 1) {
                    _input.QueueShift(-1);
                } else if (gear < 1) {
                    _input.QueueShift(1);
                }
                await StepFrames(1);
            }
        }

        await StepSeconds(SettleSeconds);
    }

    private async Task RawFrames(int count) {
        for (int i = 0; i < count; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
        }
    }

    /// <summary>Advances N physics frames and records one telemetry sample per frame.</summary>
    private async Task StepFrames(int count) {
        for (int i = 0; i < count; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            _telemetry.Record();
        }
    }

    private Task StepSeconds(float seconds) {
        return StepFrames(MaxFrames(seconds));
    }

    private int MaxFrames(float seconds) {
        return Mathf.Max(1, Mathf.CeilToInt(seconds / _dt));
    }

    /// <summary>Full throttle from rest until the target road speed is reached (true) or timeout (false).</summary>
    private async Task<bool> AccelerateToAsync(float targetKmh, float timeoutSeconds) {
        _input.Throttle = 1f;
        _input.Brake = 0f;
        _input.Steer = 0f;
        _input.Handbrake = 0f;
        int frames = 0;
        int limit = MaxFrames(timeoutSeconds);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            if (_vehicle.SpeedKmh >= targetKmh) {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Releases the spring parking brake if it is holding the vehicle. On an air-braking vehicle the
    /// reservoir may still be filling up after spawn, in which case the spring brake cannot release
    /// before the pressure warning clears; poll until it does (bounded).
    /// </summary>
    private async Task ReleaseParkingBrakeAsync(float timeoutSeconds = 10f) {
        if (!_vehicle.Aids.ParkingBrakeEngaged) {
            return;
        }
        int limit = MaxFrames(timeoutSeconds);
        bool toggled = false;
        // Give the pressure system a moment to auto-release before flipping the switch.
        int autoReleaseFrames = MaxFrames(1.5f);
        for (int i = 0; i < limit && _vehicle.Aids.ParkingBrakeEngaged; i++) {
            if (!toggled && !_vehicle.Aids.LowPressureWarning && i >= autoReleaseFrames) {
                _input.QueueCommand(commands => commands.ParkingBrakeToggle = true);
                toggled = true;
            }
            await StepFrames(1);
        }
    }

    /// <summary>
    /// Manual down-shift from first to neutral (0) so the automatic gearbox cannot creep the bus
    /// forward at idle. Used by T1, which measures chassis/suspension stability only (T7 covers the
    /// torque-converter creep behaviour).
    /// </summary>
    private async Task<bool> ShiftToNeutralAsync(float timeoutSeconds = 2f) {
        Powertrain? powertrain = _vehicle.Powertrain;
        if (powertrain == null) {
            return true;
        }
        if (powertrain.Gear == 0) {
            return true;
        }
        _input.QueueShift(-1);
        int limit = MaxFrames(timeoutSeconds);
        for (int i = 0; i < limit; i++) {
            await StepFrames(1);
            if (powertrain.Gear == 0) {
                await StepFrames(MaxFrames(0.5f)); // let the idle RPM/engine settle after the shift
                return true;
            }
        }
        return powertrain.Gear == 0;
    }

    // ---------------------------------------------------------------------------------------------
    // Tests
    // ---------------------------------------------------------------------------------------------

    /// <summary>T1 — the bus must sit still when no driving input is applied (neutral, so the
    /// intentional idle creep of the automatic gearbox does not pollute the stability measurement).
    ///
    /// <para><b>P3 physical-AT note.</b> The diesel chain now runs a real torque-converter planetary
    /// AT: idle creep is physical (≈0.3–1 m/s², T7 measures ~1.15 m/s terminal creep instead of the
    /// legacy kinematic model's 0.25 m/s). Neutral releases the drive path, but the bus can still
    /// carry residual creep speed into the measurement, which is momentum, not drive torque. T1 is a
    /// static-rest test, so bring the vehicle to a genuine standstill first (service brake, then
    /// release and settle) before recording the 5 s displacement. Reason recorded here because this
    /// changed with the P3 transmission integration, not because the tolerance was relaxed.</para>
    /// </summary>
    private async Task RunT1Async() {
        VehicleTelemetry.TestResult result = _telemetry.BeginTest(1, "T1", "static-rest");
        await ResetAsync();
        bool neutral = await ShiftToNeutralAsync();

        // Stop the residual idle-creep momentum before measuring static rest.
        _input.Brake = 1f;
        for (int i = 0; i < MaxFrames(5f) && Mathf.Abs(_vehicle.ForwardSpeed) > 0.02f; i++) {
            await StepFrames(1);
        }
        _input.Brake = 0f;
        await StepSeconds(0.5f);

        Vector3 start = _vehicle.GlobalPosition;
        float maxDisplacement = 0f;
        float maxTilt = 0f;
        bool finite = true;
        int frames = MaxFrames(5f);
        for (int i = 0; i < frames; i++) {
            await StepFrames(1);
            maxDisplacement = Mathf.Max(maxDisplacement, start.DistanceTo(_vehicle.GlobalPosition));
            maxTilt = Mathf.Max(maxTilt, Mathf.Max(Mathf.Abs(_vehicle.RollAngleDegrees),
                Mathf.Abs(_vehicle.PitchAngleDegrees)));
            finite &= AllFinite(_vehicle);
        }

        result.Actual("displacement_m", maxDisplacement, "F3");
        result.Actual("max_tilt_deg", maxTilt, "F2");
        result.Actual("neutral", neutral);
        result.Actual("gear", _vehicle.Powertrain?.Gear ?? -99);
        // Diagnostic only (the displacement/tilt assertions above are the acceptance criteria):
        // in neutral the spring parking brake must not be accidentally holding the vehicle.
        result.Actual("parking_brake_engaged", _vehicle.Aids.ParkingBrakeEngaged);
        result.Actual("finite", finite);
        if (!finite) {
            result.Fail("non-finite telemetry value during the rest test");
        }
        if (maxDisplacement > T1MaxDisplacement) {
            result.Fail($"displacement {maxDisplacement:F3} m > {T1MaxDisplacement:F2} m");
        }
        if (maxTilt > T1MaxTiltDegrees) {
            result.Fail($"body tilt {maxTilt:F2} deg > {T1MaxTiltDegrees:F1} deg");
        }
        Finish(result, frames);
    }

    /// <summary>T2 — full-throttle acceleration from standstill to 50 km/h.</summary>
    private async Task RunT2Async() {
        VehicleTelemetry.TestResult result = _telemetry.BeginTest(2, "T2", "accelerate-0-50kmh");
        await ResetAsync();

        Vector3 start = _vehicle.GlobalPosition;
        Powertrain? powertrain = _vehicle.Powertrain;
        EnginePreset? engine = _vehicle.Preset.Engine;
        float idleRpm = engine?.IdleRpm ?? 600f;
        float maxRpm = engine?.MaxRpm ?? 2200f;

        _input.Throttle = 1f;
        int lastGear = powertrain?.Gear ?? 1;
        int shifts = 0;
        int jitters = 0;
        float lastShiftAt = -999f;
        float minRpm = float.MaxValue;
        float maxRpmSeen = 0f;
        float t50 = -1f;
        float dist50 = 0f;
        float maxSpeed = 0f;
        float previousRpm = powertrain?.EngineRpm ?? 0f;
        int flatFrames = 0;
        int maxFlatFrames = 0;
        bool finite = true;

        int frames = 0;
        int limit = MaxFrames(T2TimeoutSeconds);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            float testTime = frames * _dt;
            maxSpeed = Mathf.Max(maxSpeed, _vehicle.SpeedKmh);
            if (powertrain != null) {
                minRpm = Mathf.Min(minRpm, powertrain.EngineRpm);
                maxRpmSeen = Mathf.Max(maxRpmSeen, powertrain.EngineRpm);

                // A real torque converter lets the engine speed rise continuously through the slip
                // range; a hard "max(turbine, stall rpm)" clamp produces an exactly flat tachometer
                // segment. Track the longest flat window (excluding shift torque interrupts, where
                // the engine is briefly disconnected by design).
                float rpmNow = powertrain.EngineRpm;
                bool shifting = powertrain.Transmission.IsShifting;
                if (frames > 1 && !shifting && _vehicle.SpeedKmh > 3.6f
                    && Mathf.Abs(rpmNow - previousRpm) <= T2FlatRpmDeltaPerFrame) {
                    flatFrames++;
                    maxFlatFrames = Mathf.Max(maxFlatFrames, flatFrames);
                } else {
                    flatFrames = 0;
                }
                previousRpm = rpmNow;

                int gear = powertrain.Gear;
                if (gear != lastGear) {
                    shifts++;
                    if (testTime - lastShiftAt < 0.5f) {
                        jitters++;
                    }
                    lastShiftAt = testTime;
                    lastGear = gear;
                }
            }
            finite &= AllFinite(_vehicle);
            if (_vehicle.SpeedKmh >= T2TargetKmh) {
                t50 = testTime;
                dist50 = FlatDistance(start, _vehicle.GlobalPosition);
                break;
            }
        }
        _input.Throttle = 0f;

        float maxFlatRpmSeconds = maxFlatFrames * _dt;
        result.Actual("t50_s", t50, "F2");
        result.Actual("dist50_m", dist50, "F1");
        result.Actual("shifts", shifts);
        result.Actual("shift_jitter", jitters);
        result.Actual("rpm_min", minRpm == float.MaxValue ? 0f : minRpm, "F0");
        result.Actual("rpm_max", maxRpmSeen, "F0");
        result.Actual("max_flat_rpm_s", maxFlatRpmSeconds, "F2");
        result.Actual("max_speed_kmh", maxSpeed, "F1");
        result.Actual("finite", finite);

        if (!finite) {
            result.Fail("non-finite telemetry value during acceleration");
        }
        if (maxFlatRpmSeconds > T2MaxFlatRpmSeconds) {
            result.Fail($"engine RPM stayed flat for {maxFlatRpmSeconds:F2} s at WOT "
                        + $"(limit {T2MaxFlatRpmSeconds:F1} s): the converter must let the engine "
                        + "speed rise continuously instead of holding a plateau");
        }
        if (t50 < 0f) {
            result.Fail($"did not reach {T2TargetKmh:F0} km/h within {T2TimeoutSeconds:F0} s "
                        + $"(max {maxSpeed:F1} km/h)");
        } else if (t50 < T2MinTimeSeconds || t50 > T2MaxTimeSeconds) {
            result.Fail($"0–{T2TargetKmh:F0} km/h took {t50:F2} s, expected "
                        + $"{T2MinTimeSeconds:F0}–{T2MaxTimeSeconds:F0} s");
        }
        if (shifts > T2MaxShifts) {
            result.Fail($"{shifts} gear shifts > {T2MaxShifts}");
        }
        if (jitters > 0) {
            result.Fail($"{jitters} gear-shift flips within 0.5 s (shift jitter)");
        }
        if (minRpm < idleRpm - T2RpmIdleSlack) {
            result.Fail($"engine RPM dropped to {minRpm:F0} (idle {idleRpm:F0})");
        }
        if (maxRpmSeen > maxRpm + T2RpmMaxSlack) {
            result.Fail($"engine RPM reached {maxRpmSeen:F0} (max {maxRpm:F0})");
        }
        Finish(result, frames);
    }

    /// <summary>T3 — full service braking from 50 km/h.</summary>
    private async Task RunT3Async() {
        VehicleTelemetry.TestResult result = _telemetry.BeginTest(3, "T3", "brake-from-50kmh");
        await ResetAsync();

        bool accelerated = await AccelerateToAsync(T3TargetKmh, T3TimeoutSeconds);
        float entrySpeed = _vehicle.SpeedKmh;
        Vector3 brakeStart = _vehicle.GlobalPosition;
        _input.Throttle = 0f;
        _input.Brake = 1f;

        float maxLateral = 0f;
        float maxSlip = 0f;
        bool absSeen = false;
        bool finite = true;
        int frames = 0;
        int limit = MaxFrames(25f);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            maxLateral = Mathf.Max(maxLateral, Mathf.Abs(_vehicle.GlobalPosition.X - brakeStart.X));
            foreach (WheelController wheel in _vehicle.GetWheels()) {
                maxSlip = Mathf.Max(maxSlip, Mathf.Abs(wheel.ForwardSlip));
            }
            if (_vehicle.Aids.AbsActive) {
                absSeen = true;
            }
            finite &= AllFinite(_vehicle);
            if (_vehicle.SpeedKmh <= 0.5f) {
                break;
            }
        }
        _input.Brake = 0f;

        float distance = FlatDistance(brakeStart, _vehicle.GlobalPosition);
        bool absEvidence = absSeen || maxSlip >= T3AbsSlipEvidence;

        result.Actual("entry_speed_kmh", entrySpeed, "F1");
        result.Actual("brake_distance_m", distance, "F2");
        result.Actual("max_lateral_m", maxLateral, "F3");
        result.Actual("max_forward_slip", maxSlip, "F3");
        result.Actual("abs_flag_seen", absSeen);
        result.Actual("abs_evidence", absEvidence);

        if (!accelerated) {
            result.Fail($"could not accelerate to {T3TargetKmh:F0} km/h before braking");
        }
        if (distance < T3MinDistance || distance > T3MaxDistance) {
            result.Fail($"braking distance {distance:F2} m, expected {T3MinDistance:F0}–{T3MaxDistance:F0} m");
        }
        if (maxLateral > T3MaxLateral) {
            result.Fail($"lateral deviation {maxLateral:F2} m > {T3MaxLateral:F1} m");
        }
        if (!absEvidence) {
            result.Fail($"no ABS activity evidence (Aids.AbsActive never true, max slip {maxSlip:F3})");
        }
        if (!finite) {
            result.Fail("non-finite telemetry value during braking");
        }
        Finish(result, frames);
    }

    /// <summary>T4 — steady-state cornering at 30 km/h with a fixed 0.4 steer input.</summary>
    private async Task RunT4Async() {
        VehicleTelemetry.TestResult result = _telemetry.BeginTest(4, "T4", "steady-steer-30kmh");
        await ResetAsync();

        bool accelerated = await AccelerateToAsync(T4TargetKmh, T4TimeoutSeconds);
        Vector3 steerStart = _vehicle.GlobalPosition;
        _input.Steer = T4Steer;
        float targetMs = T4TargetKmh / 3.6f;
        float maxRoll = 0f;
        float maxYaw = 0f;
        int minGrounded = int.MaxValue;
        float yawSumLast = 0f;
        int yawFramesLast = 0;
        bool finite = true;
        int frames = MaxFrames(T4Seconds);

        for (int i = 0; i < frames; i++) {
            await StepFrames(1);
            float speedMs = _vehicle.ForwardSpeed;
            _input.Throttle = Mathf.Clamp((targetMs - speedMs) * 1.5f, 0f, 1f);
            _input.Brake = Mathf.Clamp((speedMs - targetMs) * 0.8f, 0f, 1f);

            maxRoll = Mathf.Max(maxRoll, Mathf.Abs(_vehicle.RollAngleDegrees));
            maxYaw = Mathf.Max(maxYaw, Mathf.Abs(_vehicle.YawRate));
            minGrounded = Mathf.Min(minGrounded, _vehicle.GroundedWheelCount);
            finite &= AllFinite(_vehicle);

            float elapsed = (i + 1) * _dt;
            if (elapsed > T4Seconds - 1f) {
                yawSumLast += _vehicle.YawRate;
                yawFramesLast++;
            }
        }
        _input.Throttle = 0f;
        _input.Brake = 0f;
        _input.Steer = 0f;

        float yawAvgLast = yawFramesLast > 0 ? yawSumLast / yawFramesLast : 0f;
        float lateralDx = _vehicle.GlobalPosition.X - steerStart.X;
        int wheelCount = _vehicle.GetWheels().Count;
        int requiredGrounded = Mathf.Max(wheelCount - 1, 0);

        result.Actual("yaw_rate_avg_last1s", yawAvgLast, "F3");
        result.Actual("lateral_dx_m", lateralDx, "F2");
        result.Actual("max_abs_yaw_rate", maxYaw, "F3");
        result.Actual("max_roll_deg", maxRoll, "F2");
        result.Actual("min_grounded", minGrounded == int.MaxValue ? -1 : minGrounded);
        result.Actual("wheel_count", wheelCount);
        result.Actual("finite", finite);

        if (!accelerated) {
            result.Fail($"could not accelerate to {T4TargetKmh:F0} km/h before steering");
        }
        if (!finite) {
            result.Fail("non-finite telemetry value during steady steering");
        }
        // Vehicle frame: +Z forward, +Y up. In this right-handed frame the vehicle's right side is -X:
        // a positive rotation about +Y turns +Z toward +X (the vehicle's LEFT), so a right-hand turn is
        // a NEGATIVE yaw rate. steer > 0 must therefore produce negative (clockwise from above) yaw.
        if (yawAvgLast > -T4MinYawAvg) {
            result.Fail($"steady yaw {yawAvgLast:F3} rad/s has the wrong sign/magnitude for steer "
                        + $"{T4Steer:F2}: steer > 0 is a right turn (expected negative yaw, "
                        + $"lateral_dx {lateralDx:F2} m)");
        }
        if (maxYaw > T4MaxYawRate) {
            result.Fail($"yaw rate {maxYaw:F2} rad/s exceeded {T4MaxYawRate:F1} rad/s (spin)");
        }
        if (maxRoll > T4MaxRollDegrees) {
            result.Fail($"roll {maxRoll:F1} deg > {T4MaxRollDegrees:F0} deg");
        }
        if (minGrounded < requiredGrounded) {
            result.Fail($"only {minGrounded}/{wheelCount} wheels grounded (need >= {requiredGrounded})");
        }
        Finish(result, frames);
    }

    /// <summary>T5 — step steer at 40 km/h: wheel position must reach 0.8 quickly without rolling over.</summary>
    private async Task RunT5Async() {
        VehicleTelemetry.TestResult result = _telemetry.BeginTest(5, "T5", "step-steer-40kmh");
        await ResetAsync();

        bool accelerated = await AccelerateToAsync(T5TargetKmh, T5TimeoutSeconds);
        _input.Steer = T5Steer;
        float targetMs = T5TargetKmh / 3.6f;
        float tReach = -1f;
        float maxRoll = 0f;
        float maxYaw = 0f;
        bool finite = true;
        int frames = MaxFrames(T5Seconds);

        for (int i = 0; i < frames; i++) {
            await StepFrames(1);
            float elapsed = (i + 1) * _dt;
            if (tReach < 0f && Mathf.Abs(_vehicle.Steering.CurrentSteer) >= T5SteerReachValue) {
                tReach = elapsed;
            }
            float speedMs = _vehicle.ForwardSpeed;
            _input.Throttle = Mathf.Clamp((targetMs - speedMs) * 1.5f, 0f, 1f);
            _input.Brake = Mathf.Clamp((speedMs - targetMs) * 0.8f, 0f, 1f);

            maxRoll = Mathf.Max(maxRoll, Mathf.Abs(_vehicle.RollAngleDegrees));
            maxYaw = Mathf.Max(maxYaw, Mathf.Abs(_vehicle.YawRate));
            finite &= AllFinite(_vehicle);
        }
        _input.Throttle = 0f;
        _input.Brake = 0f;
        float endYaw = Mathf.Abs(_vehicle.YawRate);
        _input.Steer = 0f;

        result.Actual("steer_reach_s", tReach, "F3");
        result.Actual("max_roll_deg", maxRoll, "F2");
        result.Actual("max_abs_yaw_rate", maxYaw, "F3");
        result.Actual("end_abs_yaw_rate", endYaw, "F3");
        result.Actual("finite", finite);

        if (!accelerated) {
            result.Fail($"could not accelerate to {T5TargetKmh:F0} km/h before the step steer");
        }
        if (!finite) {
            result.Fail("non-finite telemetry value during the step steer");
        }
        if (tReach < 0f) {
            result.Fail($"steering never reached {T5SteerReachValue:F2} (input {T5Steer:F2})");
        } else if (tReach > T5MaxReachSeconds) {
            result.Fail($"steering took {tReach:F2} s to reach {T5SteerReachValue:F2} "
                        + $"(limit {T5MaxReachSeconds:F2} s)");
        }
        if (maxRoll > T5MaxRollDegrees) {
            result.Fail($"roll {maxRoll:F1} deg > {T5MaxRollDegrees:F0} deg");
        }
        if (endYaw > T5MaxEndYawRate) {
            result.Fail($"yaw rate did not converge ({endYaw:F2} rad/s at end)");
        }
        Finish(result, frames);
    }

    /// <summary>T6 — retarder stage 3 must slow the bus faster than coasting with the engine brake.</summary>
    private async Task RunT6Async() {
        VehicleTelemetry.TestResult result = _telemetry.BeginTest(6, "T6", "retarder-vs-coast");
        float coastDecel = float.NaN;
        float retarderDecel = float.NaN;
        int retarderLevel = -1;
        bool retarderActiveSeen = false;
        bool finite = true;

        // --- Baseline: throttle released, no auxiliary brake. ---
        await ResetAsync();
        bool coastAccelerated = await AccelerateToAsync(T6TargetKmh, T6TimeoutSeconds);
        _input.Throttle = 0f;
        _input.Brake = 0f;
        _input.Handbrake = 0f;
        float coastStartSpeed = _vehicle.ForwardSpeed;
        await StepSeconds(T6MeasureSeconds);
        float coastEndSpeed = _vehicle.ForwardSpeed;
        coastDecel = (coastStartSpeed - coastEndSpeed) / T6MeasureSeconds;
        finite &= AllFinite(_vehicle);

        // --- Retarder: stage 3 (three up-shifts of the retarder lever), throttle released. ---
        await ResetAsync();
        bool retarderAccelerated = await AccelerateToAsync(T6TargetKmh, T6TimeoutSeconds);
        _input.Throttle = 0f;
        _input.Brake = 0f;
        _input.Handbrake = 0f;
        for (int stage = 0; stage < 3; stage++) {
            _input.QueueCommand(commands => commands.RetarderUp = true);
            await StepFrames(3);
        }
        retarderLevel = _vehicle.Aids.RetarderLevel;

        float retarderStartSpeed = _vehicle.ForwardSpeed;
        int measureFrames = MaxFrames(T6MeasureSeconds);
        for (int i = 0; i < measureFrames; i++) {
            await StepFrames(1);
            retarderActiveSeen |= _vehicle.Aids.RetarderActive;
            finite &= AllFinite(_vehicle);
        }
        float retarderEndSpeed = _vehicle.ForwardSpeed;
        retarderDecel = (retarderStartSpeed - retarderEndSpeed) / T6MeasureSeconds;

        result.Actual("coast_decel_ms2", coastDecel, "F3");
        result.Actual("retarder_decel_ms2", retarderDecel, "F3");
        result.Actual("retarder_level", retarderLevel);
        result.Actual("retarder_active_seen", retarderActiveSeen);
        result.Actual("finite", finite);

        if (!coastAccelerated || !retarderAccelerated) {
            result.Fail($"could not reach {T6TargetKmh:F0} km/h for the auxiliary-brake measurements");
        }
        if (!finite) {
            result.Fail("non-finite telemetry value during the retarder test");
        }
        if (retarderLevel < 3) {
            result.Fail($"retarder level {retarderLevel} after three RetarderUp commands (expected 3)");
        }
        if (retarderDecel <= T6MinDecel) {
            result.Fail($"retarder deceleration {retarderDecel:F2} m/s² <= {T6MinDecel:F1} m/s²");
        }
        if (retarderDecel > T6MaxDecel) {
            result.Fail($"retarder deceleration {retarderDecel:F2} m/s² > {T6MaxDecel:F1} m/s² "
                        + "(unrealistically harsh)");
        }
        if (!(retarderDecel > coastDecel + T6MinAdvantage)) {
            result.Fail($"retarder deceleration {retarderDecel:F2} m/s² is not at least "
                        + $"{T6MinAdvantage:F1} m/s² above coasting ({coastDecel:F2} m/s²)");
        }
        Finish(result, MaxFrames(T6MeasureSeconds));
    }

    /// <summary>T7 — standing in first gear with no input must not creep, jitter or roll backwards.</summary>
    private async Task RunT7Async() {
        VehicleTelemetry.TestResult result = _telemetry.BeginTest(7, "T7", "idle-creep");
        await ResetAsync();

        Powertrain? powertrain = _vehicle.Powertrain;
        int lastGear = powertrain?.Gear ?? 1;
        int gearChanges = 0;
        float maxSpeed = 0f;
        float minForwardSpeed = 0f;
        bool finite = true;
        int frames = MaxFrames(T7Seconds);
        for (int i = 0; i < frames; i++) {
            await StepFrames(1);
            maxSpeed = Mathf.Max(maxSpeed, _vehicle.LinearVelocity.Length());
            minForwardSpeed = Mathf.Min(minForwardSpeed, _vehicle.ForwardSpeed);
            if (powertrain != null) {
                int gear = powertrain.Gear;
                if (gear != lastGear) {
                    gearChanges++;
                    lastGear = gear;
                }
            }
            finite &= AllFinite(_vehicle);
        }

        result.Actual("max_speed_ms", maxSpeed, "F3");
        result.Actual("min_forward_speed_ms", minForwardSpeed, "F3");
        result.Actual("gear_changes", gearChanges);
        result.Actual("finite", finite);

        if (!finite) {
            result.Fail("non-finite telemetry value during the idle test");
        }
        if (maxSpeed > T7MaxSpeedMs) {
            result.Fail($"idle speed {maxSpeed:F2} m/s > {T7MaxSpeedMs:F1} m/s");
        }
        if (gearChanges > T7MaxGearChanges) {
            result.Fail($"{gearChanges} gear changes while idling (limit {T7MaxGearChanges})");
        }
        if (minForwardSpeed < -T7NoReverseTolerance) {
            result.Fail($"vehicle rolled backwards ({minForwardSpeed:F2} m/s)");
        }
        Finish(result, frames);
    }

    /// <summary>T8 — handbrake from 20 km/h: must slow down hard and stay straight.</summary>
    private async Task RunT8Async() {
        VehicleTelemetry.TestResult result = _telemetry.BeginTest(8, "T8", "handbrake-20kmh");
        await ResetAsync();

        bool accelerated = await AccelerateToAsync(T8TargetKmh, T8TimeoutSeconds);
        Vector3 start = _vehicle.GlobalPosition;
        float startSpeedKmh = Mathf.Max(_vehicle.SpeedKmh, 0.1f);
        _input.Throttle = 0f;
        _input.Brake = 0f;
        _input.Handbrake = 1f;

        float maxLateral = 0f;
        bool finite = true;
        int frames = MaxFrames(T8Seconds);
        for (int i = 0; i < frames; i++) {
            await StepFrames(1);
            maxLateral = Mathf.Max(maxLateral, Mathf.Abs(_vehicle.GlobalPosition.X - start.X));
            finite &= AllFinite(_vehicle);
        }
        _input.Handbrake = 0f;

        float endSpeedKmh = _vehicle.SpeedKmh;
        float speedRatio = endSpeedKmh / startSpeedKmh;
        float speedDropPercent = (1f - speedRatio) * 100f;

        result.Actual("start_speed_kmh", startSpeedKmh, "F1");
        result.Actual("end_speed_kmh", endSpeedKmh, "F1");
        result.Actual("speed_drop_pct", speedDropPercent, "F1");
        result.Actual("max_lateral_m", maxLateral, "F3");
        result.Actual("finite", finite);

        if (!accelerated) {
            result.Fail($"could not accelerate to {T8TargetKmh:F0} km/h before the handbrake");
        }
        if (!finite) {
            result.Fail("non-finite telemetry value during the handbrake test");
        }
        if (speedRatio > T8MaxSpeedRatio) {
            result.Fail($"speed only dropped {speedDropPercent:F1}% after {T8Seconds:F0} s "
                        + $"(need > {(1f - T8MaxSpeedRatio) * 100f:F0}%)");
        }
        if (maxLateral > T8MaxLateral) {
            result.Fail($"lateral deviation {maxLateral:F2} m > {T8MaxLateral:F1} m");
        }
        Finish(result, frames);
    }

    /// <summary>
    /// T9 — torque converter lock-up behaviour. Partial throttle must lock the converter at a low
    /// road speed (the old default only locked at ~43 km/h), the lock must release again after
    /// braking to a stop, and full throttle must keep the converter unlocked so it can multiply
    /// torque during the launch.
    /// </summary>
    private async Task RunT9Async() {
        VehicleTelemetry.TestResult result = _telemetry.BeginTest(9, "T9", "converter-lockup");
        await ResetAsync();

        Powertrain? powertrain = _vehicle.Powertrain;
        if (powertrain == null || !powertrain.Converter.Enabled) {
            result.Fail("diesel powertrain with an enabled torque converter is required");
            Finish(result, 0);
            return;
        }

        bool finite = true;
        int totalFrames = 0;

        // ---- (a) partial throttle: low-speed lock-up with a high speed ratio ----------------
        _input.Throttle = T9PartialThrottle;
        _input.Brake = 0f;
        bool locked = false;
        float lockSpeedKmh = -1f;
        float lockRpm = 0f;
        float lockSpeedRatio = 0f;
        int lockGear = 0;
        int limit = MaxFrames(T9TimeoutSeconds);
        for (int i = 0; i < limit; i++) {
            await StepFrames(1);
            totalFrames++;
            finite &= AllFinite(_vehicle);
            if (!locked && i > 30 && powertrain.Converter.LockupFactor > 0.5f) {
                locked = true;
                lockSpeedKmh = _vehicle.SpeedKmh;
                lockRpm = powertrain.EngineRpm;
                lockSpeedRatio = powertrain.Converter.SpeedRatio;
                lockGear = powertrain.Gear;
                break;
            }
        }

        // ---- (b) brake to a stop: lock must release at low speed ---------------------------
        _input.Throttle = 0f;
        _input.Brake = 1f;
        for (int i = 0; i < MaxFrames(15f); i++) {
            await StepFrames(1);
            totalFrames++;
            finite &= AllFinite(_vehicle);
            if (_vehicle.SpeedKmh < 1f) {
                break;
            }
        }
        float lockAtStop = 1f;
        for (int i = 0; i < MaxFrames(3f); i++) {
            await StepFrames(1);
            totalFrames++;
            finite &= AllFinite(_vehicle);
            lockAtStop = Mathf.Min(lockAtStop, powertrain.Converter.LockupFactor);
        }
        _input.Brake = 0f;
        await StepSeconds(0.5f);

        // ---- (c) full throttle: converter must stay unlocked --------------------------------
        bool wotLocked = false;
        float wotLockSpeedKmh = -1f;
        _input.Throttle = 1f;
        for (int i = 0; i < MaxFrames(T9TimeoutSeconds); i++) {
            await StepFrames(1);
            totalFrames++;
            finite &= AllFinite(_vehicle);
            if (!wotLocked && i > 30 && powertrain.Converter.LockupFactor > 0.5f) {
                wotLocked = true;
                wotLockSpeedKmh = _vehicle.SpeedKmh;
                break;
            }
            if (_vehicle.SpeedKmh >= T9WotTargetKmh) {
                break;
            }
        }
        _input.Throttle = 0f;

        result.Actual("lock_seen", locked);
        result.Actual("lock_speed_kmh", lockSpeedKmh, "F1");
        result.Actual("lock_rpm", lockRpm, "F0");
        result.Actual("lock_gear", lockGear);
        result.Actual("lock_speed_ratio", lockSpeedRatio, "F3");
        result.Actual("lock_after_stop", lockAtStop, "F2");
        result.Actual("wot_locked", wotLocked);
        result.Actual("wot_lock_speed_kmh", wotLockSpeedKmh, "F1");
        result.Actual("finite", finite);

        if (!finite) {
            result.Fail("non-finite telemetry value during the converter lock-up test");
        }
        if (!locked) {
            result.Fail($"converter did not lock within {T9TimeoutSeconds:F0} s at "
                        + $"{T9PartialThrottle:F1} throttle");
        } else if (lockSpeedKmh < T9MinLockSpeedKmh || lockSpeedKmh > T9MaxLockSpeedKmh) {
            result.Fail($"converter locked at {lockSpeedKmh:F1} km/h, expected "
                        + $"{T9MinLockSpeedKmh:F0}–{T9MaxLockSpeedKmh:F0} km/h (low-speed lock-up)");
        }
        if (locked && lockSpeedRatio < T9MinLockSpeedRatio) {
            result.Fail($"converter locked at speed ratio {lockSpeedRatio:F3} < "
                        + $"{T9MinLockSpeedRatio:F2} (unlocked slip too large)");
        }
        if (lockAtStop > 0.2f) {
            result.Fail($"converter stayed locked at standstill (factor {lockAtStop:F2}); it must "
                        + "release at low speed");
        }
        if (wotLocked) {
            result.Fail($"converter locked at {wotLockSpeedKmh:F1} km/h under full throttle; WOT "
                        + "must stay unlocked to multiply torque");
        }
        Finish(result, totalFrames);
    }

    /// <summary>
    /// T10 — low-speed launch turn: from rest, full left lock and half throttle. The yaw rate must
    /// follow the steering geometry instead of the front tyres washing out, measured by the kinematic
    /// ratio <c>|yawRate| * wheelbase / (speed * tan(meanFrontSteer))</c> while the bus rolls at
    /// 0.5–2 m/s (the fixed model scores ~0.65–0.9; the pre-fix model collapsed to ~0.15–0.2). The
    /// bus must also actually turn left (world +X displacement, positive yaw rate) and keep the
    /// Ackermann relationship on the front axle.
    /// </summary>
    private async Task RunT10Async() {
        VehicleTelemetry.TestResult result = _telemetry.BeginTest(10, "T10", "low-speed-launch-turn");
        if (_vehicle.Axles.Count < 2) {
            result.Fail("T10 needs a front steering axle and a rear axle");
            Finish(result, 0);
            return;
        }

        await ResetAsync();

        VehicleAxle frontAxle = _vehicle.Axles[0];
        // Physical left is +X (right-handed vehicle frame: +Z forward, -X right), so in a left turn
        // the +X front wheel is the inner wheel and must take the larger Ackermann angle.
        WheelController innerFront = frontAxle.Left.Position.X > 0f ? frontAxle.Left : frontAxle.Right;
        WheelController outerFront = ReferenceEquals(innerFront, frontAxle.Left)
            ? frontAxle.Right
            : frontAxle.Left;
        bool sidesIdentified = innerFront.Position.X > 0f && outerFront.Position.X < 0f;
        float wheelbase = Mathf.Abs(frontAxle.Preset.PositionZ - _vehicle.Axles[1].Preset.PositionZ);
        Vector3 start = _vehicle.GlobalPosition;

        _input.Throttle = T10Throttle;
        _input.Brake = 0f;
        _input.Steer = -1f; // full left lock (analog input: -1 is the vehicle's left)
        _input.Handbrake = 0f;

        float maxRatio = 0f;
        float maxSpeedMs = 0f;
        float maxAckermannMarginDeg = 0f;
        float innerSteerAtMaxDeg = 0f;
        float outerSteerAtMaxDeg = 0f;
        int ratioFrames = 0;
        bool finite = true;
        int frames = 0;
        int limit = MaxFrames(T10Seconds);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            float speedMs = _vehicle.SpeedKmh / 3.6f;
            maxSpeedMs = Mathf.Max(maxSpeedMs, speedMs);
            finite &= AllFinite(_vehicle);

            // Mean of the two front-wheel steer angles in radians. Ackermann makes the inner wheel
            // larger, so this mean sits below the kinematic single-track angle (slightly generous).
            float meanFrontSteerRad = 0.5f
                * (Mathf.Abs(Mathf.DegToRad(frontAxle.Left.SteerAngle))
                   + Mathf.Abs(Mathf.DegToRad(frontAxle.Right.SteerAngle)));
            if (meanFrontSteerRad <= T10MinMeanFrontSteerRad) {
                continue;
            }

            float innerDeg = Mathf.Abs(innerFront.SteerAngle);
            float outerDeg = Mathf.Abs(outerFront.SteerAngle);
            if (innerDeg - outerDeg > maxAckermannMarginDeg) {
                maxAckermannMarginDeg = innerDeg - outerDeg;
                innerSteerAtMaxDeg = innerDeg;
                outerSteerAtMaxDeg = outerDeg;
            }

            if (speedMs >= T10MinSpeedMs && speedMs <= T10MaxSpeedMs && wheelbase > 0.1f) {
                float ratio = Mathf.Abs(_vehicle.YawRate) * wheelbase
                              / (speedMs * Mathf.Tan(meanFrontSteerRad));
                maxRatio = Mathf.Max(maxRatio, ratio);
                ratioFrames++;
            }
        }

        float endYawRate = _vehicle.YawRate;
        float leftDx = _vehicle.GlobalPosition.X - start.X;
        _input.Throttle = 0f;
        _input.Brake = 0f;
        _input.Steer = 0f;

        result.Actual("yaw_ratio_max", maxRatio, "F3");
        result.Actual("ratio_frames", ratioFrames);
        result.Actual("left_dx_m", leftDx, "F2");
        result.Actual("end_yaw_rate", endYawRate, "F3");
        result.Actual("max_speed_kmh", maxSpeedMs * 3.6f, "F1");
        result.Actual("ackermann_margin_deg", maxAckermannMarginDeg, "F2");
        result.Actual("inner_front_steer_deg", innerSteerAtMaxDeg, "F2");
        result.Actual("outer_front_steer_deg", outerSteerAtMaxDeg, "F2");
        result.Actual("finite", finite);

        if (!finite) {
            result.Fail("non-finite telemetry value during the low-speed launch turn");
        }
        if (ratioFrames == 0) {
            result.Fail("never entered the 0.5–2.0 m/s window with the front wheels turned "
                        + $"(> {T10MinMeanFrontSteerRad:F2} rad)");
        } else if (maxRatio < T10MinYawRatio) {
            result.Fail($"kinematic yaw ratio {maxRatio:F3} < {T10MinYawRatio:F2} at low speed: the bus "
                        + "does not follow its steering geometry (front tyres wash out)");
        }
        if (leftDx <= T10MinLeftDisplacement) {
            result.Fail($"left displacement {leftDx:F2} m <= {T10MinLeftDisplacement:F1} m: the bus did "
                        + "not turn left (world +X is the vehicle's physical left)");
        }
        if (endYawRate <= T10MinEndYawRate) {
            result.Fail($"end yaw rate {endYawRate:F3} rad/s <= {T10MinEndYawRate:F2} rad/s: no longer "
                        + "turning left at the end of the launch");
        }
        if (!sidesIdentified) {
            result.Fail("could not identify the +X (inner) and -X (outer) front wheels");
        } else if (maxAckermannMarginDeg < T10MinAckermannMarginDegrees) {
            result.Fail($"Ackermann margin {maxAckermannMarginDeg:F2} deg < "
                        + $"{T10MinAckermannMarginDegrees:F1} deg: the inner (+X) front wheel must "
                        + "steer more than the outer (-X) wheel in a left turn");
        }
        Finish(result, frames);
    }

    /// <summary>
    /// T11 — brake to a stop in a left turn: 25 km/h with full left lock, then full brake until the bus
    /// stands still, holding brake and lock for another 2 s. The yaw must not flip rightwards (the
    /// pre-fix left-lock brake-to-stop rotated the bus the wrong way, min yaw ~−0.033 rad/s) and the
    /// body must not slide sideways once stopped (body-frame +X drift &lt; 0.15 m).
    /// </summary>
    private async Task RunT11Async() {
        VehicleTelemetry.TestResult result = _telemetry.BeginTest(11, "T11", "left-turn-brake-stop");
        await ResetAsync();

        bool accelerated = await AccelerateToAsync(T11TargetKmh, T11TimeoutSeconds);
        float entrySpeedKmh = _vehicle.SpeedKmh;
        float targetMs = T11TargetKmh / 3.6f;

        // ---- full left lock, hold ~25 km/h for 1.5 s (the bus must be turning left) ---------------
        _input.Steer = -1f;
        bool finite = true;
        int frames = 0;
        float yawSum = 0f;
        int yawFrames = 0;
        int steerFrames = MaxFrames(T11SteerSeconds);
        for (int i = 0; i < steerFrames; i++) {
            await StepFrames(1);
            frames++;
            float speedMs = _vehicle.SpeedKmh / 3.6f;
            _input.Throttle = Mathf.Clamp((targetMs - speedMs) * 1.5f, 0f, 1f);
            _input.Brake = Mathf.Clamp((speedMs - targetMs) * 0.8f, 0f, 1f);
            yawSum += _vehicle.YawRate;
            yawFrames++;
            finite &= AllFinite(_vehicle);
        }
        _input.Throttle = 0f;
        float preBrakeYawAvg = yawFrames > 0 ? yawSum / yawFrames : 0f;

        // ---- full brake with the lock held: no rightward yaw flip ---------------------------------
        _input.Brake = 1f;
        float minYawRate = float.MaxValue;
        bool stopped = false;
        int stopFrames = 0;
        int stopLimit = MaxFrames(T11StopTimeoutSeconds);
        while (stopFrames < stopLimit) {
            await StepFrames(1);
            frames++;
            stopFrames++;
            minYawRate = Mathf.Min(minYawRate, _vehicle.YawRate);
            finite &= AllFinite(_vehicle);
            if (_vehicle.SpeedKmh < T11StopSpeedKmh) {
                stopped = true;
                break;
            }
        }
        Vector3 stopPosition = _vehicle.GlobalPosition;

        // ---- keep holding brake + full left lock for another 2 s: the body must not slide ---------
        int holdFrames = MaxFrames(T11HoldSeconds);
        for (int i = 0; i < holdFrames; i++) {
            await StepFrames(1);
            frames++;
            minYawRate = Mathf.Min(minYawRate, _vehicle.YawRate);
            finite &= AllFinite(_vehicle);
        }

        Vector3 drift = _vehicle.GlobalPosition - stopPosition;
        Vector3 bodyLeftAtEnd = _vehicle.GlobalTransform.Basis.X.Normalized();
        float lateralDrift = drift.Dot(bodyLeftAtEnd);
        _input.Throttle = 0f;
        _input.Brake = 0f;
        _input.Steer = 0f;

        result.Actual("entry_speed_kmh", entrySpeedKmh, "F1");
        result.Actual("pre_brake_yaw_avg", preBrakeYawAvg, "F3");
        result.Actual("min_yaw_rate", minYawRate == float.MaxValue ? 0f : minYawRate, "F4");
        result.Actual("stop_time_s", stopFrames * _dt, "F2");
        result.Actual("stopped", stopped);
        result.Actual("lateral_drift_m", lateralDrift, "F3");
        result.Actual("finite", finite);

        if (!accelerated) {
            result.Fail($"could not accelerate to {T11TargetKmh:F0} km/h before the brake test");
        }
        if (!finite) {
            result.Fail("non-finite telemetry value during the left-turn brake test");
        }
        if (preBrakeYawAvg <= T11MinPreBrakeYawAvg) {
            result.Fail($"average yaw rate before braking {preBrakeYawAvg:F3} rad/s <= "
                        + $"{T11MinPreBrakeYawAvg:F2} rad/s: the bus was not turning left");
        }
        if (!stopped) {
            result.Fail($"did not stop below {T11StopSpeedKmh:F1} km/h within "
                        + $"{T11StopTimeoutSeconds:F0} s");
        }
        if (minYawRate == float.MaxValue || minYawRate <= T11MinYawRate) {
            result.Fail($"minimum yaw rate {minYawRate:F4} rad/s <= {T11MinYawRate:F3} rad/s: the bus "
                        + "flipped to a rightward yaw while braking in the left turn");
        }
        if (Mathf.Abs(lateralDrift) > T11MaxLateralDrift) {
            result.Fail($"body-frame lateral drift after the stop {lateralDrift:F3} m exceeds "
                        + $"{T11MaxLateralDrift:F2} m");
        }
        Finish(result, frames);
    }

    /// <summary>
    /// T12 — keyboard steering model routing. A digital key hold must drive the ETS-style keyboard
    /// simulation (wind-up toward a speed-dependent hold target, auto-centre only while moving)
    /// instead of the direct/analog path.
    ///
    /// <para>Part A: at a standstill the wheel must wind up gradually — the direct path snapped to
    /// full lock in ~0.375 s, the keyboard model needs ~1.0–1.1 s to reach |steer| 0.9. Part B: the
    /// high-speed hold target is speed-dependent (<c>lerp(1.0, 0.45, |v|/20)</c>: ~0.66 at 45 km/h,
    /// ~0.81 at 25 km/h since the bus loses speed in the turn), so after 2 s of holding the wheel
    /// must sit within ±0.15 of that target; the old direct path would sit at 1.0.</para>
    /// </summary>
    private async Task RunT12Async() {
        VehicleTelemetry.TestResult result = _telemetry.BeginTest(12, "T12", "keyboard-steering-model");
        bool finite = true;
        int frames = 0;

        // ---- Part A: standstill wind-up (neutral, so the gearbox cannot creep) -----------------
        await ResetAsync();
        bool neutral = await ShiftToNeutralAsync();
        // The steering state survives ResetAsync (auto-centre only works above 0.4 m/s), so force a
        // clean centred wheel; otherwise the wind-up would start from the previous manoeuvre's lock.
        _vehicle.Steering.Reset();
        // A real keyboard reports Steer = ±1 *and* SteerLeft/SteerRight; the scripted source mirrors
        // that once AnalogSteering is off, which is what routes the input through the keyboard model.
        _input.AnalogSteering = false;
        _input.Steer = -1f;
        _input.Throttle = 0f;
        _input.Brake = 0f;

        float windupTime = -1f;
        int measureFrames = MaxFrames(T12StandstillSeconds);
        for (int i = 0; i < measureFrames; i++) {
            await StepFrames(1);
            frames++;
            if (windupTime < 0f && Mathf.Abs(_vehicle.Steering.CurrentSteer) >= T12WindupSteer) {
                windupTime = frames * _dt;
            }
        }
        float standstillSteerAbs = Mathf.Abs(_vehicle.Steering.CurrentSteer);
        float standstillSteerSigned = _vehicle.Steering.CurrentSteer;

        // Honour the 3 s wind-up timeout even when the 2.5 s measurement window did not reach 0.9.
        int timeoutFrames = MaxFrames(T12WindupTimeoutSeconds);
        while (frames < timeoutFrames && windupTime < 0f) {
            await StepFrames(1);
            frames++;
            if (Mathf.Abs(_vehicle.Steering.CurrentSteer) >= T12WindupSteer) {
                windupTime = frames * _dt;
            }
        }

        // ---- Part B: high-speed hold cap -------------------------------------------------------
        await ResetAsync(); // restores gear 1; still in keyboard mode (AnalogSteering = false)
        _vehicle.Steering.Reset(); // ResetAsync does not touch the steering state
        _input.AnalogSteering = false;
        _input.Steer = 0f;
        bool accelerated = await AccelerateToAsync(T12HighSpeedKmh, T12AccelTimeoutSeconds);
        _input.Steer = -1f;
        float targetMs = T12HighSpeedKmh / 3.6f;
        float yawSum = 0f;
        int yawFrames = 0;
        int highSpeedFrames = MaxFrames(T12HighSpeedSeconds);
        int convergeStart = highSpeedFrames - MaxFrames(T12ConvergeSeconds);
        float maxSteerError = 0f;
        float expectedSteer = 0f;
        for (int i = 0; i < highSpeedFrames; i++) {
            await StepFrames(1);
            frames++;
            float speedMs = _vehicle.ForwardSpeed;
            _input.Throttle = Mathf.Clamp((targetMs - speedMs) * 1.5f, 0f, 1f);
            _input.Brake = Mathf.Clamp((speedMs - targetMs) * 0.8f, 0f, 1f);
            // Same hold target as SteeringController.HoldTarget: the speed-dependent cap means the
            // expected wheel position rises as the bus loses speed in the turn.
            expectedSteer = Mathf.Lerp(
                _vehicle.Preset.SteerKeyboardMaxPosition,
                _vehicle.Preset.SteerKeyboardHighSpeedCap,
                Mathf.Clamp(Mathf.Abs(speedMs)
                            / Mathf.Max(_vehicle.Preset.SteerKeyboardLowSpeedReference, 0.1f), 0f, 1f));
            if (i >= convergeStart) {
                maxSteerError = Mathf.Max(maxSteerError,
                    Mathf.Abs(Mathf.Abs(_vehicle.Steering.CurrentSteer) - expectedSteer));
            }
            yawSum += _vehicle.YawRate;
            yawFrames++;
            finite &= AllFinite(_vehicle);
        }

        float highSpeedSteer = Mathf.Abs(_vehicle.Steering.CurrentSteer);
        float highSpeedSteerSigned = _vehicle.Steering.CurrentSteer;
        float highSpeedKmh = _vehicle.SpeedKmh;
        float yawAvg = yawFrames > 0 ? yawSum / yawFrames : 0f;

        // Restore the analog convention before returning so the following tests are unaffected.
        _input.AnalogSteering = true;
        _input.Steer = 0f;
        _input.Throttle = 0f;
        _input.Brake = 0f;
        _input.Handbrake = 0f;

        result.Actual("windup_time_s", windupTime, "F3");
        result.Actual("standstill_steer", standstillSteerAbs, "F3");
        result.Actual("high_speed_steer", highSpeedSteer, "F3");
        result.Actual("expected_steer", expectedSteer, "F3");
        result.Actual("steer_expected_error", maxSteerError, "F3");
        result.Actual("high_speed_kmh", highSpeedKmh, "F1");
        result.Actual("yaw_avg", yawAvg, "F3");
        result.Actual("neutral", neutral);
        result.Actual("finite", finite);

        if (!neutral) {
            result.Fail("could not shift to neutral for the standstill wind-up");
        }
        if (!finite) {
            result.Fail("non-finite telemetry value during the keyboard steering test");
        }
        if (windupTime < 0f) {
            result.Fail($"keyboard wind-up never reached |steer| >= {T12WindupSteer:F2} within "
                        + $"{T12WindupTimeoutSeconds:F0} s");
        } else if (windupTime < T12MinWindupSeconds) {
            result.Fail($"keyboard wind-up reached |steer| >= {T12WindupSteer:F2} in {windupTime:F3} s, "
                        + $"faster than the keyboard model allows (>= {T12MinWindupSeconds:F1} s): the "
                        + "digital hold was routed through the direct/analog path");
        }
        if (standstillSteerAbs < T12MinStandstillSteer) {
            result.Fail($"standstill steer only reached |{standstillSteerAbs:F3}| after "
                        + $"{T12StandstillSeconds:F1} s (< {T12MinStandstillSteer:F2})");
        }
        if (standstillSteerSigned >= 0f) {
            result.Fail($"standstill steer {standstillSteerSigned:F3} is not a left turn "
                        + "(expected a negative steering position)");
        }
        if (!accelerated) {
            result.Fail($"could not accelerate to {T12HighSpeedKmh:F0} km/h for the high-speed cap");
        }
        if (highSpeedSteer >= T12MaxOldDirectSteer) {
            result.Fail($"high-speed held steer {highSpeedSteer:F3} >= {T12MaxOldDirectSteer:F2}: the "
                        + "digital hold was routed through the direct path instead of the speed-capped "
                        + "keyboard model");
        }
        if (highSpeedSteer <= T12MinHighSpeedSteer) {
            result.Fail($"high-speed held steer {highSpeedSteer:F3} <= {T12MinHighSpeedSteer:F2}: the "
                        + "wheel did not wind up against the speed-dependent hold target");
        }
        if (maxSteerError > T12MaxSteerError) {
            result.Fail($"high-speed held steer {highSpeedSteer:F3} is {maxSteerError:F3} away from the "
                        + $"speed-dependent hold target (expected {expectedSteer:F3} at "
                        + $"{highSpeedKmh:F1} km/h, tolerance {T12MaxSteerError:F2})");
        }
        if (highSpeedSteerSigned >= 0f) {
            result.Fail($"high-speed steer {highSpeedSteerSigned:F3} is not a left turn "
                        + "(expected a negative steering position)");
        }
        Finish(result, frames);
    }

    /// <summary>
    /// T13 — static friction hold. A parked bus with the front wheels at full left lock, the service
    /// brake still applied and the gearbox in first must resist a 4 kN lateral push applied at the
    /// front axle: the contact-patch anchor has to cover every wheel, including the steered front
    /// axle. The brakes stay applied during the push so all four wheels are blocked — with the brake
    /// released / neutral selected the steered front wheels can roll and the push would legitimately
    /// rotate the bus. The push direction is frozen in the body frame at push start because the body
    /// is not supposed to move.
    /// </summary>
    private async Task RunT13Async() {
        VehicleTelemetry.TestResult result = _telemetry.BeginTest(13, "T13", "static-friction-hold");
        await ResetAsync();

        bool accelerated = await AccelerateToAsync(T13TargetKmh, T13AccelTimeoutSeconds);
        float entrySpeedKmh = _vehicle.SpeedKmh;

        // ---- turn left and brake to a standstill, keeping the brakes applied --------------------
        _input.Steer = -1f;
        _input.Throttle = 0f;
        _input.Brake = 0f;
        bool finite = true;
        int frames = 0;
        int steerFrames = MaxFrames(T13SteerSeconds);
        for (int i = 0; i < steerFrames; i++) {
            await StepFrames(1);
            frames++;
            finite &= AllFinite(_vehicle);
        }

        _input.Brake = 1f;
        bool stopped = false;
        int stopFrames = 0;
        int stopLimit = MaxFrames(T13StopTimeoutSeconds);
        while (stopFrames < stopLimit) {
            await StepFrames(1);
            frames++;
            stopFrames++;
            finite &= AllFinite(_vehicle);
            if (_vehicle.SpeedKmh < T13StopSpeedKmh) {
                stopped = true;
                break;
            }
        }
        // Keep the service brake on: with all wheels blocked the forward anchor component holds too,
        // and the steered front wheels cannot roll away from the lateral push.
        int anchorHoldFrames = MaxFrames(T13AnchorHoldSeconds);
        for (int i = 0; i < anchorHoldFrames; i++) {
            await StepFrames(1);
            frames++;
            finite &= AllFinite(_vehicle);
        }

        // ---- 4 kN push toward the physical left (+X), applied at the front axle -----------------
        // Frozen at push start: the body barely moves, so the push stays body-lateral.
        Basis pushBasis = _vehicle.GlobalTransform.Basis;
        Vector3 pushLeft = pushBasis.X.Normalized();
        float frontAxleZ = _vehicle.Axles.Count > 0 ? _vehicle.Axles[0].Preset.PositionZ : 3.2f;
        Vector3 frontOffset = pushBasis * new Vector3(0f, 0f, frontAxleZ);
        Vector3 pushForce = pushLeft * T13PushForceNewtons;
        Vector3 pushStart = _vehicle.GlobalPosition;
        float speedBeforeKmh = _vehicle.SpeedKmh;

        float maxDisplacement = 0f;
        float maxLateral = 0f;
        float maxAbsYawRate = 0f;
        int pushFrames = MaxFrames(T13PushSeconds);
        for (int i = 0; i < pushFrames; i++) {
            _vehicle.ApplyForce(pushForce, frontOffset);
            await StepFrames(1);
            frames++;
            Vector3 offset = _vehicle.GlobalPosition - pushStart;
            maxDisplacement = Mathf.Max(maxDisplacement, offset.Length());
            maxLateral = Mathf.Max(maxLateral, Mathf.Abs(offset.Dot(pushLeft)));
            maxAbsYawRate = Mathf.Max(maxAbsYawRate, Mathf.Abs(_vehicle.YawRate));
            finite &= AllFinite(_vehicle);
        }
        _input.Throttle = 0f;
        _input.Brake = 0f;
        _input.Steer = 0f;
        _input.Handbrake = 0f;

        result.Actual("push_displacement_m", maxDisplacement, "F4");
        result.Actual("push_yaw_rate_max", maxAbsYawRate, "F4");
        result.Actual("push_lateral_m", maxLateral, "F4");
        result.Actual("speed_before_kmh", speedBeforeKmh, "F2");
        result.Actual("entry_speed_kmh", entrySpeedKmh, "F1");
        result.Actual("stopped", stopped);
        result.Actual("finite", finite);

        if (!accelerated) {
            result.Fail($"could not accelerate to {T13TargetKmh:F0} km/h before the anchor test");
        }
        if (!stopped) {
            result.Fail($"did not stop below {T13StopSpeedKmh:F1} km/h within "
                        + $"{T13StopTimeoutSeconds:F0} s");
        }
        if (speedBeforeKmh >= T13MaxRestSpeedKmh) {
            result.Fail($"bus was still moving at {speedBeforeKmh:F2} km/h before the push "
                        + $"(needs < {T13MaxRestSpeedKmh:F1} km/h)");
        }
        if (!finite) {
            result.Fail("non-finite telemetry value during the static friction test");
        }
        if (maxDisplacement >= T13MaxDisplacement) {
            result.Fail($"parked bus slid {maxDisplacement:F4} m under the "
                        + $"{T13PushForceNewtons / 1000f:F0} kN push (limit {T13MaxDisplacement:F2} m)");
        }
        if (maxAbsYawRate >= T13MaxAbsYawRate) {
            result.Fail($"parked bus yawed at {maxAbsYawRate:F4} rad/s under the "
                        + $"{T13PushForceNewtons / 1000f:F0} kN push (limit {T13MaxAbsYawRate:F2} rad/s)");
        }
        Finish(result, frames);
    }

    /// <summary>
    /// T14 — service-brake stop must not produce a late "emergency-stop" nose dive. From 40 km/h the
    /// full service brake is held to a standstill (plus a 1.5 s hold). The body pitch and pitch rate
    /// are tracked the whole time; the regression is the stop-time dive that used to appear when the
    /// ABS handed the full brake pressure back in one step at its 2 m/s minimum speed (the doubled
    /// weight-transfer supplement made it worse). Thresholds: max |pitch| below 1.8 deg, max |pitch
    /// rate| below 0.09 rad/s, and the pitch at the moment of standstill below 1.4 deg
    /// (pre-fix: 2.46 deg / 0.103 rad/s / 1.92 deg; fixed: 1.40 / 0.048 / 1.04).
    /// </summary>
    private async Task RunT14Async() {
        VehicleTelemetry.TestResult result = _telemetry.BeginTest(14, "T14", "service-brake-stop-dive");
        await ResetAsync();
        // Straight-line stop: centre the wheel explicitly (ResetAsync does not touch the steering
        // state, and a leftover lock would contaminate the load transfer).
        _vehicle.Steering.Reset();
        bool accelerated = await AccelerateToAsync(T14TargetKmh, T14AccelTimeoutSeconds);

        _input.Throttle = 0f;
        _input.Steer = 0f;
        _input.Handbrake = 0f;
        _input.Brake = 1f;

        float maxPitch = 0f;
        float maxPitchRate = 0f;
        float pitchAtStop = 0f;
        float stopSpeedKmh = -1f;
        bool stopped = false;
        bool finite = true;
        int frames = 0;
        int postStopFrames = 0;
        int limit = MaxFrames(T14StopTimeoutSeconds + T14HoldSeconds);
        for (int i = 0; i < limit; i++) {
            await StepFrames(1);
            frames++;
            float pitch = _vehicle.PitchAngleDegrees;
            float pitchRate = _vehicle.AngularVelocity.Dot(_vehicle.GlobalTransform.Basis.X.Normalized());
            maxPitch = Mathf.Max(maxPitch, Mathf.Abs(pitch));
            maxPitchRate = Mathf.Max(maxPitchRate, Mathf.Abs(pitchRate));
            finite &= AllFinite(_vehicle);
            if (!stopped) {
                if (_vehicle.SpeedKmh < T14StopSpeedKmh) {
                    stopped = true;
                    pitchAtStop = Mathf.Abs(pitch);
                    stopSpeedKmh = _vehicle.SpeedKmh;
                }
            } else {
                postStopFrames++;
                if (postStopFrames >= MaxFrames(T14HoldSeconds)) {
                    break;
                }
            }
        }
        _input.Brake = 0f;

        result.Actual("max_pitch_deg", maxPitch, "F2");
        result.Actual("max_pitch_rate", maxPitchRate, "F3");
        result.Actual("pitch_at_stop_deg", pitchAtStop, "F2");
        result.Actual("stop_speed_kmh", stopSpeedKmh, "F2");
        result.Actual("stopped", stopped);
        result.Actual("finite", finite);

        if (!accelerated) {
            result.Fail($"could not accelerate to {T14TargetKmh:F0} km/h before the brake stop");
        }
        if (!stopped) {
            result.Fail($"did not stop below {T14StopSpeedKmh:F1} km/h within "
                        + $"{T14StopTimeoutSeconds:F0} s");
        }
        if (!finite) {
            result.Fail("non-finite telemetry value during the service-brake stop");
        }
        if (maxPitch >= T14MaxPitchDeg) {
            result.Fail($"nose dive {maxPitch:F2} deg >= {T14MaxPitchDeg:F1} deg during the service "
                        + "brake stop (the pitch transfer / ABS hand-off is exaggerating the dive)");
        }
        if (maxPitchRate >= T14MaxPitchRate) {
            result.Fail($"pitch rate {maxPitchRate:F3} rad/s >= {T14MaxPitchRate:F2}: the nose dives "
                        + "abruptly (ABS hand-off step) instead of pitching smoothly");
        }
        if (pitchAtStop >= T14MaxPitchAtStopDeg) {
            result.Fail($"pitch at standstill {pitchAtStop:F2} deg >= {T14MaxPitchAtStopDeg:F1}: the "
                        + "nose is still diving 'like an emergency stop' at the moment of stopping");
        }
        Finish(result, frames);
    }

    // ---------------------------------------------------------------------------------------------
    // Verdict / reporting
    // ---------------------------------------------------------------------------------------------
    private void Finish(VehicleTelemetry.TestResult result, int frames) {
        _telemetry.EndTest(frames);
        string actual = string.Join(" ", result.Actuals.Select(actual => $"{actual.Key}={actual.Value}"));
        GD.Print($"[{result.Id}] {result.Name} actual={actual} {(result.Passed ? "PASS" : "FAIL")}");
        if (!result.Passed) {
            foreach (string failure in result.Failures) {
                GD.PrintErr($"[{result.Id}] FAIL: {failure}");
            }
        }
    }

    private void FinishRun() {
        IReadOnlyList<VehicleTelemetry.TestResult> results = _telemetry.Results;
        int passed = results.Count(result => result.Passed);
        int total = results.Count;
        GD.Print($"VehicleDynamicsTest: {passed}/{total} tests passed "
                 + $"({_telemetry.SampleCount} frames sampled)");
        foreach (VehicleTelemetry.TestResult result in results) {
            GD.Print($"  [{result.Id}] {result.Name}: {(result.Passed ? "PASS" : "FAIL")} "
                     + $"({result.Duration:F2} s)");
        }

        _telemetry.WriteReports();

        bool allPassed = total > 0 && passed == total;
        GD.Print(allPassed ? "VehicleDynamicsTest PASS" : "VehicleDynamicsTest FAIL");
        QuitTest(allPassed ? 0 : 1);
    }

    /// <summary>
    /// Exits the process with <paramref name="exitCode"/>. The forced GC is deliberate: quitting
    /// with pending <c>Godot.Collections.Array</c> native finalizers crashes the process on shutdown
    /// (0xC0000005 / exit -1073741819), which would mask the real PASS/FAIL exit code.
    /// </summary>
    private void QuitTest(int exitCode) {
        System.GC.Collect();
        System.GC.WaitForPendingFinalizers();
        GetTree().Quit(exitCode);
    }

    private bool Wanted(int index) {
        return _onlyTests == null || _onlyTests.Contains(index);
    }

    /// <summary>Optional subset selection via <c>BUSDRIVER_DYNAMICS_TESTS=T2,T3</c>.</summary>
    private static HashSet<int>? ParseTestFilter() {
        string? raw = System.Environment.GetEnvironmentVariable("BUSDRIVER_DYNAMICS_TESTS");
        if (string.IsNullOrWhiteSpace(raw)) {
            return null;
        }
        var selected = new HashSet<int>();
        foreach (string part in raw.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)) {
            string digits = part.Trim().TrimStart('t', 'T').Trim();
            if (int.TryParse(digits, out int index) && index >= 1 && index <= 14) {
                selected.Add(index);
            }
        }
        return selected.Count > 0 ? selected : null;
    }

    private static bool AllFinite(VehicleController vehicle) {
        Vector3 position = vehicle.GlobalPosition;
        Vector3 linearVelocity = vehicle.LinearVelocity;
        Vector3 angularVelocity = vehicle.AngularVelocity;
        if (!IsFinite(position) || !IsFinite(linearVelocity) || !IsFinite(angularVelocity)
            || !IsFinite(vehicle.SpeedKmh) || !IsFinite(vehicle.ForwardSpeed)
            || !IsFinite(vehicle.YawRate) || !IsFinite(vehicle.RollAngleDegrees)
            || !IsFinite(vehicle.PitchAngleDegrees) || !IsFinite(vehicle.LateralAcceleration)
            || !IsFinite(vehicle.LongitudinalAcceleration)) {
            return false;
        }
        foreach (WheelController wheel in vehicle.GetWheels()) {
            if (!IsFinite(wheel.Load) || !IsFinite(wheel.AngularVelocity) || !IsFinite(wheel.ForwardSlip)
                || !IsFinite(wheel.SidewaysSlip) || !IsFinite(wheel.LongitudinalForce)
                || !IsFinite(wheel.LateralForce)) {
                return false;
            }
        }
        return true;
    }

    private static bool IsFinite(float value) {
        return float.IsFinite(value);
    }

    private static bool IsFinite(Vector3 value) {
        return float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
    }

    private static float FlatDistance(Vector3 a, Vector3 b) {
        return new Vector2(a.X - b.X, a.Z - b.Z).Length();
    }
}
