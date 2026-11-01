using System;
using System.Collections.Generic;
using BusDriver.Core.Vehicle.Powertrain;

namespace BusDriver.Core.Vehicle.Transmission;

/// <summary>
/// Physical automated manual transmission (docs/transmission-development-plan.md §5.2), also used for
/// the driver-clutched manual (MT) variant: with <see cref="TransmissionKind.Manual"/> (or
/// <see cref="AmtDefinition.ManualClutch"/>) the mechanism is identical — bounded C1, cone
/// synchronisers, rigid dogs — but C1 is operated by the driver's clutch pedal
/// (<see cref="TransmissionStepInput.ClutchPedal"/>) instead of the automatic launch controller, no
/// shift schedule runs, and a range change is only accepted while the pedal is depressed. No creep or
/// throttle blip is fabricated: a bad pedal/throttle combination really does slip, bog or over-rev.
///
/// Diesel topology:   Engine — C1 — AMT input shaft — (dog + gear pair) — output shaft
/// P2 hybrid (HasC0): Engine — C0 — common shaft (P2 motor) — C1 — AMT input — (dog + gear pair) — out
///
/// The mechanism is real, not a timed torque cut:
///   * C1 is a bounded-capacity friction clutch. During a launch/crawl it is driven by a slip PID
///     (feed-forward + PI(D), back-calculation anti-windup against the *achieved* capacity, thermal
///     derate). It locks by itself when the capacity can carry the load (no "engagement" timer).
///   * Every range has a bounded-capacity cone synchroniser (a friction element with capacity
///     <see cref="AmtDefinition.SynchroCapacityNm"/>) that drags the input shaft onto the target
///     ratio, and a rigid dog clutch (a <see cref="GearConstraint"/> that is only inserted into the
///     solver once the *measured* slip |ω_in − R·ω_out| has fallen inside
///     <see cref="AmtDefinition.SynchroLockRpm"/>).
///   * Timers only cover the hydraulic fill, the actuator strokes (fork travel, capacity ramps) and
///     the shift/synchroniser timeouts; every phase *transition* is driven by a measured state
///     (capacity actually gone, dog actually free, slip actually inside the window).
///
/// Shift sequence (drivable, telemetried through <see cref="TransmissionPhase"/>):
///   Steady → Fill → TorqueReduction → ClutchOpen → Disengage → Synchronize → Engage →
///   ClutchClose → TorqueRestore → Steady.
/// The drive path is physically disconnected from ClutchOpen until the C1 capacity starts to rise in
/// ClutchClose, so <see cref="TransmissionStepResult.DriveTorqueCapacityNm"/>,
/// <see cref="TransmissionStepResult.RegenTorqueCapacityNm"/> and
/// <see cref="TransmissionStepResult.OutputTorqueNm"/> are zero in that window.
///
/// Synchroniser reaction (physical, default): the cone friction acts between the input shaft and the
/// target gear wheel, so its reaction is transmitted to the output shaft through the gear pair exactly
/// like the drive path would be. The resulting output-torque blip is *mechanically necessary* — it is
/// the input shaft's angular momentum being moved, not engine drive torque — and it is visible in
/// <see cref="TransmissionStepResult.OutputTorqueNm"/> and settled in the energy ledger. The M1
/// torque-interrupt criterion is therefore expressed on the drive/regen *capacity* and on
/// <see cref="TransmissionStepResult.PathConnected"/> (the engine path is genuinely open), while the
/// synchroniser reaction is measured and reported separately.
/// <see cref="DebugSyncReactionOnOutput"/> = false selects a development variant that references the
/// cone reaction to the drivetrain boundary instead; it exists for the bench comparison only.
/// </summary>
public sealed class AmtModel : TransmissionModelBase {
    private enum ShiftPhase {
        None = 0,
        Fill,
        TorqueReduction,
        ClutchOpen,
        Disengage,
        Synchronize,
        Engage,
        ClutchClose,
        TorqueRestore,
    }

    /// <summary>Hydraulic fill / fork preload before the torque request is reduced, s.</summary>
    private const float FillSeconds = 0.05f;

    /// <summary>Fraction of the fork stroke at which the dog teeth actually start to carry torque.</summary>
    private const float DogEngageStrokeFraction = 0.6f;

    /// <summary>Fraction of the cone capacity that must be pressed before the lock window is accepted.</summary>
    private const float SyncPressureFraction = 0.5f;

    private readonly AmtDefinition _amt;
    private readonly bool _manualClutch;
    private readonly float _ratioForwardMax;
    private readonly Dictionary<int, float> _ratio = new();
    private readonly Dictionary<int, GearConstraint> _dogs = new();
    private readonly Dictionary<int, float> _fork = new();
    private readonly Dictionary<int, FrictionClutch> _syncOutput = new();

    private readonly ClutchActuator _c1Actuator = new();
    private readonly ClutchActuator _c0Actuator = new();
    private readonly ClutchActuator _syncActuator = new();
    private readonly SlipPidController _slipPid = new();
    private readonly ShiftScheduler _scheduler = new();

    private RotationalBody _input = null!;
    private RotationalBody? _common;
    private RotationalBody _syncRef = null!;
    private FrictionClutch _c1 = null!;
    private FrictionClutch? _c0;
    private FrictionClutch _syncBoundary = null!;

    private readonly float _c1MaxCapacity;
    private readonly int _maxForwardGear;
    private readonly float _launchRpmCeiling;

    private TransmissionDirection _direction = TransmissionDirection.Neutral;
    private int _engagedGear;
    private int _targetGear;
    private int _dogGear;
    private ShiftPhase _phase = ShiftPhase.None;
    private float _phaseTimer;
    private float _shiftElapsed;
    private float _shiftStartDriveTorque;
    private bool _shiftLockVerified;
    private bool _faultLockout;
    private bool _shiftIsLaunch;
    private bool _directionBlocked;
    private float _engineTorqueScale = 1f;
    private float _engineTorqueScaleTarget = 1f;
    private float _engineTorqueRampSeconds = 0.12f;
    private float _c1Command;
    private float _c1Achieved;
    private float _syncCapacity;
    private float _syncRefOmega;
    private float _appliedMotorTorqueNm;
    private int _rejectedShiftRequests;
    private float _lastForwardSpeed;
    private int _pendingForceGear;

    /// <summary>Bench hook: keep the engaged range and stop the automatic schedule from moving it.</summary>
    public bool DebugDisableSchedule;

    /// <summary>Bench hook: hydraulic restriction on the C1 capacity actually reached (1 = free).</summary>
    public float DebugC1CapacityLimit = 1f;

    /// <summary>
    /// Development switch (bench comparison only). <c>true</c> (default) routes the synchroniser
    /// reaction into the output shaft through the gear pair — the mechanically correct path, which is
    /// what makes an AMT shift produce a driveline disturbance. <c>false</c> references the same cone
    /// friction to the drivetrain boundary instead (identical input-shaft speed trajectory, identical
    /// cone heat, but no output-torque blip: the cone reaction is settled as output work in the
    /// ledger). Used only to document the difference in the M1 bench.
    /// </summary>
    public bool DebugSyncReactionOnOutput = true;

