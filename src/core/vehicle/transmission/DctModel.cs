using System;
using System.Collections.Generic;
using BusDriver.Core.Vehicle.Powertrain;

namespace BusDriver.Core.Vehicle.Transmission;

/// <summary>
/// Physical dual-clutch transmission (docs/transmission-development-plan.md §5.3, P4).
///
/// Two independent power paths are modelled explicitly:
/// <code>
/// Engine ─ K1 (bounded friction clutch) ─ odd input shaft  ─ odd gear pair  ─ Output
/// Engine ─ K2 (bounded friction clutch) ─ even input shaft ─ even gear pair ─ Output
/// </code>
/// Each input shaft has its own inertia, clutch capacity/actuator/slip/thermal state and its own
/// synchroniser. The idle shaft is preselected with a bounded synchroniser friction torque until the
/// measured slip is inside <c>SynchroLockRpm</c>; only then is a rigid dog <see cref="GearConstraint"/>
/// added. The output torque is the sum of the actual dog-constraint reactions of both paths (each
/// clutch torque times its own ratio), never a copy of the engine torque. A normal adjacent upshift
/// requires <c>PreselectedReady</c>, then reduces engine torque, overlaps K1/K2 capacity, locks the
/// oncoming shaft, opens the offgoing clutch and only afterwards re-allows preselection. Same-shaft
/// skips decouple the old dog first, re-synchronise, then engage the new dog; interruption is allowed
/// there but two dogs on the same shaft are never engaged together.
/// </summary>
public sealed class DctModel : TransmissionModelBase {
    private enum ShiftPhase {
        None = 0,
        Preselect,
        TorqueReduction,
        Handover,
        ClutchOpen,
        Disengage,
        Synchronize,
        Engage,
        ClutchClose,
        TorqueRestore,
        DirectionWait,
    }

    private sealed class ShaftRuntime {
        public int Index;
        public RotationalBody Body = null!;
        public FrictionClutch Clutch = null!;
        public ClutchActuator Actuator = new();
        public ClutchActuator SyncActuator = new();
        public float MaxCapacity;
        public float CommandCapacity;
        public bool ThermalProtect;
    }

    private const float LaunchEndSpeedRpmFactor = 1.8f;
    private const float CapacityOpenThresholdNm = 5f;
    private const float SyncEngagedFraction = 0.10f;

    private readonly DctDefinition _dct;
    private readonly ShiftScheduler _scheduler = new();
    private readonly Dictionary<int, float> _gearRatios = new();
    private readonly Dictionary<int, int> _gearShaft = new();
    private readonly Dictionary<int, GearConstraint> _gearDogs = new();
    private readonly Dictionary<int, FrictionClutch> _gearSynchros = new();
    private readonly Dictionary<int, int> _shaftDogGear = new() { [1] = 0, [2] = 0 };
    private readonly ShaftRuntime[] _shafts = new ShaftRuntime[3];
    private readonly SlipPidController _launchPid = new();

    private RotationalBody _oddShaft = null!;
    private RotationalBody _evenShaft = null!;

    private TransmissionDirection _engagedDirection = TransmissionDirection.Neutral;
    private int _engagedGear;
    private int _engagedShaft;
    private int _targetGear;
    private ShiftPhase _phase = ShiftPhase.None;
    private float _phaseTimer;
    private float _shiftElapsed;
    private float _torqueScale = 1f;
    private float _torqueScaleTarget = 1f;
    private float _inputThrottle;
    private float _prevForwardSpeed;

    private int _shiftTarget;
    private int _shiftShaft;
    private int _shiftOldShaft;
    private int _shiftOldGear;
    private bool _handoverDownshift;

    private bool _launchActive;

    private bool _preselectMode;
    private int _preselectGear;
    private int _preselectShaft;
    private bool _preselectReady;
    private int _syncGear;
    private int _syncShaft;
    private float _syncElapsed;
    private float _lastPreselectSeconds;
    private float _syncCapacityCurrent;

    private int _debugRequestGear = int.MinValue;
    private int _debugPreselectGear = int.MinValue;

    /// <summary>Development fault injection: scales the synchroniser capacity (1 = normal).</summary>
    public float DebugSynchroCapacityScale = 1f;

    /// <summary>Development: disables automatic scheduling (debug requests still work).</summary>
    public bool DebugDisableSchedule;

    /// <summary>Output-shaft speed above which a D↔R change is refused (path opened, waits).</summary>
    public float DirectionChangeMaxOutputOmega = 3.2f;

    /// <summary>Slip below which a clutch is considered locked, rad/s.</summary>
    public float LockSlipOmega = TransmissionMath.RpmToRadPerSec(30f);

    public DctModel(TransmissionDefinition definition) : base(definition) {
        _dct = definition.Dct
               ?? throw new TransmissionConfigurationException($"{definition.Id}: missing dct block");
        if (definition.Engine == null) {
            throw new TransmissionConfigurationException($"{definition.Id}: dct requires an engine block");
        }

        Kind = TransmissionKind.Dct;
        BuildGearTables();
        Initialize();
        _scheduler.Definition = Definition.Schedule;
        _scheduler.Reset(0);
        ConfigureLaunchPid();
    }

    // ---- public bench/diagnostic surface -------------------------------------------------------

    public float EngineOmegaRadPerSec => EngineBody?.Omega ?? 0f;
    public float OddShaftOmegaRadPerSec => _oddShaft.Omega;
    public float EvenShaftOmegaRadPerSec => _evenShaft.Omega;
    public float OutputShaftOmegaRadPerSec => OutputBody.Omega;

    public float K1CapacityNm => _shafts[1].Clutch.EffectiveCapacityNm;
    public float K2CapacityNm => _shafts[2].Clutch.EffectiveCapacityNm;
    public float K1SlipRadPerSec => _shafts[1].Clutch.SlipRadPerSec;
    public float K2SlipRadPerSec => _shafts[2].Clutch.SlipRadPerSec;
    public float K1TemperatureC => _shafts[1].Clutch.TemperatureC;
    public float K2TemperatureC => _shafts[2].Clutch.TemperatureC;

    /// <summary>Current preselected gear (0 = none).</summary>
    public int PreselectedGear => _preselectGear;

    /// <summary>True when the preselected dog is rigidly engaged and the hand-over may start.</summary>
    public bool PreselectReady => _preselectReady;

    /// <summary>Elapsed synchronisation time of the current/last preselection, s.</summary>
    public float PreselectElapsedSeconds => _preselectReady ? _lastPreselectSeconds : _syncElapsed;

    /// <summary>Duration of the last successful preselection, s.</summary>
    public float LastPreselectSeconds => _lastPreselectSeconds;

