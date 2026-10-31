using System;
using System.Collections.Generic;
using BusDriver.Core.Vehicle.Powertrain;

namespace BusDriver.Core.Vehicle.Transmission;

/// <summary>
/// Physical planetary automatic transmission: torque converter + lock-up clutch, a data-driven
/// planetary topology (two gearsets for the CR-CR 4AT prototype) with bounded-capacity clutches and
/// brakes, and a shift coordinator that overlaps capacities and verifies lock-up from measured slip.
/// The gear ratios are derived from the topology (PlanetaryKinematics), never read from a table.
/// </summary>
public sealed class PlanetaryAtModel : TransmissionModelBase {
    private enum ShiftPhase {
        None = 0,
        Fill,
        TorqueTransfer,
        InertiaPhase,
        LockVerify,
    }

    private sealed class ElementRuntime {
        public PlanetaryElementDefinition Definition = null!;
        public FrictionClutch Clutch = null!;
        public ClutchActuator Actuator = new();
        public float CommandCapacity;
        public float FillTimer;
        public float MaxCapacity;
    }

    private readonly PlanetaryDefinition _planetary;
    private readonly Dictionary<string, RotationalBody> _bodies = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ElementRuntime> _elements = new(StringComparer.Ordinal);
    private readonly List<ElementRuntime> _elementList = new();
    private readonly Dictionary<int, List<string>> _gearElements = new();
    private readonly Dictionary<int, float> _gearRatios = new();
    private readonly ShiftScheduler _scheduler = new();

    private RotationalBody _turbine = null!;
    private RotationalBody _engineBody = null!;
    private CoreTorqueConverter _converter = null!;
    private FrictionClutch _tcc = null!;

    private TransmissionDirection _engagedDirection = TransmissionDirection.Neutral;
    private int _engagedGear;
    private int _targetGear;
    private ShiftPhase _shiftPhase = ShiftPhase.None;
    private readonly List<string> _oncoming = new();
    private readonly List<string> _offgoing = new();
    private float _phaseTimer;
    private float _shiftElapsed;
    private bool _shiftDownshift;
    private float _torqueScaleTarget = 1f;
    private float _torqueScale = 1f;
    private float _converterHeatJ;
    private bool _flareReported;
    private bool _tieUpReported;
    private float _lastTurbineOmega;
    private float _turbineRiseRate;

    /// <summary>Derived input/output speed ratio for each range (from the topology, not a table).</summary>
    public IReadOnlyDictionary<int, float> DerivedGearRatios => _gearRatios;

    /// <summary>Element ids engaged in each range.</summary>
    public IReadOnlyDictionary<int, List<string>> GearElementSets => _gearElements;

    /// <summary>Bench-only: disables automatic scheduling so a forced gear stays engaged.</summary>
    public bool DebugDisableSchedule;
    public void DebugForceGear(int gear) {
        if (!_gearElements.TryGetValue(gear, out List<string>? ids)) {
            throw new TransmissionConfigurationException($"unknown gear {gear}");
        }
        _engagedGear = gear;
        _targetGear = 0;
        _shiftPhase = ShiftPhase.None;
        _engagedDirection = gear < 0 ? TransmissionDirection.Reverse : TransmissionDirection.Drive;
        foreach (ElementRuntime element in _elementList) {
            bool engaged = ids.Contains(element.Definition.Id);
            element.CommandCapacity = engaged ? element.MaxCapacity : 0f;
            element.FillTimer = engaged ? element.Definition.FillSeconds : 0f;
            element.Actuator.Reset(engaged ? element.MaxCapacity : 0f);
        }
        _scheduler.Reset(gear);
    }

    public float TurbineOmegaRadPerSec => _turbine.Omega;

    public float EngineOmegaRadPerSec => _engineBody.Omega;

    public bool ConverterLockedNow => _converter.LockupFraction > 0.95f && _tcc.Locked;

    public float ConverterLockupFraction => _converter.LockupFraction;

    public float TccSlipOmega => _tcc.SlipRadPerSec;