    /// <summary>Output-shaft speed above which a Drive/Reverse reversal is refused, rad/s.</summary>
    public float DirectionChangeMaxOutputOmega = 3.2f;

    /// <summary>Inertia of the P2 common (motor) shaft between C0 and C1, kg·m².</summary>
    public float CommonShaftInertiaKgM2 = 0.18f;

    /// <summary>
    /// Speed limit of the P2 motor / common shaft, rpm (0 = derive it from the engine's max speed).
    /// A machine cannot keep delivering torque past its rated speed, and an unloaded common shaft
    /// (mechanical path open, C0 open) is exactly the case where the caller may still request torque:
    /// without this limit the machine would accelerate without bound and report a large "motor power"
    /// with nothing connected. The limiter only stops torque that would raise the speed further.
    /// </summary>
    public float MotorMaxRpm;

    public AmtModel(TransmissionDefinition definition) : base(definition) {
        if (definition.Kind is not (TransmissionKind.Amt or TransmissionKind.Manual)) {
            throw new TransmissionConfigurationException(
                $"{definition.Id}: AmtModel handles amt/manual, got {TransmissionKindIds.ToId(definition.Kind)}");
        }
        _amt = definition.Amt
               ?? throw new TransmissionConfigurationException($"{definition.Id}: amt definition requires an 'amt' block");
        EngineDefinition engine = definition.Engine
                                  ?? throw new TransmissionConfigurationException($"{definition.Id}: amt requires an engine block");
        if (_amt.ForwardGearRatios.Count < 2) {
            throw new TransmissionConfigurationException($"{definition.Id}: AMT needs at least two forward ranges");
        }
        _manualClutch = _amt.ManualClutch || definition.Kind == TransmissionKind.Manual;
        if (_manualClutch && _amt.HasC0) {
            throw new TransmissionConfigurationException(
                $"{definition.Id}: a manual (MT) gearbox cannot carry a P2 C0 disconnect clutch");
        }
        Kind = definition.Kind;
        _c1MaxCapacity = MathF.Max(_amt.C1CapacityNm, 1f);
        _maxForwardGear = _amt.ForwardGearRatios.Count;
        _launchRpmCeiling = Math.Clamp(
            MathF.Max(engine.IdleRpm * 1.8f, engine.PeakTorqueRpm),
            engine.IdleRpm * 1.5f, MathF.Max(engine.MaxRpm * 0.8f, engine.IdleRpm * 1.6f));
        _ratioForwardMax = MathF.Max(_amt.ForwardGearRatios[0], 1e-4f);
        Initialize();
        Engine!.Reset(true);   // Initialize()->ResetBodies() zeroes the flywheel; start it idling
        _scheduler.Definition = Definition.Schedule;
        _scheduler.Reset(0);
    }

    // ---- construction ---------------------------------------------------------------------------

    protected override void Build() {
        for (int index = 0; index < _amt.ForwardGearRatios.Count; index++) {
            _ratio[index + 1] = MathF.Max(_amt.ForwardGearRatios[index], 1e-4f);
        }
        _ratio[-1] = -MathF.Max(_amt.ReverseGearRatio, 1e-4f);

        OutputBody = System.AddBody("output", MathF.Max(Definition.OutputInertiaKgM2, 1e-4f));

        RotationalBody engineBody = System.AddBody("engine", MathF.Max(Definition.Engine!.InertiaKgM2, 0.1f));
        EngineBody = engineBody;
        Engine = new CoreEngine(Definition.Engine, engineBody, true);
        // A manual gearbox lets the driver drag the engine down with the clutch closed, so it can stall.
        // The automatic models keep the launch controller in charge and never load the engine to zero.
        Engine.AllowStall = _manualClutch;
        // A P2 hybrid turns the engine with its traction motor through C0; a plain diesel cranks on
        // its own starter motor (needed to restart after a stall).
        Engine.StarterAssist = !_amt.HasC0;

        _input = System.AddBody("amt_input", MathF.Max(Definition.InputInertiaKgM2, 1e-3f));

        if (_amt.HasC0) {
            _common = System.AddBody("common_shaft", MathF.Max(CommonShaftInertiaKgM2, 1e-3f));
            _c1 = System.AddClutch(_common, _input, 1f, "C1");
            _c0 = System.AddClutch(engineBody, _common, 1f, "C0");
            ConfigureClutchThermal(_c0, _amt.ClutchThermalMassJPerK, _amt.ClutchCoolingWPerK,
                _amt.ClutchMaxTemperatureC);
            _c0Actuator.FirstOrderTauSeconds = 0.02f;
            _c0.ResetThermal();
        } else {
            _c1 = System.AddClutch(engineBody, _input, 1f, "C1");
        }
        ConfigureClutchThermal(_c1, _amt.ClutchThermalMassJPerK, _amt.ClutchCoolingWPerK,
            _amt.ClutchMaxTemperatureC);
        // The slip controller's back-calculation time constant is 50 ms, so the hydraulic actuator has
        // to track its command faster than that; otherwise normal rate limiting would look like
        // saturation and the integrator would be wound down during every transient.
        _c1Actuator.FirstOrderTauSeconds = 0.008f;
        _c1Actuator.Reset(0f);
        _c1.ResetThermal();

        // Synchroniser reference: a speed boundary that carries the *target* input-shaft speed
        // (ratio * output speed). The cone friction drags the input shaft onto it; its reaction is
        // settled as drivetrain work in the ledger (see the class comment).
        _syncRef = System.AddBody("sync_reference", 1f, true, 0f);
        _syncBoundary = System.AddClutch(_input, _syncRef, 1f, "SYNC");
        ConfigureClutchThermal(_syncBoundary, 4000f, 8f, 240f);
        _syncBoundary.ResetThermal();
        _syncActuator.FirstOrderTauSeconds = 0.01f;
        _syncActuator.RatePerSecond = MathF.Max(_amt.SynchroCapacityNm, 1f) / 0.02f;

        foreach (KeyValuePair<int, float> pair in _ratio) {
            int gear = pair.Key;
            // Rigid dog clutch + constant-mesh gear pair lumped into one ratio constraint. It is
            // inserted into the solver only while the dog is actually engaged (see EngageDog).
            GearConstraint dog = System.AddGear(_input, OutputBody, pair.Value, $"dog_{gear}");
            System.Constraints.Remove(dog);
            _dogs[gear] = dog;
            _fork[gear] = 0f;
            // Optional fully physical synchroniser reaction (development switch): cone friction
            // straight into the output shaft through the gear pair.
            var sync = System.AddClutch(_input, OutputBody, pair.Value, $"sync_{gear}");
            ConfigureClutchThermal(sync, 4000f, 8f, 240f);
            sync.CapacityNm = 0f;
            sync.EffectiveCapacityNm = 0f;
            _syncOutput[gear] = sync;
        }

        _slipPid.Configure(_amt.C1Pid, MathF.Max(_c1MaxCapacity * _amt.C1Pid.IntegralLimitFraction, 1f));
        _slipPid.Reset();
    }