    /// <summary>Measured synchroniser slip of the preselection target, rad/s.</summary>
    public float PreselectSlipRadPerSec {
        get {
            if (_syncGear != 0) {
                return _shafts[_syncShaft].Body.Omega - _gearRatios[_syncGear] * OutputBody.Omega;
            }
            if (_preselectReady && _preselectGear != 0 && _gearRatios.ContainsKey(_preselectGear)) {
                return _shafts[_preselectShaft].Body.Omega -
                       _gearRatios[_preselectGear] * OutputBody.Omega;
            }
            return 0f;
        }
    }

    /// <summary>Gear currently rigidly engaged on the odd input shaft (0 = open).</summary>
    public int OddDogGear => _shaftDogGear[1];

    /// <summary>Gear currently rigidly engaged on the even input shaft (0 = open).</summary>
    public int EvenDogGear => _shaftDogGear[2];

    /// <summary>Number of rigid dog constraints currently engaged on the odd shaft (must be 0/1).</summary>
    public int OddDogEngagedCount => CountEngagedDogs(1);

    /// <summary>Number of rigid dog constraints currently engaged on the even shaft (must be 0/1).</summary>
    public int EvenDogEngagedCount => CountEngagedDogs(2);

    /// <summary>True while the engaged shaft's clutch is inside its lock window.</summary>
    public bool EngagedClutchLocked =>
        _engagedShaft != 0 && _shafts[_engagedShaft].Clutch.Locked;

    public bool LaunchActive => _launchActive;

    /// <summary>Bench hook: force a steady engaged gear (bypasses the shift coordinator).</summary>
    public void DebugForceGear(int gear) {
        if (gear != 0 && !_gearRatios.ContainsKey(gear)) {
            throw new TransmissionConfigurationException($"unknown gear {gear}");
        }
        DisengageAllDogs();
        CancelAllSync();
        OpenAllPath();
        _engagedGear = 0;
        _engagedShaft = 0;
        _phase = ShiftPhase.None;
        _targetGear = 0;
        _launchActive = false;
        _torqueScale = _torqueScaleTarget = 1f;
        _phaseTimer = _shiftElapsed = 0f;
        foreach (ShaftRuntime shaft in new[] { _shafts[1], _shafts[2] }) {
            shaft.CommandCapacity = 0f;
            shaft.Actuator.Reset(0f);
            shaft.SyncActuator.Reset(0f);
        }
        foreach (FrictionClutch synchro in _gearSynchros.Values) {
            synchro.CapacityNm = 0f;
            synchro.EffectiveCapacityNm = 0f;
        }
        if (gear != 0) {
            _engagedGear = gear;
            _engagedShaft = _gearShaft[gear];
            _engagedDirection = gear < 0 ? TransmissionDirection.Reverse : TransmissionDirection.Drive;
            EngageDog(gear);
            ShaftRuntime active = _shafts[_engagedShaft];
            active.CommandCapacity = active.MaxCapacity;
            active.Actuator.Reset(active.MaxCapacity);
            float ratio = _gearRatios[gear];
            active.Body.Omega = ratio * OutputBody.Omega;
            if (EngineBody != null) {
                EngineBody.Omega = active.Body.Omega;
            }
        } else {
            _engagedDirection = TransmissionDirection.Neutral;
        }
        _scheduler.Reset(gear == 0 ? 0 : gear);
    }

    /// <summary>Bench hook: request a shift target on the next step (overrides the schedule once).</summary>
    public void DebugRequestShift(int gear) {
        _debugRequestGear = gear;
    }

    /// <summary>Bench hook: force the proactive preselection candidate (0 clears the override).</summary>
    public void DebugPreselectGear(int gear) {
        _debugPreselectGear = gear == 0 ? int.MinValue : gear;
    }

    /// <summary>Bench hook: clear all dog/sync state (used by the same-shaft invariant test).</summary>
    public void DebugOpenPath() {
        DisengageAllDogs();
        CancelAllSync();
        OpenAllPath();
        _engagedGear = 0;
        _engagedShaft = 0;
        _phase = ShiftPhase.None;
    }

    /// <summary>Bench hook: free-wheel the output inertia/load (used by stability checks).</summary>
    public void DebugSetTorqueScale(float scale) {
        _torqueScale = _torqueScaleTarget = Math.Clamp(scale, 0f, 1.5f);
    }

    // ---- construction -------------------------------------------------------------------------

    protected override void Build() {
        EngineDefinition engineDefinition = Definition.Engine!;
        var engineBody = System.AddBody("engine", MathF.Max(engineDefinition.InertiaKgM2, 0.1f));
        EngineBody = engineBody;
        Engine = new CoreEngine(engineDefinition, engineBody, true);

        _oddShaft = System.AddBody("odd_input", MathF.Max(Definition.InputInertiaKgM2, 0.05f));
        _evenShaft = System.AddBody("even_input", MathF.Max(Definition.InputInertiaKgM2, 0.05f));
        OutputBody = System.AddBody("output", MathF.Max(Definition.OutputInertiaKgM2, 1e-3f));

        _shafts[1] = new ShaftRuntime {
            Index = 1,
            Body = _oddShaft,
            Clutch = System.AddClutch(engineBody, _oddShaft, 1f, "K1"),
            MaxCapacity = MathF.Max(_dct.K1CapacityNm, 1f),
        };
        _shafts[2] = new ShaftRuntime {
            Index = 2,
            Body = _evenShaft,
            Clutch = System.AddClutch(engineBody, _evenShaft, 1f, "K2"),
            MaxCapacity = MathF.Max(_dct.K2CapacityNm, 1f),
        };
        foreach (ShaftRuntime shaft in new[] { _shafts[1], _shafts[2] }) {
            ConfigureClutchThermal(shaft.Clutch, _dct.ClutchThermalMassJPerK,
                _dct.ClutchCoolingWPerK, _dct.ClutchMaxTemperatureC);
            shaft.Actuator.Reset(0f);
            shaft.Actuator.RatePerSecond = shaft.MaxCapacity /
                                          MathF.Max(_dct.ClutchOpenSeconds, 0.02f);
            shaft.Actuator.FirstOrderTauSeconds = 0.02f;
            shaft.SyncActuator.Reset(0f);
            shaft.SyncActuator.RatePerSecond = MathF.Max(_dct.SynchroCapacityNm, 1f) /
                                               MathF.Max(_dct.PreselectSeconds, 0.05f);
            shaft.SyncActuator.FirstOrderTauSeconds = 0.02f;
        }

        foreach (KeyValuePair<int, float> pair in _gearRatios) {
            int gear = pair.Key;
            int shaftIndex = _gearShaft[gear];
            RotationalBody body = shaftIndex == 1 ? _oddShaft : _evenShaft;
            var synchro = System.AddClutch(body, OutputBody, pair.Value, $"synchro_{gear}");
            ConfigureClutchThermal(synchro, 4000f, 8f, 220f);
            synchro.CapacityNm = 0f;
            synchro.EffectiveCapacityNm = 0f;
            _gearSynchros[gear] = synchro;

            // Add-and-remove once so the solver arrays are sized for the full dog set, while the
            // initial state has no dog engaged.
            GearConstraint dog = System.AddGear(body, OutputBody, pair.Value, $"dog_{gear}");
            _gearDogs[gear] = dog;
        }
        RemoveAllDogConstraints();
    }