    /// <summary>Development fault injection: scales the oncoming element capacity (1 = normal).</summary>
    public float DebugOncomingScale = 1f;

    /// <summary>Development fault injection: keep the offgoing elements engaged to force a tie-up.</summary>
    public bool DebugHoldOffgoing;

    /// <summary>Development fault injection: scales the offgoing element capacity (1 = normal).</summary>
    public float DebugOffgoingScale = 1f;

    /// <summary>Output-shaft speed below which a direction change is allowed, rad/s.</summary>
    public float DirectionChangeMaxOutputOmega = 3.2f;

    /// <summary>Slip below which a friction element is considered locked, rad/s.</summary>
    public float LockSlipOmega = TransmissionMath.RpmToRadPerSec(28f);

    private const float DirectionChangeWaitTimeout = 6f;

    public PlanetaryAtModel(TransmissionDefinition definition) : base(definition) {
        _planetary = definition.Planetary
                     ?? throw new TransmissionConfigurationException($"{definition.Id}: missing planetary block");
        if (definition.Engine == null) {
            throw new TransmissionConfigurationException($"{definition.Id}: planetary_at requires an engine block");
        }
        Kind = TransmissionKind.PlanetaryAt;
        Initialize();
        _scheduler.Definition = Definition.Schedule;
        _scheduler.Reset();
    }

    // ---- construction ---------------------------------------------------------------------------

    protected override void Build() {
        // 1) merge permanently connected planetary nodes into rigid bodies.
        var parent = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (PlanetaryGearsetDefinition gearset in _planetary.Gearsets) {
            AddNode(parent, gearset.SunNode);
            AddNode(parent, gearset.RingNode);
            AddNode(parent, gearset.CarrierNode);
        }
        AddNode(parent, _planetary.InputNode);
        AddNode(parent, _planetary.OutputNode);
        foreach (PlanetaryConnection connection in _planetary.FixedConnections) {
            if (parent.ContainsKey(connection.NodeA) && parent.ContainsKey(connection.NodeB)) {
                Union(parent, connection.NodeA, connection.NodeB);
            }
        }

        var bodyByRoot = new Dictionary<string, RotationalBody>(StringComparer.Ordinal);
        RotationalBody BodyFor(string node) {
            string root = Find(parent, node);
            if (!bodyByRoot.TryGetValue(root, out RotationalBody? body)) {
                float inertia = root == Find(parent, _planetary.InputNode)
                    ? MathF.Max(Definition.InputInertiaKgM2, 0.05f)
                    : 0.15f;
                body = System.AddBody(root, inertia);
                bodyByRoot[root] = body;
            }
            return body;
        }

        foreach (PlanetaryGearsetDefinition gearset in _planetary.Gearsets) {
            System.AddPlanetary(BodyFor(gearset.SunNode), BodyFor(gearset.RingNode),
                BodyFor(gearset.CarrierNode), gearset.SunTeeth, gearset.RingTeeth, gearset.Id);
        }

        _turbine = BodyFor(_planetary.InputNode);
        RotationalBody output = BodyFor(_planetary.OutputNode);
        if (ReferenceEquals(output, _turbine)) {
            throw new TransmissionConfigurationException(
                $"{Definition.Id}: input and output nodes are rigidly connected (ratio 1 only)");
        }
        OutputBody = output;

        _engineBody = System.AddBody("engine", MathF.Max(Definition.Engine!.InertiaKgM2, 0.1f));
        EngineBody = _engineBody;
        Engine = new CoreEngine(Definition.Engine, _engineBody, true);
        _converter = new CoreTorqueConverter(_planetary.Converter);
        _tcc = System.AddClutch(_engineBody, _turbine, 1f, "TCC");
        ConfigureClutchThermal(_tcc, _planetary.Converter.OilThermalMassJPerK,
            _planetary.Converter.OilCoolingWPerK * 2f, _planetary.Converter.MaxOilTemperatureC);

        foreach (PlanetaryElementDefinition element in _planetary.Elements) {
            RotationalBody a = BodyFor(element.NodeA);
            RotationalBody? b = element.Type == PlanetaryElementType.Clutch ? BodyFor(element.NodeB) : null;
            var clutch = System.AddClutch(a, b, 1f, element.Id);
            clutch.OneWaySign = element.OneWaySign;
            ConfigureClutchThermal(clutch, element.ThermalMassJPerK, element.CoolingWPerK,
                element.MaxTemperatureC);
            var runtime = new ElementRuntime {
                Definition = element,
                Clutch = clutch,
                MaxCapacity = element.CapacityNm,
            };
            runtime.Actuator.Reset(0f);
            runtime.Actuator.RatePerSecond = element.CapacityNm / MathF.Max(element.RampSeconds, 0.01f);
            runtime.Actuator.FirstOrderTauSeconds = 0.02f;
            _elements[element.Id] = runtime;
            _elementList.Add(runtime);
        }

        _gearElements.Clear();
        _gearRatios.Clear();
        foreach (PlanetaryGearDefinition gear in _planetary.Gears) {
            PlanetaryKinematics.Result result = PlanetaryKinematics.Compute(_planetary, gear.Elements);
            if (!result.Success) {
                throw new TransmissionConfigurationException(
                    $"{Definition.Id}: gear {gear.Index} kinematics invalid: {result.Error}");
            }
            _gearElements[gear.Index] = new List<string>(gear.Elements);
            _gearRatios[gear.Index] = result.Ratio;
        }
        if (_planetary.Reverse == null) {
            throw new TransmissionConfigurationException($"{Definition.Id}: reverse range is missing");
        }
        PlanetaryKinematics.Result reverse = PlanetaryKinematics.Compute(_planetary, _planetary.Reverse.Elements);
        if (!reverse.Success) {
            throw new TransmissionConfigurationException($"{Definition.Id}: reverse kinematics invalid: {reverse.Error}");
        }
        _gearElements[-1] = new List<string>(_planetary.Reverse.Elements);
        _gearRatios[-1] = reverse.Ratio;
    }