    protected override void ResetModel() {
        DisengageAllDogs();
        foreach (int gear in _fork.Keys) {
            _fork[gear] = 0f;
        }
        _direction = TransmissionDirection.Neutral;
        _engagedGear = 0;
        _targetGear = 0;
        _phase = ShiftPhase.None;
        _phaseTimer = _shiftElapsed = 0f;
        _shiftStartDriveTorque = 0f;
        _shiftLockVerified = false;
        _faultLockout = false;
        _directionBlocked = false;
        _shiftIsLaunch = false;
        _engineTorqueScale = _engineTorqueScaleTarget = 1f;
        _c1Command = _c1Achieved = 0f;
        _syncCapacity = 0f;
        _syncRefOmega = 0f;
        _appliedMotorTorqueNm = 0f;
        _c1Actuator.Reset(0f);
        _c0Actuator.Reset(0f);
        _syncActuator.Reset(0f);
        _c1.CapacityNm = 0f;
        _c1.EffectiveCapacityNm = 0f;
        if (_c0 != null) {
            _c0Actuator.Command = 0f;
            _c0.CapacityNm = 0f;
            _c0.EffectiveCapacityNm = 0f;
        }
        _syncBoundary.CapacityNm = 0f;
        _syncBoundary.EffectiveCapacityNm = 0f;
        foreach (FrictionClutch sync in _syncOutput.Values) {
            sync.CapacityNm = 0f;
            sync.EffectiveCapacityNm = 0f;
        }
        _slipPid.Reset();
        _scheduler.Reset(0);
        _lastForwardSpeed = 0f;
        _pendingForceGear = 0;
        _rejectedShiftRequests = 0;
        LastShiftRequestRejected = false;
        Engine?.Reset(true);
    }

    protected override void AlignInitialState(in TransmissionStepInput input) {
        // Nothing is engaged at t=0 (the box starts in neutral), so the only thing that needs to be
        // consistent is the input shaft: it is free and at rest.
        _input.Omega = 0f;
        _syncRef.Omega = 0f;
    }

    // ---- bench hooks ----------------------------------------------------------------------------

    /// <summary>Engages a range directly (ratio/lock-up benches); the schedule is disabled.</summary>
    public void DebugForceGear(int gear) {
        if (!_ratio.ContainsKey(gear)) {
            throw new TransmissionConfigurationException($"unknown AMT range {gear}");
        }
        _pendingForceGear = gear;
        DebugDisableSchedule = true;
    }

    /// <summary>True when this instance is a driver-clutched manual (MT) gearbox.</summary>
    public bool IsManualClutch => _manualClutch;

    /// <summary>
    /// Manual shift requests refused so far because the clutch pedal was not depressed far enough
    /// (one count per driver edge). A refused request never changes the engaged range.
    /// </summary>
    public int RejectedShiftRequests => _rejectedShiftRequests;

    /// <summary>True when the last executed step refused a manual shift request (pedal not depressed).</summary>
    public bool LastShiftRequestRejected { get; private set; }

    /// <summary>Driver clutch pedal travel used by the current step, [0,1] (0 = released, 1 = pressed).</summary>
    public float ClutchPedalUsed => Math.Clamp(Input.ClutchPedal, 0f, 1f);

    /// <summary>True while the clutch pedal is far enough down to allow a range change.</summary>
    public bool ManualShiftAllowed =>
        !_manualClutch || Math.Clamp(Input.ClutchPedal, 0f, 1f) >= PedalEngageThreshold;

    private float PedalEngageThreshold => Math.Clamp(_amt.ClutchPedalEngageThreshold, 0f, 1f);

    public float InputOmegaRadPerSec => _input.Omega;

    /// <summary>Output-shaft speed, rad/s (positive forward).</summary>
    public float OutputOmegaRadPerSec => OutputBody.Omega;

    public float EngineOmegaRadPerSec => EngineBody!.Omega;

    /// <summary>P2 common (motor) shaft speed, rad/s (engine speed when there is no C0).</summary>
    public float CommonShaftOmegaRadPerSec => (_common ?? EngineBody!).Omega;

    public float C1SlipRadPerSec => _c1.SlipRadPerSec;

    public float C1EffectiveCapacityNm => _c1.EffectiveCapacityNm;

    public float C1TemperatureC => _c1.TemperatureC;

    public float C0TemperatureC => _c0?.TemperatureC ?? 0f;

    public bool C1LockedNow => _c1.Locked;

    public bool C0LockedNow => _c0?.Locked ?? false;

    public float EngineTorqueScale => _engineTorqueScale;

    /// <summary>Range whose dog is physically engaged (0 = none).</summary>
    public int DogGear => _dogGear;

    /// <summary>Engine speed the launch controller targets at full pedal, rpm.</summary>
    public float LaunchRpmCeiling => _launchRpmCeiling;

    /// <summary>Measured synchroniser slip of the range currently being synchronised, rad/s.</summary>
    public float SynchroSlipRadPerSec {
        get {
            int gear = _targetGear != 0 ? _targetGear : _engagedGear;
            if (gear == 0 || !_ratio.TryGetValue(gear, out float ratio)) {
                return 0f;
            }
            return _input.Omega - ratio * OutputBody.Omega;
        }
    }

    // ---- per outer step control -----------------------------------------------------------------