    private void RemoveAllDogConstraints() {
        foreach (GearConstraint dog in _gearDogs.Values) {
            while (System.Constraints.Remove(dog)) {
            }
        }
        _shaftDogGear[1] = 0;
        _shaftDogGear[2] = 0;
    }

    private void BuildGearTables() {
        _gearRatios.Clear();
        _gearShaft.Clear();
        for (int gear = 1; gear <= _dct.GearCount; gear++) {
            float ratio = _dct.RatioForGear(gear, out int shaft);
            if (ratio == 0f || shaft is not (1 or 2)) {
                continue;
            }
            _gearRatios[gear] = ratio;
            _gearShaft[gear] = shaft;
        }
        float reverseRatio = _dct.RatioForGear(-1, out int reverseShaft);
        if (reverseRatio != 0f && reverseShaft is 1 or 2) {
            _gearRatios[-1] = reverseRatio;
            _gearShaft[-1] = reverseShaft;
        }
    }

    private void ConfigureLaunchPid() {
        _launchPid.Configure(_dct.LaunchPid, MathF.Max(_dct.K1CapacityNm, _dct.K2CapacityNm) * 0.8f);
        // The catalog PID defaults are tuned in different units for the AMT; clamp to a stable range
        // and add a feed-forward so the launch controller can actually carry engine torque.
        _launchPid.Kp = Math.Clamp(_launchPid.Kp, 60f, 400f);
        _launchPid.Ki = Math.Clamp(_launchPid.Ki, 150f, 1500f);
        _launchPid.Kd = Math.Clamp(_launchPid.Kd, 0.5f, 20f);
        _launchPid.Reset();
    }

    protected override void ResetModel() {
        DisengageAllDogs();
        _engagedDirection = TransmissionDirection.Neutral;
        _engagedGear = 0;
        _engagedShaft = 0;
        _targetGear = 0;
        _phase = ShiftPhase.None;
        _phaseTimer = 0f;
        _shiftElapsed = 0f;
        _torqueScale = _torqueScaleTarget = 1f;
        _inputThrottle = 0f;
        _prevForwardSpeed = 0f;
        _shiftTarget = _shiftShaft = _shiftOldShaft = 0;
        _shiftOldGear = 0;
        _handoverDownshift = false;
        _launchActive = false;
        _launchPid.Reset();
        _preselectMode = false;
        _preselectGear = 0;
        _preselectShaft = 0;
        _preselectReady = false;
        _syncGear = 0;
        _syncShaft = 0;
        _syncElapsed = 0f;
        _lastPreselectSeconds = 0f;
        _syncCapacityCurrent = 0f;
        _debugRequestGear = int.MinValue;
        _debugPreselectGear = int.MinValue;
        foreach (ShaftRuntime shaft in new[] { _shafts[1], _shafts[2] }) {
            shaft.CommandCapacity = 0f;
            shaft.Actuator.Reset(0f);
            shaft.SyncActuator.Reset(0f);
            shaft.ThermalProtect = false;
            shaft.Clutch.CapacityNm = 0f;
            shaft.Clutch.EffectiveCapacityNm = 0f;
        }
        foreach (FrictionClutch synchro in _gearSynchros.Values) {
            synchro.CapacityNm = 0f;
            synchro.EffectiveCapacityNm = 0f;
        }
        Engine?.Reset(true);
        _scheduler.Reset(0);
    }

    // ---- per-outer-step control -----------------------------------------------------------------

    protected override void BeginOuterStep(in TransmissionStepInput input) {
        float dt = MathF.Max(input.Dt, 1e-4f);
        _inputThrottle = Math.Clamp(input.Throttle, 0f, 1f);

        // Direction request handling (D/N/R). The physical state is opened before a reversal; the
        // reverse range itself is still reached through the normal synchronised engagement.
        if (input.Direction != _engagedDirection) {
            HandleDirectionChange(input);
            return;
        }

        if (_engagedDirection == TransmissionDirection.Neutral) {
            EnterNeutral();
            return;
        }

        if (_phase == ShiftPhase.DirectionWait) {
            if (MathF.Abs(OutputBody.Omega) <= DirectionChangeMaxOutputOmega) {
                _phase = ShiftPhase.None;
                _scheduler.Reset(0);
                BeginLaunch(FirstGearForDirection());
            } else {
                OpenAllPath();
            }
            return;
        }

        if (_phase != ShiftPhase.None) {
            UpdateShift(dt, input);
            return;
        }

        // Direction gate: an engaged path must not drive against a significant rolling direction.
        if ((_engagedDirection == TransmissionDirection.Drive &&
             OutputBody.Omega < -DirectionChangeMaxOutputOmega) ||
            (_engagedDirection == TransmissionDirection.Reverse &&
             OutputBody.Omega > DirectionChangeMaxOutputOmega)) {
            OpenAllPath();
            DisengageAllDogs();
            CancelAllSync();
            _engagedGear = 0;
            _engagedShaft = 0;
            _phase = ShiftPhase.DirectionWait;
            _targetGear = 0;
            return;
        }

        if (_engagedGear == 0) {
            // D/R selected from standstill: engage the crawl gear through synchroniser + launch clutch.
            BeginLaunch(FirstGearForDirection());
            return;
        }

        // Steady-state capacity commands: engaged clutch closed, idle shaft open (preselection uses
        // the synchroniser, never the clutch).
        _shafts[_engagedShaft].CommandCapacity = _shafts[_engagedShaft].MaxCapacity;
        _shafts[_engagedShaft == 1 ? 2 : 1].CommandCapacity = 0f;

        float acceleration = EstimateAcceleration(input.ForwardSpeedMs, dt);
        if (!DebugDisableSchedule) {
            float inputRpm = TransmissionMath.RadPerSecToRpm(InputShaftOmega());
            _scheduler.Update(input, inputRpm, input.ForwardSpeedMs, acceleration, _engagedGear,
                MaxForwardGear(), true);
        }

        int wanted = _debugRequestGear != int.MinValue
            ? _debugRequestGear
            : _scheduler.TargetGear;
        _debugRequestGear = int.MinValue;

        if (wanted != 0 && wanted != _engagedGear) {
            HandleShiftRequest(wanted, input);
            return;
        }

        CheckPreselectProgress(dt);
        UpdateProactivePreselect(input);
    }