    protected override void ResetModel() {
        _engagedDirection = TransmissionDirection.Neutral;
        _engagedGear = 0;
        _targetGear = 0;
        _shiftPhase = ShiftPhase.None;
        _oncoming.Clear();
        _offgoing.Clear();
        _phaseTimer = _shiftElapsed = 0f;
        _torqueScale = _torqueScaleTarget = 1f;
        _converterHeatJ = 0f;
        _flareReported = _tieUpReported = false;
        _lastForwardSpeed = 0f;
        foreach (ElementRuntime element in _elementList) {
            element.CommandCapacity = 0f;
            element.FillTimer = 0f;
            element.Actuator.Reset(0f);
        }
        Engine?.Reset(true);
        _converter.Reset();
        _scheduler.Reset(0);
    }

    // ---- per-outer-step control -----------------------------------------------------------------

    protected override void BeginOuterStep(in TransmissionStepInput input) {
        inputThrottle = input.Throttle;
        float outputOmega = OutputBody.Omega;
        float forwardSpeed = input.ForwardSpeedMs;
        float outerDt = MathF.Max(input.Dt, 1e-4f);
        _turbineRiseRate = (_turbine.Omega - _lastTurbineOmega) / outerDt;
        _lastTurbineOmega = _turbine.Omega;

        // Direction change: the mechanical direction reversal requires a (near) stop; while the
        // output is still turning the path is opened and no torque is delivered.
        if (input.Direction != _engagedDirection) {
            bool reversal = _engagedDirection is TransmissionDirection.Drive or TransmissionDirection.Reverse
                            && input.Direction is TransmissionDirection.Drive or TransmissionDirection.Reverse;
            OpenAllElements();
            _shiftPhase = ShiftPhase.None;
            _targetGear = 0;
            _engagedGear = 0;
            if (!reversal || MathF.Abs(outputOmega) <= DirectionChangeMaxOutputOmega) {
                _engagedDirection = input.Direction;
                _scheduler.Reset(0);
                if (_engagedDirection == TransmissionDirection.Drive) {
                    BeginShift(1);
                } else if (_engagedDirection == TransmissionDirection.Reverse) {
                    BeginShift(-1);
                }
            } else {
                Result.Phase = TransmissionPhase.DirectionChange;
            }
            return;
        }

        if (_engagedDirection == TransmissionDirection.Neutral) {
            OpenAllElements();
            return;
        }

        if (_shiftPhase != ShiftPhase.None) {
            UpdateShift(input.Dt, input);
            return;
        }

        if (_engagedGear <= 0) {
            if (input.Throttle > 0.02f && MathF.Abs(forwardSpeed) < 3f) {
                BeginShift(_engagedDirection == TransmissionDirection.Reverse ? -1 : 1);
            }
            return;
        }

        // Schedule on the higher of turbine/engine speed: a locked (or nearly locked) converter lets
        // the engine reach the upshift point before the turbine does, and using only the turbine
        // would keep the engine pinned at the governor instead of shifting.
        float shiftRpm = MathF.Max(TransmissionMath.RadPerSecToRpm(_engineBody.Omega),
            TransmissionMath.RadPerSecToRpm(_turbine.Omega));
        if (DebugDisableSchedule) {
            return;
        }
        _scheduler.Update(input, shiftRpm, forwardSpeed,
            EstimateAcceleration(forwardSpeed, input.Dt), _engagedGear, MaxForwardGear(), true);
        int wanted = _scheduler.TargetGear;
        if (wanted == 0 || wanted == _engagedGear) {
            return;
        }
        if (!_gearRatios.ContainsKey(wanted)) {
            _scheduler.NotifyRequestRejected(_engagedGear);
            return;
        }
        // Over-speed guard: reject a downshift that would spin the input beyond the engine limit.
        float targetOmega = _gearRatios[wanted] * outputOmega;
        float maxOmega = TransmissionMath.RpmToRadPerSec(Definition.Engine!.MaxRpm * 1.08f);
        if (MathF.Abs(targetOmega) > maxOmega && MathF.Abs(targetOmega) > MathF.Abs(_turbine.Omega)) {
            _scheduler.NotifyRequestRejected(_engagedGear);
            return;
        }
        BeginShift(wanted);
    }