    protected override void BeginOuterStep(in TransmissionStepInput input) {
        float dt = MathF.Max(input.Dt, 1e-4f);
        _shiftLockVerified = false;
        LastShiftRequestRejected = false;

        if (_pendingForceGear != 0) {
            ApplyForcedGear(_pendingForceGear);
            _pendingForceGear = 0;
        }

        UpdateDirection(in input);

        if (_directionBlocked || _faultLockout) {
            CommandPathOpen();
            return;
        }

        if (_phase != ShiftPhase.None) {
            UpdateShift(dt);
            return;
        }

        if (_direction == TransmissionDirection.Neutral) {
            CommandPathOpen();
            if (_dogGear != 0) {
                BeginShift(0);
            }
            _engagedGear = 0;
            _targetGear = 0;
            return;
        }

        if (_dogGear == 0) {
            _engagedGear = 0;
            _targetGear = 0;
            // An MT is only put into a range with the clutch depressed (the lever cannot engage the dog
            // through a loaded clutch); the automatic AMT engages as soon as the driver selects a range.
            if (_manualClutch && !ManualShiftAllowed) {
                return;
            }
            BeginShift(_direction == TransmissionDirection.Reverse ? -1 : 1);
            return;
        }

        // A reversal that was not released yet (should not persist, but never drive the wrong way).
        if ((_direction == TransmissionDirection.Reverse) != (_engagedGear < 0)) {
            BeginShift(0);
            return;
        }

        if (_manualClutch) {
            // No schedule: the driver's lever edges are the only source of range requests, and they are
            // only accepted with the clutch depressed (otherwise the request is refused, not faked).
            int delta = input.ManualUpshift ? 1 : input.ManualDownshift ? -1 : 0;
            if (delta != 0) {
                int from = _engagedGear > 0 ? _engagedGear : 1;
                int requested = Math.Clamp(from + delta, 1, _maxForwardGear);
                if (_direction == TransmissionDirection.Reverse) {
                    _rejectedShiftRequests++;
                    LastShiftRequestRejected = true;
                } else if (requested != _engagedGear) {
                    if (ManualShiftAllowed) {
                        BeginShift(requested);
                    } else {
                        _rejectedShiftRequests++;
                        LastShiftRequestRejected = true;
                    }
                }
            }
            return;
        }

        if (DebugDisableSchedule) {
            return;
        }

        float shiftRpm = TransmissionMath.RadPerSecToRpm(MathF.Max(MathF.Abs(_input.Omega), 0f));
        _scheduler.Update(in input, shiftRpm, input.ForwardSpeedMs,
            EstimateAcceleration(input.ForwardSpeedMs, dt), _engagedGear, _maxForwardGear, true);
        int wanted = _scheduler.TargetGear;
        if (wanted == 0 || wanted == _engagedGear) {
            return;
        }
        if (!_ratio.ContainsKey(wanted)) {
            _scheduler.NotifyRequestRejected(_engagedGear);
            return;
        }
        // Over-speed guard: refuse a downshift that would spin the input past the engine limit.
        float targetOmega = _ratio[wanted] * OutputBody.Omega;
        float maxOmega = TransmissionMath.RpmToRadPerSec(Definition.Engine!.MaxRpm * 1.06f);
        if (MathF.Abs(targetOmega) > maxOmega && MathF.Abs(targetOmega) > MathF.Abs(_input.Omega)) {
            _scheduler.NotifyRequestRejected(_engagedGear);
            return;
        }
        BeginShift(wanted);
    }

    private void UpdateDirection(in TransmissionStepInput input) {
        TransmissionDirection requested = input.Direction;
        if (requested == _direction) {
            _directionBlocked = false;
            return;
        }

        bool reversal = (_direction is TransmissionDirection.Drive or TransmissionDirection.Reverse)
                        && (requested is TransmissionDirection.Drive or TransmissionDirection.Reverse);
        bool moving = MathF.Abs(OutputBody.Omega) > DirectionChangeMaxOutputOmega;
        if (reversal && moving) {
            // The mechanical direction cannot be reversed while the vehicle is still rolling: open the
            // path through the normal sequenced release and deliver no torque until it has stopped.
            if (_phase == ShiftPhase.None && _dogGear != 0) {
                BeginShift(0);
            }
            _directionBlocked = true;
            return;
        }

        _directionBlocked = false;
        _direction = requested;
        _scheduler.Reset(0);
        if (_phase == ShiftPhase.None && _dogGear != 0) {
            // Release the current range first; the new range is engaged on a later step.
            BeginShift(0);
        }
    }

    private float EstimateAcceleration(float forwardSpeed, float dt) {
        float accel = dt > 1e-5f ? (forwardSpeed - _lastForwardSpeed) / dt : 0f;
        _lastForwardSpeed = forwardSpeed;
        return Math.Clamp(accel, -4f, 4f);
    }

    private void ApplyForcedGear(int gear) {
        DisengageAllDogs();
        foreach (int key in _fork.Keys) {
            _fork[key] = key == gear ? 1f : 0f;
        }
        _engagedGear = gear;
        _targetGear = 0;
        _dogGear = 0;
        _phase = ShiftPhase.None;
        _phaseTimer = _shiftElapsed = 0f;
        _faultLockout = false;
        _direction = gear < 0 ? TransmissionDirection.Reverse : TransmissionDirection.Drive;
        EngageDog(gear);
        _input.Omega = _ratio[gear] * OutputBody.Omega;
        _c1Actuator.Reset(_c1MaxCapacity);
        _c1Command = _c1Achieved = _c1MaxCapacity;
        _engineTorqueScale = _engineTorqueScaleTarget = 1f;
        _scheduler.NotifyShiftCompleted(gear);
        _slipPid.Reset();
    }

    private void BeginShift(int target) {
        if (target == _engagedGear && _dogGear == target) {
            return;
        }
        if (target != 0 && !_ratio.ContainsKey(target)) {
            return;
        }
        _targetGear = target;
        _phase = ShiftPhase.Fill;
        _phaseTimer = 0f;
        _shiftElapsed = 0f;
        _shiftStartDriveTorque = Engine?.DriveTorqueNm ?? 0f;
        // A range engagement from neutral (launch) has no offgoing element to unload: the torque cut is
        // only meaningful when the old range has to be unloaded before the dog can be released.
        _shiftIsLaunch = _dogGear == 0;
        // A manual gearbox has no ECU torque reduction: the driver lifts off and opens the clutch, so the
        // engine keeps responding to the throttle (that is what lets it rev between gears).
        _engineTorqueScaleTarget = _manualClutch ? 1f : 0f;
        _engineTorqueRampSeconds = MathF.Max(_amt.TorqueReductionSeconds, 1e-3f);
        _syncActuator.Command = 0f;
        _syncCapacity = 0f;
        _slipPid.Reset();
    }