    private float EstimateAcceleration(float forwardSpeed, float dt) {
        float acceleration = dt > 1e-5f ? (forwardSpeed - _prevForwardSpeed) / dt : 0f;
        _prevForwardSpeed = forwardSpeed;
        return Math.Clamp(acceleration, -4f, 4f);
    }

    private void HandleDirectionChange(in TransmissionStepInput input) {
        if (input.Direction == TransmissionDirection.Neutral) {
            _engagedDirection = TransmissionDirection.Neutral;
            EnterNeutral();
            return;
        }

        bool wasNeutral = _engagedDirection == TransmissionDirection.Neutral;
        bool moving = MathF.Abs(OutputBody.Omega) > DirectionChangeMaxOutputOmega;
        _engagedDirection = input.Direction;
        OpenAllPath();
        DisengageAllDogs();
        CancelAllSync();
        _engagedGear = 0;
        _engagedShaft = 0;
        _targetGear = 0;
        _launchActive = false;
        if (!wasNeutral && moving) {
            // D <-> R reversal while rolling: open the path and wait for the vehicle to slow down.
            _phase = ShiftPhase.DirectionWait;
            _phaseTimer = 0f;
        } else {
            // Neutral -> D/R may launch at any speed: synchronise the crawl gear and close the
            // launch clutch through the same physical path.
            _phase = ShiftPhase.None;
            _scheduler.Reset(0);
            BeginLaunch(FirstGearForDirection());
        }
    }

    private void EnterNeutral() {
        OpenAllPath();
        DisengageAllDogs();
        CancelAllSync();
        _engagedGear = 0;
        _engagedShaft = 0;
        _targetGear = 0;
        _phase = ShiftPhase.None;
        _launchActive = false;
        _torqueScale = _torqueScaleTarget = 1f;
        _scheduler.Reset(0);
    }

    private int FirstGearForDirection() =>
        _engagedDirection == TransmissionDirection.Reverse ? -1 : 1;

    private int MaxForwardGear() {
        int max = 0;
        foreach (int gear in _gearRatios.Keys) {
            if (gear > max) {
                max = gear;
            }
        }
        return max;
    }

    private void HandleShiftRequest(int wanted, in TransmissionStepInput input) {
        if (!_gearRatios.ContainsKey(wanted)) {
            _scheduler.NotifyRequestRejected(_engagedGear);
            return;
        }
        bool reverseWanted = wanted < 0;
        if (reverseWanted != (_engagedDirection == TransmissionDirection.Reverse)) {
            _scheduler.NotifyRequestRejected(_engagedGear);
            return;
        }

        float ratio = _gearRatios[wanted];
        float targetInputOmega = ratio * OutputBody.Omega;
        float maxEngineOmega = TransmissionMath.RpmToRadPerSec(Definition.Engine!.MaxRpm * 1.08f);
        if (MathF.Abs(targetInputOmega) > maxEngineOmega &&
            MathF.Abs(targetInputOmega) > MathF.Abs(InputShaftOmega())) {
            _scheduler.NotifyRequestRejected(_engagedGear);
            return;
        }

        int targetShaft = _gearShaft[wanted];
        if (targetShaft == _engagedShaft) {
            CancelAllSync();
            BeginSynchronousShift(wanted);
            return;
        }

        // Target is on the idle shaft: require a physically completed preselection first.
        if (_preselectReady && _preselectGear == wanted) {
            BeginHandover(wanted, input);
            return;
        }

        CancelAllSync();
        StartPreselect(wanted);
        _phase = ShiftPhase.Preselect;
        _targetGear = wanted;
        _phaseTimer = 0f;
    }

    private void UpdateProactivePreselect(in TransmissionStepInput input) {
        if (_engagedGear == 0 || _engagedDirection != TransmissionDirection.Drive) {
            CancelAllSync();
            return;
        }
        int idleShaft = _engagedShaft == 1 ? 2 : 1;
        int candidate = ChoosePreselectCandidate(idleShaft);
        if (candidate == 0) {
            CancelAllSync();
            return;
        }
        if (_preselectReady && _preselectGear == candidate) {
            return;
        }
        if (_preselectMode && _preselectGear == candidate && _syncGear == candidate) {
            return;
        }
        CancelAllSync();
        StartPreselect(candidate);
    }

    private int ChoosePreselectCandidate(int idleShaft) {
        if (_debugPreselectGear != int.MinValue) {
            int forced = _debugPreselectGear;
            if (forced != _engagedGear && _gearRatios.ContainsKey(forced) &&
                _gearShaft[forced] == idleShaft && forced > 0) {
                return forced;
            }
            return 0;
        }
        int up = _engagedGear + 1;
        int down = _engagedGear - 1;
        bool upOk = up <= MaxForwardGear() && _gearShaft.TryGetValue(up, out int upShaft) &&
                    upShaft == idleShaft;
        bool downOk = down >= 1 && _gearShaft.TryGetValue(down, out int downShaft) &&
                      downShaft == idleShaft;
        if (upOk && downOk) {
            return _inputThrottle > 0.15f ? up : down;
        }
        return upOk ? up : downOk ? down : 0;
    }

    // ---- preselection / synchronisation --------------------------------------------------------

    private void StartPreselect(int gear) {
        if (!_gearRatios.ContainsKey(gear) || gear < 0) {
            return;
        }
        int shaftIndex = _gearShaft[gear];
        if (_shaftDogGear[shaftIndex] != 0) {
            DisengageDog(shaftIndex);
        }
        _preselectMode = true;
        _preselectGear = gear;
        _preselectShaft = shaftIndex;
        _preselectReady = false;
        _syncGear = gear;
        _syncShaft = shaftIndex;
        _syncElapsed = 0f;
        _syncCapacityCurrent = 0f;
        _shafts[shaftIndex].SyncActuator.Reset(0f);
        _targetGear = gear;
        Result.Phase = TransmissionPhase.Preselect;
    }

    private void StartSynchronousEngagement(int gear) {
        _preselectMode = false;
        _syncGear = gear;
        _syncShaft = _gearShaft[gear];
        _syncElapsed = 0f;
        _syncCapacityCurrent = 0f;
        _shafts[_syncShaft].SyncActuator.Reset(0f);
        _phase = ShiftPhase.Synchronize;
        _phaseTimer = 0f;
        _shiftElapsed = 0f;
    }