    private float _lastForwardSpeed;

    private float EstimateAcceleration(float forwardSpeed, float dt) {
        float accel = dt > 1e-5f ? (forwardSpeed - _lastForwardSpeed) / dt : 0f;
        _lastForwardSpeed = forwardSpeed;
        return Math.Clamp(accel, -4f, 4f);
    }

    private int MaxForwardGear() {
        int max = 0;
        foreach (int index in _gearRatios.Keys) {
            if (index > max) {
                max = index;
            }
        }
        return max;
    }

    private void BeginShift(int target) {
        if (target == _engagedGear || !_gearElements.ContainsKey(target)) {
            return;
        }
        _targetGear = target;
        _phaseTimer = 0f;
        _shiftElapsed = 0f;
        _flareReported = _tieUpReported = false;
        _oncoming.Clear();
        _offgoing.Clear();
        List<string> targetElements = _gearElements[target];
        List<string> current = _engagedGear != 0 && _gearElements.TryGetValue(_engagedGear, out List<string>? set)
            ? set
            : new List<string>();
        foreach (string id in targetElements) {
            if (!current.Contains(id)) {
                _oncoming.Add(id);
            }
        }
        foreach (string id in current) {
            if (!targetElements.Contains(id)) {
                _offgoing.Add(id);
            }
        }
        _shiftDownshift = IsDownshift(target, _engagedGear);
        _shiftPhase = ShiftPhase.Fill;
        _torqueScaleTarget = _shiftDownshift ? 1f : Math.Clamp(0.55f + inputThrottle * 0.3f, 0.55f, 1f);

        foreach (string id in _oncoming) {
            ElementRuntime element = _elements[id];
            element.CommandCapacity = 0f;
            element.FillTimer = 0f;
        }
        if (_shiftDownshift) {
            foreach (string id in _offgoing) {
                _elements[id].CommandCapacity = 0f;
            }
        }
        Result.Phase = TransmissionPhase.Fill;
    }

    private float inputThrottle;