    private void UpdateShift(float dt) {
        _phaseTimer += dt;
        _shiftElapsed += dt;

        if (_shiftElapsed > MathF.Max(_amt.ShiftTimeoutSeconds, 0.2f)) {
            AbortShift(TransmissionFault.LockTimeout,
                $"shift to range {_targetGear} exceeded {_amt.ShiftTimeoutSeconds:0.##} s");
            return;
        }

        switch (_phase) {
            case ShiftPhase.Fill: {
                // Hydraulic fill + fork preload: the clutch keeps carrying torque, the engine torque
                // request is already ramping down.
                if (_phaseTimer >= FillSeconds) {
                    AdvanceTo(ShiftPhase.TorqueReduction);
                }
                break;
            }
            case ShiftPhase.TorqueReduction: {
                if (_manualClutch) {
                    // Nothing to reduce (no ECU torque cut on an MT): this is the driver's lever pause
                    // while the pedal goes down, kept to the actuator minimum time.
                    if (_phaseTimer >= MathF.Max(_amt.TorqueReductionSeconds, 0.01f)) {
                        AdvanceTo(ShiftPhase.ClutchOpen);
                    }
                    break;
                }
                float driveTorque = MathF.Abs(Engine?.DriveTorqueNm ?? 0f);
                bool reduced = _shiftIsLaunch
                    || driveTorque <= MathF.Max(_shiftStartDriveTorque, 0f) * 0.25f + 5f;
                if (_phaseTimer >= MathF.Max(_amt.TorqueReductionSeconds, 0.01f) && reduced) {
                    AdvanceTo(ShiftPhase.ClutchOpen);
                }
                break;
            }
            case ShiftPhase.ClutchOpen: {
                // Wait until the C1 capacity is physically gone: only then is the path really open.
                if (_c1.EffectiveCapacityNm <= 1f) {
                    AdvanceTo(ShiftPhase.Disengage);
                }
                break;
            }
            case ShiftPhase.Disengage: {
                int oldGear = _dogGear;
                if (oldGear != 0) {
                    float stroke = 1f / MathF.Max(_amt.DisengageSeconds, 1e-3f);
                    _fork[oldGear] = MathF.Max(0f, _fork[oldGear] - stroke * dt);
                    if (_fork[oldGear] <= DogEngageStrokeFraction) {
                        DisengageDog(oldGear);
                    }
                    if (_fork[oldGear] > 0f) {
                        break;
                    }
                }
                if (_targetGear == 0) {
                    CompleteNeutral();
                } else {
                    AdvanceTo(ShiftPhase.Synchronize);
                }
                break;
            }
            case ShiftPhase.Synchronize: {
                float targetOmega = _ratio[_targetGear] * OutputBody.Omega;
                float slip = _input.Omega - targetOmega;
                bool pressed = _syncActuator.Current
                               >= MathF.Max(_amt.SynchroCapacityNm, 1f) * SyncPressureFraction;
                if (pressed && MathF.Abs(slip) <= TransmissionMath.RpmToRadPerSec(_amt.SynchroLockRpm)) {
                    AdvanceTo(ShiftPhase.Engage);
                } else if (_phaseTimer > MathF.Max(_amt.SynchroTimeoutSeconds, 0.05f)) {
                    AbortShift(TransmissionFault.SyncTimeout,
                        $"synchroniser could not reach range {_targetGear} within " +
                        $"{_amt.SynchroTimeoutSeconds:0.##} s (slip " +
                        $"{TransmissionMath.RadPerSecToRpm(slip):0} rpm)");
                }
                break;
            }
            case ShiftPhase.Engage: {
                int gear = _targetGear;
                if (_dogGear == gear) {
                    // Dog already meshed; finish the fork stroke and hand the path back to C1.
                    _fork[gear] = TransmissionMath.MoveTowards(_fork[gear], 1f,
                        dt / MathF.Max(_amt.EngageSeconds, 1e-3f));
                    if (_fork[gear] >= 1f) {
                        AdvanceTo(ShiftPhase.ClutchClose);
                    }
                    break;
                }
                float targetOmega = _ratio[gear] * OutputBody.Omega;
                float slip = _input.Omega - targetOmega;
                bool insideWindow = MathF.Abs(slip) <= TransmissionMath.RpmToRadPerSec(_amt.SynchroLockRpm);
                float strokeRate = dt / MathF.Max(_amt.EngageSeconds, 1e-3f);
                if (_fork[gear] < DogEngageStrokeFraction) {
                    _fork[gear] = MathF.Min(DogEngageStrokeFraction, _fork[gear] + strokeRate);
                }
                // The blocking ring only lets the sleeve through when the speed window is met: this is
                // the measured engagement gate, never a timer.
                if (_fork[gear] >= DogEngageStrokeFraction && insideWindow) {
                    EngageDog(gear);
                    _engagedGear = gear;
                    _shiftLockVerified = true;
                } else if (_fork[gear] >= DogEngageStrokeFraction
                           && _phaseTimer > MathF.Max(_amt.SynchroTimeoutSeconds, 0.05f) * 2f) {
                    AbortShift(TransmissionFault.SyncTimeout,
                        $"dog could not be engaged in range {gear} (slip " +
                        $"{TransmissionMath.RadPerSecToRpm(slip):0} rpm)");
                }
                break;
            }
            case ShiftPhase.ClutchClose: {
                if (_manualClutch) {
                    // The pedal owns the clutch again: the phase ends once the actuator has settled on
                    // the pedal-derived capacity (the driver may still be holding it down, in which case
                    // the box is simply shifted and stays disengaged until the pedal comes up).
                    float target = PedalCapacity();
                    bool settled = MathF.Abs(_c1.EffectiveCapacityNm - target) <= _c1MaxCapacity * 0.02f;
                    float slip = _c1.SlipRadPerSec;
                    bool locked = _c1.EffectiveCapacityNm >= _c1MaxCapacity * 0.9f
                                  && MathF.Abs(slip) <= TransmissionMath.RpmToRadPerSec(_amt.LockSlipRpm);
                    bool minimumTime = _phaseTimer >= MathF.Max(_amt.ClutchCloseSeconds, 1e-3f) * 0.5f;
                    if ((settled && minimumTime) || locked
                        || _phaseTimer > MathF.Max(_amt.ClutchCloseSeconds, 1e-3f) * 4f) {
                        AdvanceTo(ShiftPhase.TorqueRestore);
                    }
                    break;
                }
                float shiftSlip = _c1.SlipRadPerSec;
                bool slipClosed = MathF.Abs(shiftSlip) <= TransmissionMath.RpmToRadPerSec(_amt.LockSlipRpm);
                bool closed = _shiftIsLaunch
                    ? slipClosed || _phaseTimer >= MathF.Max(_amt.ClutchCloseSeconds, 1e-3f)
                    : _c1.EffectiveCapacityNm >= _c1MaxCapacity * 0.9f && slipClosed;
                if (closed || _phaseTimer > MathF.Max(_amt.ClutchCloseSeconds, 1e-3f) * 4f) {
                    AdvanceTo(ShiftPhase.TorqueRestore);
                }
                break;
            }
            case ShiftPhase.TorqueRestore: {
                if (_engineTorqueScale >= 0.98f) {
                    CompleteShift();
                }
                break;
            }
        }
    }

    private void AdvanceTo(ShiftPhase next) {
        _phase = next;
        _phaseTimer = 0f;
        if (next == ShiftPhase.TorqueRestore) {
            _engineTorqueScaleTarget = 1f;
            _engineTorqueRampSeconds = MathF.Max(_amt.TorqueRestoreSeconds, 1e-3f);
        }
    }

    private void CompleteShift() {
        _targetGear = 0;
        _phase = ShiftPhase.None;
        _phaseTimer = 0f;
        _engineTorqueScaleTarget = 1f;
        _syncActuator.Command = 0f;
        _slipPid.Pause();
        _scheduler.NotifyShiftCompleted(_engagedGear);
    }

    private void CompleteNeutral() {
        _engagedGear = 0;
        _targetGear = 0;
        _phase = ShiftPhase.None;
        _phaseTimer = 0f;
        _engineTorqueScaleTarget = 1f;
        _syncActuator.Command = 0f;
        _slipPid.Reset();
        _scheduler.NotifyShiftCompleted(0);
    }

    private void AbortShift(TransmissionFault fault, string detail) {
        // Safe state: the box drops out (no dog, C1 open) and stays there until Reset. Never publish
        // torque from a mechanism that failed its own lock criterion.
        DisengageAllDogs();
        _faultLockout = true;
        _targetGear = 0;
        _engagedGear = 0;
        _phase = ShiftPhase.None;
        _phaseTimer = 0f;
        _engineTorqueScaleTarget = 0f;
        _syncActuator.Command = 0f;
        _scheduler.NotifyRequestRejected(0);
        RaiseFault(fault, detail);
    }

