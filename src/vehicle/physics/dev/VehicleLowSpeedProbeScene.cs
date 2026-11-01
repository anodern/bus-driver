using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using BusDriver.Core.Vehicle.Powertrain;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Headless diagnostic probe for low-speed steering / tyre behaviour (see
/// <c>docs/driving-simulation.md</c> §4.1). It is a manual reproduction aid, not a pass/fail test —
/// the automated regressions are T10–T13 in <see cref="VehicleDynamicsTestScene"/>.
///
/// <list type="number">
/// <item><b>P1</b> standstill, service brake held, full left lock on the wheel — chassis must not drift.</item>
/// <item><b>P2</b> release the brake at idle (D, converter creep), wheel still at left lock — which way
///   does the bus move?</item>
/// <item><b>P3</b> launch from rest holding A, then throttle: does the bus turn left or push the steered
///   front wheels straight ahead?</item>
/// <item><b>P4</b> cruise at 20 km/h, then hold A: direction of the yaw and lateral displacement.</item>
/// <item><b>P5</b> 30 km/h left turn, brake to a stop, hold, release the brake with A held: which way
///   does the stopped bus drift?</item>
/// <item><b>P6</b> 15 km/h left turn, brake to a stop while still holding A: lateral velocity at stop.</item>
/// <item><b>P7</b> parked with full left lock, gear neutral, no brake: pure steering-at-rest drift.</item>
/// <item><b>P8</b> keyboard hold at standstill (digital A hold): wind-up time to 90% lock.</item>
/// <item><b>P9</b> keyboard hold at 45 km/h: speed-dependent hold cap (ETS-style), not full lock.</item>
/// <item><b>P10</b> static friction: parked at full left lock, 4 kN lateral push at the front axle.</item>
/// <item><b>P11</b> straight-line service-brake stop (S) from 40 km/h: frame-by-frame pitch / load /
///   hold diagnostics around the stop (the "nose dives sharply when nearly stopped" report).</item>
/// <item><b>P12</b> same stop with the handbrake (Space) for comparison.</item>
/// </list>
///
/// Logs one CSV-ish <c>PROBE,</c> line per 6 physics frames plus a <c>SUMMARY</c> line per phase. The
/// scenario uses <see cref="VehicleController.ReadPlayerInput"/> = false and writes
/// <see cref="VehicleController.Input"/> directly, so the keyboard model (steer = ±1, no analog axis)
/// is reproduced exactly; the steering controller therefore takes its direct slew path just as it
/// does for a real keyboard. Set <c>PROBE_VEHICLE=vehicle/driveable/remark1.sii</c> to load a real
/// SII vehicle through <see cref="VehicleLoader"/> instead of the code-built CityBus2Axle preset
/// (the PMG-aligned mount positions put the "_L" wheel on +X, the opposite of the code-built path).
/// </summary>
public partial class VehicleLowSpeedProbeScene : Node3D {
    private const float GroundSize = 4000f;

    private VehicleController _vehicle = null!;
    private float _dt = 1f / 60f;
    private double _simTime;
    private string _phase = "init";
    private int _sampleIndex;
    private readonly List<string> _lines = new();

    // Per-phase accumulator.
    private Vector3 _phaseStart;
    private float _phaseMaxSpeed;
    private float _phaseMaxAbsLateralVel;
    private float _phaseMinYaw;
    private float _phaseMaxYaw;
    private float _phaseMaxAbsFrontLatForce;
    private float _phaseMaxAbsSlipDeg;
    private float _phaseEndYawIntegral;

    public override async void _Ready() {
        try {
            await RunAsync();
        } catch (Exception e) {
            GD.PrintErr($"VehicleLowSpeedProbe: unhandled exception: {e}");
            QuitProbe(2);
        }
    }

    private async Task RunAsync() {
        _dt = 1f / Mathf.Max(Engine.PhysicsTicksPerSecond, 1);
        BuildWorld();
        await RawFrames(1);
        CreateVehicle();
        await RawFrames(2);
        await ResetAsync();
        PrintWheels("spawn");

        // Diagnostic shortcut: only the straight-line brake-stop phases (P11/P12), used when tuning
        // the pitch transfer / stop transient.
        if (System.Environment.GetEnvironmentVariable("PROBE_ONLY_BRAKESTOP") == "1") {
            await RunBrakeStopAsync("P11_service_brake_stop", serviceBrake: true);
            await RunBrakeStopAsync("P12_handbrake_stop", serviceBrake: false);
            GD.Print("VehicleLowSpeedProbe DONE");
            QuitProbe(0);
            return;
        }

        // ---- P1: standstill + full left lock, service brake held ------------------------------
        BeginPhase("P1_parked_steer_left", SamplesOn: true);
        SetInputs(throttle: 0f, brake: 1f, steerKeyboardLeft: true, handbrake: 0f);
        await StepSeconds(2.5f);
        EndPhase("P1_parked_steer_left");

        // ---- P2: release the brake, idle creep in gear 1, wheel still at left lock ------------
        BeginPhase("P2_idle_creep_left", SamplesOn: true);
        SetInputs(throttle: 0f, brake: 0f, steerKeyboardLeft: true, handbrake: 0f);
        await StepSeconds(4f);
        EndPhase("P2_idle_creep_left");

        // ---- P3: launch from rest while holding A, then throttle ------------------------------
        await ResetAsync();
        BeginPhase("P3_launch_left", SamplesOn: true);
        SetInputs(throttle: 0f, brake: 0f, steerKeyboardLeft: true, handbrake: 0f);
        await StepSeconds(1f);
        SetInputs(throttle: 0.6f, brake: 0f, steerKeyboardLeft: true, handbrake: 0f);
        await StepSeconds(4f);
        EndPhase("P3_launch_left");

        // ---- P4: cruise at 20 km/h, then hold A -----------------------------------------------
        await ResetAsync();
        await AccelerateToAsync(20f, 30f);
        BeginPhase("P4_cruise_left_20kmh", SamplesOn: true);
        SetInputs(throttle: 0f, brake: 0f, steerKeyboardLeft: true, handbrake: 0f);
        for (int i = 0; i < MaxFrames(6f); i++) {
            float spd = _vehicle.ForwardSpeed;
            SetInputs(throttle: Mathf.Clamp((20f / 3.6f - spd) * 1.5f, 0f, 1f),
                brake: Mathf.Clamp((spd - 20f / 3.6f) * 0.8f, 0f, 1f),
                steerKeyboardLeft: true, handbrake: 0f);
            await StepFrames(1);
        }
        EndPhase("P4_cruise_left_20kmh");

        // ---- P5: turn left, stop, hold, release brake ----------------------------------------
        await ResetAsync();
        await AccelerateToAsync(30f, 40f);
        BeginPhase("P5_turn_stop_release", SamplesOn: true);
        SetInputs(throttle: 0.3f, brake: 0f, steerKeyboardLeft: true, handbrake: 0f);
        await StepSeconds(2f);
        // Brake to a stop, keep holding the wheel left.
        int brakeFrames = 0;
        while (_vehicle.SpeedKmh > 0.2f && brakeFrames < MaxFrames(12f)) {
            SetInputs(throttle: 0f, brake: 1f, steerKeyboardLeft: true, handbrake: 0f);
            await StepFrames(1);
            brakeFrames++;
        }
        GD.Print($"PROBE,{_phase},stopped_at_t={_simTime:F3},speed={_vehicle.SpeedKmh:F4}");
        SetInputs(throttle: 0f, brake: 1f, steerKeyboardLeft: true, handbrake: 0f);
        await StepSeconds(1f);
        Vector3 releasePos = _vehicle.GlobalPosition;
        // Release the brake, keep the wheel at full left lock: what happens to the stopped bus?
        SetInputs(throttle: 0f, brake: 0f, steerKeyboardLeft: true, handbrake: 0f);
        await StepSeconds(3f);
        Vector3 drift = _vehicle.GlobalPosition - releasePos;
        GD.Print($"PROBE,{_phase},release_drift,dx={drift.X:F4},dz={drift.Z:F4},"
                 + $"speed={_vehicle.SpeedKmh:F4},yawRate={_vehicle.YawRate:F5}");
        EndPhase("P5_turn_stop_release");

        // ---- P6: turn at 15 km/h then brake to a stop while still holding A -------------------
        await ResetAsync();
        await AccelerateToAsync(15f, 30f);
        BeginPhase("P6_brake_in_turn", SamplesOn: true);
        SetInputs(throttle: 0.3f, brake: 0f, steerKeyboardLeft: true, handbrake: 0f);
        await StepSeconds(1.5f);
        for (int i = 0; i < MaxFrames(12f) && _vehicle.SpeedKmh > 0.2f; i++) {
            SetInputs(throttle: 0f, brake: 1f, steerKeyboardLeft: true, handbrake: 0f);
            await StepFrames(1);
        }
        SetInputs(throttle: 0f, brake: 1f, steerKeyboardLeft: true, handbrake: 0f);
        await StepSeconds(2f);
        EndPhase("P6_brake_in_turn");

        // ---- P7: parked with the wheel at left lock, gear neutral, no brake ------------------
        // Pure "steering while standing still" drift, isolated from idle creep.
        await ResetAsync();
        await ShiftToNeutralAsync();
        Vector3 parkedPos = _vehicle.GlobalPosition;
        BeginPhase("P7_parked_neutral_steer_left", SamplesOn: true);
        SetInputs(throttle: 0f, brake: 0f, steerKeyboardLeft: true, handbrake: 0f);
        await StepSeconds(3f);
        Vector3 parkDrift = _vehicle.GlobalPosition - parkedPos;
        GD.Print($"PROBE,{_phase},parked_drift,dx={parkDrift.X:F4},dz={parkDrift.Z:F4},"
                 + $"speed={_vehicle.SpeedKmh:F4},yawRate={_vehicle.YawRate:F5}");
        EndPhase("P7_parked_neutral_steer_left");

        // ---- P8: keyboard hold model (standstill wind-up, then high-speed cap) ----------------
        // Vehicle has no InputSource here, so this exercises the digital-hold branch exactly like a
        // real keyboard (SteerLeft/SteerRight), not the analog axis.
        await ResetAsync();
        await ShiftToNeutralAsync();
        _vehicle.Steering.Reset();          // Start the wind-up from straight ahead
        BeginPhase("P8_keyboard_steer_hold", SamplesOn: true);
        SetInputs(0f, 0f, false, 0f);
        _vehicle.Input.SteerLeft = true;
        _vehicle.Input.SteerRight = false;
        float lockTime = -1f;
        for (int i = 0; i < MaxFrames(2.5f); i++) {
            await StepFrames(1);
            if (lockTime < 0f && Mathf.Abs(_vehicle.Steering.CurrentSteer) >= 0.9f) {
                lockTime = (i + 1) * _dt;
            }
        }
        GD.Print($"PROBE,{_phase},standstill,t90_steer_s={lockTime:F3},"
                 + $"steer={_vehicle.Steering.CurrentSteer:F3}");
        _vehicle.Input.SteerLeft = false;
        EndPhase("P8_keyboard_steer_hold");

        await ResetAsync();
        await AccelerateToAsync(45f, 45f);
        _vehicle.Steering.Reset();
        BeginPhase("P9_keyboard_steer_high_speed", SamplesOn: true);
        SetInputs(0f, 0f, false, 0f);
        _vehicle.Input.SteerLeft = true;
        for (int i = 0; i < MaxFrames(4f); i++) {
            float spd = _vehicle.ForwardSpeed;
            SetInputs(Mathf.Clamp((45f / 3.6f - spd) * 1.5f, 0f, 1f),
                Mathf.Clamp((spd - 45f / 3.6f) * 0.8f, 0f, 1f), false, 0f);
            _vehicle.Input.SteerLeft = true;
            await StepFrames(1);
        }
        float expectCap = Mathf.Lerp(1f, 0.45f, Mathf.Clamp(_vehicle.ForwardSpeed / 20f, 0f, 1f));
        GD.Print($"PROBE,{_phase},high_speed,steer={_vehicle.Steering.CurrentSteer:F3},"
                 + $"expected_cap={expectCap:F3},speed_kmh={_vehicle.SpeedKmh:F1},yaw={_vehicle.YawRate:F4}");
        _vehicle.Input.SteerLeft = false;
        EndPhase("P9_keyboard_steer_high_speed");

        // ---- P10: static friction hold, 4 kN lateral push at the front axle -------------------
        // The service brake stays applied: all four wheels are blocked, so every wheel's contact
        // patch can hold in any tangential direction (with free-rolling wheels the steered front
        // axle could legitimately roll away under a front-mounted push).
        await ResetAsync();
        await AccelerateToAsync(10f, 20f);
        SetInputs(throttle: 0.3f, brake: 0f, steerKeyboardLeft: true, handbrake: 0f);
        await StepSeconds(1f);
        for (int i = 0; i < MaxFrames(8f) && _vehicle.SpeedKmh > 0.2f; i++) {
            SetInputs(throttle: 0f, brake: 1f, steerKeyboardLeft: true, handbrake: 0f);
            await StepFrames(1);
        }
        SetInputs(throttle: 0f, brake: 1f, steerKeyboardLeft: true, handbrake: 0f);
        // Wait until the bus is genuinely at rest; the anchor needs a few frames below 0.03 m/s.
        for (int i = 0; i < MaxFrames(5f) && _vehicle.LinearVelocity.Length() > 0.01f; i++) {
            await StepFrames(1);
        }
        float speedBeforeKmh = _vehicle.SpeedKmh;
        BeginPhase("P10_static_friction_push", SamplesOn: true);
        Vector3 pushStart = _vehicle.GlobalPosition;
        float pushYawMax = 0f;
        Basis pushBasis = _vehicle.GlobalTransform.Basis;
        Vector3 pushForce = pushBasis.X.Normalized() * 4000f;
        Vector3 pushOffset = pushBasis * new Vector3(0f, 0f, 3.2f);
        for (int i = 0; i < MaxFrames(1.2f); i++) {
            SetInputs(throttle: 0f, brake: 1f, steerKeyboardLeft: true, handbrake: 0f);
            _vehicle.ApplyForce(pushForce, pushOffset);
            await StepFrames(1);
            pushYawMax = Mathf.Max(pushYawMax, Mathf.Abs(_vehicle.YawRate));
        }
        Vector3 pushDrift = _vehicle.GlobalPosition - pushStart;
        GD.Print($"PROBE,{_phase},push,displacement={pushDrift.Length():F4},"
                 + $"body_lateral={pushDrift.Dot(pushBasis.X):F4},max_yaw={pushYawMax:F4},"
                 + $"speed_before_kmh={speedBeforeKmh:F3}");
        EndPhase("P10_static_friction_push");

        // ---- P11: straight-line SERVICE-brake stop (S) ---------------------------------------
        await RunBrakeStopAsync("P11_service_brake_stop", serviceBrake: true);
        // ---- P12: straight-line HANDBRAKE stop (Space) ---------------------------------------
        await RunBrakeStopAsync("P12_handbrake_stop", serviceBrake: false);

        GD.Print("VehicleLowSpeedProbe DONE");
        QuitProbe(0);
    }

    /// <summary>
    /// Accelerate to 40 km/h and stop with either the service brake (S) or the handbrake (Space),
    /// logging the pitch transient frame by frame around the stop. This is the diagnostic for the
    /// "nose dives sharply at the moment of stopping with S but not with Space" report.
    /// </summary>
    private async Task RunBrakeStopAsync(string tag, bool serviceBrake) {
        await ResetAsync();
        // Straight-line stop: centre the steering wheel explicitly (ResetAsync does not touch the
        // steering state, and a leftover lock would contaminate slip/ABS/load transfer).
        _vehicle.Steering.Reset();
        await AccelerateToAsync(40f, 45f);
        SetInputs(0f, 0f, false, 0f);
        if (serviceBrake) {
            _vehicle.Input.Brake = 1f;
            _vehicle.Input.Handbrake = 0f;
        } else {
            _vehicle.Input.Brake = 0f;
            _vehicle.Input.Handbrake = 1f;
        }
        SetInputs(0f, serviceBrake ? 1f : 0f, false, serviceBrake ? 0f : 1f);

        float t = 0f;
        float maxPitch = 0f;
        float maxPitchRate = 0f;
        float maxPitchTorque = 0f;
        float minLongAccel = 0f;
        int logFrame = 0;
        for (int i = 0; i < MaxFrames(10f); i++) {
            await RawFrames(1);
            t += _dt;
            float speedKmh = _vehicle.SpeedKmh;
            float pitch = _vehicle.PitchAngleDegrees;
            float pitchRate = _vehicle.AngularVelocity.Dot(_vehicle.GlobalTransform.Basis.X.Normalized());
            maxPitch = Mathf.Max(maxPitch, pitch);
            maxPitchRate = Mathf.Max(maxPitchRate, Mathf.Abs(pitchRate));
            maxPitchTorque = Mathf.Max(maxPitchTorque, Mathf.Abs(_vehicle.PitchTransferTorque));
            minLongAccel = Mathf.Min(minLongAccel, _vehicle.SmoothedLongitudinalAccel);
            // Dense logging near the stop (the interesting transient), sparse otherwise.
            bool dense = speedKmh < 6f;
            if (dense || (logFrame++ % 12) == 0) {
                PrintBrakeStop(tag, t, speedKmh, pitch, pitchRate);
            }
            if (speedKmh < 0.05f && i > 10) {
                // Keep logging 1.5 s after the stop to see the suspension settle.
                for (int j = 0; j < MaxFrames(1.5f); j++) {
                    await RawFrames(1);
                    t += _dt;
                    maxPitch = Mathf.Max(maxPitch, _vehicle.PitchAngleDegrees);
                    float pr = _vehicle.AngularVelocity.Dot(_vehicle.GlobalTransform.Basis.X.Normalized());
                    maxPitchRate = Mathf.Max(maxPitchRate, Mathf.Abs(pr));
                    maxPitchTorque = Mathf.Max(maxPitchTorque, Mathf.Abs(_vehicle.PitchTransferTorque));
                    minLongAccel = Mathf.Min(minLongAccel, _vehicle.SmoothedLongitudinalAccel);
                    if (j < MaxFrames(0.4f) || (j % 3) == 0) {
                        PrintBrakeStop(tag, t, _vehicle.SpeedKmh, _vehicle.PitchAngleDegrees, pr);
                    }
                }
                break;
            }
        }
        GD.Print($"BSTOP_SUMMARY,{tag},max_pitch_deg={maxPitch:F2},max_abs_pitch_rate={maxPitchRate:F3},"
                 + $"max_abs_pitch_torque={maxPitchTorque:F0},min_smoothed_accel={minLongAccel:F2}");
        _vehicle.Input.Brake = 0f;
        _vehicle.Input.Handbrake = 0f;
    }

    private void PrintBrakeStop(string tag, float t, float speedKmh, float pitch, float pitchRate) {
        IReadOnlyList<WheelController> wheels = _vehicle.GetWheels();
        float frontLoad = wheels[0].Load + wheels[1].Load;
        float rearLoad = wheels[wheels.Count - 2].Load + wheels[wheels.Count - 1].Load;
        float frontSpring = 0.5f * (wheels[0].SpringLength + wheels[1].SpringLength);
        float rearSpring = 0.5f * (wheels[wheels.Count - 2].SpringLength + wheels[wheels.Count - 1].SpringLength);
        float frontLon = wheels[0].LongitudinalForce + wheels[1].LongitudinalForce;
        float rearLon = wheels[wheels.Count - 2].LongitudinalForce + wheels[wheels.Count - 1].LongitudinalForce;
        float frontHold = 0f;
        float rearHold = 0f;
        int holding = 0;
        foreach (WheelController wheel in wheels) {
            if (wheel.IsStaticFrictionHolding) {
                holding++;
            }
        }
        frontHold = wheels[0].StaticFrictionForce + wheels[1].StaticFrictionForce;
        rearHold = wheels[wheels.Count - 2].StaticFrictionForce + wheels[wheels.Count - 1].StaticFrictionForce;
        float frontBrake = wheels[0].BrakeTorque + wheels[1].BrakeTorque;
        float frontPark = wheels[0].ParkingBrakeTorque + wheels[1].ParkingBrakeTorque;
        GD.Print($"BSTOP,{tag},t={t:F3},speed={speedKmh:F3},fwd={_vehicle.ForwardSpeed:F4},"
                 + $"accel_sm={_vehicle.SmoothedLongitudinalAccel:F2},"
                 + $"pitch={pitch:F2},pitchRate={pitchRate:F3},pitchTorque={_vehicle.PitchTransferTorque:F0},"
                 + $"frontLoad={frontLoad:F0},rearLoad={rearLoad:F0},"
                 + $"frontSpring={frontSpring:F3},rearSpring={rearSpring:F3},"
                 + $"frontLon={frontLon:F0},rearLon={rearLon:F0},"
                 + $"frontBrake={frontBrake:F0},frontPark={frontPark:F0},"
                 + $"frontHold={frontHold:F0},rearHold={rearHold:F0},holding={holding},"
                 + $"p_bar={_vehicle.Brakes.BrakePressureBar:F2},reservoir={_vehicle.Brakes.ReservoirPressureBar:F2},"
                 + $"abs={(_vehicle.Aids.AbsActive ? 1 : 0)},absAct={_vehicle.Aids.AbsActivity:F2},"
                 + $"absWheels={_vehicle.Aids.AbsWheelCount},"
                 + $"modF={_vehicle.DrivingSystems.AbsModifierAt(0):F2},"
                 + $"modR={_vehicle.DrivingSystems.AbsModifierAt(wheels.Count - 2):F2},"
                 + $"slipF={wheels[0].SlipRatio:F3},slipR={wheels[wheels.Count - 2].SlipRatio:F3},"
                 + $"omegaF={wheels[0].AngularVelocity:F2},omegaR={wheels[wheels.Count - 2].AngularVelocity:F2},"
                 + $"brakeF={wheels[0].BrakeTorque:F0},brakeR={wheels[wheels.Count - 2].BrakeTorque:F0}");
    }

    // ---------------------------------------------------------------------------------------------
    // Scenario helpers
    // ---------------------------------------------------------------------------------------------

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
        string sii = System.Environment.GetEnvironmentVariable("PROBE_VEHICLE") ?? "";
        if (!string.IsNullOrWhiteSpace(sii)) {
            _vehicle = VehicleLoader.LoadFromSii(sii, this, groundY: 0f, readPlayerInput: false);
            GD.Print($"PROBE,vehicle,loaded_from_sii={sii}");
        } else {
            _vehicle = new VehicleController {
                Name = "ProbeBus",
                Preset = VehiclePresetFactory.CityBus2Axle(),
                ReadPlayerInput = false,
                AutoBuild = true,
            };
            AddChild(_vehicle);
            GD.Print("PROBE,vehicle,code_built=CityBus2Axle");
        }
        _vehicle.ReadPlayerInput = false;
        // Tuning override for the brake-stop diagnostics: PROBE_PITCH_GAIN=0|0.5|1 (default = preset).
        string gainEnv = System.Environment.GetEnvironmentVariable("PROBE_PITCH_GAIN") ?? "";
        if (float.TryParse(gainEnv, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float gain)) {
            _vehicle.Preset.PitchTransferGain = gain;
            GD.Print($"PROBE,pitch_gain_override={gain:F2}");
        }
        // Electrified vehicles need a drive selector + HV ready before the throttle does anything.
        if (_vehicle.Electric != null || _vehicle.Hybrid != null) {
            _vehicle.Selector = DriveSelector.Drive;
            GD.Print("PROBE,electrified_selector=Drive");
        }
        // ABS tuning overrides for the brake-stop diagnostics (PROBE_ABS_* env vars).
        DrivingAidsPreset aidsPreset = _vehicle.Preset.DrivingAids;
        if (aidsPreset != null) {
            ApplyFloatOverride("PROBE_ABS_APPLY_RATE", v => aidsPreset.AbsApplyRatePerSecond = v);
            ApplyFloatOverride("PROBE_ABS_RELEASE_RATE", v => aidsPreset.AbsReleaseRatePerSecond = v);
            ApplyFloatOverride("PROBE_ABS_MIN_FRACTION", v => aidsPreset.AbsMinPressureFraction = v);
            ApplyFloatOverride("PROBE_ABS_MIN_SPEED", v => aidsPreset.AbsMinSpeedMs = v);
            ApplyFloatOverride("PROBE_ABS_HYSTERESIS", v => aidsPreset.AbsSlipHysteresis = v);
            ApplyFloatOverride("PROBE_ABS_TARGET", v => aidsPreset.AbsSlipTarget = v);
            ApplyFloatOverride("PROBE_ABS_HANDOFF", v => aidsPreset.AbsLowSpeedHandoffSeconds = v);
            GD.Print($"PROBE,abs_cfg,apply={aidsPreset.AbsApplyRatePerSecond:F1},"
                     + $"release={aidsPreset.AbsReleaseRatePerSecond:F1},"
                     + $"minFrac={aidsPreset.AbsMinPressureFraction:F2},"
                     + $"minSpeed={aidsPreset.AbsMinSpeedMs:F2},hyst={aidsPreset.AbsSlipHysteresis:F2},"
                     + $"target={aidsPreset.AbsSlipTarget:F2},handoff={aidsPreset.AbsLowSpeedHandoffSeconds:F2}");
        }
        // Brake-stop diagnostics use the drivetrain; the vehicle must not need the parking brake.
        TeleportToStart();
        DumpPreset();
    }

    private static void ApplyFloatOverride(string envName, Action<float> apply) {
        string raw = System.Environment.GetEnvironmentVariable(envName) ?? "";
        if (float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float value)) {
            apply(value);
            GD.Print($"PROBE,override,{envName}={value:F3}");
        }
    }

    private void DumpPreset() {
        VehiclePreset preset = _vehicle.Preset;
        GD.Print($"PROBE,preset,mass={preset.Mass:F0},maxSteer={preset.MaxSteerAngle:F1},"
                 + $"hsFactor={preset.HighSpeedSteerFactor:F2},steerSpeedRef={preset.SteerSpeedReference:F1},"
                 + $"kbRate={preset.SteerKeyboardRate:F2},kbMax={preset.SteerKeyboardMaxPosition:F2},"
                 + $"steerMode={preset.SteeringMode},mode={preset.SteeringMode},"
                 + $"ackermann={preset.UseAckermann},dampLin={_vehicle.LinearDamp:F3},dampAng={_vehicle.AngularDamp:F3},"
                 + $"com=({preset.CenterOfMass.X:F2},{preset.CenterOfMass.Y:F2},{preset.CenterOfMass.Z:F2})");
        foreach (VehicleAxle axle in _vehicle.Axles) {
            GD.Print($"PROBE,axle,{axle.Preset.Name},z={axle.Preset.PositionZ:F2},track={axle.Preset.TrackWidth:F2},"
                     + $"steer={axle.Preset.IsSteering},powered={axle.Preset.IsPowered},"
                     + $"L=({axle.Left.Position.X:F2},{axle.Left.Position.Y:F2},{axle.Left.Position.Z:F2}) "
                     + $"R=({axle.Right.Position.X:F2},{axle.Right.Position.Y:F2},{axle.Right.Position.Z:F2}),"
                     + $"radius={axle.Left.Radius:F2},springMax={axle.Left.Preset?.SpringMaxForce:F0}");
        }
        FrictionPreset friction = preset.DefaultFriction;
        GD.Print($"PROBE,friction,Bcde=({friction?.B:X:F2},{friction?.C:X:F2},{friction?.D:X:F2},{friction?.E:X:F2}),"
                 + $"crr={preset.TireModel?.RollingResistanceCoefficient:F4},"
                 + $"latRelax={preset.TireModel?.LateralRelaxationLength:F2},"
                 + $"loadSens={preset.TireModel?.LoadSensitivity:F2}");
        GD.Print($"PROBE,powertrain,diesel={_vehicle.Powertrain != null},electric={_vehicle.Electric != null},"
                 + $"hybrid={_vehicle.Hybrid != null}");
    }

    private void PrintWheels(string label) {
        var names = new List<string>();
        foreach (WheelController wheel in _vehicle.GetWheels()) {
            names.Add($"{wheel.Name}(x={wheel.Position.X:F2},z={wheel.Position.Z:F2})");
        }
        GD.Print($"PROBE,wheels,{label},{string.Join(" ", names)}");
    }

    private void SetInputs(float throttle, float brake, bool steerKeyboardLeft, float handbrake) {
        _vehicle.Input.Throttle = throttle;
        _vehicle.Input.Brake = brake;
        _vehicle.Input.Handbrake = handbrake;
        _vehicle.Input.Steer = steerKeyboardLeft ? -1f : 0f;
        _vehicle.Input.SteerLeft = steerKeyboardLeft;
        _vehicle.Input.SteerRight = false;
        _vehicle.Input.Clutch = 0f;
    }

    private void BeginPhase(string phase, bool SamplesOn) {
        _phase = phase;
        _phaseStart = _vehicle.GlobalPosition;
        _phaseMaxSpeed = 0f;
        _phaseMaxAbsLateralVel = 0f;
        _phaseMinYaw = float.MaxValue;
        _phaseMaxYaw = float.MinValue;
        _phaseMaxAbsFrontLatForce = 0f;
        _phaseMaxAbsSlipDeg = 0f;
        _phaseEndYawIntegral = _vehicle.YawRate;
        GD.Print($"PROBE,phase_begin,{phase},t={_simTime:F3},pos=({_phaseStart.X:F3},{_phaseStart.Z:F3}),"
                 + $"steer={_vehicle.Steering.CurrentSteer:F3},speed={_vehicle.SpeedKmh:F3}");
    }

    private void EndPhase(string phase) {
        Vector3 end = _vehicle.GlobalPosition;
        Vector3 delta = end - _phaseStart;
        // +X is the vehicle's physical LEFT (right-handed frame: +Z fwd, -X right).
        float headingChange = Mathf.RadToDeg(Mathf.Atan2(delta.X, delta.Z));
        GD.Print($"SUMMARY,{phase},dx_left={(delta.X):F3},dz_fwd={(delta.Z):F3},"
                 + $"heading_change_deg={headingChange:F2},max_speed_kmh={_phaseMaxSpeed:F2},"
                 + $"max_abs_lateral_vel={_phaseMaxAbsLateralVel:F3},yaw_min={_phaseMinYaw:F4},"
                 + $"yaw_max={_phaseMaxYaw:F4},yaw_end={_vehicle.YawRate:F4},"
                 + $"max_abs_front_lat_force={_phaseMaxAbsFrontLatForce:F0},"
                 + $"max_abs_slip_deg={_phaseMaxAbsSlipDeg:F2},steer_norm={_vehicle.Steering.CurrentSteer:F3}");
    }

    private void Sample() {
        _simTime += _dt;
        _sampleIndex++;
        Vector3 pos = _vehicle.GlobalPosition;
        Vector3 lin = _vehicle.LinearVelocity;
        Vector3 localVel = _vehicle.GlobalTransform.Basis.Transposed() * lin; // X = left, Z = fwd
        float latVel = localVel.X;
        float fwdVel = localVel.Z;
        _phaseMaxSpeed = Mathf.Max(_phaseMaxSpeed, _vehicle.SpeedKmh);
        _phaseMaxAbsLateralVel = Mathf.Max(_phaseMaxAbsLateralVel, Mathf.Abs(latVel));
        _phaseMinYaw = Mathf.Min(_phaseMinYaw, _vehicle.YawRate);
        _phaseMaxYaw = Mathf.Max(_phaseMaxYaw, _vehicle.YawRate);

        IReadOnlyList<WheelController> wheels = _vehicle.GetWheels();
        WheelController frontA = wheels[0]; // Front_L: local -X = physical RIGHT
        WheelController frontB = wheels[1]; // Front_R: local +X = physical LEFT
        WheelController rearA = wheels[wheels.Count - 2];
        WheelController rearB = wheels[wheels.Count - 1];
        float frontLat = frontA.LateralForce + frontB.LateralForce;
        float rearLat = rearA.LateralForce + rearB.LateralForce;
        _phaseMaxAbsFrontLatForce = Mathf.Max(_phaseMaxAbsFrontLatForce, Mathf.Abs(frontLat));
        _phaseMaxAbsSlipDeg = Mathf.Max(_phaseMaxAbsSlipDeg, Mathf.Max(
            Mathf.Abs(frontA.SlipAngleDegrees), Mathf.Abs(frontB.SlipAngleDegrees)));

        if (_sampleIndex % 6 != 0) {
            return;
        }
        string line = string.Create(CultureInfo.InvariantCulture,
            $"PROBE,{_phase},t={_simTime:F3},speed={_vehicle.SpeedKmh:F2},fwd={fwdVel:F3},latL={latVel:F3},"
            + $"yaw={_vehicle.YawRate:F4},px={pos.X:F3},pz={pos.Z:F3},"
            + $"steer={_vehicle.Steering.CurrentSteer:F3},"
            + $"steerA={frontA.SteerAngle:F1},steerB={frontB.SteerAngle:F1},"
            + $"slipA={frontA.SlipAngleDegrees:F2},slipB={frontB.SlipAngleDegrees:F2},"
            + $"latA={frontA.LateralForce:F0},latB={frontB.LateralForce:F0},"
            + $"lonA={frontA.LongitudinalForce:F0},lonB={frontB.LongitudinalForce:F0},"
            + $"loadA={frontA.Load:F0},loadB={frontB.Load:F0},"
            + $"rearLat={rearLat:F0},rearDrive={rearA.LongitudinalForce:F0},"
            + $"holdA={frontA.StaticFrictionForce:F0},holdB={frontB.StaticFrictionForce:F0},"
            + $"holdRear={(rearA.StaticFrictionForce + rearB.StaticFrictionForce):F0},"
            + $"holding={((frontA.IsStaticFrictionHolding ? 1 : 0) + (frontB.IsStaticFrictionHolding ? 1 : 0) + (rearA.IsStaticFrictionHolding ? 1 : 0) + (rearB.IsStaticFrictionHolding ? 1 : 0))},"
            + $"esc={( _vehicle.Aids.StabilityControlActive ? 1 : 0)},"
            + $"asr={(_vehicle.Aids.TractionControlActive ? 1 : 0)},"
            + $"abs={(_vehicle.Aids.AbsActive ? 1 : 0)},"
            + $"park={(_vehicle.Aids.ParkingBrakeEngaged ? 1 : 0)}");
        GD.Print(line);
        _lines.Add(line);
    }

    // ---- frame / reset plumbing ---------------------------------------------------------------

    private async Task RawFrames(int count) {
        for (int i = 0; i < count; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
        }
    }

    private async Task StepFrames(int count) {
        for (int i = 0; i < count; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            Sample();
        }
    }

    private Task StepSeconds(float seconds) => StepFrames(MaxFrames(seconds));

    private int MaxFrames(float seconds) => Mathf.Max(1, Mathf.CeilToInt(seconds / _dt));

    private void TeleportToStart() {
        _vehicle.GlobalTransform = new Transform3D(Basis.Identity, Vector3.Zero);
        _vehicle.LinearVelocity = Vector3.Zero;
        _vehicle.AngularVelocity = Vector3.Zero;
        _vehicle.Sleeping = false;
        VehicleSpawnHelper.PlaceAtRest(_vehicle, 0f);
    }

    private async Task ResetAsync() {
        _phase = "setup";
        SetInputs(0f, 0f, false, 0f);
        TeleportToStart();
        _vehicle.Aids.RetarderLevel = 0;
        _vehicle.Commands.ClearEdges();
        await ReleaseParkingBrakeAsync();
        // Walk the automatic gearbox to first.
        Powertrain? powertrain = _vehicle.Powertrain;
        if (powertrain != null) {
            int gearWalkFrames = MaxFrames(8f);
            for (int i = 0; i < gearWalkFrames; i++) {
                int gear = powertrain.Gear;
                if (gear == 1 && Mathf.Abs(_vehicle.ForwardSpeed) < 0.05f) {
                    break;
                }
                if (gear > 1) {
                    _vehicle.Input.ShiftDown = true;
                } else if (gear < 1) {
                    _vehicle.Input.ShiftUp = true;
                }
                await StepFrames(1);
            }
        }
        await StepSeconds(1f);
    }

    /// <summary>Manual down-shift to neutral so the idle creep cannot move the bus.</summary>
    private async Task<bool> ShiftToNeutralAsync(float timeoutSeconds = 3f) {
        Powertrain? powertrain = _vehicle.Powertrain;
        if (powertrain == null) {
            return true;
        }
        if (powertrain.Gear == 0) {
            return true;
        }
        _vehicle.Input.ShiftDown = true;
        int limit = MaxFrames(timeoutSeconds);
        for (int i = 0; i < limit; i++) {
            await StepFrames(1);
            if (powertrain.Gear == 0) {
                await StepSeconds(0.5f);
                return true;
            }
            if (powertrain.Gear > 0) {
                _vehicle.Input.ShiftDown = true;
            }
        }
        return powertrain.Gear == 0;
    }

    private async Task ReleaseParkingBrakeAsync(float timeoutSeconds = 10f) {        if (!_vehicle.Aids.ParkingBrakeEngaged) {
            return;
        }
        int limit = MaxFrames(timeoutSeconds);
        bool toggled = false;
        int autoReleaseFrames = MaxFrames(1.5f);
        for (int i = 0; i < limit && _vehicle.Aids.ParkingBrakeEngaged; i++) {
            if (!toggled && !_vehicle.Aids.LowPressureWarning && i >= autoReleaseFrames) {
                _vehicle.Commands.ParkingBrakeToggle = true;
                toggled = true;
            }
            await StepFrames(1);
        }
    }

    private async Task<bool> AccelerateToAsync(float targetKmh, float timeoutSeconds) {
        int frames = 0;
        int limit = MaxFrames(timeoutSeconds);
        while (frames < limit) {
            SetInputs(throttle: 1f, brake: 0f, steerKeyboardLeft: false, handbrake: 0f);
            await StepFrames(1);
            frames++;
            if (_vehicle.SpeedKmh >= targetKmh) {
                return true;
            }
        }
        return false;
    }

    private void QuitProbe(int exitCode) {
        System.GC.Collect();
        System.GC.WaitForPendingFinalizers();
        GetTree().Quit(exitCode);
    }
}