    private bool IsDownshift(int target, int current) {
        float targetRatio = MathF.Abs(_gearRatios.TryGetValue(target, out float tr) ? tr : 0f);
        float currentRatio = MathF.Abs(_gearRatios.TryGetValue(current, out float cr) ? cr : 0f);
        return targetRatio > currentRatio;
    }

    private void UpdateShift(float dt, in TransmissionStepInput input) {
        _phaseTimer += dt;
        _shiftElapsed += dt;
        Result.Phase = _shiftPhase switch {
            ShiftPhase.Fill => TransmissionPhase.Fill,
            ShiftPhase.TorqueTransfer => TransmissionPhase.TorqueTransfer,
            ShiftPhase.InertiaPhase => TransmissionPhase.InertiaPhase,
            ShiftPhase.LockVerify => TransmissionPhase.LockVerify,
            _ => TransmissionPhase.Steady,
        };

        switch (_shiftPhase) {
            case ShiftPhase.Fill: {
                bool filled = true;
                foreach (string id in _oncoming) {
                    ElementRuntime element = _elements[id];
                    if (element.CommandCapacity <= 0f) {
                        element.FillTimer += dt;
                        if (element.FillTimer >= element.Definition.FillSeconds) {
                            element.CommandCapacity = element.MaxCapacity;
                        } else {
                            filled = false;
                        }
                    }
                }
                if (filled) {
                    _shiftPhase = ShiftPhase.TorqueTransfer;
                    _phaseTimer = 0f;
                }
                break;
            }
            case ShiftPhase.TorqueTransfer: {
                float oncomingFraction = MinimumCapacityFraction(_oncoming);
                if (!_shiftDownshift) {
                    // Controlled torque transfer: keep the offgoing element slipping (just below the
                    // torque it carried) while the oncoming element takes over. Releasing it to zero
                    // immediately, or leaving it fully locked while the oncoming element locks,
                    // would produce a rigid tie-up.
                    foreach (string id in _oncoming) {
                        _elements[id].CommandCapacity = _elements[id].MaxCapacity;
                    }
                    float hold = oncomingFraction > 0.80f ? 0f : 0.15f;
                    foreach (string id in _offgoing) {
                        _elements[id].CommandCapacity = _elements[id].MaxCapacity * hold;
                    }
                } else {
                    foreach (string id in _oncoming) {
                        _elements[id].CommandCapacity = _elements[id].MaxCapacity;
                    }
                    foreach (string id in _offgoing) {
                        _elements[id].CommandCapacity = 0f;
                    }
                }
                float offgoingFraction = MaximumCapacityFraction(_offgoing);
                float targetOmega = _gearRatios[_targetGear] * OutputBody.Omega;
                DetectShiftFaults(_turbine.Omega - targetOmega);
                if (_phaseTimer > 0.40f && oncomingFraction < 0.50f && !_shiftDownshift) {
                    RaiseFault(TransmissionFault.Flare,
                        "oncoming element did not reach capacity during the hand-over (flare)");
                }
                if (oncomingFraction > 0.55f && offgoingFraction < 0.35f) {
                    _shiftPhase = ShiftPhase.InertiaPhase;
                    _phaseTimer = 0f;
                }
                break;
            }
            case ShiftPhase.InertiaPhase: {
                foreach (string id in _oncoming) {
                    _elements[id].CommandCapacity = _elements[id].MaxCapacity;
                }
                foreach (string id in _offgoing) {
                    _elements[id].CommandCapacity = 0f;
                }
                float targetOmega = _gearRatios[_targetGear] * OutputBody.Omega;
                float error = _turbine.Omega - targetOmega;
                DetectShiftFaults(error);
                if (AllLocked(_gearElements[_targetGear])
                    && MathF.Abs(error) < LockSlipOmega * 2f) {
                    _shiftPhase = ShiftPhase.LockVerify;
                    _phaseTimer = 0f;
                }
                break;
            }
            case ShiftPhase.LockVerify: {
                if (AllLocked(_gearElements[_targetGear])) {
                    CompleteShift();
                } else if (_phaseTimer > 0.30f) {
                    RaiseFault(TransmissionFault.LockTimeout,
                        $"target gear {_targetGear} elements did not lock within 0.30 s");
                    AbortShift();
                }
                break;
            }
        }

        if (_shiftPhase != ShiftPhase.None && _shiftPhase != ShiftPhase.LockVerify
            && _shiftElapsed > MathF.Max(Definition.Schedule.PostShiftBanSeconds + 1.5f,
                Definition.Schedule.PostShiftBanSeconds + 3f)) {
            RaiseFault(TransmissionFault.LockTimeout, "shift exceeded the phase timeout");
            AbortShift();
        }
    }