    private void CommandPathOpen() {
        _c1Command = 0f;
        if (_manualClutch && !_faultLockout && !_directionBlocked) {
            // Neutral on an MT: the clutch follows the pedal (the engine may spin the input shaft) and
            // the throttle still reaches the engine — the driver can blip it, there is no ECU cut.
            _c1Command = PedalCapacity();
            _engineTorqueScaleTarget = 1f;
        } else {
            _engineTorqueScaleTarget = 0f;
        }
        if (_phase == ShiftPhase.None) {
            _syncActuator.Command = 0f;
        }
    }

    // ---- substep physics ------------------------------------------------------------------------

    protected override void PrepareSubstep(float dt) {
        // 1) Engine: the torque-shaping factor is an ECU request, the crankshaft speed is integrated
        //    by the solver (never kinematically driven).
        _engineTorqueScale = TransmissionMath.MoveTowards(_engineTorqueScale, _engineTorqueScaleTarget,
            dt / MathF.Max(_engineTorqueRampSeconds, 1e-3f));
        Engine!.TorqueScale = _engineTorqueScale;
        Engine.Step(dt, Input.Throttle, Input.ExhaustBrakeRequested, Input.EnginePresent,
            Input.EngineStartRequest, Input.EngineStopRequest);

        // 2) P2 motor torque on the common shaft (or directly on the crankshaft for a motor that is
        //    not on the common shaft). The motor work is booked by the base ledger from the torque
        //    that is actually applied, so the speed limiter below cannot break the energy balance.
        float motorTorque = Input.MotorTorqueNm;
        if (motorTorque != 0f) {
            float motorLimitRpm = MotorMaxRpm > 1f ? MotorMaxRpm : (Definition.Engine?.MaxRpm ?? 0f);
            if (motorLimitRpm > 1f) {
                float motorRpm = TransmissionMath.RadPerSecToRpm(MotorBody.Omega);
                bool pushingFaster = MathF.Sign(motorTorque) == MathF.Sign(motorRpm);
                if (MathF.Abs(motorRpm) > motorLimitRpm * 1.15f
                    || (MathF.Abs(motorRpm) >= motorLimitRpm && pushingFaster)) {
                    motorTorque = 0f;
                }
            }
            if (!float.IsFinite(motorTorque)) {
                motorTorque = 0f;
            }
        }
        _appliedMotorTorqueNm = motorTorque;
        if (motorTorque != 0f) {
            MotorBody.ExternalTorque += motorTorque;
        }

        // 3) C0 (engine disconnect clutch, P2): closed while the engine runs or is being cranked,
        //    open when it is off/stopping so the motor can drive the wheels alone.
        if (_c0 != null) {
            bool wantClosed = Input.EnginePresent
                              && Engine.State is EngineRunState.Cranking or EngineRunState.Running;
            _c0Actuator.RatePerSecond = MathF.Max(_amt.C0CapacityNm, 1f)
                                        / MathF.Max(wantClosed ? _amt.C0EngageSeconds : _amt.C0DisengageSeconds,
                                            0.01f);
            _c0Actuator.Command = wantClosed ? MathF.Max(_amt.C0CapacityNm, 1f) : 0f;
            float c0 = _c0Actuator.Step(dt);
            _c0.CapacityNm = c0;
            _c0.EffectiveCapacityNm = ClampCapacityForTemperature(_c0);
        }

        // 4) Synchroniser: cone capacity only while a shift is actually synchronising/engaging.
        bool syncActive = _phase is ShiftPhase.Synchronize or ShiftPhase.Engage
                          && _targetGear != 0 && !_faultLockout && !_directionBlocked;
        _syncActuator.Command = syncActive ? MathF.Max(_amt.SynchroCapacityNm, 1f) : 0f;
        _syncCapacity = _syncActuator.Step(dt);
        _syncRef.Omega = syncActive ? _ratio[_targetGear] * OutputBody.Omega : _input.Omega;
        _syncRefOmega = _syncRef.Omega;
        ApplySyncCapacity(syncActive);

        // 5) C1 capacity: shift ramps or the launch slip controller.
        UpdateClutchCapacity(dt);

        // 6) Mechanical losses as a real drag torque on the input shaft (parasitic + mesh loss).
        float ratioAbs = MathF.Abs(OutputBody.Omega) > 1e-3f
            ? MathF.Abs(_input.Omega / OutputBody.Omega)
            : 1f;
        float transmitted = MathF.Abs(Result.OutputTorqueNm) > 1f
            ? MathF.Abs(Result.OutputTorqueNm) / MathF.Max(ratioAbs, 0.1f)
            : MathF.Abs(Engine.NetTorqueNm);
        float loss = Definition.ParasiticTorqueNm + (1f - Definition.Efficiency) * transmitted;
        ApplyDragTorque(_input, loss, dt);
    }

    private void ApplySyncCapacity(bool active) {
        float capacity = active ? _syncCapacity : 0f;
        if (DebugSyncReactionOnOutput) {
            _syncBoundary.CapacityNm = 0f;
            _syncBoundary.EffectiveCapacityNm = 0f;
            foreach (KeyValuePair<int, FrictionClutch> pair in _syncOutput) {
                bool on = active && pair.Key == _targetGear;
                pair.Value.AmbientTemperatureC = Input.AmbientTemperatureC;
                pair.Value.CapacityNm = on ? capacity : 0f;
                pair.Value.EffectiveCapacityNm = on ? ClampCapacityForTemperature(pair.Value) : 0f;
            }
        } else {
            foreach (FrictionClutch sync in _syncOutput.Values) {
                sync.CapacityNm = 0f;
                sync.EffectiveCapacityNm = 0f;
            }
            _syncBoundary.AmbientTemperatureC = Input.AmbientTemperatureC;
            _syncBoundary.CapacityNm = capacity;
            _syncBoundary.EffectiveCapacityNm = ClampCapacityForTemperature(_syncBoundary);
        }
    }

    private void UpdateClutchCapacity(float dt) {
        if (_manualClutch) {
            UpdateManualClutchCommand();
        } else {
            UpdateAutomaticClutchCommand(dt);
        }

        _c1Actuator.Command = _c1Command;
        float achieved = _c1Actuator.Step(dt);
        float limit = Math.Clamp(DebugC1CapacityLimit, 0f, 1.5f);
        if (limit < 1f) {
            achieved = MathF.Min(achieved, _c1MaxCapacity * limit);
        }
        _c1Achieved = achieved;
        _c1.CapacityNm = achieved;
        _c1.EffectiveCapacityNm = ClampCapacityForTemperature(_c1);
    }