    private void CheckPreselectProgress(float dt) {
        if (!_preselectMode || _preselectReady || _syncGear == 0) {
            return;
        }
        _syncElapsed += dt;
        float targetOmega = _gearRatios[_syncGear] * OutputBody.Omega;
        float slip = _shafts[_syncShaft].Body.Omega - targetOmega;
        if (_syncCapacityCurrent < MathF.Max(_dct.SynchroCapacityNm, 1f) * SyncEngagedFraction) {
            return;
        }
        if (MathF.Abs(slip) > TransmissionMath.RpmToRadPerSec(_dct.SynchroLockRpm)) {
            return;
        }

        EngageDog(_syncGear);
        _preselectReady = true;
        _lastPreselectSeconds = _syncElapsed;
        _preselectGear = _syncGear;
        _preselectShaft = _syncShaft;
        _syncGear = 0;
        _syncElapsed = 0f;
        _preselectMode = false;
        _shafts[_preselectShaft].SyncActuator.Command = 0f;
    }

    private void CancelAllSync() {
        if (_preselectMode || _preselectReady) {
            if (_preselectReady && _preselectShaft != 0 && _shaftDogGear[_preselectShaft] == _preselectGear) {
                DisengageDog(_preselectShaft);
            }
        }
        _preselectMode = false;
        _preselectGear = 0;
        _preselectShaft = 0;
        _preselectReady = false;
        _syncGear = 0;
        _syncShaft = 0;
        _syncElapsed = 0f;
        _syncCapacityCurrent = 0f;
        foreach (ShaftRuntime shaft in new[] { _shafts[1], _shafts[2] }) {
            shaft.SyncActuator.Command = 0f;
        }
    }

    // ---- shift sequences ------------------------------------------------------------------------

    private void BeginHandover(int target, in TransmissionStepInput input) {
        _shiftOldShaft = _engagedShaft;
        _shiftOldGear = _engagedGear;
        _shiftShaft = _gearShaft[target];
        _shiftTarget = target;
        _targetGear = target;
        _launchActive = false;
        float oldRatio = _gearRatios.TryGetValue(_engagedGear, out float current) ? current : 0f;
        float newRatio = _gearRatios[target];
        _handoverDownshift = MathF.Abs(newRatio) > MathF.Abs(oldRatio);
        _torqueScaleTarget = _handoverDownshift
            ? 0.90f
            : Math.Clamp(0.55f + _inputThrottle * 0.30f, 0.55f, 1f);
        _phase = ShiftPhase.TorqueReduction;
        _phaseTimer = 0f;
        _shiftElapsed = 0f;
        _shafts[_shiftShaft].CommandCapacity = 0f;
        _shafts[_shiftOldShaft].CommandCapacity = _shafts[_shiftOldShaft].MaxCapacity;
        _shafts[_shiftShaft].Actuator.Command = 0f;
    }

    private void BeginSynchronousShift(int target) {
        _shiftOldShaft = _engagedShaft;
        _shiftOldGear = _engagedGear;
        _shiftShaft = _gearShaft[target];
        _shiftTarget = target;
        _targetGear = target;
        _launchActive = false;
        _torqueScaleTarget = 0f;
        _phase = ShiftPhase.TorqueReduction;
        _phaseTimer = 0f;
        _shiftElapsed = 0f;
        _shafts[_shiftOldShaft].CommandCapacity = _shafts[_shiftOldShaft].MaxCapacity;
        _shafts[_shiftShaft].CommandCapacity = 0f;
    }

    private void BeginLaunch(int gear) {
        if (!_gearRatios.ContainsKey(gear)) {
            return;
        }
        CancelAllSync();
        OpenAllPath();
        _launchActive = true;
        _shiftOldShaft = 0;
        _shiftOldGear = 0;
        _shiftShaft = _gearShaft[gear];
        _shiftTarget = gear;
        _targetGear = gear;
        _torqueScale = _torqueScaleTarget = 1f;
        _launchPid.Reset();
        StartSynchronousEngagement(gear);
    }