    private void DetectShiftFaults(float error) {
        float targetOmega = _gearRatios[_targetGear] * OutputBody.Omega;
        float limit = TransmissionMath.RpmToRadPerSec(250f);

        // Tie-up: both the offgoing and the oncoming elements hold at the same time while the
        // topology demands different speeds. Checked before flare because a genuine tie-up also
        // distorts the input speed.
        bool bothLocked = _offgoing.Count > 0 && AllLocked(_oncoming) && AllLocked(_offgoing);
        if (!_tieUpReported && bothLocked) {
            _tieUpReported = true;
            RaiseFault(TransmissionFault.TieUp, "oncoming and offgoing elements locked simultaneously");
            return;
        }
        if (!_flareReported && !_shiftDownshift && _turbine.Omega > targetOmega + limit
            && _turbineRiseRate > 3f
            && MinimumCapacityFraction(_oncoming) > 0.3f && _phaseTimer > 0.10f) {
            _flareReported = true;
            RaiseFault(TransmissionFault.Flare,
                $"input speed {TransmissionMath.RadPerSecToRpm(_turbine.Omega):0} rpm above target " +
                $"{TransmissionMath.RadPerSecToRpm(targetOmega):0} rpm during upshift");
            return;
        }
        if (!_tieUpReported && MathF.Abs(error) > limit && _phaseTimer > 0.25f
            && MaximumCapacityFraction(_offgoing) > 0.3f) {
            _tieUpReported = true;
            RaiseFault(TransmissionFault.TieUp, "both elements carried capacity while the input speed diverged");
            return;
        }
        if (!_tieUpReported && _phaseTimer > 0.25f && MaximumCapacityFraction(_offgoing) > 0.3f) {
            float totalElementTorque = 0f;
            foreach (ElementRuntime element in _elementList) {
                totalElementTorque += MathF.Abs(element.Clutch.TorqueNm);
            }
            float engineTorque = MathF.Abs(Engine?.NetTorqueNm ?? 0f) + 300f;
            if (totalElementTorque > engineTorque * 8f) {
                _tieUpReported = true;
                RaiseFault(TransmissionFault.TieUp, "conflicting element torque above the engine torque budget");
            }
        }
    }

    private void CompleteShift() {
        _engagedGear = _targetGear;
        _targetGear = 0;
        _shiftPhase = ShiftPhase.None;
        _phaseTimer = 0f;
        _torqueScaleTarget = 1f;
        foreach (ElementRuntime element in _elementList) {
            element.CommandCapacity = _gearElements[_engagedGear].Contains(element.Definition.Id)
                ? element.MaxCapacity
                : 0f;
        }
        _scheduler.NotifyShiftCompleted(_engagedGear);
        Result.ShiftLockVerified = true;
    }

    private void AbortShift() {
        _targetGear = 0;
        _shiftPhase = ShiftPhase.None;
        _torqueScaleTarget = 1f;
        foreach (ElementRuntime element in _elementList) {
            element.CommandCapacity = _gearElements.TryGetValue(_engagedGear, out List<string>? set)
                                       && set.Contains(element.Definition.Id)
                ? element.MaxCapacity
                : 0f;
        }
        _scheduler.NotifyRequestRejected(_engagedGear);
    }

    private bool AllLocked(List<string> ids) {
        foreach (string id in ids) {
            if (MathF.Abs(_elements[id].Clutch.SlipRadPerSec) > LockSlipOmega) {
                return false;
            }
        }
        return true;
    }