    /// <summary>
    /// Manual (MT) clutch: outside the phases that must hold the path open for the dog/synchroniser,
    /// the driver's pedal is the only capacity command. There is no launch PID, no creep assist and no
    /// throttle blip: a badly released pedal really slips or bogs the engine.
    /// </summary>
    private void UpdateManualClutchCommand() {
        bool pedalOwnsClutch = !_faultLockout && !_directionBlocked
                               && _phase is ShiftPhase.None or ShiftPhase.Fill
                                   or ShiftPhase.TorqueReduction or ShiftPhase.ClutchClose
                                   or ShiftPhase.TorqueRestore;
        // A mechanical/hydraulic clutch linkage follows the pedal within tens of milliseconds.
        _c1Actuator.RatePerSecond = _c1MaxCapacity / 0.05f;
        // ClutchOpen / Disengage / Synchronize / Engage: the model keeps the path open so the dog can be
        // released and synchronised no matter what the driver does with the pedal.
        _c1Command = pedalOwnsClutch ? PedalCapacity() : 0f;
    }

    /// <summary>
    /// Manual clutch pedal curve: free travel up to <see cref="AmtDefinition.ClutchPedalBitePoint"/>
    /// (full capacity), a smooth bite ramp down to zero at
    /// <see cref="AmtDefinition.ClutchPedalEngageThreshold"/>, fully disengaged above it.
    /// </summary>
    private float PedalCapacity() {
        float free = Math.Clamp(_amt.ClutchPedalFreeCapacityFraction, 0f, 1f);
        float full = _c1MaxCapacity * free;
        float pedal = Math.Clamp(Input.ClutchPedal, 0f, 1f);
        float bite = Math.Clamp(_amt.ClutchPedalBitePoint, 0f, 0.999f);
        float threshold = Math.Clamp(_amt.ClutchPedalEngageThreshold, bite + 1e-3f, 1f);
        if (pedal <= bite) {
            return full;
        }
        if (pedal >= threshold) {
            return 0f;
        }
        float t = (pedal - bite) / (threshold - bite);
        return full * (1f - TransmissionMath.SmoothStep01(t));
    }

    private void UpdateAutomaticClutchCommand(float dt) {
        bool openPhase = _phase is ShiftPhase.ClutchOpen or ShiftPhase.Disengage
            or ShiftPhase.Synchronize or ShiftPhase.Engage;
        bool closePhase = _phase == ShiftPhase.ClutchClose && !_shiftIsLaunch;
        bool shiftRamp = _phase is ShiftPhase.Fill or ShiftPhase.TorqueReduction;
        if (_phase == ShiftPhase.ClutchClose && _shiftIsLaunch) {
            // Launch take-up: the slip controller closes the clutch (a blind ramp would stall the
            // engine against the stationary driveline).
            UpdateLaunchControl(dt);
        } else if (openPhase) {
            _c1Actuator.RatePerSecond = _c1MaxCapacity / MathF.Max(_amt.ClutchOpenSeconds, 1e-3f);
            _c1Command = 0f;
        } else if (closePhase) {
            _c1Actuator.RatePerSecond = _c1MaxCapacity / MathF.Max(_amt.ClutchCloseSeconds, 1e-3f);
            _c1Command = _c1MaxCapacity;
        } else if (shiftRamp) {
            // Fill / torque reduction: the clutch still carries the pre-shift torque; the engine
            // torque request is what comes down. The capacity is deliberately left untouched.
        } else if (_phase == ShiftPhase.TorqueRestore
                   || (!_faultLockout && !_directionBlocked && _dogGear != 0 && _engagedGear != 0)) {
            UpdateLaunchControl(dt);
        } else {
            _c1Actuator.RatePerSecond = _c1MaxCapacity / 0.05f;
            _c1Command = 0f;
        }
    }

    /// <summary>
    /// C1 launch/crawl controller: a slip target derived from the engine launch speed and the measured
    /// input speed, driven by the PI(D) with feed-forward and back-calculation anti-windup against the
    /// capacity the hydraulic actuator actually reached.
    /// </summary>
    private void UpdateLaunchControl(float dt) {
        float limit = Math.Clamp(DebugC1CapacityLimit, 0f, 1.5f);
        float capacityLimit = MathF.Max(_c1MaxCapacity * MathF.Min(limit, 1f), 1f);
        _c1Actuator.RatePerSecond = _c1MaxCapacity / 0.05f;

        bool engineDrives = Engine != null
                            && Engine.State is EngineRunState.Running or EngineRunState.Cranking;
        if (!engineDrives) {
            // Electric (P2) drive / launch: the motor drives from zero speed, so the clutch simply
            // applies; there is no engine to stall and no slip target to hold.
            _c1Command = capacityLimit;
            return;
        }

        float idle = Definition.Engine!.IdleRpm;
        float pedal = Math.Clamp(Input.Throttle, 0f, 1f);
        float inputRpm = TransmissionMath.RadPerSecToRpm(_input.Omega);
        // The engine speed the launch controller holds: the driver's pedal sets the launch speed, and
        // while the vehicle is still below it the controller keeps at least LaunchSlipRpm of slip so
        // the launch slips instead of stalling. Once the input shaft catches up the target slip falls to
        // zero and the clutch locks by itself (the capacity then carries the engine torque).
        float pedalTargetRpm = idle + pedal * MathF.Max(_launchRpmCeiling - idle, 0f);
        float engineTargetRpm = MathF.Min(_launchRpmCeiling,
            MathF.Max(pedalTargetRpm, inputRpm + MathF.Max(_amt.LaunchSlipRpm, 0f)));
        float slipTargetRpm = MathF.Max(0f, engineTargetRpm - inputRpm);

        float slip = MotorBody.Omega - _input.Omega;
        float error = slip - TransmissionMath.RpmToRadPerSec(slipTargetRpm);
        float feedForward = MathF.Max(Engine.NetTorqueNm, 0f);
        // Anti-windup reference: the capacity the actuator will *settle* at, i.e. the commanded value
        // after the hydraulic restriction and the thermal derate (the protections). The rate limiter
        // is a slew limit, not a saturation, so it must not be fed back as actuator saturation.
        _slipPid.IntegralLimit = MathF.Max(capacityLimit, 1f);
        float derate = TemperatureDerate(_c1);
        float pidAchieved = MathF.Min(_c1Command, capacityLimit * derate);
        float command = _slipPid.Update(error, feedForward, pidAchieved, dt);
        _c1Command = MathF.Min(command, capacityLimit);
    }

    /// <summary>Capacity derate factor of the lumped plate thermal protection (1 when not over temperature).</summary>
    private static float TemperatureDerate(FrictionClutch clutch) {
        if (clutch.TemperatureC <= clutch.MaxTemperatureC) {
            return 1f;
        }
        float over = clutch.TemperatureC - clutch.MaxTemperatureC;
        return Math.Clamp(1f - over / 40f, 0.15f, 1f);
    }

    protected override void AfterSubstep(float dt) {
        Engine?.ClampReverseRotation();
        if (_c0 != null && _common != null) {
            // The common shaft is not clamped: a P2 motor may turn it backwards for reverse.
        }
        if (!DebugSyncReactionOnOutput) {
            float lambda = _syncBoundary.AccumulatedImpulse;
            if (lambda != 0f) {
                // Reaction of the cone friction on the drivetrain boundary. The impulse applied to the
                // reference body is (−1)·λ; its speed is held by the boundary, so the work is exact.
                StepOutputWork += (-lambda) * _syncRefOmega;
            }
        }
        if (!float.IsFinite(_input.Omega)) {
            _input.Omega = 0f;
        }
    }

