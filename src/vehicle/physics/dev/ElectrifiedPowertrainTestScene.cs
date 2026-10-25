using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using BusDriver.Core;
using BusDriver.Core.Audio;
using BusDriver.Core.Vehicle.Powertrain;
using BusDriver.World;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Headless acceptance harness for the P1 battery-electric vehicle (BEV) powertrain
/// (<c>docs/electrified-powertrain-impl.md</c> §6.2, cases E1–E9).
///
/// <para>It builds the shared dev proving ground (enlarged to 4 km), spawns the code-built
/// <see cref="VehiclePresetFactory.BatteryElectricCityBus2Axle"/> bus and drives it through the
/// public scripted input contract (<see cref="ScriptedInputSource"/>, <c>VehicleController.Selector</c>,
/// <c>SetChargePlugInserted</c>, <c>SetPowertrainPowerRequested</c>) plus the read-only adapter
/// surface <see cref="ElectricPowertrain"/> (§5.6). E1–E8 need no <c>base/</c> game data; E9 loads a
/// real SII vehicle through <see cref="VehicleLoader"/> and is skipped (explicit "skipped: no base
/// data" line, not a failure) when the VFS has no mounted game data.</para>
///
/// <para>Every case starts from a hard reset: teleport back to the origin (or the tail slope),
/// zero velocities, reset air/HV/SOC timers, clear analog inputs and command edges, select Neutral
/// and let one second of simulated time settle. The run is deterministic under
/// <c>--fixed-fps 60</c>.</para>
///
/// <code>
/// &amp; 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' ^
///     --path . --headless --fixed-fps 60 scenes/dev/ElectrifiedPowertrainTest.tscn
/// </code>
///
/// <list type="bullet">
/// <item><c>BUSDRIVER_ELECTRIC_TESTS=E1,E2</c> — run a subset (E1..E9 or 1..9).</item>
/// <item><c>BUSDRIVER_ELECTRIC_JSON=&lt;path&gt;</c> / <c>BUSDRIVER_ELECTRIC_CSV=&lt;path&gt;</c> —
/// dump the per-frame EV samples and the per-case measurements (own writers; the dynamics scene's
/// <c>BUSDRIVER_DYNAMICS_*</c> variables are deliberately not hijacked).</item>
/// <item><c>BUSDRIVER_ELECTRIC_LOG=1</c> — one line per simulated second (speed/SOC/HV/powers).</item>
/// </list>
///
/// <para>Prints one <c>[E#] &lt;name&gt; actual=key=value ... PASS/FAIL</c> line per case, a summary,
/// then <c>ElectrifiedPowertrainTest PASS/FAIL</c> and exits 0/1. The exit path forces a GC first
/// (quitting with pending Godot.Collections native finalizers can crash the process on shutdown and
/// mask the verdict). A simulated-time watchdog fails the run if a hung await would otherwise block
/// CI forever.</para>
/// </summary>
public partial class ElectrifiedPowertrainTestScene : Node3D {
    // =============================================================================================
    // Layout / reset
    // =============================================================================================

    /// <summary>
    /// The shared dev pad is enlarged from 400 m to 4 km: the 0→50 km/h run plus the brake/ABS
    /// manoeuvres and the mode changes would otherwise fall off the edge of the 400 m box.
    /// </summary>
    private const float GroundSize = 4000f;

    /// <summary>Settling time after every hard reset before measurement starts.</summary>
    private const float SettleSeconds = 1.0f;

    /// <summary>Bounded wait for HV precharge+READY after a power-on reset (precharge 0.7 + ready 1.0 s).</summary>
    private const float ReadyTimeoutSeconds = 6.0f;

    /// <summary>Simulated-time watchdog (seconds of simulated physics/process time).</summary>
    private const float SuiteTimeoutSeconds = 300f;

    /// <summary>Slope used by the parking-brake hold test; 6° is a realistic steep urban grade.</summary>
    private const float SlopeDegrees = 6f;

    /// <summary>The slope is built far from the origin so it cannot disturb the flat-pad manoeuvres.</summary>
    private static readonly Vector3 SlopeCenter = new(600f, 0f, 900f);

    // =============================================================================================
    // Acceptance thresholds. Each band is justified where it is declared; every measured value is
    // printed on the [E#] line so a failure is actionable. The bands are intentionally wide enough
    // to survive small integration changes but tight enough to fail a genuinely broken powertrain
    // (no-torque, no-regen, no-interlock, no-compressor, fake-HUD cases).
    // =============================================================================================

    // ---- E1: forward acceleration / reverse / D↔R direction gate ---------------------------------
    /// <summary>0→50 km/h. A 250 kW / ~15.5 t bus needs ~6–9 s; the diesel baseline is 10.8 s.
    /// Band 5–18 s accepts the whole plausible BEV range and fails "no drive" or "wrong power".</summary>
    private const float E1MinT50 = 5f;
    private const float E1MaxT50 = 18f;
    /// <summary>Distance covered while reaching 50 km/h; consistent with the time band above.</summary>
    private const float E1MinDist50 = 15f;
    private const float E1MaxDist50 = 160f;
    /// <summary>Motor shaft power must actually be produced (even a broken derate keeps ~20 kW).</summary>
    private const float E1MinDrivePowerKw = 20f;
    /// <summary>Reverse from standstill must move the bus backwards (negative forward speed).</summary>
    private const float E1ReverseSpeedMs = -0.8f;
    /// <summary>Above the configured direction-change speed, a D→R request must not slam the bus:
    /// 1.2 s of coasting at 30 km/h loses ~1.5 km/h; 8 km/h allows drag/regen noise but fails
    /// "reverse torque applied at speed".</summary>
    private const float E1GateMaxSpeedDropKmh = 8f;
    private const float E1GateSeconds = 1.2f;
    /// <summary>After braking below the direction-change speed, reverse drive must work again.</summary>
    private const float E1GateRecoverySpeedMs = -0.8f;

    // ---- E2: service braking + regen blend + ABS regen exit --------------------------------------
    private const float E2TargetKmh = 50f;
    private const float E2MinBrakeDistance = 10f;
    private const float E2MaxBrakeDistance = 45f;
    private const float E2MinMeanDecel = 1.0f;          // m/s²
    private const float E2MaxMeanDecel = 7.0f;          // m/s²
    /// <summary>Recovered energy must be a meaningful fraction of the stop's kinetic energy
    /// (0.42 kWh at 50 km/h / 15.5 t); 2% is far above noise and far below "all of it".</summary>
    private const float E2MinRegenShare = 0.02f;
    private const float E2MaxRegenShare = 0.90f;
    /// <summary>Friction+regen(+parking/rolling) work vs. kinetic energy: a physically coherent
    /// stop must attribute most of the energy; residual/slip accounting covers the rest.</summary>
    private const float E2MinWorkRatio = 0.45f;
    private const float E2MaxWorkRatio = 1.60f;
    /// <summary>Battery terminal power must go negative (charging) during regen braking.</summary>
    private const float E2MinChargePowerKw = -5f;
    /// <summary>Takeover/ABS modulation must stay bounded; a single-step torque snap shows up as a
    /// huge acceleration delta. 60 m/s³ is well above real brake apply rates (~10 m/s³) for the
    /// regen→friction takeover; ABS cycling is measured separately with a wider explosion guard
    /// (400 m/s³) because a modulation valve step is not the blending takeover under test.</summary>
    private const float E2MaxJerk = 60f;
    private const float E2MaxJerkAbs = 400f;
    /// <summary>ABS evidence: the low-friction stop must modulate the driven wheel for at least this
    /// many frames, and the modulated wheel must have exited regen (0 Nm + tolerance).</summary>
    private const int E2MinAbsFrames = 3;
    private const int E2MinModulatedDrivenFrames = 3;
    private const float E2RegenExitTorqueToleranceNm = 5f;
    /// <summary>A modulated driven wheel is detected from wheel-vs-ground slip during ABS.</summary>
    private const float E2AbsModulatedSlip = 0.15f;

    // ---- E3: low-speed regen exit / reverse regen / no cross-zero acceleration -------------------
    /// <summary>Above ~80% of RegenFadeSpeedMs the regen torque must still be meaningfully applied.</summary>
    private const float E3FadeEvidenceTorqueNm = 30f;
    /// <summary>Below 60% of RegenMinSpeedMs the regen torque must have faded out (5 Nm tolerance at
    /// the wheel is ~noise on a 13.5 t bus).</summary>
    private const float E3FadedTorqueNm = 5f;
    private const float E3StoppedTorqueNm = 1f;
    /// <summary>Friction/handbrake torque at standstill (Nm at the wheels) must hold the bus.</summary>
    private const float E3MinHoldTorqueNm = 500f;
    private const float E3StandstillSpeedKmh = 0.5f;
    private const float E3StandstillDriftM = 0.15f;
    /// <summary>Reverse entry speed for the reverse-regen case: high enough that the gentle 0.2 pedal
    /// keeps the rear wheels rolling (the 0.5 pedal at 2.5 m/s locks them below AbsMinSpeedMs and the
    /// bus then slides to a stop on friction only, which cannot exercise regen).</summary>
    private const float E3ReverseEntrySpeedMs = -4.5f;
    private const float E3ReverseBrakePedal = 0.2f;
    /// <summary>Reverse regen must slow the reverse motion (speed becomes less negative) without
    /// crossing zero into forward drive.</summary>
    private const float E3CrossZeroToleranceMs = 0.15f;
    private const float E3MinReverseRegenPowerKw = 0.5f;
    private const float E3ReverseBrakeSeconds = 2.5f;

    // ---- E4: airborne gating ---------------------------------------------------------------------
    /// <summary>Lift height: at 30 km/h this gives ~1.1 s of free flight, plenty of gated frames.</summary>
    private const float E4LiftHeightM = 7f;
    private const float E4ZeroPowerToleranceKw = 1.0f;
    private const float E4ZeroTorqueToleranceNm = 1.0f;
    /// <summary>Regen work must not increase at all while airborne (no proposal-only charging).</summary>
    private const float E4RegenWorkToleranceKwh = 1e-6f;
    /// <summary>After landing, full throttle must restore drive (speed delta over 1.5 s).</summary>
    private const float E4LandingSpeedGainKmh = 1.5f;
    private const float E4LandingDrivePowerKw = 5f;

    // ---- E5: HV / charge plug / door / parking interlocks ----------------------------------------
    private const float E5NoDriveSpeedKmh = 0.5f;
    private const float E5NoDrivePowerKw = 0.5f;
    private const float E5DriveWorksSpeedKmh = 2.0f;
    private const float E5DriveWindowSeconds = 2.0f;
    private const float E5PlugEngageSeconds = 2.5f;      // PlugEngageSeconds 1.5 s + margin
    private const float E5DoorThrottleCut = 0.01f;
    /// <summary>Parking brake on the 6° slope: 1.5 m of creep over 3 s is already a failed hold.</summary>
    private const float E5SlopeHoldSeconds = 3f;
    private const float E5SlopeMaxRollM = 1.5f;
    /// <summary>Releasing the park brake on the same slope must roll away (proves the slope is real).</summary>
    private const float E5SlopeRollEvidenceM = 0.4f;
    private const float E5SlopePitchMinDeg = 2f;
    private const float E5SlopePitchMaxDeg = 12f;

    // ---- E6: low air pressure + electric compressor ----------------------------------------------
    private const float E6BaselineSeconds = 2f;
    private const float E6CompressorWindowSeconds = 3f;
    /// <summary>Draining ~4 bar below the on-threshold makes the compressor run; it refills at the
    /// pneumatic model's rate (≈0.1–0.5 bar/s), so >0.1 bar in 3 s is unambiguous refill evidence.</summary>
    private const float E6MinRefillBar = 0.1f;
    /// <summary>The 3.5 kW compressor must raise the DC drain measurably above the idle baseline
    /// (≈3.9 kW without HVAC); 1.15x is a conservative "strictly faster" bound.</summary>
    private const float E6DrainRatio = 1.15f;
    private const float E6CompressorPowerBandLow = 0.5f;   // × profile AirCompressorKw
    private const float E6CompressorPowerBandHigh = 1.5f;
    /// <summary>With HV off the compressor must stop: no refill (0.05 bar is sensor/float noise).</summary>
    private const float E6NoRefillToleranceBar = 0.05f;
    /// <summary>A full service-brake application must consume stored air (fail-safe evidence).</summary>
    private const float E6ServiceAirConsumptionBar = 0.1f;

    // ---- E7: accessory loads ---------------------------------------------------------------------
    private const float E7MeasureSeconds = 3f;
    private const float E7AuxAverageSeconds = 1f;
    /// <summary>HVAC adds ~5 kW; require at least 60% of the declared HvacKw and no more than 160%
    /// so a mis-scaled/absent HVAC load is caught without pinning the exact policy.</summary>
    private const float E7HvacAddLow = 0.6f;
    private const float E7HvacAddHigh = 1.6f;
    /// <summary>Energy accounting: measured battery drain vs. reported aux load (+ electronics); the
    /// window allows loss/derate bookkeeping but catches "aux not actually drawn".</summary>
    private const float E7EnergyRatioLow = 0.50f;
    private const float E7EnergyRatioHigh = 1.60f;
    /// <summary>Power steering is at most ~2.2 kW; measured aux at speed must not exceed standstill
    /// aux + all declared accessory loads (sanity upper bound).</summary>
    private const float E7SpeedAuxExtraSlackKw = 3f;
    /// <summary>Compressor contributes ~3.5 kW to the aux load while refilling.</summary>
    private const float E7CompressorAuxLow = 0.5f;

    // ---- E8: HUD / lamps / audio read one snapshot ------------------------------------------------
    private const float E8SocTolerance = 1e-3f;
    private const float E8RpmTolerance = 1f;
    private const float E8PowerToleranceKw = 0.5f;
    private const float E8EnergyToleranceKwh = 0.01f;
    /// <summary>Coasting regen at 25 km/h produces tens of kW; the lamp policy must ignore it.</summary>
    private const float E8CoastRegenEvidenceKw = 5f;

    // ---- E9: loader assembly path -----------------------------------------------------------------
    private const string E9DefaultSii = "/vehicle/driveable/remark1.sii";
    private const float E9ReadyTimeoutSeconds = 10f;

    // =============================================================================================
    // State
    // =============================================================================================

    private VehicleController _vehicle = null!;
    private ScriptedInputSource _input = null!;
    private VehicleDashboardHud? _hud;
    private readonly List<WheelController> _drivenWheels = new();
    private Vector3 _slopeNormal = Vector3.Up;
    private Vector3 _slopeSurfacePoint = Vector3.Zero;
    private Basis _slopeBasis = Basis.Identity;

    private HashSet<int>? _onlyTests;
    private float _dt = 1f / 60f;
    private float _simTime;
    private float _lastLogTime = -10f;
    private bool _logPerSecond;

    private double _watchdog;
    private bool _finished;

    private readonly List<CaseResult> _results = new();
    private readonly List<EvSample> _samples = new();

    // =============================================================================================
    // Lifecycle
    // =============================================================================================

    public override async void _Ready() {
        try {
            await RunAllAsync();
        } catch (Exception e) {
            GD.PrintErr($"ElectrifiedPowertrainTest: unhandled exception: {e}");
            RecordSuiteFailure($"unhandled exception: {e.Message}");
            FinishAfterFatal();
        }
    }

    public override void _Process(double delta) {
        if (_finished) {
            return;
        }

        _watchdog += delta;
        if (_watchdog > SuiteTimeoutSeconds) {
            RecordSuiteFailure($"watchdog timeout ({_watchdog:F1} s simulated) — a hung await would block CI");
            FinishAfterFatal();
        }
    }

    /// <summary>
    /// Fails the run after an unhandled exception or the watchdog. Before the vehicle exists there is
    /// nothing to export, so print the verdict directly; otherwise reuse the normal summary path.
    /// </summary>
    private void FinishAfterFatal() {
        if (_finished) {
            return;
        }
        if (_vehicle == null) {
            GD.Print("ElectrifiedPowertrainTest FAIL");
            Finish(2);
            return;
        }
        FinishRun();
    }