    private float MinimumCapacityFraction(List<string> ids) {
        if (ids.Count == 0) {
            return 1f;
        }
        float minimum = 1f;
        foreach (string id in ids) {
            ElementRuntime element = _elements[id];
            minimum = MathF.Min(minimum, element.Clutch.EffectiveCapacityNm / MathF.Max(element.MaxCapacity, 1f));
        }
        return minimum;
    }

    private float MaximumCapacityFraction(List<string> ids) {
        if (ids.Count == 0) {
            return 0f;
        }
        float maximum = 0f;
        foreach (string id in ids) {
            ElementRuntime element = _elements[id];
            maximum = MathF.Max(maximum, element.Clutch.EffectiveCapacityNm / MathF.Max(element.MaxCapacity, 1f));
        }
        return maximum;
    }

    private void OpenAllElements() {
        foreach (ElementRuntime element in _elementList) {
            element.CommandCapacity = 0f;
        }
    }

    // ---- substep physics ------------------------------------------------------------------------

    protected override void PrepareSubstep(float dt) {
        Engine!.TorqueScale = _torqueScale;
        Engine.Step(dt, Input.Throttle, Input.ExhaustBrakeRequested, true,
            Input.EngineStartRequest, Input.EngineStopRequest);
        _torqueScale = TransmissionMath.MoveTowards(_torqueScale, _torqueScaleTarget,
            dt / MathF.Max(0.10f, 0.10f));

        bool lockupAllowed = _shiftPhase == ShiftPhase.None && _engagedGear != 0
                             && _engagedDirection == TransmissionDirection.Drive;
        _converter.Step(dt, _engineBody.Omega, _turbine.Omega, Input.Throttle,
            Input.ForwardSpeedMs, lockupAllowed);
        _engineBody.ExternalTorque -= _converter.PumpTorqueNm;
        _turbine.ExternalTorque += _converter.TurbineTorqueNm;
        _tcc.CapacityNm = _converter.TccCapacityNm;
        _tcc.EffectiveCapacityNm = _tcc.CapacityNm;

        // Mechanical losses are applied as a real drag torque on the turbine shaft: bearing/seal
        // parasitic plus the gear train mesh loss referred to the input.
        float ratioAbs = MathF.Abs(OutputBody.Omega) > 1e-3f
            ? MathF.Abs(_turbine.Omega / OutputBody.Omega)
            : 1f;
        float transmitted = MathF.Abs(Result.OutputTorqueNm) > 1f
            ? MathF.Abs(Result.OutputTorqueNm) / MathF.Max(ratioAbs, 0.1f)
            : MathF.Abs(Engine.NetTorqueNm);
        float loss = Definition.ParasiticTorqueNm + (1f - Definition.Efficiency) * transmitted;
        ApplyDragTorque(_turbine, loss, dt);

        float ambient = Input.AmbientTemperatureC;
        if (DebugHoldOffgoing && _shiftPhase != ShiftPhase.None) {
            foreach (string id in _offgoing) {
                _elements[id].CommandCapacity = _elements[id].MaxCapacity;
            }
        }
        foreach (ElementRuntime element in _elementList) {
            element.Clutch.AmbientTemperatureC = ambient;
            bool fillComplete = element.FillTimer >= element.Definition.FillSeconds;
            float command = element.CommandCapacity;
            if (!fillComplete && element.CommandCapacity > 0f) {
                command = 0f;
            }
            element.Actuator.Command = command;
            float capacity = element.Actuator.Step(dt);
            element.Clutch.CapacityNm = capacity;
            element.Clutch.EffectiveCapacityNm = ClampCapacityForTemperature(element.Clutch);
        }
        // Debug injection scales only the shift-in-progress elements so a bench run can force
        // an early (flare) or late (tie-up) hand-over and prove the detection path.
        if (_shiftPhase != ShiftPhase.None) {
            foreach (string id in _oncoming) {
                ElementRuntime element = _elements[id];
                element.Clutch.CapacityNm *= MathF.Max(DebugOncomingScale, 0f);
                element.Clutch.EffectiveCapacityNm = element.Clutch.CapacityNm;
            }
            foreach (string id in _offgoing) {
                ElementRuntime element = _elements[id];
                element.Clutch.CapacityNm *= MathF.Max(DebugOffgoingScale, 0f);
                element.Clutch.EffectiveCapacityNm = element.Clutch.CapacityNm;
            }
        }
    }