    private void UpdateShift(float dt, in TransmissionStepInput input) {
        _phaseTimer += dt;
        _shiftElapsed += dt;

        switch (_phase) {
            case ShiftPhase.Preselect: {
                CheckPreselectProgress(dt);
                if (_preselectReady && _preselectGear == _targetGear) {
                    BeginHandover(_targetGear, input);
                }
                return;
            }
            case ShiftPhase.TorqueReduction: {
                _shafts[_shiftOldShaft].CommandCapacity = _shafts[_shiftOldShaft].MaxCapacity;
                _shafts[_shiftShaft].CommandCapacity = 0f;
                if (_phaseTimer >= MathF.Max(_dct.TorqueReductionSeconds, 0.02f)) {
                    if (_preselectReady && _preselectGear == _shiftTarget &&
                        _shiftShaft != _shiftOldShaft) {
                        _phase = ShiftPhase.Handover;
                        _phaseTimer = 0f;
                        _torqueScaleTarget = _handoverDownshift ? 0.9f : _torqueScale;
                    } else {
                        _phase = ShiftPhase.ClutchOpen;
                        _phaseTimer = 0f;
                    }
                }
                return;
            }
            case ShiftPhase.Handover: {
                ApplyHandoverCapacities();
                float oncomingSlip = _shafts[_shiftShaft].Clutch.SlipRadPerSec;
                bool offgoingOpened = _shafts[_shiftOldShaft].Clutch.EffectiveCapacityNm <=
                                      CapacityOpenThresholdNm;
                bool newLocked = MathF.Abs(oncomingSlip) < LockSlipOmega &&
                                 _shafts[_shiftShaft].Clutch.EffectiveCapacityNm > 1f;
                // The oncoming clutch locks only after the offgoing clutch has fully released the
                // conflicting constraint; only then is the old dog released and the shift completed.
                if (offgoingOpened && newLocked) {
                    CompleteCrossShaftShift();
                } else if (_shiftElapsed > MathF.Max(_dct.ShiftTimeoutSeconds, 0.3f)) {
                    RaiseFault(TransmissionFault.LockTimeout, "DCT hand-over did not lock in time");
                    AbortShift();
                }
                return;
            }
            case ShiftPhase.ClutchOpen: {
                _shafts[_shiftOldShaft].CommandCapacity = 0f;
                bool opened = _shafts[_shiftOldShaft].Clutch.EffectiveCapacityNm <= CapacityOpenThresholdNm;
                if (opened || _phaseTimer > 1.2f) {
                    if (_shiftOldShaft != 0 && _shaftDogGear[_shiftOldShaft] == _shiftOldGear) {
                        DisengageDog(_shiftOldShaft);
                    }
                    _engagedGear = 0;
                    _engagedShaft = 0;
                    _phase = ShiftPhase.Disengage;
                    _phaseTimer = 0f;
                }
                return;
            }
            case ShiftPhase.Disengage: {
                _phase = ShiftPhase.Synchronize;
                _phaseTimer = 0f;
                _syncGear = _shiftTarget;
                _syncShaft = _shiftShaft;
                _syncElapsed = 0f;
                _syncCapacityCurrent = 0f;
                _shafts[_syncShaft].SyncActuator.Reset(0f);
                return;
            }
            case ShiftPhase.Synchronize: {
                _syncElapsed += dt;
                float targetOmega = _gearRatios[_syncGear] * OutputBody.Omega;
                float slip = _shafts[_syncShaft].Body.Omega - targetOmega;
                if (_syncCapacityCurrent >= MathF.Max(_dct.SynchroCapacityNm, 1f) * SyncEngagedFraction &&
                    MathF.Abs(slip) <= TransmissionMath.RpmToRadPerSec(_dct.SynchroLockRpm)) {
                    EngageDog(_syncGear);
                    _engagedGear = _shiftTarget;
                    _engagedShaft = _shiftShaft;
                    _syncGear = 0;
                    _shafts[_syncShaft].SyncActuator.Command = 0f;
                    _phase = ShiftPhase.Engage;
                    _phaseTimer = 0f;
                } else if (_phaseTimer > MathF.Max(_dct.SynchroTimeoutSeconds, 0.1f)) {
                    RaiseFault(TransmissionFault.SyncTimeout,
                        $"DCT synchroniser did not reach gear {_shiftTarget} in time");
                    AbortShift();
                }
                return;
            }
            case ShiftPhase.Engage: {
                _phase = ShiftPhase.ClutchClose;
                _phaseTimer = 0f;
                _shafts[_shiftShaft].CommandCapacity = 0f;
                _shafts[_shiftShaft].Actuator.Command = 0f;
                if (_launchActive) {
                    _launchPid.Reset();
                }
                return;
            }
            case ShiftPhase.ClutchClose: {
                ShaftRuntime oncoming = _shafts[_shiftShaft];
                if (_launchActive) {
                    // Capacity comes from the per-substep launch PID (see PrepareSubstep).
                    oncoming.CommandCapacity = oncoming.MaxCapacity;
                } else {
                    float progress = Math.Clamp(
                        _phaseTimer / MathF.Max(_dct.ClutchCloseSeconds, 0.02f), 0f, 1f);
                    oncoming.CommandCapacity = oncoming.MaxCapacity *
                                               TransmissionMath.SmoothStep01(progress);
                    if (progress >= 1f) {
                        FinishSyncShift();
                    }
                }
                return;
            }
            case ShiftPhase.TorqueRestore: {
                _torqueScale = TransmissionMath.MoveTowards(_torqueScale, 1f,
                    dt / MathF.Max(_dct.TorqueRestoreSeconds, 0.02f));
                if (_shiftOldShaft is 1 or 2 && _shiftOldShaft != _shiftShaft) {
                    _shafts[_shiftOldShaft].CommandCapacity = 0f;
                }
                if (_shiftOldShaft is 1 or 2 && _shiftOldShaft != _shiftShaft &&
                    _shiftOldGear != 0 && _shaftDogGear[_shiftOldShaft] == _shiftOldGear &&
                    _shafts[_shiftOldShaft].Clutch.EffectiveCapacityNm <= CapacityOpenThresholdNm) {
                    DisengageDog(_shiftOldShaft);
                }
                _shafts[_shiftShaft].CommandCapacity = _shafts[_shiftShaft].MaxCapacity;
                if (_phaseTimer >= MathF.Max(_dct.TorqueRestoreSeconds, 0.02f)) {
                    FinishSplitShift();
                }
                return;
            }
            default:
                return;
        }
    }

    private void ApplyHandoverCapacities() {
        // The direct constraint solver cannot carry two incompatible locked friction constraints at
        // once (it releases the largest-slip one with zero torque). The physical hand-over therefore
        // uses a short controlled overlap: the oncoming clutch is commanded to full capacity first
        // and the offgoing clutch releases quickly; as soon as it is open the oncoming path takes the
        // torque and pulls the engine to the new synchronous speed (no virtual output torque).
        float releaseSeconds = MathF.Max(0.04f, _dct.HandoverSeconds * 0.20f);
        float engageSeconds = MathF.Max(0.04f, _dct.HandoverSeconds * 0.20f);
        float release = Math.Clamp(_phaseTimer / releaseSeconds, 0f, 1f);
        float engage = Math.Clamp(_phaseTimer / engageSeconds, 0f, 1f);
        ShaftRuntime offgoing = _shafts[_shiftOldShaft];
        ShaftRuntime oncoming = _shafts[_shiftShaft];
        oncoming.CommandCapacity = oncoming.MaxCapacity * TransmissionMath.SmoothStep01(engage);
        offgoing.CommandCapacity = offgoing.MaxCapacity *
                                   (1f - TransmissionMath.SmoothStep01(release));
    }

    private void CompleteCrossShaftShift() {
        _engagedGear = _shiftTarget;
        _engagedShaft = _shiftShaft;
        _preselectMode = false;
        _preselectGear = 0;
        _preselectShaft = 0;
        _preselectReady = false;
        _shafts[_shiftShaft].CommandCapacity = _shafts[_shiftShaft].MaxCapacity;
        _shafts[_shiftOldShaft].CommandCapacity = 0f;
        if (_shiftOldShaft is 1 or 2 && _shiftOldGear != 0 &&
            _shaftDogGear[_shiftOldShaft] == _shiftOldGear) {
            DisengageDog(_shiftOldShaft);
        }
        _phase = ShiftPhase.TorqueRestore;
        _phaseTimer = 0f;
        _torqueScaleTarget = 1f;
        _scheduler.NotifyShiftCompleted(_engagedGear);
        Result.ShiftLockVerified = true;
    }

    private void FinishSyncShift() {
        _engagedGear = _shiftTarget;
        _engagedShaft = _shiftShaft;
        _phase = ShiftPhase.TorqueRestore;
        _phaseTimer = 0f;
        _torqueScaleTarget = 1f;
        _scheduler.NotifyShiftCompleted(_engagedGear);
        Result.ShiftLockVerified = true;
    }