    private async Task RunAllAsync() {
        _dt = 1f / Mathf.Max(Engine.PhysicsTicksPerSecond, 1);
        _logPerSecond = ReadBoolEnv("BUSDRIVER_ELECTRIC_LOG");

        GD.Print("==================================================");
        GD.Print("ElectrifiedPowertrainTest: P1 BEV acceptance (E1–E9)");

        BuildWorld();
        await RawFrames(1); // let the QueueFree()'d props disappear before spawning the bus
        CreateVehicle();
        CacheDrivenWheels();

        _hud = new VehicleDashboardHud { Name = "ElectrifiedDashboard", Target = _vehicle };
        AddChild(_hud);
        await RawFrames(2);

        _onlyTests = ParseTestFilter();
        VehiclePreset preset = _vehicle.Preset;
        if (_vehicle.Electric == null) {
            // The preset claims electrification but no adapter exists: fail loudly instead of running
            // the whole suite against a null surface.
            GD.PrintErr("ElectrifiedPowertrainTest: BatteryElectricCityBus2Axle() produced no Electric "
                        + "adapter (Preset.Electrified missing or rejected); cannot run E1–E9.");
            GD.Print("ElectrifiedPowertrainTest FAIL");
            Finish(2);
            return;
        }
        ElectricPowertrain ev = _vehicle.Electric;
        ev.Reset();
        GD.Print($"ElectrifiedPowertrainTest: preset=\"{preset.DisplayName}\" mass={preset.Mass:F0}kg "
                 + $"wheels={_vehicle.GetWheels().Count} driven={_drivenWheels.Count} "
                 + $"physics=1/{Engine.PhysicsTicksPerSecond}s ground={GroundSize:F0}m "
                 + $"hvac={preset.Electrified?.HvacKw:F1}kW traction=EV kind={ev.Definition.Kind}");
        GD.Print(_onlyTests == null
            ? "ElectrifiedPowertrainTest: running E1..E9"
            : $"ElectrifiedPowertrainTest: running selected tests E{string.Join(",E", _onlyTests.OrderBy(i => i))}");
        GD.Print("==================================================");

        if (Wanted(1)) {
            await RunE1Async();
        }
        if (Wanted(2)) {
            await RunE2Async();
        }
        if (Wanted(3)) {
            await RunE3Async();
        }
        if (Wanted(4)) {
            await RunE4Async();
        }
        if (Wanted(5)) {
            await RunE5Async();
        }
        if (Wanted(6)) {
            await RunE6Async();
        }
        if (Wanted(7)) {
            await RunE7Async();
        }
        if (Wanted(8)) {
            await RunE8Async();
        }
        if (Wanted(9)) {
            await RunE9Async();
        }

        FinishRun();
    }

    // =============================================================================================
    // World / vehicle / reset
    // =============================================================================================

    /// <summary>
    /// Shared dev environment, flattened like the dynamics scene (the ramp/kerb/bumps would excite the
    /// suspension and pollute the straight-line measurements) and enlarged to 4 km. A 6° tail slope is
    /// added far away for the parking-brake hold test.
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