    protected override void AfterSubstep(float dt) {
        if (_engineBody.Omega < 0f) {
            _engineBody.Omega = 0f;
        }
        _converterHeatJ += _converter.HeatJ;
    }

    protected override float ExtraHeatJ() {
        float heat = _converterHeatJ;
        _converterHeatJ = 0f;
        return heat;
    }

    // ---- reporting ------------------------------------------------------------------------------

    protected override float InputShaftOmega() => _turbine.Omega;

    protected override float TurbineOmega() => _turbine.Omega;

    protected override void PublishResult() {
        Result.EngagedGear = _engagedGear;
        Result.TargetGear = _targetGear;
        Result.Ratio = MathF.Abs(OutputBody.Omega) > 1e-3f ? _turbine.Omega / OutputBody.Omega : 0f;
        Result.ConverterTorqueRatio = _converter.TorqueRatio;
        Result.ConverterSlipRatio = _converter.SlipRatio;
        Result.ConverterLocked = _converter.LockupFraction > 0.95f && _tcc.Locked;
        Result.C1Locked = _tcc.Locked;
        Result.TorqueInterruptionActive = ComputeDriveTorqueCapacity() < 1f;
        if (_shiftPhase == ShiftPhase.None && Result.Phase == TransmissionPhase.Steady) {
            Result.Phase = _engagedGear == 0 ? TransmissionPhase.Neutral : TransmissionPhase.Steady;
        }
        foreach (ElementRuntime element in _elementList) {
            PublishClutch(element.Clutch);
        }
        PublishShaft(_engineBody, Engine?.NetTorqueNm ?? 0f);
        PublishShaft(_turbine);
        PublishShaft(OutputBody);
    }

    protected override float ComputeDriveTorqueCapacity() {
        return BestPathCapacity(_engagedGear, _targetGear);
    }

    private float BestPathCapacity(int gearA, int gearB) {
        float best = 0f;
        best = MathF.Max(best, PathCapacity(gearA));
        if (gearB != 0 && gearB != gearA) {
            best = MathF.Max(best, PathCapacity(gearB));
        }
        return best;
    }

    private float PathCapacity(int gear) {
        if (gear == 0 || !_gearElements.TryGetValue(gear, out List<string>? ids)) {
            return 0f;
        }
        float minimum = float.PositiveInfinity;
        foreach (string id in ids) {
            float capacity = _elements[id].Clutch.EffectiveCapacityNm;
            if (capacity < 1f) {
                return 0f;
            }
            minimum = MathF.Min(minimum, capacity);
        }
        float ratio = MathF.Abs(_gearRatios[gear]);
        return MathF.Max(0f, minimum * ratio * Definition.Efficiency);
    }

    protected override float ComputeRegenTorqueCapacity() {
        return ComputeDriveTorqueCapacity() * Definition.ReverseEfficiency;
    }

    protected override bool ComputePathConnected() => ComputeDriveTorqueCapacity() >= 1f;

    // ---- union-find helpers ---------------------------------------------------------------------

    private static void AddNode(Dictionary<string, string> parent, string node) {
        if (!string.IsNullOrWhiteSpace(node) && !parent.ContainsKey(node)) {
            parent[node] = node;
        }
    }

    private static string Find(Dictionary<string, string> parent, string node) {
        string root = node;
        while (parent[root] != root) {
            root = parent[root];
        }
        while (parent[node] != root) {
            string next = parent[node];
            parent[node] = root;
            node = next;
        }
        return root;
    }

    private static void Union(Dictionary<string, string> parent, string a, string b) {
        string ra = Find(parent, a);
        string rb = Find(parent, b);
        if (ra != rb) {
            parent[rb] = ra;
        }
    }
}