    private void FinishSplitShift() {
        _phase = ShiftPhase.None;
        _phaseTimer = 0f;
        _shiftElapsed = 0f;
        _targetGear = 0;
        _launchActive = false;
        _torqueScale = _torqueScaleTarget = 1f;
        _shafts[_shiftShaft].CommandCapacity = _shafts[_shiftShaft].MaxCapacity;
        if (_shiftOldShaft is 1 or 2 && _shiftOldShaft != _shiftShaft) {
            _shafts[_shiftOldShaft].CommandCapacity = 0f;
            if (_shiftOldGear != 0 && _shaftDogGear[_shiftOldShaft] == _shiftOldGear) {
                DisengageDog(_shiftOldShaft);
            }
        }
    }

    private void AbortShift() {
        OpenAllPath();
        DisengageAllDogs();
        CancelAllSync();
        _phase = ShiftPhase.None;
        _phaseTimer = 0f;
        _shiftElapsed = 0f;
        _targetGear = 0;
        _engagedGear = 0;
        _engagedShaft = 0;
        _launchActive = false;
        _torqueScale = _torqueScaleTarget = 1f;
        _scheduler.NotifyRequestRejected(0);
    }

    // ---- substep physics ------------------------------------------------------------------------

    protected override void PrepareSubstep(float dt) {
        Engine!.TorqueScale = _torqueScale;
        Engine.Step(dt, Input.Throttle, Input.ExhaustBrakeRequested, Input.EnginePresent,
            Input.EngineStartRequest, Input.EngineStopRequest);

        _torqueScale = TransmissionMath.MoveTowards(_torqueScale, _torqueScaleTarget,
            dt / 0.10f);

        // Mechanical losses: bearings/seals + gear-mesh loss referred to each active input shaft.
        float efficiency = Input.Direction == TransmissionDirection.Reverse
            ? Definition.ReverseEfficiency
            : Definition.Efficiency;
        for (int index = 1; index <= 2; index++) {
            ShaftRuntime shaft = _shafts[index];
            float transmitted = MathF.Abs(shaft.Clutch.TorqueNm);
            float loss = 0.5f * Definition.ParasiticTorqueNm +
                         (1f - Math.Clamp(efficiency, 0.3f, 1f)) * transmitted;
            ApplyDragTorque(shaft.Body, loss, dt);
        }

        // Thermal protection: de-rate/open the affected clutch and report a single explainable fault.
        float ambient = Input.AmbientTemperatureC;
        foreach (ShaftRuntime shaft in new[] { _shafts[1], _shafts[2] }) {
            shaft.Clutch.AmbientTemperatureC = ambient;
            if (shaft.Clutch.TemperatureC > _dct.ClutchMaxTemperatureC + 5f) {
                if (!shaft.ThermalProtect) {
                    shaft.ThermalProtect = true;
                    RaiseFault(TransmissionFault.OverTemperature,
                        $"{shaft.Clutch.Name} at {shaft.Clutch.TemperatureC:0} °C: capacity removed");
                }
            } else if (shaft.ThermalProtect &&
                       shaft.Clutch.TemperatureC < _dct.ClutchMaxTemperatureC - 10f) {
                shaft.ThermalProtect = false;
            }

            shaft.Actuator.Command = MathF.Max(shaft.CommandCapacity, 0f);
            float capacity = shaft.Actuator.Step(dt);
            shaft.Clutch.CapacityNm = capacity;
            shaft.Clutch.EffectiveCapacityNm = shaft.ThermalProtect
                ? 0f
                : ClampCapacityForTemperature(shaft.Clutch);
        }

        // Launch clutch closed-loop slip control (only during a launch's ClutchClose phase).
        if (_launchActive && _phase == ShiftPhase.ClutchClose && _engagedShaft != 0) {
            ApplyLaunchControl(dt);
        }

        // Synchroniser capacity: only the shaft/gear currently being synchronised carries torque.
        AdvanceSynchroniser(dt);
    }

    private void ApplyLaunchControl(float dt) {
        ShaftRuntime clutchShaft = _shafts[_engagedShaft];
        float targetShaftOmega = _gearRatios[_engagedGear] * OutputBody.Omega;
        float engineOmega = EngineBody?.Omega ?? 0f;
        float slip = engineOmega - targetShaftOmega;
        float idleOmega = TransmissionMath.RpmToRadPerSec(Definition.Engine!.IdleRpm);
        float speedRamp = Math.Clamp(targetShaftOmega / MathF.Max(idleOmega * LaunchEndSpeedRpmFactor, 1f),
            0f, 1f);
        float targetSlip = TransmissionMath.RpmToRadPerSec(_dct.LaunchSlipRpm) * (1f - speedRamp);
        float feedForward = _inputThrottle * clutchShaft.MaxCapacity * 0.75f;
        if (_inputThrottle < 0.02f) {
            feedForward = clutchShaft.MaxCapacity * 0.06f;
        }
        float command = _launchPid.Update(slip - targetSlip, feedForward,
            clutchShaft.Clutch.EffectiveCapacityNm, dt);
        clutchShaft.CommandCapacity = Math.Clamp(command, 0f, clutchShaft.MaxCapacity);

        bool lockCondition = MathF.Abs(slip) < LockSlipOmega &&
                             targetShaftOmega > idleOmega * 1.05f;
        if (lockCondition) {
            clutchShaft.CommandCapacity = clutchShaft.MaxCapacity;
            _engagedGear = _shiftTarget;
            _engagedShaft = _shiftShaft;
            _phase = ShiftPhase.TorqueRestore;
            _phaseTimer = 0f;
            _targetGear = 0;
            _torqueScaleTarget = 1f;
            _scheduler.NotifyShiftCompleted(_engagedGear);
            Result.ShiftLockVerified = true;
        }
    }

    private void AdvanceSynchroniser(float dt) {
        for (int index = 1; index <= 2; index++) {
            ShaftRuntime shaft = _shafts[index];
            float command = 0f;
            if (_syncGear != 0 && _syncShaft == index) {
                float maxCapacity = MathF.Max(_dct.SynchroCapacityNm, 1f);
                command = maxCapacity * MathF.Max(DebugSynchroCapacityScale, 0f);
            }
            // Preselecting shaft must have its K clutch open: never fight the clutch.
            if (_preselectMode && _preselectShaft == index) {
                shaft.CommandCapacity = 0f;
            }
            shaft.SyncActuator.Command = command;
            float capacity = shaft.SyncActuator.Step(dt);
            if (_syncGear != 0 && _syncShaft == index) {
                _syncCapacityCurrent = capacity;
            }
        }

        foreach (KeyValuePair<int, FrictionClutch> pair in _gearSynchros) {
            int gear = pair.Key;
            bool active = _syncGear == gear;
            FrictionClutch synchro = pair.Value;
            if (!active) {
                synchro.CapacityNm = 0f;
                synchro.EffectiveCapacityNm = 0f;
                continue;
            }
            float capacity = _shafts[_syncShaft].SyncActuator.Current;
            synchro.AmbientTemperatureC = Input.AmbientTemperatureC;
            synchro.CapacityNm = capacity;
            synchro.EffectiveCapacityNm = ClampCapacityForTemperature(synchro);
        }
    }