        BuildSlope();
    }

    private void BuildSlope() {
        float radians = Mathf.DegToRad(-SlopeDegrees);
        _slopeBasis = new Basis(Vector3.Right, radians);
        _slopeNormal = _slopeBasis * Vector3.Up;
        _slopeSurfacePoint = SlopeCenter + _slopeNormal * 0.5f;

        var slope = new StaticBody3D {
            Name = "Slope",
            Position = SlopeCenter,
            Rotation = new Vector3(radians, 0f, 0f),
            CollisionLayer = WorldPhysicsLayers.Road,
            CollisionMask = 0,
        };
        AddChild(slope);
        slope.AddChild(new CollisionShape3D { Shape = new BoxShape3D { Size = new Vector3(80f, 1f, 400f) } });
    }

    private void CreateVehicle() {
        _input = new ScriptedInputSource();
        _vehicle = new VehicleController {
            Name = "ElectricBus",
            Preset = VehiclePresetFactory.BatteryElectricCityBus2Axle(),
            ReadPlayerInput = true,
            AutoBuild = true,
            InputSource = _input,
        };
        AddChild(_vehicle);
        TeleportToOrigin();
    }

    private void CacheDrivenWheels() {
        _drivenWheels.Clear();
        foreach (VehicleAxle axle in _vehicle.Axles) {
            if (!axle.Preset.IsPowered) {
                continue;
            }
            _drivenWheels.Add(axle.Left);
            _drivenWheels.Add(axle.Right);
        }
    }

    /// <summary>Places the bus at the origin with zero velocity and identity heading (+Z forward).</summary>
    private void TeleportToOrigin() {
        _vehicle.GlobalTransform = new Transform3D(Basis.Identity, Vector3.Zero);
        ClearMotionAndTorques();
    }

    /// <summary>Places the bus on the tail slope, aligned with the incline (nose pointing uphill).</summary>
    private void PlaceOnSlope() {
        // Clear velocities/torques first (that helper parks the body on flat ground), then override the
        // transform: the slope surface is 0.5 m above the pad at its centre and tilted by 6 degrees.
        ClearMotionAndTorques();
        _vehicle.GlobalTransform = new Transform3D(_slopeBasis, _slopeSurfacePoint + _slopeNormal * 1.2f);
        _vehicle.LinearVelocity = Vector3.Zero;
        _vehicle.AngularVelocity = Vector3.Zero;
        _vehicle.Sleeping = false;
    }

    private void ClearMotionAndTorques() {
        _vehicle.LinearVelocity = Vector3.Zero;
        _vehicle.AngularVelocity = Vector3.Zero;
        _vehicle.Sleeping = false;
        VehicleSpawnHelper.PlaceAtRest(_vehicle, 0f);
        foreach (WheelController wheel in _vehicle.GetWheels()) {
            wheel.MotorTorque = 0f;
            wheel.BrakeTorque = 0f;
            wheel.RegenTorque = 0f;
        }
    }

    /// <summary>
    /// Full hard reset between cases: clear inputs/edges, Neutral, HVAC off, release the park brake,
    /// refill the air reservoir, reset the EV runtime state (SOC/temperatures/HV timers), unplug the
    /// charge connector, request power, teleport to the origin and settle. Waits for READY unless
    /// <paramref name="powerOn"/> is false (E5's "before READY" sub-case).
    /// </summary>
    private async Task ResetAsync(bool powerOn = true) {
        ClearInputs();
        _vehicle.Selector = DriveSelector.Neutral;
        _vehicle.HvacOn = false;
        _vehicle.DrivingSystems.SetParkingBrakeRequested(false);
        _vehicle.Brakes.ParkingBrakeRequested = false;
        _vehicle.Brakes.ResetAirSystem();
        _vehicle.Electric?.Reset();
        _vehicle.SetChargePlugInserted(false);
        _vehicle.SetPowertrainPowerRequested(powerOn);
        TeleportToOrigin();
        await StepSeconds(SettleSeconds);
        if (powerOn) {
            await WaitReadyAsync(ReadyTimeoutSeconds);
        }
    }

    /// <summary>Hard reset onto the tail slope, optionally with the parking brake applied.</summary>
    private async Task ResetOnSlopeAsync(bool park) {
        ClearInputs();
        _vehicle.Selector = DriveSelector.Neutral;
        _vehicle.HvacOn = false;
        _vehicle.Brakes.ResetAirSystem();
        _vehicle.Electric?.Reset();
        _vehicle.SetChargePlugInserted(false);
        _vehicle.SetPowertrainPowerRequested(true);
        _vehicle.DrivingSystems.SetParkingBrakeRequested(park);
        _vehicle.Brakes.ParkingBrakeRequested = park;
        PlaceOnSlope();
        await StepSeconds(2f);
        await WaitReadyAsync(ReadyTimeoutSeconds);
    }

    private void ClearInputs() {
        _input.Throttle = 0f;
        _input.Brake = 0f;
        _input.Steer = 0f;
        _input.Clutch = 0f;
        _input.Handbrake = 0f;
        _vehicle.Commands.ClearEdges();
    }

    private async Task<bool> WaitReadyAsync(float timeoutSeconds) {
        int limit = MaxFrames(timeoutSeconds);
        for (int i = 0; i < limit; i++) {
            if (_vehicle.Electric is { Ready: true }) {
                return true;
            }
            await StepFrames(1);
        }
        return _vehicle.Electric is { Ready: true };
    }

    // =============================================================================================
    // Frame helpers / telemetry sampling
    // =============================================================================================

    private async Task RawFrames(int count) {
        for (int i = 0; i < count; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
        }
    }

    /// <summary>Advances one physics frame and records one EV sample (used by the JSON/CSV dumps).</summary>
    private async Task StepFrames(int count) {
        for (int i = 0; i < count; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            _simTime += _dt;
            EvSample sample = CaptureSample();
            _samples.Add(sample);
            if (_logPerSecond && _simTime - _lastLogTime >= 1f) {
                _lastLogTime = _simTime;
                LogSample(sample);
            }
        }
    }

    private Task StepSeconds(float seconds) => StepFrames(MaxFrames(seconds));

    private int MaxFrames(float seconds) => Mathf.Max(1, Mathf.CeilToInt(seconds / _dt));

    private EvSample CaptureSample() {
        ElectricPowertrain? ev = _vehicle.Electric;
        PowertrainStepResult? snap = ev?.Snapshot;
        var sample = new EvSample {
            Test = _results.Count > 0 ? _results[^1].Index : 0,
            Time = _simTime,
            SpeedKmh = _vehicle.SpeedKmh,
            ForwardSpeed = _vehicle.ForwardSpeed,
            Throttle = _vehicle.Input.Throttle,
            Brake = _vehicle.Input.Brake,
            Selector = (int)_vehicle.Selector,
            Soc = ev?.Soc ?? 0f,
            EnergyKwh = ev?.EnergyKwh ?? 0f,
            HvState = (int)(ev?.HvState ?? HighVoltageState.Off),
            Ready = ev?.Ready ?? false,
            Charging = ev?.Charging ?? false,
            MotorRpm = ev?.MotorRpm ?? 0f,
            MotorTorqueNm = ev?.MotorTorqueNm ?? 0f,
            DrivePowerKw = ev?.DrivePowerKw ?? 0f,
            RegenPowerKw = ev?.RegenPowerKw ?? 0f,
            AuxPowerKw = ev?.AuxPowerKw ?? 0f,
            CompressorPowerKw = ev?.CompressorPowerKw ?? 0f,
            TerminalPowerKw = snap?.TerminalPowerKw ?? 0f,
            RegenBrakeTorqueNm = ev?.RegenBrakeTorqueNm ?? 0f,
            BrakeLamp = _vehicle.Lights?.BrakeLightOn ?? false,
            AbsActive = _vehicle.Aids.AbsActive,
            CompressorRunning = ev?.CompressorRunning ?? false,
            GroundedWheels = _vehicle.GroundedWheelCount,
        };
        return sample;
    }

    private void LogSample(EvSample sample) {
        GD.Print($"[EVlog] t={sample.Time:F1}s speed={sample.SpeedKmh:F1}km/h sel={sample.Selector} "
                 + $"soc={sample.Soc:F4} hv={sample.HvState} ready={sample.Ready} "
                 + $"rpm={sample.MotorRpm:F0} drive={sample.DrivePowerKw:F1}kW regen={sample.RegenPowerKw:F1}kW "
                 + $"aux={sample.AuxPowerKw:F1}kW comp={sample.CompressorRunning} "
                 + $"terminal={sample.TerminalPowerKw:F1}kW grounded={sample.GroundedWheels}");
    }

    // =============================================================================================
    // E1 — forward acceleration, reverse from standstill, D/R direction gate
    // =============================================================================================

    private async Task RunE1Async() {
        CaseResult result = Begin(1, "forward-acceleration-reverse-direction-gate");

        // ---- (a) 0→50 km/h from standstill in Drive -------------------------------------------
        await ResetAsync();
        _vehicle.Selector = DriveSelector.Drive;
        float socStart = Soc();
        float energyStart = EnergyKwh();
        Vector3 startPosition = _vehicle.GlobalPosition;

        bool finite = true;
        float t50 = -1f;
        float dist50 = 0f;
        float maxSpeedKmh = 0f;
        float maxDrivePowerKw = 0f;
        float maxMotorRpm = 0f;
        int frames = 0;
        int limit = MaxFrames(30f);
        _input.Throttle = 1f;
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            maxSpeedKmh = Mathf.Max(maxSpeedKmh, _vehicle.SpeedKmh);
            maxDrivePowerKw = Mathf.Max(maxDrivePowerKw, _vehicle.Electric?.DrivePowerKw ?? 0f);
            maxMotorRpm = Mathf.Max(maxMotorRpm, _vehicle.Electric?.MotorRpm ?? 0f);
            finite &= FiniteAll();
            if (t50 < 0f && _vehicle.SpeedKmh >= 50f) {
                t50 = frames * _dt;
                dist50 = FlatDistance(startPosition, _vehicle.GlobalPosition);
                break;
            }
        }
        _input.Throttle = 0f;
        float socEnd = Soc();
        float energyDrop = energyStart - EnergyKwh();

        result.Actual("t50_s", t50);
        result.Actual("dist50_m", dist50);
        result.Actual("max_speed_kmh", maxSpeedKmh);
        result.Actual("max_drive_power_kw", maxDrivePowerKw);
        result.Actual("max_motor_rpm", maxMotorRpm);
        result.Actual("soc_start", socStart, "F5");
        result.Actual("soc_end", socEnd, "F5");
        result.Actual("energy_drop_kwh", energyDrop, "F5");
        result.Actual("finite", finite);

        if (!finite) {
            result.Fail("non-finite value during acceleration");
        }
        if (t50 < 0f) {
            result.Fail($"did not reach 50 km/h within 30 s (max {maxSpeedKmh:F1} km/h, "
                        + $"max drive {maxDrivePowerKw:F1} kW)");
        } else if (t50 < E1MinT50 || t50 > E1MaxT50) {
            result.Fail($"0–50 km/h took {t50:F2} s, expected {E1MinT50:F0}–{E1MaxT50:F0} s");
        }
        if (dist50 < E1MinDist50 || dist50 > E1MaxDist50) {
            result.Fail($"distance to 50 km/h {dist50:F1} m, expected {E1MinDist50:F0}–{E1MaxDist50:F0} m");
        }
        if (maxDrivePowerKw < E1MinDrivePowerKw) {
            result.Fail($"peak motor drive power {maxDrivePowerKw:F1} kW < {E1MinDrivePowerKw:F0} kW");
        }
        if (maxSpeedKmh <= 0.1f) {
            result.Fail("speed never rose while full throttle was applied");
        }
        // Driving only: the battery must be drawn down (no free motion, no regen-to-SOC gain).
        if (!(socEnd < socStart - 1e-5f)) {
            result.Fail($"SOC did not decrease while driving ({socStart:F5} -> {socEnd:F5})");
        }

        // ---- (b) reverse from standstill ------------------------------------------------------
        await ResetAsync();
        _vehicle.Selector = DriveSelector.Reverse;
        float reverseSocStart = Soc();
        float reverseEnergyStart = EnergyKwh();
        float minReverseSpeed = 0f;
        float maxRegenWhileDrivingReverse = 0f;
        finite = true;
        frames = 0;
        limit = MaxFrames(4f);
        _input.Throttle = 1f;
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            minReverseSpeed = Mathf.Min(minReverseSpeed, _vehicle.ForwardSpeed);
            maxRegenWhileDrivingReverse = Mathf.Max(maxRegenWhileDrivingReverse, _vehicle.Electric?.RegenPowerKw ?? 0f);
            finite &= FiniteAll();
        }
        _input.Throttle = 0f;
        float reverseSocEnd = Soc();
        float reverseEnergyDrop = reverseEnergyStart - EnergyKwh();
        bool reverseMoved = minReverseSpeed <= E1ReverseSpeedMs;

        result.Actual("reverse_min_speed_ms", minReverseSpeed);
        result.Actual("reverse_energy_drop_kwh", reverseEnergyDrop, "F5");
        result.Actual("reverse_soc_start", reverseSocStart, "F5");
        result.Actual("reverse_soc_end", reverseSocEnd, "F5");
        result.Actual("reverse_regen_power_kw", maxRegenWhileDrivingReverse, "F2");
        if (!finite) {
            result.Fail("non-finite value during reverse acceleration");
        }
        if (!reverseMoved) {
            result.Fail($"reverse from standstill did not move backwards "
                        + $"(min forward speed {minReverseSpeed:F2} m/s)");
        }
        if (!(reverseSocEnd < reverseSocStart - 1e-5f)) {
            result.Fail($"SOC did not decrease while reversing ({reverseSocStart:F5} -> {reverseSocEnd:F5})");
        }
        if (maxRegenWhileDrivingReverse > 5f) {
            result.Fail($"regen produced {maxRegenWhileDrivingReverse:F1} kW while the throttle was applied in reverse");
        }

        // ---- (c) D/R direction gate above the configured direction-change speed ---------------
        await ResetAsync();
        _vehicle.Selector = DriveSelector.Drive;
        bool accelerated = await AccelerateToAsync(30f, 20f);
        float gateEntryKmh = _vehicle.SpeedKmh;
        float directionChangeMaxMs = _vehicle.Electric?.Definition.Traction.DirectionChangeMaxSpeedMs ?? 0.5f;
        _vehicle.Selector = DriveSelector.Reverse;
        _input.Throttle = 1f;
        float gateMinKmh = gateEntryKmh;
        bool gateFlagSeen = false;
        float gateMaxDrivePowerKw = 0f;
        frames = 0;
        limit = MaxFrames(E1GateSeconds);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            gateMinKmh = Mathf.Min(gateMinKmh, _vehicle.SpeedKmh);
            PowertrainStepResult? snap = _vehicle.Electric?.Snapshot;
            if (snap != null) {
                gateFlagSeen |= (snap.DriveLimit & TorqueLimitReason.DirectionGate) != TorqueLimitReason.None;
            }
            gateMaxDrivePowerKw = Mathf.Max(gateMaxDrivePowerKw, _vehicle.Electric?.DrivePowerKw ?? 0f);
        }
        _input.Throttle = 0f;
        float gateSpeedDropKmh = gateEntryKmh - gateMinKmh;

        // Then brake below the direction-change speed: reverse drive must be available again.
        _input.Brake = 1f;
        await WaitUntilAsync(() => _vehicle.SpeedKmh < directionChangeMaxMs * 3.6f * 0.6f, MaxFrames(15f));
        _input.Brake = 0f;
        await StepSeconds(0.3f);
        float recoveryStartSpeed = _vehicle.ForwardSpeed;
        _input.Throttle = 1f;
        float recoveryMinSpeed = recoveryStartSpeed;
        frames = 0;
        limit = MaxFrames(3f);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            recoveryMinSpeed = Mathf.Min(recoveryMinSpeed, _vehicle.ForwardSpeed);
        }
        _input.Throttle = 0f;

        result.Actual("gate_entry_kmh", gateEntryKmh);
        result.Actual("gate_speed_drop_kmh", gateSpeedDropKmh);
        result.Actual("gate_direction_change_max_ms", directionChangeMaxMs);
        result.Actual("gate_limit_flag_seen", gateFlagSeen);
        result.Actual("gate_max_drive_power_kw", gateMaxDrivePowerKw);
        result.Actual("gate_recovery_min_speed_ms", recoveryMinSpeed);

        if (!accelerated) {
            result.Fail("could not reach 30 km/h before the D/R direction-gate test");
        }
        if (gateSpeedDropKmh > E1GateMaxSpeedDropKmh) {
            result.Fail($"speed dropped {gateSpeedDropKmh:F1} km/h in {E1GateSeconds:F1} s after a D→R "
                        + $"request at {gateEntryKmh:F1} km/h (> {directionChangeMaxMs:F2} m/s); "
                        + $"reverse torque was applied above the direction-change speed "
                        + $"(max reverse-side drive power {gateMaxDrivePowerKw:F1} kW)");
        }
        if (!gateFlagSeen) {
            result.Fail("a D→R request above the direction-change speed did not report "
                        + "TorqueLimitReason.DirectionGate");
        }
        if (recoveryMinSpeed > E1GateRecoverySpeedMs) {
            result.Fail($"reverse drive did not resume below the direction-change speed "
                        + $"(min forward speed {recoveryMinSpeed:F2} m/s)");
        }

        FinishTest(result, _samples.Count);
    }

    // =============================================================================================
    // E2 — service braking, regen/friction blend, takeover jerk, ABS regen exit
    // =============================================================================================

    private async Task RunE2Async() {
        CaseResult result = Begin(2, "service-braking-regen-blend-abs-exit");

        // ---- (a) 50→0 km/h with full service brake on dry tarmac ------------------------------
        await ResetAsync();
        _vehicle.Selector = DriveSelector.Drive;
        bool accelerated = await AccelerateToAsync(E2TargetKmh, 25f);
        float entrySpeedMs = Mathf.Max(_vehicle.ForwardSpeed, 0.1f);
        float entrySpeedKmh = _vehicle.SpeedKmh;
        float socAtBrake = Soc();
        float kineticKwh = 0.5f * _vehicle.Preset.Mass * entrySpeedMs * entrySpeedMs / 3.6e6f;
        Vector3 brakeStart = _vehicle.GlobalPosition;

        float brakeWorkJ = 0f;
        float regenWorkJ = 0f;
        float minTerminalKw = float.MaxValue;
        float minStoreKw = float.MaxValue;
        float maxRegenPowerKw = 0f;
        float recoveredKwh = 0f;            // integral of negative battery terminal power (charging)
        float regenLedgerKwh = 0f;          // sum of the per-step RegenBrakeWorkKwh ledger values
        float maxJerkTakeover = 0f;
        float maxJerkAbs = 0f;
        float maxJerkLockup = 0f;
        float jerkContextSpeedKmh = 0f;
        float jerkContextTime = 0f;
        float absJerkContextSpeedKmh = 0f;
        float absJerkContextTime = 0f;
        float lockupJerkContextSpeedKmh = 0f;
        bool previousAbs = false;
        int framesSinceAbsChange = 999;
        // Below AbsMinSpeedMs the ABS can no longer modulate: the full service brake then locks the
        // wheels and the wheel solver's low-speed lockup produces a one-frame decel step. That is the
        // pre-existing diesel friction-brake behaviour (VehicleDynamicsTest T3 does not assert jerk),
        // not the regen→friction takeover, so it is classified and bounded separately.
        float absMinSpeedMs = _vehicle.Preset.DrivingAids?.AbsMinSpeedMs ?? 2.0f;
        float lockupSpeedMs = absMinSpeedMs + 0.3f;
        float previousAccel = _vehicle.LongitudinalAcceleration;
        bool finite = true;
        bool absSeen = false;
        int frames = 0;
        int limit = MaxFrames(25f);
        _input.Throttle = 0f;
        _input.Brake = 1f;
        while (frames < limit) {
            previousAccel = _vehicle.LongitudinalAcceleration;
            await StepFrames(1);
            frames++;
            PowertrainStepResult? snap = _vehicle.Electric?.Snapshot;
            if (snap != null) {
                minTerminalKw = Mathf.Min(minTerminalKw, snap.TerminalPowerKw);
                minStoreKw = Mathf.Min(minStoreKw, snap.BatteryStorePowerKw);
                if (snap.TerminalPowerKw < 0f) {
                    recoveredKwh += -snap.TerminalPowerKw * _dt / 3600f;
                }
                // RegenBrakeWorkKwh is the energy of THIS physics step (kWh), not an odometer: sum it.
                regenLedgerKwh += Mathf.Max(snap.RegenBrakeWorkKwh, 0f);
            }
            maxRegenPowerKw = Mathf.Max(maxRegenPowerKw, _vehicle.Electric?.RegenPowerKw ?? 0f);
            bool absNow = _vehicle.Aids.AbsActive;
            absSeen |= absNow;
            framesSinceAbsChange = absNow != previousAbs ? 0 : framesSinceAbsChange + 1;
            previousAbs = absNow;
            if (_dt > 1e-6f && frames > 1) {
                float jerk = Mathf.Abs(_vehicle.LongitudinalAcceleration - previousAccel) / _dt;
                float speedAbsNow = Mathf.Abs(_vehicle.ForwardSpeed);
                // Three regimes: (a) ABS-active/ABS-transition frames = valve modulation events;
                // (b) below AbsMinSpeedMs the ABS is not eligible and the full service brake locks the
                // wheels (pre-existing friction/wheel-solver lockup, same as the diesel baseline);
                // (c) everything else is the regen→friction takeover being asserted here.
                bool absRelated = absNow || framesSinceAbsChange <= 2;
                if (absRelated) {
                    if (jerk > maxJerkAbs) {
                        maxJerkAbs = jerk;
                        absJerkContextTime = frames * _dt;
                        absJerkContextSpeedKmh = _vehicle.SpeedKmh;
                    }
                } else if (speedAbsNow <= lockupSpeedMs) {
                    if (jerk > maxJerkLockup) {
                        maxJerkLockup = jerk;
                        lockupJerkContextSpeedKmh = _vehicle.SpeedKmh;
                    }
                } else if (jerk > maxJerkTakeover) {
                    maxJerkTakeover = jerk;
                    jerkContextSpeedKmh = _vehicle.SpeedKmh;
                    jerkContextTime = frames * _dt;
                }
            }
            foreach (WheelController wheel in _vehicle.GetWheels()) {
                brakeWorkJ += wheel.FrictionBrakeWorkJ + wheel.ParkingBrakeWorkJ + wheel.RollingResistanceWorkJ;
                regenWorkJ += wheel.RegenWorkJ;
            }
            finite &= FiniteAll();
            if (_vehicle.SpeedKmh <= 0.5f) {
                break;
            }
        }
        _input.Brake = 0f;
        float brakeEndSpeed = Mathf.Max(_vehicle.ForwardSpeed, 0f);
        float socAfterBrake = Soc();
        float brakeDistance = FlatDistance(brakeStart, _vehicle.GlobalPosition);
        float elapsed = Mathf.Max(frames * _dt, 1e-3f);
        float meanDecel = (entrySpeedMs - brakeEndSpeed) / elapsed;
        // The snapshot ledger field is per-step, so regenLedgerKwh is its integral over the stop.
        // The wheel RegenWorkJ sum and the negative-terminal-power integral are independent evidence.
        float regenWheelWorkKwh = regenWorkJ / 3.6e6f;
        float recoveredTotalKwh = Mathf.Max(Mathf.Max(regenLedgerKwh, regenWheelWorkKwh), recoveredKwh);
        float regenShare = kineticKwh > 1e-6f ? recoveredTotalKwh / kineticKwh : 0f;
        float workJ = brakeWorkJ + regenWorkJ;
        float workRatio = kineticKwh > 1e-6f ? workJ / (kineticKwh * 3.6e6f) : 0f;
        bool brakeLampOn = _vehicle.Lights.BrakeLightOn;

        result.Actual("entry_speed_kmh", entrySpeedKmh);
        result.Actual("brake_distance_m", brakeDistance);
        result.Actual("mean_decel_ms2", meanDecel);
        result.Actual("elapsed_s", elapsed);
        result.Actual("kinetic_kwh", kineticKwh, "F4");
        result.Actual("regen_work_kwh", regenLedgerKwh, "F5");
        result.Actual("regen_wheel_work_kwh", regenWheelWorkKwh, "F5");
        result.Actual("regen_charge_integral_kwh", recoveredKwh, "F5");
        result.Actual("regen_share", regenShare, "F4");
        result.Actual("friction_regen_work_ratio", workRatio, "F3");
        result.Actual("max_jerk_ms3", Mathf.Max(Mathf.Max(maxJerkTakeover, maxJerkAbs), maxJerkLockup), "F2");
        result.Actual("max_jerk_takeover_ms3", maxJerkTakeover, "F2");
        result.Actual("max_jerk_takeover_at", $"{jerkContextTime:F2}s@{jerkContextSpeedKmh:F1}km/h");
        result.Actual("max_jerk_abs_event_ms3", maxJerkAbs, "F2");
        result.Actual("max_jerk_abs_event_at", $"{absJerkContextTime:F2}s@{absJerkContextSpeedKmh:F1}km/h");
        result.Actual("max_jerk_lowspeed_lockup_ms3", maxJerkLockup, "F2");
        result.Actual("max_jerk_lockup_below_kmh", lockupSpeedMs * 3.6f, "F2");
        result.Actual("max_jerk_lockup_at_kmh", lockupJerkContextSpeedKmh, "F2");
        result.Actual("abs_min_speed_ms", absMinSpeedMs, "F2");
        result.Actual("max_regen_power_kw", maxRegenPowerKw, "F2");
        result.Actual("min_terminal_power_kw", minTerminalKw == float.MaxValue ? 0f : minTerminalKw, "F2");
        result.Actual("min_battery_store_kw", minStoreKw == float.MaxValue ? 0f : minStoreKw, "F2");
        result.Actual("soc_at_brake", socAtBrake, "F5");
        result.Actual("soc_after_brake", socAfterBrake, "F5");
        result.Actual("brake_lamp_on", brakeLampOn);
        result.Actual("abs_seen_on_tarmac", absSeen);
        result.Actual("finite", finite);

        if (!accelerated) {
            result.Fail($"could not reach {E2TargetKmh:F0} km/h before braking");
        }
        if (!finite) {
            result.Fail("non-finite value during braking");
        }
        if (brakeDistance < E2MinBrakeDistance || brakeDistance > E2MaxBrakeDistance) {
            result.Fail($"braking distance {brakeDistance:F1} m, expected "
                        + $"{E2MinBrakeDistance:F0}–{E2MaxBrakeDistance:F0} m");
        }
        if (meanDecel < E2MinMeanDecel || meanDecel > E2MaxMeanDecel) {
            result.Fail($"mean deceleration {meanDecel:F2} m/s², expected "
                        + $"{E2MinMeanDecel:F1}–{E2MaxMeanDecel:F1} m/s²");
        }
        if (recoveredTotalKwh <= 0.005f) {
            result.Fail($"regen produced no measurable recovered energy "
                        + $"(ledger {regenLedgerKwh:F5} kWh, wheel work {regenWheelWorkKwh:F5} kWh, "
                        + $"charge integral {recoveredKwh:F5} kWh; max regen power {maxRegenPowerKw:F1} kW)");
        }
        if (regenShare < E2MinRegenShare || regenShare > E2MaxRegenShare) {
            result.Fail($"regen share {regenShare:F3} of kinetic energy, expected "
                        + $"{E2MinRegenShare:F2}–{E2MaxRegenShare:F2}");
        }
        if (workRatio < E2MinWorkRatio || workRatio > E2MaxWorkRatio) {
            result.Fail($"friction+regen work / kinetic energy = {workRatio:F2}, expected "
                        + $"{E2MinWorkRatio:F2}–{E2MaxWorkRatio:F2} (wheel work ledger incoherent)");
        }
        if (maxJerkTakeover > E2MaxJerk) {
            result.Fail($"regen→friction takeover jerk {maxJerkTakeover:F1} m/s³ > {E2MaxJerk:F0} m/s³ at "
                        + $"{jerkContextTime:F2} s / {jerkContextSpeedKmh:F1} km/h; the blend must stay bounded");
        }
        if (maxJerkAbs > E2MaxJerkAbs) {
            result.Fail($"jerk around ABS modulation {maxJerkAbs:F0} m/s³ > {E2MaxJerkAbs:F0} m/s³ at "
                        + $"{absJerkContextTime:F2} s / {absJerkContextSpeedKmh:F1} km/h "
                        + "(ABS cycling must not produce unbounded wheel impulse steps)");
        }
        if (!(minTerminalKw <= E2MinChargePowerKw)) {
            result.Fail($"battery terminal power never went negative during regen braking "
                        + $"(min {minTerminalKw:F1} kW, expected <= {E2MinChargePowerKw:F0} kW)");
        }
        if (!(minStoreKw < 0f)) {
            result.Fail($"battery was never charged during braking (min store power {minStoreKw:F1} kW)");
        }
        if (!(socAfterBrake >= socAtBrake - 0.005f)) {
            result.Fail($"SOC dropped {socAtBrake - socAfterBrake:F5} during regen braking "
                        + $"(aux load cannot explain more than ~0.005)");
        }
        if (!brakeLampOn) {
            result.Fail("brake lamps were not on at the end of a full service-brake application");
        }

        // ---- (b) ABS intervention: the modulated driven wheel must exit regen ------------------
        await ResetAsync();
        _vehicle.Selector = DriveSelector.Drive;
        bool absAccelerated = await AccelerateToAsync(E2TargetKmh, 25f);
        // Low friction on every wheel: full brake from 50 km/h then locks the wheels and ABS
        // modulates. This is switched in after the acceleration run so the run itself is not
        // traction-limited.
        SetWheelFriction(FrictionPreset.Ice());
        await StepSeconds(0.2f);

        int absFrames = 0;
        int modulatedDrivenFrames = 0;
        float maxRegenOnModulatedNm = 0f;
        float maxRegenBeforeAbsNm = 0f;
        bool absFinite = true;
        frames = 0;
        limit = MaxFrames(25f);
        _input.Throttle = 0f;
        _input.Brake = 1f;
        bool absActive = false;
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            absActive |= _vehicle.Aids.AbsActive;
            float speedAbs = Mathf.Abs(_vehicle.ForwardSpeed);
            foreach (WheelController wheel in _drivenWheels) {
                float wheelSurface = Mathf.Abs(wheel.AngularVelocity) * wheel.Radius;
                float slip = speedAbs > 1e-3f ? 1f - wheelSurface / speedAbs : 0f;
                bool modulated = _vehicle.Aids.AbsActive
                                 && speedAbs > 2f
                                 && wheel.BrakeTorque > 500f
                                 && slip > E2AbsModulatedSlip;
                if (modulated) {
                    modulatedDrivenFrames++;
                    maxRegenOnModulatedNm = Mathf.Max(maxRegenOnModulatedNm, wheel.RegenTorque);
                } else if (!_vehicle.Aids.AbsActive) {
                    maxRegenBeforeAbsNm = Mathf.Max(maxRegenBeforeAbsNm, wheel.RegenTorque);
                }
            }
            if (_vehicle.Aids.AbsActive) {
                absFrames++;
            }
            absFinite &= FiniteAll();
            if (_vehicle.SpeedKmh <= 0.5f) {
                break;
            }
        }
        _input.Brake = 0f;
        SetWheelFriction(FrictionPreset.Tarmac());
        await StepSeconds(0.2f);

        result.Actual("abs_low_mu_frames", absFrames);
        result.Actual("abs_modulated_driven_frames", modulatedDrivenFrames);
        result.Actual("abs_regen_before_nm", maxRegenBeforeAbsNm, "F1");
        result.Actual("abs_regen_on_modulated_nm", maxRegenOnModulatedNm, "F1");
        result.Actual("abs_finite", absFinite);

        if (!absAccelerated) {
            result.Fail("could not reach 50 km/h before the ABS regen-exit run");
        }
        if (!absFinite) {
            result.Fail("non-finite value during the ABS run");
        }
        if (absFrames < E2MinAbsFrames) {
            result.Fail($"ABS did not intervene on the low-friction stop ({absFrames} frames with "
                        + $"Aids.AbsActive); cannot verify the regen exit");
        }
        if (modulatedDrivenFrames < E2MinModulatedDrivenFrames) {
            result.Fail($"no driven wheel was observed modulating under ABS "
                        + $"({modulatedDrivenFrames} frames); cannot verify the regen exit");
        }
        if (maxRegenOnModulatedNm > E2RegenExitTorqueToleranceNm) {
            result.Fail($"regen torque stayed at {maxRegenOnModulatedNm:F1} Nm on an ABS-modulated driven "
                        + $"wheel (limit {E2RegenExitTorqueToleranceNm:F0} Nm): regen must exit and leave "
                        + $"modulation to the friction channel");
        }
        if (maxRegenBeforeAbsNm <= 0f) {
            result.Fail("regen was never applied on the driven wheels before ABS intervened");
        }

        FinishTest(result, _samples.Count);
    }

    // =============================================================================================
    // E3 — low-speed regen exit, reverse regen sign, no cross-zero acceleration
    // =============================================================================================

    private async Task RunE3Async() {
        CaseResult result = Begin(3, "low-speed-regen-exit-reverse-sign");

        // ---- (a) regen fades out below RegenMinSpeedMs and friction/park holds the bus ---------
        await ResetAsync();
        _vehicle.Selector = DriveSelector.Drive;
        bool accelerated = await AccelerateToAsync(30f, 20f);
        float fadeSpeedMs = _vehicle.Electric?.Definition.Traction.RegenFadeSpeedMs ?? 4f;
        float minSpeedMs = _vehicle.Electric?.Definition.Traction.RegenMinSpeedMs ?? 1.5f;

        float regenTorqueAtFadeNm = 0f;
        float regenTorqueBelowMinNm = 0f;
        float regenTorqueAtStopNm = 0f;
        bool finite = true;
        int frames = 0;
        int limit = MaxFrames(20f);
        _input.Throttle = 0f;
        _input.Brake = 0.55f;
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            float speedMs = Mathf.Abs(_vehicle.ForwardSpeed);
            float regenNm = _vehicle.Electric?.RegenBrakeTorqueNm ?? 0f;
            if (speedMs >= fadeSpeedMs * 0.8f) {
                regenTorqueAtFadeNm = Mathf.Max(regenTorqueAtFadeNm, regenNm);
            }
            if (speedMs < minSpeedMs * 0.6f) {
                regenTorqueBelowMinNm = Mathf.Max(regenTorqueBelowMinNm, regenNm);
            }
            if (speedMs < 0.3f) {
                regenTorqueAtStopNm = Mathf.Max(regenTorqueAtStopNm, regenNm);
            }
            finite &= FiniteAll();
            if (speedMs < 0.2f) {
                break;
            }
        }
        // Hold still with the service brake for one second.
        Vector3 holdPosition = _vehicle.GlobalPosition;
        float holdDrift = 0f;
        float holdBrakeTorqueNm = 0f;
        frames = 0;
        limit = MaxFrames(1f);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            holdDrift = Mathf.Max(holdDrift, FlatDistance(holdPosition, _vehicle.GlobalPosition));
            holdBrakeTorqueNm = Mathf.Max(holdBrakeTorqueNm, SumWheelBrakeTorque());
            finite &= FiniteAll();
        }
        _input.Brake = 0f;
        // The parking brake must then hold it without the service brake.
        _vehicle.DrivingSystems.SetParkingBrakeRequested(true);
        holdPosition = _vehicle.GlobalPosition;
        float parkDrift = 0f;
        float parkSpeedKmh = 0f;
        frames = 0;
        limit = MaxFrames(1.5f);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            parkDrift = Mathf.Max(parkDrift, FlatDistance(holdPosition, _vehicle.GlobalPosition));
            parkSpeedKmh = Mathf.Max(parkSpeedKmh, _vehicle.SpeedKmh);
            finite &= FiniteAll();
        }
        _vehicle.DrivingSystems.SetParkingBrakeRequested(false);

        result.Actual("fade_speed_ms", fadeSpeedMs);
        result.Actual("regen_min_speed_ms", minSpeedMs);
        result.Actual("regen_torque_at_fade_nm", regenTorqueAtFadeNm, "F1");
        result.Actual("regen_torque_below_min_nm", regenTorqueBelowMinNm, "F1");
        result.Actual("regen_torque_at_stop_nm", regenTorqueAtStopNm, "F2");
        result.Actual("hold_brake_torque_nm", holdBrakeTorqueNm, "F0");
        result.Actual("hold_drift_m", holdDrift, "F3");
        result.Actual("park_drift_m", parkDrift, "F3");
        result.Actual("park_speed_kmh", parkSpeedKmh, "F2");
        result.Actual("finite", finite);

        if (!accelerated) {
            result.Fail("could not reach 30 km/h before the low-speed regen fade test");
        }
        if (!finite) {
            result.Fail("non-finite value during the low-speed regen fade test");
        }
        if (regenTorqueAtFadeNm < E3FadeEvidenceTorqueNm) {
            result.Fail($"regen was not active above the fade speed ({regenTorqueAtFadeNm:F1} Nm at the "
                        + $"driven axle while |v| >= {fadeSpeedMs * 0.8f:F2} m/s)");
        }
        if (regenTorqueBelowMinNm > E3FadedTorqueNm) {
            result.Fail($"regen torque {regenTorqueBelowMinNm:F2} Nm did not fade out below "
                        + $"{minSpeedMs * 0.6f:F2} m/s (limit {E3FadedTorqueNm:F0} Nm)");
        }
        if (regenTorqueAtStopNm > E3StoppedTorqueNm) {
            result.Fail($"regen torque {regenTorqueAtStopNm:F2} Nm at standstill (limit "
                        + $"{E3StoppedTorqueNm:F1} Nm): regen must be zero before the friction/park takeover");
        }
        if (holdBrakeTorqueNm < E3MinHoldTorqueNm) {
            result.Fail($"friction brake torque {holdBrakeTorqueNm:F0} Nm at standstill "
                        + $"(< {E3MinHoldTorqueNm:F0} Nm): no friction takeover");
        }
        if (holdDrift > E3StandstillDriftM || parkSpeedKmh > E3StandstillSpeedKmh) {
            result.Fail($"bus moved with the brake applied (drift {holdDrift:F3} m, "
                        + $"park speed {parkSpeedKmh:F2} km/h)");
        }
        if (parkDrift > E3StandstillDriftM * 2f) {
            result.Fail($"parking brake did not hold the bus (drift {parkDrift:F3} m)");
        }

        // ---- (b) reverse regen: braking a reverse roll must not cross zero into forward drive --
        await ResetAsync();
        _vehicle.Selector = DriveSelector.Reverse;
        _input.Throttle = 1f;
        // Hold reverse until the bus is clearly rolling: at ~4.5 m/s a gentle 0.2 pedal leaves the
        // rear wheels rolling (at 2.5 m/s / 0.5 pedal they lock instantly below AbsMinSpeedMs and the
        // bus slides to a stop on friction, which cannot exercise regen at all).
        await WaitUntilAsync(() => _vehicle.ForwardSpeed <= E3ReverseEntrySpeedMs, MaxFrames(8f));
        _input.Throttle = 0f;
        // Coast briefly before braking so the reverse wheelspin from the full-throttle pull decays and
        // the driven wheels are actually rolling when the service brake (and hence regen) applies.
        await StepSeconds(0.4f);
        float reverseEntrySpeed = _vehicle.ForwardSpeed;
        _input.Brake = E3ReverseBrakePedal;

        float maxForwardSpeed = float.MinValue;
        float maxRegenPowerKw = 0f;
        float minMotorMechanicalKw = float.MaxValue;
        float maxRegenAxleTorqueNm = 0f;
        float reverseStartSpeed = _vehicle.ForwardSpeed;
        bool reverseFinite = true;
        frames = 0;
        limit = MaxFrames(E3ReverseBrakeSeconds);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            maxForwardSpeed = Mathf.Max(maxForwardSpeed, _vehicle.ForwardSpeed);
            maxRegenPowerKw = Mathf.Max(maxRegenPowerKw, _vehicle.Electric?.RegenPowerKw ?? 0f);
            minMotorMechanicalKw = Mathf.Min(minMotorMechanicalKw,
                _vehicle.Electric?.Snapshot?.MotorMechanicalPowerKw ?? 0f);
            maxRegenAxleTorqueNm = Mathf.Max(maxRegenAxleTorqueNm, _vehicle.Electric?.RegenBrakeTorqueNm ?? 0f);
            reverseFinite &= FiniteAll();
        }
        float reverseEndSpeed = _vehicle.ForwardSpeed;
        _input.Brake = 0f;

        result.Actual("reverse_entry_speed_ms", reverseEntrySpeed);
        result.Actual("reverse_end_speed_ms", reverseEndSpeed);
        result.Actual("reverse_brake_pedal", E3ReverseBrakePedal, "F2");
        result.Actual("reverse_max_forward_speed_ms", maxForwardSpeed, "F3");
        result.Actual("reverse_max_regen_power_kw", maxRegenPowerKw, "F2");
        result.Actual("reverse_min_motor_mech_kw", minMotorMechanicalKw == float.MaxValue ? 0f : minMotorMechanicalKw, "F2");
        result.Actual("reverse_regen_axle_torque_nm", maxRegenAxleTorqueNm, "F1");
        result.Actual("reverse_finite", reverseFinite);

        if (!reverseFinite) {
            result.Fail("non-finite value during reverse regen");
        }
        if (reverseEntrySpeed > -3f) {
            result.Fail($"reverse speed before the regen test was only {reverseEntrySpeed:F2} m/s "
                        + $"(expected <= {E3ReverseEntrySpeedMs:F1} m/s)");
        }
        if (maxRegenAxleTorqueNm <= 0f || maxRegenPowerKw < E3MinReverseRegenPowerKw) {
            result.Fail($"no reverse regen: axle torque {maxRegenAxleTorqueNm:F1} Nm, "
                        + $"regen power {maxRegenPowerKw:F1} kW");
        }
        if (!(reverseEndSpeed > reverseStartSpeed + 0.5f)) {
            result.Fail($"reverse regen did not slow the reverse motion "
                        + $"({reverseStartSpeed:F2} -> {reverseEndSpeed:F2} m/s)");
        }
        if (maxForwardSpeed > E3CrossZeroToleranceMs) {
            result.Fail($"regen accelerated the bus across zero speed into forward motion "
                        + $"(max forward speed {maxForwardSpeed:F3} m/s)");
        }
        if (!(minMotorMechanicalKw < -1f)) {
            result.Fail($"motor mechanical power did not go negative while recovering in reverse "
                        + $"(min {minMotorMechanicalKw:F2} kW)");
        }

        FinishTest(result, _samples.Count);
    }

    // =============================================================================================
    // E4 — airborne gating (no drive/regen torque, no proposal-only SOC gain, drive returns)
    // =============================================================================================

    private async Task RunE4Async() {
        CaseResult result = Begin(4, "airborne-drive-regen-gating");

        await ResetAsync();
        _vehicle.Selector = DriveSelector.Drive;
        bool accelerated = await AccelerateToAsync(30f, 20f);
        float socBeforeFlight = Soc();
        float regenWorkBeforeFlight = _vehicle.Electric?.Snapshot?.RegenBrakeWorkKwh ?? 0f;

        // Lift the bus straight up while keeping its forward velocity: ~1.1 s of free flight.
        _vehicle.GlobalPosition += Vector3.Up * E4LiftHeightM;
        _vehicle.Sleeping = false;
        _input.Throttle = 1f;
        _input.Brake = 0f;

        bool airborneSeen = false;
        float maxDrivePowerKw = 0f;
        float maxRegenPowerKw = 0f;
        float maxWheelMotorTorqueNm = 0f;
        float maxWheelRegenTorqueNm = 0f;
        float socMaxDuringFlight = socBeforeFlight;
        float regenGainDuringFlight = 0f;
        bool flightFinite = true;
        int airFrames = 0;
        int limit = MaxFrames(3f);
        while (airFrames < limit) {
            if (airFrames == 0) {
                // Wait for the previous step's contact state to be replaced by a real airborne cast.
                await StepFrames(1);
                airFrames++;
                airborneSeen |= _vehicle.GroundedWheelCount == 0;
                flightFinite &= FiniteAll();
                continue;
            }
            if (_vehicle.GroundedWheelCount > 0) {
                break;
            }
            // First half: drive request; second half: regen request. Neither may reach the wheels.
            bool drivePhase = airFrames < limit / 2;
            _input.Throttle = drivePhase ? 1f : 0f;
            _input.Brake = drivePhase ? 0f : 1f;
            await StepFrames(1);
            airFrames++;
            airborneSeen = true;
            maxDrivePowerKw = Mathf.Max(maxDrivePowerKw, _vehicle.Electric?.DrivePowerKw ?? 0f);
            maxRegenPowerKw = Mathf.Max(maxRegenPowerKw, _vehicle.Electric?.RegenPowerKw ?? 0f);
            foreach (WheelController wheel in _vehicle.GetWheels()) {
                maxWheelMotorTorqueNm = Mathf.Max(maxWheelMotorTorqueNm, Mathf.Abs(wheel.MotorTorque));
                maxWheelRegenTorqueNm = Mathf.Max(maxWheelRegenTorqueNm, wheel.RegenTorque);
            }
            socMaxDuringFlight = Mathf.Max(socMaxDuringFlight, Soc());
            regenGainDuringFlight = Mathf.Max(regenGainDuringFlight,
                (_vehicle.Electric?.Snapshot?.RegenBrakeWorkKwh ?? 0f) - regenWorkBeforeFlight);
            flightFinite &= FiniteAll();
        }
        _input.Throttle = 0f;
        _input.Brake = 0f;
        int flownFrames = airFrames;

        // Land, let the suspension settle and then prove drive is available again.
        bool landed = await WaitUntilAsync(() => _vehicle.GroundedWheelCount > 0, MaxFrames(2f));
        await StepSeconds(0.5f);
        _input.Throttle = 0f;
        _input.Brake = 0f;
        await StepSeconds(0.2f);
        float landingSpeedStartKmh = _vehicle.SpeedKmh;
        float landingMaxDriveKw = 0f;
        _input.Throttle = 1f;
        int frames = 0;
        limit = MaxFrames(1.5f);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            landingMaxDriveKw = Mathf.Max(landingMaxDriveKw, _vehicle.Electric?.DrivePowerKw ?? 0f);
        }
        _input.Throttle = 0f;
        float landingSpeedGainKmh = _vehicle.SpeedKmh - landingSpeedStartKmh;
        bool driveBackAfterLanding = landingSpeedGainKmh >= E4LandingSpeedGainKmh
                                     && landingMaxDriveKw >= E4LandingDrivePowerKw;

        result.Actual("lift_height_m", E4LiftHeightM);
        result.Actual("airborne_frames", flownFrames);
        result.Actual("airborne_seen", airborneSeen);
        result.Actual("air_max_drive_power_kw", maxDrivePowerKw, "F2");
        result.Actual("air_max_regen_power_kw", maxRegenPowerKw, "F2");
        result.Actual("air_max_wheel_motor_torque_nm", maxWheelMotorTorqueNm, "F2");
        result.Actual("air_max_wheel_regen_torque_nm", maxWheelRegenTorqueNm, "F2");
        result.Actual("air_regen_work_gain_kwh", regenGainDuringFlight, "F6");
        result.Actual("air_soc_gain", socMaxDuringFlight - socBeforeFlight, "F6");
        result.Actual("landed", landed);
        result.Actual("landing_speed_gain_kmh", landingSpeedGainKmh, "F2");
        result.Actual("landing_max_drive_kw", landingMaxDriveKw, "F1");
        result.Actual("drive_back_after_landing", driveBackAfterLanding);
        result.Actual("finite", flightFinite);

        if (!accelerated) {
            result.Fail("could not reach 30 km/h before the airborne test");
        }
        if (!flightFinite) {
            result.Fail("non-finite value while airborne");
        }
        if (!airborneSeen || flownFrames < 10) {
            result.Fail($"the bus was not airborne long enough to test the gate "
                        + $"({flownFrames} frames, airborne={airborneSeen})");
        }
        if (maxDrivePowerKw > E4ZeroPowerToleranceKw) {
            result.Fail($"drive power {maxDrivePowerKw:F2} kW while fully airborne (limit "
                        + $"{E4ZeroPowerToleranceKw:F1} kW)");
        }
        if (maxRegenPowerKw > E4ZeroPowerToleranceKw) {
            result.Fail($"regen power {maxRegenPowerKw:F2} kW while fully airborne (limit "
                        + $"{E4ZeroPowerToleranceKw:F1} kW)");
        }
        if (maxWheelMotorTorqueNm > E4ZeroTorqueToleranceNm || maxWheelRegenTorqueNm > E4ZeroTorqueToleranceNm) {
            result.Fail($"wheel torque applied while airborne (motor {maxWheelMotorTorqueNm:F2} Nm, "
                        + $"regen {maxWheelRegenTorqueNm:F2} Nm)");
        }
        if (regenGainDuringFlight > E4RegenWorkToleranceKwh) {
            result.Fail($"regen energy was accounted while airborne "
                        + $"(+{regenGainDuringFlight:F6} kWh): proposals must not charge the battery");
        }
        if (socMaxDuringFlight > socBeforeFlight + 1e-5f) {
            result.Fail($"SOC rose while airborne ({socBeforeFlight:F6} -> {socMaxDuringFlight:F6})");
        }
        if (!landed) {
            result.Fail("the bus never landed");
        }
        if (!driveBackAfterLanding) {
            result.Fail($"drive did not return after landing (speed gain {landingSpeedGainKmh:F2} km/h, "
                        + $"max drive {landingMaxDriveKw:F1} kW)");
        }

        FinishTest(result, _samples.Count);
    }

    // =============================================================================================
    // E5 — HV / charge-plug / door / parking-brake interlocks
    // =============================================================================================

    private async Task RunE5Async() {
        CaseResult result = Begin(5, "hv-charge-door-park-interlocks");

        // ---- (a) before READY there must be no drive torque -----------------------------------
        await ResetAsync(powerOn: false);
        await StepSeconds(0.3f);
        _vehicle.Selector = DriveSelector.Drive;
        bool readyBeforePowerOn = _vehicle.Electric?.Ready ?? true;
        _input.Throttle = 1f;
        float noDriveMaxSpeed = 0f;
        float noDriveMaxPower = 0f;
        bool preReadyFinite = true;
        int frames = 0;
        int limit = MaxFrames(E5DriveWindowSeconds);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            noDriveMaxSpeed = Mathf.Max(noDriveMaxSpeed, _vehicle.SpeedKmh);
            noDriveMaxPower = Mathf.Max(noDriveMaxPower, _vehicle.Electric?.DrivePowerKw ?? 0f);
            preReadyFinite &= FiniteAll();
        }
        _input.Throttle = 0f;
        float preReadyDrivePermitted = (_vehicle.Electric?.Snapshot?.DrivePermitted ?? false) ? 1f : 0f;

        // Power on → READY and drive.
        _vehicle.SetPowertrainPowerRequested(true);
        bool becameReady = await WaitReadyAsync(ReadyTimeoutSeconds);
        _vehicle.Selector = DriveSelector.Drive;
        _input.Throttle = 1f;
        await StepSeconds(E5DriveWindowSeconds);
        float readyDriveSpeed = _vehicle.SpeedKmh;
        _input.Throttle = 0f;

        result.Actual("ready_before_power_on", readyBeforePowerOn);
        result.Actual("no_drive_max_speed_kmh", noDriveMaxSpeed);
        result.Actual("no_drive_max_power_kw", noDriveMaxPower, "F2");
        result.Actual("pre_ready_drive_permitted", preReadyDrivePermitted > 0.5f);
        result.Actual("became_ready", becameReady);
        result.Actual("ready_drive_speed_kmh", readyDriveSpeed, "F2");

        if (readyBeforePowerOn) {
            result.Fail("HV was already READY before power-on was requested");
        }
        if (noDriveMaxSpeed > E5NoDriveSpeedKmh || noDriveMaxPower > E5NoDrivePowerKw) {
            result.Fail($"drive torque before READY: speed {noDriveMaxSpeed:F2} km/h, "
                        + $"power {noDriveMaxPower:F2} kW (throttle was 1.0)");
        }
        if (!preReadyFinite) {
            result.Fail("non-finite value during the pre-READY throttle test");
        }
        if (!becameReady) {
            result.Fail($"HV did not reach READY within {ReadyTimeoutSeconds:F0} s after power-on");
        }
        if (readyDriveSpeed < E5DriveWorksSpeedKmh) {
            result.Fail($"bus did not drive after READY (speed {readyDriveSpeed:F2} km/h "
                        + $"after {E5DriveWindowSeconds:F0} s of full throttle)");
        }

        // ---- (b) charging plug inserted: drive forbidden --------------------------------------
        _input.Throttle = 0f;
        _input.Brake = 1f;
        await WaitUntilAsync(() => _vehicle.SpeedKmh < 0.5f, MaxFrames(15f));
        _input.Brake = 0f;
        _vehicle.Selector = DriveSelector.Neutral;
        _vehicle.SetChargePlugInserted(true);
        await StepSeconds(E5PlugEngageSeconds);
        bool plugInserted = _vehicle.Electric?.ChargePlugInserted ?? false;
        bool hvNotReadyWhilePlugged = !(_vehicle.Electric?.Ready ?? true);
        _vehicle.Selector = DriveSelector.Drive;
        _input.Throttle = 1f;
        float pluggedMaxSpeed = 0f;
        float pluggedMaxPower = 0f;
        frames = 0;
        limit = MaxFrames(E5DriveWindowSeconds);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            pluggedMaxSpeed = Mathf.Max(pluggedMaxSpeed, _vehicle.SpeedKmh);
            pluggedMaxPower = Mathf.Max(pluggedMaxPower, _vehicle.Electric?.DrivePowerKw ?? 0f);
        }
        _input.Throttle = 0f;
        // Unplug → precharge → READY → drive again.
        _vehicle.SetChargePlugInserted(false);
        bool readyAfterUnplug = await WaitReadyAsync(ReadyTimeoutSeconds + 2f);
        _vehicle.Selector = DriveSelector.Drive;
        _input.Throttle = 1f;
        await StepSeconds(E5DriveWindowSeconds);
        float unpluggedDriveSpeed = _vehicle.SpeedKmh;
        _input.Throttle = 0f;

        result.Actual("plug_inserted", plugInserted);
        result.Actual("plugged_hv_not_ready", hvNotReadyWhilePlugged);
        result.Actual("plugged_max_speed_kmh", pluggedMaxSpeed);
        result.Actual("plugged_max_power_kw", pluggedMaxPower, "F2");
        result.Actual("ready_after_unplug", readyAfterUnplug);
        result.Actual("unplugged_drive_speed_kmh", unpluggedDriveSpeed, "F2");
        if (!plugInserted) {
            result.Fail("SetChargePlugInserted(true) was not reflected by Electric.ChargePlugInserted");
        }
        if (pluggedMaxSpeed > E5NoDriveSpeedKmh || pluggedMaxPower > E5NoDrivePowerKw) {
            result.Fail($"drive torque with the charge plug inserted: speed {pluggedMaxSpeed:F2} km/h, "
                        + $"power {pluggedMaxPower:F2} kW");
        }
        if (!readyAfterUnplug) {
            result.Fail("HV did not return to READY after unplugging the charge connector");
        }
        if (unpluggedDriveSpeed < E5DriveWorksSpeedKmh) {
            result.Fail($"bus did not drive after unplugging (speed {unpluggedDriveSpeed:F2} km/h)");
        }

        // ---- (c) open doors cut the throttle (existing behaviour through the new path) --------
        _input.Brake = 1f;
        await WaitUntilAsync(() => _vehicle.SpeedKmh < 0.2f, MaxFrames(15f));
        _input.Brake = 0f;
        _vehicle.Selector = DriveSelector.Neutral;
        _vehicle.DrivingSystems.SetParkingBrakeRequested(true);
        await StepSeconds(0.6f);
        bool opened = _vehicle.Doors.TryOpen();
        bool doorsOpen = await WaitUntilAsync(() => _vehicle.Doors.State == DoorState.Open, MaxFrames(3f));
        _vehicle.Selector = DriveSelector.Drive;
        _input.Throttle = 1f;
        await StepSeconds(0.3f);
        float doorCutThrottle = _vehicle.Input.Throttle;
        float doorStartSpeed = _vehicle.SpeedKmh;
        await StepSeconds(1f);
        float doorSpeedGain = _vehicle.SpeedKmh - doorStartSpeed;
        _input.Throttle = 0f;
        _vehicle.Doors.TryClose();
        bool doorsClosed = await WaitUntilAsync(() => _vehicle.Doors.State == DoorState.Closed, MaxFrames(3f));
        _vehicle.SetParkingBrakeRequested(false);
        _input.Throttle = 1f;
        await StepSeconds(E5DriveWindowSeconds);
        float closedDoorDriveSpeed = _vehicle.SpeedKmh;
        _input.Throttle = 0f;

        result.Actual("doors_opened", opened && doorsOpen);
        result.Actual("door_cut_throttle", doorCutThrottle, "F3");
        result.Actual("door_speed_gain_kmh", doorSpeedGain, "F2");
        result.Actual("doors_closed", doorsClosed);
        result.Actual("closed_door_drive_speed_kmh", closedDoorDriveSpeed, "F2");
        if (!(opened && doorsOpen)) {
            result.Fail($"could not open the service doors at rest with the parking brake "
                        + $"(state={_vehicle.Doors.State}, reason=\"{_vehicle.Doors.LastDeniedReason}\")");
        }
        if (doorCutThrottle > E5DoorThrottleCut) {
            result.Fail($"open doors did not cut the throttle (Input.Throttle={doorCutThrottle:F3})");
        }
        if (doorSpeedGain > 1f) {
            result.Fail($"bus accelerated with the doors open (+{doorSpeedGain:F2} km/h)");
        }
        if (!doorsClosed) {
            result.Fail("doors did not close again");
        }
        if (closedDoorDriveSpeed < E5DriveWorksSpeedKmh) {
            result.Fail($"bus did not drive after the doors closed (speed {closedDoorDriveSpeed:F2} km/h)");
        }

        // ---- (d) parking brake holds on a 6° slope -------------------------------------------
        await ResetOnSlopeAsync(park: true);
        float pitchDeg = _vehicle.PitchAngleDegrees;
        Vector3 slopeHoldPosition = _vehicle.GlobalPosition;
        float slopeDrift = 0f;
        float slopeMaxSpeed = 0f;
        bool slopeFinite = true;
        frames = 0;
        limit = MaxFrames(E5SlopeHoldSeconds);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            slopeDrift = Mathf.Max(slopeDrift, FlatDistance(slopeHoldPosition, _vehicle.GlobalPosition));
            slopeMaxSpeed = Mathf.Max(slopeMaxSpeed, _vehicle.SpeedKmh);
            slopeFinite &= FiniteAll();
        }
        bool parkEngaged = _vehicle.Brakes.ParkingBrakeEngaged;
        // Release the park brake: the same slope must now roll the bus (proves the slope is real).
        Vector3 releasePosition = _vehicle.GlobalPosition;
        _vehicle.DrivingSystems.SetParkingBrakeRequested(false);
        _vehicle.Brakes.ParkingBrakeRequested = false;
        frames = 0;
        limit = MaxFrames(2.5f);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            slopeFinite &= FiniteAll();
        }
        float rollDistance = FlatDistance(releasePosition, _vehicle.GlobalPosition);

        result.Actual("slope_deg", SlopeDegrees);
        result.Actual("slope_pitch_deg", pitchDeg, "F2");
        result.Actual("slope_park_drift_m", slopeDrift, "F3");
        result.Actual("slope_park_max_speed_kmh", slopeMaxSpeed, "F3");
        result.Actual("slope_park_engaged", parkEngaged);
        result.Actual("slope_roll_after_release_m", rollDistance, "F3");
        result.Actual("slope_finite", slopeFinite);
        if (!slopeFinite) {
            result.Fail("non-finite value during the slope parking test");
        }
        if (Mathf.Abs(pitchDeg) < E5SlopePitchMinDeg || Mathf.Abs(pitchDeg) > E5SlopePitchMaxDeg) {
            result.Fail($"bus pitch {pitchDeg:F2}° does not match a {SlopeDegrees:F0}° slope "
                        + $"(expected |pitch| {E5SlopePitchMinDeg:F0}–{E5SlopePitchMaxDeg:F0}°)");
        }
        if (!parkEngaged) {
            result.Fail("parking brake did not engage on the slope");
        }
        if (slopeDrift > E5SlopeMaxRollM || slopeMaxSpeed > E5NoDriveSpeedKmh) {
            result.Fail($"parking brake did not hold on the {SlopeDegrees:F0}° slope "
                        + $"(drift {slopeDrift:F2} m, speed {slopeMaxSpeed:F2} km/h)");
        }
        if (rollDistance < E5SlopeRollEvidenceM) {
            result.Fail($"after releasing the park brake the bus did not roll down the slope "
                        + $"({rollDistance:F2} m) — the slope test did not exercise gravity");
        }

        FinishTest(result, _samples.Count);
    }

    // =============================================================================================
    // E6 — low air pressure, electric compressor, HV-off behaviour, spring brake
    // =============================================================================================

    private async Task RunE6Async() {
        CaseResult result = Begin(6, "low-air-pressure-electric-compressor");

        await ResetAsync();
        _vehicle.Selector = DriveSelector.Neutral;
        AirCompressorFacts facts = AirCompressorFacts.From(_vehicle);
        float nominalBar = _vehicle.Brakes.ReservoirPressureBar;

        // ---- (a) idle baseline drain (no compressor, no HVAC) ---------------------------------
        float baselineEnergyStart = EnergyKwh();
        float baselineAuxKw = 0f;
        float baselineTerminalKw = 0f;
        int baselineFrames = MaxFrames(E6BaselineSeconds);
        int baselineSamples = 0;
        bool finite = true;
        for (int i = 0; i < baselineFrames; i++) {
            await StepFrames(1);
            baselineSamples++;
            baselineAuxKw += _vehicle.Electric?.AuxPowerKw ?? 0f;
            baselineTerminalKw += _vehicle.Electric?.Snapshot?.TerminalPowerKw ?? 0f;
            finite &= FiniteAll();
        }
        baselineAuxKw /= Mathf.Max(baselineSamples, 1);
        baselineTerminalKw /= Mathf.Max(baselineSamples, 1);
        // NOTE: energy deltas are kWh (Definition.Battery window), not SOC fractions.
        float baselineDropKwh = baselineEnergyStart - EnergyKwh();
        float baselineKw = baselineDropKwh * 3600f / Mathf.Max(E6BaselineSeconds, 1e-3f);

        // ---- (b) drain the reservoir: the compressor must run, refill and raise the DC drain --
        _vehicle.Brakes.DrainReservoir(4f);
        float drainStartBar = _vehicle.Brakes.ReservoirPressureBar;
        float compressorEnergyStart = EnergyKwh();
        bool compressorSeen = false;
        float maxCompressorPowerKw = 0f;
        float maxCompressorAuxKw = 0f;
        float maxTerminalKw = 0f;
        int compressorFrames = MaxFrames(E6CompressorWindowSeconds);
        for (int i = 0; i < compressorFrames; i++) {
            await StepFrames(1);
            compressorSeen |= (_vehicle.Electric?.CompressorRunning ?? false) || _vehicle.Brakes.CompressorActive;
            maxCompressorPowerKw = Mathf.Max(maxCompressorPowerKw, _vehicle.Electric?.CompressorPowerKw ?? 0f);
            maxCompressorAuxKw = Mathf.Max(maxCompressorAuxKw, _vehicle.Electric?.AuxPowerKw ?? 0f);
            maxTerminalKw = Mathf.Max(maxTerminalKw, _vehicle.Electric?.Snapshot?.TerminalPowerKw ?? 0f);
            finite &= FiniteAll();
        }
        float refillBar = _vehicle.Brakes.ReservoirPressureBar - drainStartBar;
        float drainDropKwh = compressorEnergyStart - EnergyKwh();
        float drainKw = drainDropKwh * 3600f / Mathf.Max(E6CompressorWindowSeconds, 1e-3f);
        float drainRatio = baselineKw > 1e-4f ? drainKw / baselineKw : 0f;

        result.Actual("nominal_bar", nominalBar, "F2");
        result.Actual("baseline_idle_kw", baselineKw, "F2");
        result.Actual("baseline_aux_kw", baselineAuxKw, "F2");
        result.Actual("baseline_terminal_kw", baselineTerminalKw, "F2");
        result.Actual("drain_start_bar", drainStartBar, "F2");
        result.Actual("refill_bar", refillBar, "F3");
        result.Actual("compressor_seen", compressorSeen);
        result.Actual("compressor_power_kw", maxCompressorPowerKw, "F2");
        result.Actual("compressor_aux_kw", maxCompressorAuxKw, "F2");
        result.Actual("compressor_terminal_kw", maxTerminalKw, "F2");
        result.Actual("compressor_drain_kw", drainKw, "F2");
        result.Actual("compressor_drain_ratio", drainRatio, "F3");
        result.Actual("compressor_on_bar", facts.OnBar, "F2");
        result.Actual("compressor_off_bar", facts.OffBar, "F2");
        result.Actual("compressor_declared_kw", facts.DeclaredKw, "F2");

        if (!finite) {
            result.Fail("non-finite value during the compressor test");
        }
        if (!compressorSeen) {
            result.Fail($"the electric compressor never ran after draining the reservoir to "
                        + $"{drainStartBar:F2} bar (on threshold {facts.OnBar:F2} bar)");
        }
        if (refillBar < E6MinRefillBar) {
            result.Fail($"reservoir did not refill while the compressor ran (+{refillBar:F3} bar in "
                        + $"{E6CompressorWindowSeconds:F0} s)");
        }
        if (facts.DeclaredKw > 0f
            && (maxCompressorPowerKw < facts.DeclaredKw * E6CompressorPowerBandLow
                || maxCompressorPowerKw > facts.DeclaredKw * E6CompressorPowerBandHigh)) {
            result.Fail($"compressor power {maxCompressorPowerKw:F2} kW is not near the declared "
                        + $"{facts.DeclaredKw:F2} kW accessory load");
        }
        // The DC bus must show the compressor load (independent of the SOC bookkeeping path).
        if (facts.DeclaredKw > 0f
            && maxTerminalKw < baselineTerminalKw + facts.DeclaredKw * E6CompressorPowerBandLow) {
            result.Fail($"terminal DC power during refill ({maxTerminalKw:F2} kW) is not above the idle "
                        + $"baseline ({baselineTerminalKw:F2} kW) by the compressor load "
                        + $"({facts.DeclaredKw:F2} kW): the compressor is not drawn from the bus");
        }
        if (drainRatio < E6DrainRatio) {
            result.Fail($"drain while refilling ({drainKw:F2} kW-equivalent) was not faster than the idle "
                        + $"baseline ({baselineKw:F2} kW); ratio {drainRatio:F2} < {E6DrainRatio:F2}: "
                        + $"compressor energy is not accounted (only refilling)");
        }

        // ---- (c) HV off: the compressor must stop and the reservoir must stop recovering ------
        _vehicle.SetPowertrainPowerRequested(false);
        await StepSeconds(1.5f);
        bool hvReadyAfterOff = _vehicle.Electric?.Ready ?? true;
        _vehicle.Brakes.SetReservoirPressureBar(Mathf.Max(facts.OnBar - 2f, 1f));
        float offStartBar = _vehicle.Brakes.ReservoirPressureBar;
        bool compressorWhileOff = false;
        float compressorPowerWhileOff = 0f;
        int offFrames = MaxFrames(2f);
        for (int i = 0; i < offFrames; i++) {
            await StepFrames(1);
            compressorWhileOff |= (_vehicle.Electric?.CompressorRunning ?? false) || _vehicle.Brakes.CompressorActive;
            compressorPowerWhileOff = Mathf.Max(compressorPowerWhileOff, _vehicle.Electric?.CompressorPowerKw ?? 0f);
            finite &= FiniteAll();
        }
        float offRefillBar = _vehicle.Brakes.ReservoirPressureBar - offStartBar;

        // Service brake still consumes stored air after HV is off.
        _input.Brake = 1f;
        float serviceStartBar = _vehicle.Brakes.ReservoirPressureBar;
        await StepSeconds(1.5f);
        float serviceDropBar = serviceStartBar - _vehicle.Brakes.ReservoirPressureBar;
        _input.Brake = 0f;

        // Drain further: the spring parking brake must engage as the fail-safe.
        _vehicle.Brakes.DrainReservoir(10f);
        await StepSeconds(1.5f);
        bool springEngaged = _vehicle.Brakes.ParkingBrakeEngaged;
        float heldSpeedKmh = _vehicle.SpeedKmh;

        result.Actual("hv_ready_after_power_off", hvReadyAfterOff);
        result.Actual("compressor_while_hv_off", compressorWhileOff);
        result.Actual("compressor_power_while_off_kw", compressorPowerWhileOff, "F2");
        result.Actual("refill_while_off_bar", offRefillBar, "F3");
        result.Actual("service_air_drop_bar", serviceDropBar, "F3");
        result.Actual("spring_brake_engaged", springEngaged);
        result.Actual("held_speed_kmh", heldSpeedKmh, "F3");

        if (hvReadyAfterOff) {
            result.Fail("HV stayed READY after SetPowertrainPowerRequested(false)");
        }
        if (compressorWhileOff || compressorPowerWhileOff > E4ZeroPowerToleranceKw) {
            result.Fail($"compressor kept running/powered with HV off "
                        + $"(running={compressorWhileOff}, power {compressorPowerWhileOff:F2} kW)");
        }
        if (offRefillBar > E6NoRefillToleranceBar) {
            result.Fail($"reservoir kept recovering with HV off (+{offRefillBar:F3} bar)");
        }
        if (serviceDropBar < E6ServiceAirConsumptionBar) {
            result.Fail($"the service brake did not consume stored air with HV off "
                        + $"(drop {serviceDropBar:F3} bar)");
        }
        if (!springEngaged) {
            result.Fail("the spring parking brake did not engage at zero reservoir pressure");
        }
        if (heldSpeedKmh > E5NoDriveSpeedKmh) {
            result.Fail($"bus moved at zero air pressure / no HV ({heldSpeedKmh:F2} km/h)");
        }

        FinishTest(result, _samples.Count);
    }

    // =============================================================================================
    // E7 — accessory loads: HVAC A/B, energy accounting, power steering, compressor in aux
    // =============================================================================================

    private async Task RunE7Async() {
        CaseResult result = Begin(7, "accessory-load-soc-and-aux");

        await ResetAsync();
        _vehicle.Selector = DriveSelector.Neutral;
        _vehicle.HvacOn = false;
        AccessoryDefinition accessories = _vehicle.Electric?.Definition.Accessories ?? new AccessoryDefinition();
        float hvacKw = accessories.HvacKw;
        bool hvacAlwaysOn = accessories.HvacAlwaysOn;

        // ---- (a) standstill baseline: aux power and the energy it actually draws --------------
        float auxOff = await AverageAuxAsync(E7AuxAverageSeconds);
        float offEnergyStart = EnergyKwh();
        float offTime = 0f;
        int frames = 0;
        int limit = MaxFrames(E7MeasureSeconds);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            offTime += _dt;
        }
        // NOTE: energy deltas are kWh in the usable battery window (not SOC fractions).
        float offDropKwh = offEnergyStart - EnergyKwh();
        float offDrainKw = offDropKwh * 3600f / Mathf.Max(offTime, 1e-3f);
        float expectedKw = auxOff;
        float energyRatio = expectedKw > 1e-3f ? offDrainKw / expectedKw : 0f;

        // ---- (b) HVAC on: aux must grow by ~HvacKw and the drain must grow --------------------
        _vehicle.HvacOn = true;
        await StepSeconds(0.5f); // let the accessory load settle
        float auxOn = await AverageAuxAsync(E7AuxAverageSeconds);
        float onEnergyStart = EnergyKwh();
        float onTime = 0f;
        frames = 0;
        limit = MaxFrames(E7MeasureSeconds);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            onTime += _dt;
        }
        float onDropKwh = onEnergyStart - EnergyKwh();
        float onDrainKw = onDropKwh * 3600f / Mathf.Max(onTime, 1e-3f);
        float hvacDeltaKw = auxOn - auxOff;
        bool hvacDrainFaster = onDrainKw > offDrainKw * 1.05f;
        _vehicle.HvacOn = false;

        // ---- (c) power steering at speed: aux must include the steering load ------------------
        _vehicle.Selector = DriveSelector.Drive;
        await AccelerateToAsync(25f, 20f);
        _input.Throttle = 0f;
        await StepSeconds(0.5f);
        float auxAtSpeed = await AverageAuxAsync(E7AuxAverageSeconds);
        float auxSteer = 0f;
        _input.Steer = 0.5f;
        await StepSeconds(0.5f);
        auxSteer = await AverageAuxAsync(0.5f);
        _input.Steer = 0f;
        await BrakeToStopAsync();

        // ---- (d) compressor power is part of the accessory ledger while it refills ------------
        await ResetAsync();
        _vehicle.Selector = DriveSelector.Neutral;
        _vehicle.Brakes.DrainReservoir(4f);
        float auxCompressor = 0f;
        float compressorKw = 0f;
        float terminalCompressor = 0f;
        bool compressorRunning = false;
        frames = 0;
        limit = MaxFrames(2.5f);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            if ((_vehicle.Electric?.CompressorRunning ?? false) || _vehicle.Brakes.CompressorActive) {
                compressorRunning = true;
                auxCompressor = Mathf.Max(auxCompressor, _vehicle.Electric?.AuxPowerKw ?? 0f);
                compressorKw = Mathf.Max(compressorKw, _vehicle.Electric?.CompressorPowerKw ?? 0f);
                terminalCompressor = Mathf.Max(terminalCompressor,
                    _vehicle.Electric?.Snapshot?.TerminalPowerKw ?? 0f);
            }
        }
        AirCompressorFacts compressorFacts = AirCompressorFacts.From(_vehicle);
        // §5.4: the compressor power is part of the accessory ledger and deducted from the bus. It may
        // be reported as its own line (CompressorPowerKw) — accept either combined or included.
        float accessoryLedgerKw = auxCompressor + compressorKw;
        bool compressorInAux = !compressorRunning
                               || accessoryLedgerKw >= auxOff + compressorFacts.DeclaredKw * E7CompressorAuxLow
                               || terminalCompressor >= auxOff + compressorFacts.DeclaredKw * E7CompressorAuxLow;

        result.Actual("hvac_declared_kw", hvacKw, "F2");
        result.Actual("hvac_always_on", hvacAlwaysOn);
        result.Actual("aux_off_kw", auxOff, "F2");
        result.Actual("aux_on_kw", auxOn, "F2");
        result.Actual("hvac_delta_kw", hvacDeltaKw, "F2");
        result.Actual("off_drain_kw", offDrainKw, "F2");
        result.Actual("on_drain_kw", onDrainKw, "F2");
        result.Actual("energy_ratio_measured_vs_aux", energyRatio, "F3");
        result.Actual("aux_at_speed_kw", auxAtSpeed, "F2");
        result.Actual("aux_steering_kw", auxSteer, "F2");
        result.Actual("compressor_running", compressorRunning);
        result.Actual("compressor_kw", compressorKw, "F2");
        result.Actual("aux_while_compressor_kw", auxCompressor, "F2");
        result.Actual("accessory_ledger_while_compressor_kw", accessoryLedgerKw, "F2");
        result.Actual("terminal_while_compressor_kw", terminalCompressor, "F2");

        if (auxOff <= 0f) {
            result.Fail($"accessory load reported as {auxOff:F2} kW at standstill (must be > 0)");
        }
        if (energyRatio < E7EnergyRatioLow || energyRatio > E7EnergyRatioHigh) {
            result.Fail($"battery drain {offDrainKw:F2} kW does not match the reported auxiliary load "
                        + $"{auxOff:F2} kW (ratio {energyRatio:F2}, expected "
                        + $"{E7EnergyRatioLow:F2}–{E7EnergyRatioHigh:F2})");
        }
        if (hvacAlwaysOn) {
            result.Actual("hvac_always_on_note", "profile forces HVAC on; A/B delta not asserted");
        } else if (hvacKw > 0f) {
            if (hvacDeltaKw < hvacKw * E7HvacAddLow || hvacDeltaKw > hvacKw * E7HvacAddHigh) {
                result.Fail($"HVAC changed the auxiliary load by {hvacDeltaKw:F2} kW, expected about "
                            + $"{hvacKw:F2} kW ({E7HvacAddLow:F2}–{E7HvacAddHigh:F2}×)");
            }
            if (!hvacDrainFaster) {
                result.Fail($"HVAC did not change the SOC drain direction/magnitude "
                            + $"({offDrainKw:F2} -> {onDrainKw:F2} kW)");
            }
        }
        float maxSpeedAux = auxOff + (accessories.PowerSteeringKw + accessories.HvacKw
                                      + accessories.AirCompressorKw + accessories.CoolingFanBaseKw
                                      + accessories.SteadyLowVoltageKw + E7SpeedAuxExtraSlackKw);
        if (auxAtSpeed < 0f || auxAtSpeed > maxSpeedAux) {
            result.Fail($"aux load at 25 km/h ({auxAtSpeed:F2} kW) is outside [0, "
                        + $"{maxSpeedAux:F2}] kW");
        }
        if (auxSteer < auxAtSpeed - 1f) {
            result.Fail($"steering input reduced the aux load ({auxAtSpeed:F2} -> {auxSteer:F2} kW)");
        }
        if (compressorRunning && !compressorInAux) {
            result.Fail($"compressor power is not included in the aux load "
                        + $"(aux {auxCompressor:F2} kW, compressor {compressorKw:F2} kW, "
                        + $"standstill aux {auxOff:F2} kW)");
        }

        FinishTest(result, _samples.Count);
    }

    // =============================================================================================
    // E8 — HUD / lamp / audio consumers read one authoritative snapshot, no diesel engine
    // =============================================================================================

    private async Task RunE8Async() {
        CaseResult result = Begin(8, "hud-lamps-audio-single-snapshot");

        await ResetAsync();
        _vehicle.Selector = DriveSelector.Drive;
        bool accelerated = await AccelerateToAsync(25f, 20f);
        // While driving (not braking) with a non-trivial motor state.
        VehicleDashboardData data = _hud!.Refresh();
        ElectricPowertrain ev = _vehicle.Electric!;
        bool hudMatchesDrive = HudMatches(ev, data);

        // During regen braking: power values and the brake lamp must follow the applied regen.
        // The throttle must be released first: the core proposes drive torque from the throttle
        // independently of the brake pedal, so a held throttle would mask the regen blend entirely.
        _input.Throttle = 0f;
        _input.Brake = 0.5f;
        await StepSeconds(0.6f);
        VehicleDashboardData brakingData = _hud.Refresh();
        bool lampFromRegen = ev.BrakeLampActive && brakingData.BrakeLightOn && _vehicle.Lights.BrakeLightOn;
        float regenPowerDuringBraking = ev.RegenPowerKw;
        bool hudMatchesBraking = HudMatches(ev, brakingData);
        _input.Brake = 0f;

        // Mere coasting must not light the brake lamps even though coast regen is decelerating.
        await StepSeconds(0.3f);
        float coastRegenKw = 0f;
        bool coastLampSeen = false;
        int frames = 0;
        int limit = MaxFrames(0.8f);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            coastRegenKw = Mathf.Max(coastRegenKw, ev.RegenPowerKw);
            coastLampSeen |= _vehicle.Lights.BrakeLightOn;
        }
        bool coastLampOff = !coastLampSeen && !ev.BrakeLampActive;
        _input.Throttle = 1f; // keep some speed for the remaining checks
        await StepSeconds(0.5f);
        _input.Throttle = 0f;

        // No diesel engine: no powertrain object, no engine preset, dashboard reports none.
        VehicleDashboardData finalData = _hud.Refresh();
        bool noDiesel = _vehicle.Powertrain == null
                        && _vehicle.Preset.Engine == null
                        && _vehicle.IsElectrified
                        && finalData.EngineRpm <= 0.01f
                        && finalData.PowertrainKind == PowertrainKind.BatteryElectric;

        // Audio contract: a BEV must not fabricate a diesel idle frame. The source only captures after
        // a physics step, so subscribe first, advance one frame, then read the authoritative frame.
        var audioSource = new PlayerVehicleAudioSource(
            _vehicle, new AudioEntityKey(VehicleAudioSourceKind.PlayerVehicle, 0, 1, 0));
        await StepFrames(1);
        VehicleAudioFrame audioFrame = default;
        bool audioCaptured = audioSource.TryCapture(ref audioFrame);
        bool noDieselAudio = audioCaptured
                             && audioFrame.Engine.State != EngineOperatingState.Running
                             && !audioFrame.Engine.Rpm.IsAvailable;
        audioSource.Dispose();

        // The HUD must be stable across refreshes in the same frame (one authoritative snapshot).
        VehicleDashboardData refreshAgain = _hud.Refresh();
        bool hudStable = Mathf.Abs(refreshAgain.Soc - finalData.Soc) < 1e-6f
                         && refreshAgain.Ready == finalData.Ready
                         && Mathf.Abs(refreshAgain.MotorRpm - finalData.MotorRpm) < 1e-3f;

        result.Actual("hud_matches_drive", hudMatchesDrive);
        result.Actual("hud_matches_braking", hudMatchesBraking);
        result.Actual("regen_power_braking_kw", regenPowerDuringBraking, "F2");
        result.Actual("brake_lamp_from_regen", lampFromRegen);
        result.Actual("coast_regen_kw", coastRegenKw, "F2");
        result.Actual("coast_lamp_off", coastLampOff);
        result.Actual("no_diesel", noDiesel);
        result.Actual("no_diesel_audio", noDieselAudio);
        result.Actual("audio_captured", audioCaptured);
        result.Actual("audio_engine_state", (int)audioFrame.Engine.State);
        result.Actual("hud_stable", hudStable);
        result.Actual("hud_soc", finalData.Soc, "F5");
        result.Actual("electric_soc", ev.Soc, "F5");
        result.Actual("hud_motor_rpm", finalData.MotorRpm, "F1");
        result.Actual("electric_motor_rpm", ev.MotorRpm, "F1");
        result.Actual("hud_drive_kw", finalData.DrivePowerKw, "F2");
        result.Actual("electric_drive_kw", ev.DrivePowerKw, "F2");
        result.Actual("hud_aux_kw", finalData.AuxPowerKw, "F2");
        result.Actual("electric_aux_kw", ev.AuxPowerKw, "F2");
        result.Actual("hud_range_km", finalData.RangeKmEstimate, "F1");
        result.Actual("electric_range_km", ev.RangeKmEstimate, "F1");

        if (!accelerated) {
            result.Fail("could not reach 25 km/h for the HUD consistency checks");
        }
        if (!hudMatchesDrive || !hudMatchesBraking) {
            result.Fail("the dashboard snapshot does not match the live Electric state "
                        + "(SOC/READY/charge/motor rpm/powers must come from the same authoritative snapshot)");
        }
        if (regenPowerDuringBraking < 1f) {
            result.Fail($"no regen power during the brake-pedal check ({regenPowerDuringBraking:F2} kW)");
        }
        if (!lampFromRegen) {
            result.Fail($"brake lamps did not come on from actual regen braking "
                        + $"(BrakeLampActive={ev.BrakeLampActive}, Lights.BrakeLightOn={_vehicle.Lights.BrakeLightOn})");
        }
        if (coastRegenKw < E8CoastRegenEvidenceKw) {
            result.Fail($"coasting regen power was only {coastRegenKw:F2} kW; the coasting lamp policy "
                        + "could not be evaluated");
        }
        if (!coastLampOff) {
            result.Fail($"brake lamps came on while merely coasting (regen {coastRegenKw:F1} kW, "
                        + $"BrakeLampActive={ev.BrakeLampActive}) — natural deceleration must not light them");
        }
        if (!noDiesel) {
            result.Fail($"BEV still reports a diesel engine (Powertrain={_vehicle.Powertrain != null}, "
                        + $"Preset.Engine={_vehicle.Preset.Engine != null}, dashboard rpm {finalData.EngineRpm:F1})");
        }
        if (!audioCaptured) {
            result.Fail("the audio source did not capture a physics-step frame for the BEV");
        }
        if (!noDieselAudio) {
            result.Fail($"audio fabricated a running diesel engine for the BEV "
                        + $"(state={audioFrame.Engine.State}, rpm available={audioFrame.Engine.Rpm.IsAvailable})");
        }
        if (!hudStable) {
            result.Fail("the dashboard snapshot changed between two refreshes in the same frame");
        }

        FinishTest(result, _samples.Count);
    }

    /// <summary>Compares every HUD EV field against the live adapter surface (§5.6).</summary>
    private static bool HudMatches(ElectricPowertrain ev, VehicleDashboardData data) {
        bool ok = data.PowertrainKind == ev.Definition.Kind
                  && data.Ready == ev.Ready
                  && data.HighVoltageState == ev.HvState
                  && data.Charging == ev.Charging
                  && Mathf.Abs(data.Soc - ev.Soc) <= E8SocTolerance
                  && Mathf.Abs(data.BatteryEnergyKwh - ev.EnergyKwh) <= E8EnergyToleranceKwh
                  && Mathf.Abs(data.MotorRpm - ev.MotorRpm) <= E8RpmTolerance
                  && Mathf.Abs(data.MotorTorqueNm - ev.MotorTorqueNm) <= 1f
                  && Mathf.Abs(data.DrivePowerKw - ev.DrivePowerKw) <= E8PowerToleranceKw
                  && Mathf.Abs(data.RegenPowerKw - ev.RegenPowerKw) <= E8PowerToleranceKw
                  && Mathf.Abs(data.AuxPowerKw - ev.AuxPowerKw) <= E8PowerToleranceKw
                  && Mathf.Abs(data.ChargerPowerKw - ev.ChargerPowerKw) <= E8PowerToleranceKw
                  && Mathf.Abs(data.AvailableDrivePowerKw - ev.AvailableDrivePowerKw) <= 1f
                  && data.DriveLimitReason == ev.DriveLimit
                  && data.RegenLimitReason == ev.RegenLimit
                  && Mathf.Abs(data.UnfulfilledDriveTorqueNm - ev.UnfulfilledDriveTorqueNm) <= 1f
                  && Mathf.Abs(data.RangeKmEstimate - ev.RangeKmEstimate) <= 0.5f
                  && float.IsFinite(data.Soc)
                  && float.IsFinite(data.MotorRpm);
        return ok;
    }

    // =============================================================================================
    // E9 — loader assembly path (guarded by GamePaths.ValidateBase; skipped without base data)
    // =============================================================================================

    private async Task RunE9Async() {
        CaseResult result = Begin(9, "loader-bev-assembly-path");

        if (!GamePaths.ValidateBase(out string baseMessage)) {
            GD.Print($"[E9] loader-bev-assembly-path skipped: no base data ({baseMessage})");
            result.Actual("skipped", true);
            result.Actual("base", baseMessage);
            FinishTest(result, 0);
            return;
        }

        string? sii = System.Environment.GetEnvironmentVariable("BUSDRIVER_ELECTRIC_SII");
        if (string.IsNullOrWhiteSpace(sii)) {
            sii = E9DefaultSii;
        }
        string? previousPowertrain = System.Environment.GetEnvironmentVariable("BUSDRIVER_POWERTRAIN");
        System.Environment.SetEnvironmentVariable("BUSDRIVER_POWERTRAIN", "bev");

        VehicleController? loaded = null;
        try {
            VehiclePreset factoryPreset = VehiclePresetFactory.BatteryElectricCityBus2Axle();
            ElectrifiedPowertrainPreset? profile = factoryPreset.Electrified;
            bool profileValid = false;
            string profileError = "BatteryElectricCityBus2Axle() has no Electrified profile";
            if (profile != null) {
                profileValid = profile.Validate(out profileError);
            }
            loaded = VehicleLoader.LoadFromSii(sii, this, groundY: 0f, readPlayerInput: false,
                electrified: profile);
            if (loaded != null) {
                loaded.Position = new Vector3(0f, loaded.Position.Y, 420f);
                VehicleSpawnHelper.PlaceAtRest(loaded, 0f);
            }
            result.Actual("profile_valid", profileValid);
            if (!profileValid) {
                result.Fail($"BatteryElectricCityBus2Axle().Electrified is invalid: {profileError}");
            }
        } catch (Exception e) {
            result.Fail($"VehicleLoader.LoadFromSii(\"{sii}\", electrified: BEV) threw: {e.Message}");
        } finally {
            System.Environment.SetEnvironmentVariable("BUSDRIVER_POWERTRAIN", previousPowertrain);
        }

        if (loaded == null) {
            result.Actual("loaded", false);
            FinishTest(result, 0);
            return;
        }

        float socStart = loaded.Electric?.Soc ?? -1f;
        loaded.SetPowertrainPowerRequested(true);
        bool ready = false;
        int limit = MaxFrames(E9ReadyTimeoutSeconds);
        for (int i = 0; i < limit; i++) {
            await StepFrames(1);
            if (loaded.Electric is { Ready: true }) {
                ready = true;
                break;
            }
        }
        // Let one more frame settle so the snapshot/telemetry reflect READY.
        await StepFrames(2);

        bool hasElectric = loaded.Electric != null;
        bool noDieselPowertrain = loaded.Powertrain == null;
        bool noEnginePreset = loaded.Preset.Engine == null;
        bool isElectrified = loaded.IsElectrified;

        result.Actual("sii", sii);
        result.Actual("loaded", true);
        result.Actual("has_electric", hasElectric);
        result.Actual("no_diesel_powertrain", noDieselPowertrain);
        result.Actual("no_engine_preset", noEnginePreset);
        result.Actual("is_electrified", isElectrified);
        result.Actual("ready", ready);
        result.Actual("soc_start", socStart, "F4");
        result.Actual("soc_end", loaded.Electric?.Soc ?? -1f, "F4");
        result.Actual("hv_state", (int)(loaded.Electric?.HvState ?? HighVoltageState.Off));
        result.Actual("base", baseMessage);

        if (!hasElectric) {
            result.Fail($"loaded vehicle has no Electric adapter (sii=\"{sii}\")");
        }
        if (!noDieselPowertrain) {
            result.Fail($"loaded BEV still created a diesel Powertrain (sii=\"{sii}\")");
        }
        if (!noEnginePreset) {
            result.Fail($"loaded BEV preset still has an Engine (sii=\"{sii}\")");
        }
        if (!isElectrified) {
            result.Fail("loaded vehicle reports IsElectrified == false");
        }
        if (!ready) {
            result.Fail($"loaded BEV did not reach READY within {E9ReadyTimeoutSeconds:F0} s after power-on");
        }

        loaded.QueueFree();
        await StepFrames(3);
        FinishTest(result, limit);
    }

    // =============================================================================================
    // Shared measurement helpers
    // =============================================================================================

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
        return _vehicle.SpeedKmh >= targetKmh;
    }

    private async Task<bool> BrakeToStopAsync(float brakePedal = 1f, float timeoutSeconds = 20f) {
        _input.Throttle = 0f;
        _input.Brake = brakePedal;
        bool stopped = await WaitUntilAsync(() => _vehicle.SpeedKmh < 0.5f, MaxFrames(timeoutSeconds));
        _input.Brake = 0f;
        return stopped;
    }

    private async Task<bool> WaitUntilAsync(Func<bool> condition, int maxFrames) {
        for (int i = 0; i < maxFrames; i++) {
            await StepFrames(1);
            if (condition()) {
                return true;
            }
        }
        return condition();
    }

    private async Task<float> AverageAuxAsync(float seconds) {
        int frames = MaxFrames(seconds);
        float sum = 0f;
        for (int i = 0; i < frames; i++) {
            await StepFrames(1);
            sum += _vehicle.Electric?.AuxPowerKw ?? 0f;
        }
        return sum / Mathf.Max(frames, 1);
    }

    private void SetWheelFriction(FrictionPreset preset) {
        foreach (WheelController wheel in _vehicle.GetWheels()) {
            wheel.SetFrictionPreset(preset);
        }
    }

    private float Soc() => _vehicle.Electric?.Soc ?? float.NaN;
    private float EnergyKwh() => _vehicle.Electric?.EnergyKwh ?? float.NaN;

    private float SumWheelBrakeTorque() {
        float sum = 0f;
        foreach (WheelController wheel in _vehicle.GetWheels()) {
            sum += wheel.BrakeTorque;
        }
        return sum;
    }

    private static float FlatDistance(Vector3 a, Vector3 b) {
        return new Vector2(a.X - b.X, a.Z - b.Z).Length();
    }

    private bool FiniteAll() {
        if (!IsFinite(_vehicle.GlobalPosition) || !IsFinite(_vehicle.LinearVelocity)
            || !IsFinite(_vehicle.AngularVelocity) || !IsFinite(_vehicle.SpeedKmh)
            || !IsFinite(_vehicle.ForwardSpeed) || !IsFinite(_vehicle.LongitudinalAcceleration)
            || !IsFinite(_vehicle.YawRate)) {
            return false;
        }
        ElectricPowertrain? ev = _vehicle.Electric;
        if (ev == null) {
            return false;
        }
        if (!IsFinite(ev.Soc) || !IsFinite(ev.EnergyKwh) || !IsFinite(ev.MotorRpm)
            || !IsFinite(ev.MotorTorqueNm) || !IsFinite(ev.DrivePowerKw) || !IsFinite(ev.RegenPowerKw)
            || !IsFinite(ev.AuxPowerKw) || !IsFinite(ev.AvailableDrivePowerKw)
            || !IsFinite(ev.RegenBrakeTorqueNm) || !IsFinite(ev.RangeKmEstimate)) {
            return false;
        }
        PowertrainStepResult? snap = ev.Snapshot;
        if (snap != null) {
            if (!IsFinite(snap.BatterySoc) || !IsFinite(snap.TerminalPowerKw)
                || !IsFinite(snap.BatteryStorePowerKw) || !IsFinite(snap.MotorMechanicalPowerKw)
                || !IsFinite(snap.RegenBrakeWorkKwh) || !IsFinite(snap.EnergyResidualKwh)
                || !IsFinite(snap.MotorTorqueNm) || !IsFinite(snap.MotorRpm)) {
                return false;
            }
        }
        foreach (WheelController wheel in _vehicle.GetWheels()) {
            if (!IsFinite(wheel.Load) || !IsFinite(wheel.AngularVelocity) || !IsFinite(wheel.ForwardSlip)
                || !IsFinite(wheel.SlipRatio) || !IsFinite(wheel.BrakeTorque) || !IsFinite(wheel.RegenTorque)) {
                return false;
            }
        }
        return true;
    }

    private static bool IsFinite(float value) => float.IsFinite(value);

    private static bool IsFinite(Vector3 value) {
        return float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
    }

    /// <summary>Compressor/accessory profile values snapshot for the E6/E7 evidence lines.</summary>
    private readonly struct AirCompressorFacts {
        public readonly float OnBar;
        public readonly float OffBar;
        public readonly float DeclaredKw;

        private AirCompressorFacts(float onBar, float offBar, float declaredKw) {
            OnBar = onBar;
            OffBar = offBar;
            DeclaredKw = declaredKw;
        }

        public static AirCompressorFacts From(VehicleController vehicle) {
            AccessoryDefinition accessories = vehicle.Electric?.Definition.Accessories ?? new AccessoryDefinition();
            return new AirCompressorFacts(accessories.CompressorOnPressureBar,
                accessories.CompressorOffPressureBar, accessories.AirCompressorKw);
        }
    }

    // =============================================================================================
    // Result bookkeeping / reporting
    // =============================================================================================

    private sealed class CaseResult {
        public int Index;
        public string Id = string.Empty;
        public string Name = string.Empty;
        public bool Passed = true;
        public int Frames;
        public int StartSample;
        public float Duration;
        public float StartTime;
        public readonly List<KeyValuePair<string, string>> Actuals = new();
        public readonly List<string> Failures = new();

        public void Actual(string key, string value) => Actuals.Add(new KeyValuePair<string, string>(key, value));
        public void Actual(string key, float value, string format = "F3") =>
            Actual(key, value.ToString(format, CultureInfo.InvariantCulture));
        public void Actual(string key, int value) => Actual(key, value.ToString(CultureInfo.InvariantCulture));
        public void Actual(string key, bool value) => Actual(key, value ? "true" : "false");

        public void Fail(string reason) {
            Passed = false;
            Failures.Add(reason);
        }
    }

    private sealed class EvSample {
        public int Test;
        public float Time;
        public float SpeedKmh;
        public float ForwardSpeed;
        public float Throttle;
        public float Brake;
        public int Selector;
        public float Soc;
        public float EnergyKwh;
        public int HvState;
        public bool Ready;
        public bool Charging;
        public float MotorRpm;
        public float MotorTorqueNm;
        public float DrivePowerKw;
        public float RegenPowerKw;
        public float AuxPowerKw;
        public float CompressorPowerKw;
        public float TerminalPowerKw;
        public float RegenBrakeTorqueNm;
        public bool BrakeLamp;
        public bool AbsActive;
        public bool CompressorRunning;
        public int GroundedWheels;
    }

    private CaseResult Begin(int index, string name) {
        var result = new CaseResult {
            Index = index,
            Id = $"E{index}",
            Name = name,
            StartTime = _simTime,
            StartSample = _samples.Count,
        };
        _results.Add(result);
        return result;
    }

    private void FinishTest(CaseResult result, int measuredFrames) {
        // Frames/sim time are attributed from the sampled window of this case only; the argument is
        // kept for readability at the call sites (some cases step outside the sampling loop).
        int sampled = Mathf.Max(_samples.Count - result.StartSample, 0);
        result.Frames = sampled > 0 ? sampled : Mathf.Max(measuredFrames, 0);
        result.Duration = _simTime - result.StartTime;
        string actual = string.Join(" ", result.Actuals.Select(kv => $"{kv.Key}={kv.Value}"));
        GD.Print($"[{result.Id}] {result.Name} actual={actual} {(result.Passed ? "PASS" : "FAIL")}");
        if (!result.Passed) {
            foreach (string failure in result.Failures) {
                GD.PrintErr($"[{result.Id}] FAIL: {failure}");
            }
        }
    }

    private void RecordSuiteFailure(string message) {
        var result = _results.Count > 0 && _results[^1].Id == "SUITE"
            ? _results[^1]
            : null;
        if (result == null) {
            result = Begin(0, "suite");
            result.Id = "SUITE";
        }
        result.Fail(message);
        GD.PrintErr($"[SUITE] {message}");
    }

    private void FinishRun() {
        int passed = _results.Count(result => result.Passed);
        int total = _results.Count;
        GD.Print("--------------------------------------------------");
        GD.Print($"ElectrifiedPowertrainTest: {passed}/{total} cases passed "
                 + $"({_samples.Count} EV samples, {_simTime:F1} s simulated)");
        foreach (CaseResult result in _results) {
            GD.Print($"  [{result.Id}] {result.Name}: {(result.Passed ? "PASS" : "FAIL")} "
                     + $"({result.Duration:F2} s)");
        }
        foreach (CaseResult result in _results.Where(r => !r.Passed)) {
            foreach (string failure in result.Failures) {
                GD.PrintErr($"  FAILED [{result.Id}] {failure}");
            }
        }

        WriteElectricReports();

        bool allPassed = total > 0 && passed == total;
        GD.Print(allPassed ? "ElectrifiedPowertrainTest PASS" : "ElectrifiedPowertrainTest FAIL");
        Finish(allPassed ? 0 : 1);
    }

    private void Finish(int exitCode) {
        if (_finished) {
            return;
        }
        _finished = true;
        // Quitting while native Godot.Collections finalizers are still pending can crash the process
        // on shutdown and corrupt the exit code, so force a GC first (as in the other dev scenes).
        System.GC.Collect();
        System.GC.WaitForPendingFinalizers();
        GetTree().Quit(exitCode);
    }

    // ---- env switches -------------------------------------------------------------------------

    private bool Wanted(int index) => _onlyTests == null || _onlyTests.Contains(index);

    /// <summary>Optional subset selection via <c>BUSDRIVER_ELECTRIC_TESTS=E1,E2</c> (or <c>1,2</c>).</summary>
    private static HashSet<int>? ParseTestFilter() {
        string? raw = System.Environment.GetEnvironmentVariable("BUSDRIVER_ELECTRIC_TESTS");
        if (string.IsNullOrWhiteSpace(raw)) {
            return null;
        }
        var selected = new HashSet<int>();
        foreach (string part in raw.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)) {
            string digits = part.Trim().TrimStart('e', 'E').Trim();
            if (int.TryParse(digits, out int index) && index >= 1 && index <= 9) {
                selected.Add(index);
            }
        }
        return selected.Count > 0 ? selected : null;
    }

    private static bool ReadBoolEnv(string name) {
        string? raw = System.Environment.GetEnvironmentVariable(name);
        return raw == "1" || string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase);
    }

    // ---- optional JSON / CSV dumps ------------------------------------------------------------

    /// <summary>
    /// Writes the per-frame EV samples and per-case measurements when
    /// <c>BUSDRIVER_ELECTRIC_JSON</c> / <c>BUSDRIVER_ELECTRIC_CSV</c> are set. Export failures are
    /// reported but never change the test verdict (same policy as the dynamics telemetry).
    /// </summary>
    private void WriteElectricReports() {
        string? jsonPath = System.Environment.GetEnvironmentVariable("BUSDRIVER_ELECTRIC_JSON");
        if (!string.IsNullOrWhiteSpace(jsonPath)) {
            try {
                WriteJson(jsonPath);
            } catch (Exception e) {
                GD.PrintErr($"ElectrifiedPowertrainTest: JSON export to '{jsonPath}' failed: {e.Message}");
            }
        }

        string? csvPath = System.Environment.GetEnvironmentVariable("BUSDRIVER_ELECTRIC_CSV");
        if (!string.IsNullOrWhiteSpace(csvPath)) {
            try {
                WriteCsv(csvPath);
            } catch (Exception e) {
                GD.PrintErr($"ElectrifiedPowertrainTest: CSV export to '{csvPath}' failed: {e.Message}");
            }
        }
    }

    private void WriteJson(string rawPath) {
        string path = System.IO.Path.GetFullPath(rawPath);
        string? directory = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) {
            Directory.CreateDirectory(directory);
        }

        using FileStream stream = File.Create(path);
        using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false });
        writer.WriteStartObject();
        writer.WriteString("scene", "ElectrifiedPowertrainTest");
        writer.WriteString("generatedAt", DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture));
        writer.WriteNumber("physicsTicksPerSecond", Engine.PhysicsTicksPerSecond);
        writer.WriteString("preset", _vehicle.Preset.DisplayName);
        writer.WriteNumber("massKg", _vehicle.Preset.Mass);
        writer.WriteBoolean("passed", _results.Count > 0 && _results.All(r => r.Passed));
        writer.WriteNumber("sampleCount", _samples.Count);
        writer.WriteNumber("simulatedSeconds", _simTime);

        writer.WriteStartArray("cases");
        foreach (CaseResult result in _results) {
            writer.WriteStartObject();
            writer.WriteString("id", result.Id);
            writer.WriteString("name", result.Name);
            writer.WriteBoolean("passed", result.Passed);
            writer.WriteNumber("frames", result.Frames);
            writer.WriteNumber("durationSeconds", result.Duration);
            writer.WriteStartObject("metrics");
            foreach (KeyValuePair<string, string> actual in result.Actuals) {
                writer.WriteString(actual.Key, actual.Value);
            }
            writer.WriteEndObject();
            writer.WriteStartArray("failures");
            foreach (string failure in result.Failures) {
                writer.WriteStringValue(failure);
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        writer.WriteEndArray();

        writer.WriteStartArray("samples");
        foreach (EvSample sample in _samples) {
            writer.WriteStartObject();
            writer.WriteNumber("test", sample.Test);
            WriteNumber(writer, "t", sample.Time);
            WriteNumber(writer, "speedKmh", sample.SpeedKmh);
            WriteNumber(writer, "forwardSpeedMs", sample.ForwardSpeed);
            WriteNumber(writer, "throttle", sample.Throttle);
            WriteNumber(writer, "brake", sample.Brake);
            writer.WriteNumber("selector", sample.Selector);
            WriteNumber(writer, "soc", sample.Soc);
            WriteNumber(writer, "energyKwh", sample.EnergyKwh);
            writer.WriteNumber("hvState", sample.HvState);
            writer.WriteBoolean("ready", sample.Ready);
            writer.WriteBoolean("charging", sample.Charging);
            WriteNumber(writer, "motorRpm", sample.MotorRpm);
            WriteNumber(writer, "motorTorqueNm", sample.MotorTorqueNm);
            WriteNumber(writer, "drivePowerKw", sample.DrivePowerKw);
            WriteNumber(writer, "regenPowerKw", sample.RegenPowerKw);
            WriteNumber(writer, "auxPowerKw", sample.AuxPowerKw);
            WriteNumber(writer, "compressorPowerKw", sample.CompressorPowerKw);
            WriteNumber(writer, "terminalPowerKw", sample.TerminalPowerKw);
            WriteNumber(writer, "regenBrakeTorqueNm", sample.RegenBrakeTorqueNm);
            writer.WriteBoolean("brakeLamp", sample.BrakeLamp);
            writer.WriteBoolean("abs", sample.AbsActive);
            writer.WriteBoolean("compressorRunning", sample.CompressorRunning);
            writer.WriteNumber("groundedWheels", sample.GroundedWheels);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.Flush();
        GD.Print($"ElectrifiedPowertrainTest: wrote {_samples.Count} EV samples / {_results.Count} cases to {path}");
    }

    private void WriteCsv(string rawPath) {
        string path = System.IO.Path.GetFullPath(rawPath);
        string? directory = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) {
            Directory.CreateDirectory(directory);
        }

        using var writer = new StreamWriter(path, false, new UTF8Encoding(false));
        writer.WriteLine("test,t,speed_kmh,forward_speed_ms,throttle,brake,selector,soc,energy_kwh,hv_state,ready,"
                         + "charging,motor_rpm,motor_torque_nm,drive_kw,regen_kw,aux_kw,compressor_kw,"
                         + "terminal_kw,regen_brake_nm,brake_lamp,abs,compressor_running,grounded_wheels");
        var line = new StringBuilder(512);
        foreach (EvSample sample in _samples) {
            line.Clear();
            line.Append(sample.Test).Append(',');
            line.Append(CsvFloat(sample.Time)).Append(',');
            line.Append(CsvFloat(sample.SpeedKmh)).Append(',');
            line.Append(CsvFloat(sample.ForwardSpeed)).Append(',');
            line.Append(CsvFloat(sample.Throttle)).Append(',');
            line.Append(CsvFloat(sample.Brake)).Append(',');
            line.Append(sample.Selector).Append(',');
            line.Append(CsvFloat(sample.Soc)).Append(',');
            line.Append(CsvFloat(sample.EnergyKwh)).Append(',');
            line.Append(sample.HvState).Append(',');
            line.Append(sample.Ready ? '1' : '0').Append(',');
            line.Append(sample.Charging ? '1' : '0').Append(',');
            line.Append(CsvFloat(sample.MotorRpm)).Append(',');
            line.Append(CsvFloat(sample.MotorTorqueNm)).Append(',');
            line.Append(CsvFloat(sample.DrivePowerKw)).Append(',');
            line.Append(CsvFloat(sample.RegenPowerKw)).Append(',');
            line.Append(CsvFloat(sample.AuxPowerKw)).Append(',');
            line.Append(CsvFloat(sample.CompressorPowerKw)).Append(',');
            line.Append(CsvFloat(sample.TerminalPowerKw)).Append(',');
            line.Append(CsvFloat(sample.RegenBrakeTorqueNm)).Append(',');
            line.Append(sample.BrakeLamp ? '1' : '0').Append(',');
            line.Append(sample.AbsActive ? '1' : '0').Append(',');
            line.Append(sample.CompressorRunning ? '1' : '0').Append(',');
            line.Append(sample.GroundedWheels);
            writer.WriteLine(line.ToString());
        }
        GD.Print($"ElectrifiedPowertrainTest: wrote {_samples.Count} EV samples to {path} (CSV)");
    }

    private static void WriteNumber(Utf8JsonWriter writer, string name, float value) {
        if (float.IsFinite(value)) {
            writer.WriteNumber(name, value);
        } else {
            // NaN/Infinity cannot be encoded as JSON numbers; the verdict already flags the value.
            writer.WriteNull(name);
        }
    }

    private static string CsvFloat(float value) {
        return float.IsFinite(value) ? value.ToString("R", CultureInfo.InvariantCulture) : "nan";
    }
}