    protected override float MotorShaftOmega() => MotorBody.Omega;

    /// <summary>Motor torque actually applied this substep (after the speed limiter).</summary>
    protected override float MotorTorque() => _appliedMotorTorqueNm;

    private RotationalBody MotorBody => _common ?? EngineBody!;

    // ---- reporting ------------------------------------------------------------------------------

    protected override float InputShaftOmega() => _input.Omega;

    protected override float TurbineOmega() => _input.Omega;

    protected override void PublishResult() {
        LimitDeadEngineOutputTorque();
        Result.EngagedGear = _engagedGear;
        Result.TargetGear = _targetGear;
        Result.Ratio = MathF.Abs(OutputBody.Omega) > 1e-3f
            ? _input.Omega / OutputBody.Omega
            : 0f;
        Result.Phase = _faultLockout
            ? TransmissionPhase.Fault
            : _directionBlocked
                ? TransmissionPhase.DirectionChange
                : _phase == ShiftPhase.None
                    ? (_direction == TransmissionDirection.Neutral
                        ? TransmissionPhase.Neutral
                        : TransmissionPhase.Steady)
                    : PhaseFor(_phase);
        Result.C1Locked = _c1.Locked;
        Result.C0Locked = _c0?.Locked ?? false;
        Result.ShiftLockVerified = _shiftLockVerified;
        Result.MotorRpm = TransmissionMath.RadPerSecToRpm(MotorBody.Omega);
        float driveCapacity = ComputeDriveTorqueCapacity();
        Result.TorqueInterruptionActive = (_phase is ShiftPhase.ClutchOpen or ShiftPhase.Disengage
                or ShiftPhase.Synchronize or ShiftPhase.Engage && driveCapacity < 1f)
            // On an MT the driver can hold the clutch open with a range selected: the path is then
            // genuinely unable to carry drive torque, exactly like the automated interrupt window.
            || (_manualClutch && _engagedGear != 0 && _targetGear == 0 && driveCapacity < 1f);

        PublishClutch(_c1);
        if (_c0 != null) {
            PublishClutch(_c0);
        }
        if (_phase is ShiftPhase.Synchronize or ShiftPhase.Engage && _targetGear != 0) {
            if (DebugSyncReactionOnOutput && _syncOutput.TryGetValue(_targetGear, out FrictionClutch? sync)) {
                PublishClutch(sync);
            } else {
                PublishClutch(_syncBoundary);
            }
        }
        PublishShaft(EngineBody!, Engine?.NetTorqueNm ?? 0f);
        if (_common != null) {
            PublishShaft(_common, Input.MotorTorqueNm);
        }
        PublishShaft(_input);
        PublishShaft(OutputBody, Result.OutputTorqueNm);
    }

    /// <summary>
    /// A dead engine cannot deliver torque to the wheels: all it can do is absorb its own drag.
    /// The output shaft is a prescribed-motion boundary, so on a manual box with the clutch left
    /// engaged on a stalled engine the boundary can force the engine to track a commanded speed
    /// change and dump the resulting reaction into the wheels. That free torque source drives a
    /// stick-slip limit cycle at a standstill: the bus creeps, the driveline drags the dead engine
    /// up and down (tacho jitter), the driven wheels spin backwards and forwards (wheel twitch) and
    /// ASR reacts to the fake spin every frame (lamp chatter). Capping the reported output torque to
    /// drag × gear ratio keeps the model energy-honest where it matters — the wheel torque — and is
    /// a no-op while the dead engine is simply being turned over by the vehicle, because then the
    /// driveline torque already equals the drag.
    /// </summary>
    private void LimitDeadEngineOutputTorque() {
        if (!_manualClutch || Engine == null) {
            return;
        }
        if (Engine.State is EngineRunState.Running or EngineRunState.Cranking) {
            return;
        }
        if (_engagedGear == 0 || !_ratio.TryGetValue(_engagedGear, out float ratio)) {
            return;
        }
        float drag = MathF.Abs(Engine.Definition.DeadEngineDragTorqueNm(Engine.Rpm));
        float limit = drag * MathF.Abs(ratio) * MathF.Max(Definition.Efficiency, 0.1f);
        Result.OutputTorqueNm = Math.Clamp(Result.OutputTorqueNm, -limit, limit);
    }

    private static TransmissionPhase PhaseFor(ShiftPhase phase) => phase switch {
        ShiftPhase.Fill => TransmissionPhase.Fill,
        ShiftPhase.TorqueReduction => TransmissionPhase.TorqueReduction,
        ShiftPhase.ClutchOpen => TransmissionPhase.ClutchOpen,
        ShiftPhase.Disengage => TransmissionPhase.Disengage,
        ShiftPhase.Synchronize => TransmissionPhase.Synchronize,
        ShiftPhase.Engage => TransmissionPhase.Engage,
        ShiftPhase.ClutchClose => TransmissionPhase.ClutchClose,
        ShiftPhase.TorqueRestore => TransmissionPhase.TorqueRestore,
        _ => TransmissionPhase.Steady,
    };

    protected override float ComputeDriveTorqueCapacity() {
        float best = PathCapacity(_dogGear);
        if (_targetGear != 0 && _dogGear == _targetGear) {
            best = MathF.Max(best, PathCapacity(_targetGear));
        }
        return best;
    }

    private float PathCapacity(int gear) {
        if (gear == 0 || !_ratio.TryGetValue(gear, out float ratio)) {
            return 0f;
        }
        if (gear != _dogGear) {
            return 0f;
        }
        float c1 = _c1.EffectiveCapacityNm;
        if (c1 < 1f) {
            return 0f;
        }
        return c1 * MathF.Abs(ratio) * MathF.Max(Definition.Efficiency, 0.1f);
    }

    protected override float ComputeRegenTorqueCapacity() =>
        ComputeDriveTorqueCapacity() * MathF.Max(Definition.ReverseEfficiency, 0.1f);

    protected override bool ComputePathConnected() => ComputeDriveTorqueCapacity() >= 1f;

    // ---- dog / fork helpers ---------------------------------------------------------------------

    private void EngageDog(int gear) {
        if (!_dogs.TryGetValue(gear, out GearConstraint? dog)) {
            return;
        }
        if (_dogGear == gear && System.Constraints.Contains(dog)) {
            return;
        }
        if (_dogGear != 0) {
            DisengageDog(_dogGear);
        }
        if (!System.Constraints.Contains(dog)) {
            System.Constraints.Add(dog);
        }
        _dogGear = gear;
    }

    private void DisengageDog(int gear) {
        if (_dogs.TryGetValue(gear, out GearConstraint? dog)) {
            System.Constraints.Remove(dog);
        }
        if (_dogGear == gear) {
            _dogGear = 0;
        }
    }

    private void DisengageAllDogs() {
        foreach (GearConstraint dog in _dogs.Values) {
            System.Constraints.Remove(dog);
        }
        _dogGear = 0;
    }
}