    // ---- reporting ------------------------------------------------------------------------------

    protected override float InputShaftOmega() {
        if (_engagedShaft is 1 or 2) {
            return _shafts[_engagedShaft].Body.Omega;
        }
        if (_syncGear != 0 && _syncShaft is 1 or 2) {
            return _shafts[_syncShaft].Body.Omega;
        }
        if (_preselectShaft is 1 or 2) {
            return _shafts[_preselectShaft].Body.Omega;
        }
        return _oddShaft.Omega;
    }

    protected override float TurbineOmega() => InputShaftOmega();

    protected override void AlignInitialState(in TransmissionStepInput input) {
        if (_engagedGear != 0 && _gearRatios.TryGetValue(_engagedGear, out float ratio)) {
            float omega = ratio * OutputBody.Omega;
            ShaftRuntime active = _shafts[_engagedShaft];
            active.Body.Omega = omega;
            if (EngineBody != null) {
                EngineBody.Omega = omega;
            }
        } else {
            _oddShaft.Omega = 0f;
            _evenShaft.Omega = 0f;
        }
        _prevForwardSpeed = input.ForwardSpeedMs;
    }

    protected override void PublishResult() {
        Result.EngagedGear = _engagedGear;
        Result.TargetGear = _targetGear;
        Result.PreselectedGear = _preselectGear;
        Result.Ratio = MathF.Abs(OutputBody.Omega) > 1e-3f
            ? InputShaftOmega() / OutputBody.Omega
            : 0f;
        Result.Phase = MapPhase();
        Result.TorqueInterruptionActive =
            _phase is ShiftPhase.ClutchOpen or ShiftPhase.Disengage or ShiftPhase.Synchronize or
                ShiftPhase.Engage;
        Result.C1Locked = EngagedClutchLocked;
        Result.ShiftLockVerified = _shaftDogGear[1] != 0 || _shaftDogGear[2] != 0;
        if (Result.Fault != TransmissionFault.None) {
            Result.Phase = TransmissionPhase.Fault;
        }

        PublishClutch(_shafts[1].Clutch);
        PublishClutch(_shafts[2].Clutch);
        foreach (KeyValuePair<int, FrictionClutch> pair in _gearSynchros) {
            if (pair.Value.EffectiveCapacityNm > 0.5f) {
                PublishClutch(pair.Value);
            }
        }

        if (EngineBody != null) {
            PublishShaft(EngineBody, Engine?.NetTorqueNm ?? 0f);
        }
        PublishShaft(_oddShaft);
        PublishShaft(_evenShaft);
        PublishShaft(OutputBody);
    }

    private TransmissionPhase MapPhase() => _phase switch {
        ShiftPhase.None => _engagedGear == 0 ? TransmissionPhase.Neutral : TransmissionPhase.Steady,
        ShiftPhase.Preselect => TransmissionPhase.Preselect,
        ShiftPhase.TorqueReduction => TransmissionPhase.TorqueReduction,
        ShiftPhase.Handover => TransmissionPhase.Handover,
        ShiftPhase.ClutchOpen => TransmissionPhase.ClutchOpen,
        ShiftPhase.Disengage => TransmissionPhase.Disengage,
        ShiftPhase.Synchronize => TransmissionPhase.Synchronize,
        ShiftPhase.Engage => TransmissionPhase.Engage,
        ShiftPhase.ClutchClose => TransmissionPhase.ClutchClose,
        ShiftPhase.TorqueRestore => TransmissionPhase.TorqueRestore,
        ShiftPhase.DirectionWait => TransmissionPhase.DirectionChange,
        _ => TransmissionPhase.Steady,
    };

    protected override float ComputeDriveTorqueCapacity() {
        return SumPathCapacity(forward: true);
    }

    protected override float ComputeRegenTorqueCapacity() {
        return SumPathCapacity(forward: false);
    }

    private float SumPathCapacity(bool forward) {
        float capacity = 0f;
        for (int index = 1; index <= 2; index++) {
            int gear = _shaftDogGear[index];
            if (gear == 0) {
                continue;
            }
            float clutchCapacity = _shafts[index].Clutch.EffectiveCapacityNm;
            if (clutchCapacity < 1f) {
                continue;
            }
            float ratio = MathF.Abs(_gearRatios[gear]);
            float efficiency = forward ? Definition.Efficiency : Definition.ReverseEfficiency;
            capacity += clutchCapacity * ratio * Math.Clamp(efficiency, 0.3f, 1f);
        }
        return capacity;
    }

    protected override bool ComputePathConnected() => ComputeDriveTorqueCapacity() >= 1f;

    // ---- dog / shaft helpers --------------------------------------------------------------------

    private void EngageDog(int gear) {
        int shaft = _gearShaft[gear];
        if (_shaftDogGear[shaft] == gear) {
            return;
        }
        if (_shaftDogGear[shaft] != 0) {
            DisengageDog(shaft);
        }
        GearConstraint dog = _gearDogs[gear];
        if (!System.Constraints.Contains(dog)) {
            System.Constraints.Add(dog);
        }
        _shaftDogGear[shaft] = gear;
    }

    private void DisengageDog(int shaft) {
        int gear = _shaftDogGear[shaft];
        if (gear == 0) {
            return;
        }
        if (_gearDogs.TryGetValue(gear, out GearConstraint? dog)) {
            System.Constraints.Remove(dog);
        }
        _shaftDogGear[shaft] = 0;
    }

    private void DisengageAllDogs() {
        foreach (GearConstraint dog in _gearDogs.Values) {
            while (System.Constraints.Remove(dog)) {
                // A dog can only be present once under normal operation; remove defensively anyway.
            }
        }
        _shaftDogGear[1] = 0;
        _shaftDogGear[2] = 0;
    }

    private int CountEngagedDogs(int shaft) {
        int count = 0;
        foreach (KeyValuePair<int, GearConstraint> pair in _gearDogs) {
            if (_gearShaft[pair.Key] == shaft && System.Constraints.Contains(pair.Value)) {
                count++;
            }
        }
        return count;
    }

    private void OpenAllPath() {
        _shafts[1].CommandCapacity = 0f;
        _shafts[2].CommandCapacity = 0f;
    }
}
