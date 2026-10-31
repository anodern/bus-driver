using System;
using BusDriver.Core.Vehicle.Powertrain;

namespace BusDriver.Core.Vehicle.Transmission;

/// <summary>
/// Mechanical belt/chain CVT as a lumped-parameter equivalent (plan §5.4):
///
/// <code>
/// engine ─ C1 launch clutch (bounded capacity, slip PID) ─ primary (J_primary)
///        ─ variator (continuous r = ω_primary / ω_secondary, RatioMin..RatioMax)
///        ─ secondary (J_secondary)
///        ─ direction mechanism (D / R friction clutches, near-zero-speed gate)
///        ─ output shaft
/// </code>
///
/// The variator is a bounded-capacity ratio constraint: while the transmitted torque is inside
/// <see cref="CvtDefinition.ClampCapacity"/> the belt locks and enforces <c>ω_primary = r·ω_secondary</c>;
/// above capacity it slips and the friction work becomes belt/oil heat. The ratio is changed by
/// re-aiming the constraint (row coefficient + <see cref="RotationalConstraint.Value"/>) at the profile's
/// rate limit, never by writing shaft speeds: the resulting shaft work is attributed to the variator
/// port so the inherited energy ledger stays closed.
///
/// <para>Controller: target engine speed from the profile's economy map plus pedal boost, clamped to
/// TargetRpmMin/Max → target ratio = ω_engine_target / ω_secondary (clamped, held at standstill where the
/// launch clutch decouples the engine) → rate-limited approach. There is no discrete shift sequence, so
/// normal operation never interrupts torque like an AMT.</para>
///
/// <para>Losses: engine-driven oil pump drag, driveline efficiency loss, belt slip heat, and a lumped
/// oil thermal model (heating from slip/pump work, cooling to ambient) that derates the variator and
/// clutch capacities above <see cref="CvtDefinition.MaxOilTemperatureC"/>.</para>
/// </summary>
public sealed class CvtModel : TransmissionModelBase {
    /// <summary>Slip below which the launch clutch is ramped to full capacity and considered locked, rad/s.</summary>
    private const float LockSlipOmega = 2.1f; // ≈20 rpm

    /// <summary>Output speed below which the launch clutch slip PID is active, rad/s (~1 m/s at fd 5.2).</summary>
    private const float LaunchSpeedThresholdOmega = 6f;

    /// <summary>Output speed above which the launch phase may lock once the slip has converged, rad/s.</summary>
    private const float LaunchLockMinOutputOmega = 4f;

    private readonly CvtDefinition _cvt;
    private readonly ClutchActuator _launchActuator = new();
    private readonly ClutchActuator _forwardActuator = new();
    private readonly ClutchActuator _reverseActuator = new();
    private readonly SlipPidController _launchPid = new();

    private RotationalBody _primary = null!;
    private RotationalBody _secondary = null!;
    private RotationalBody _engineBody = null!;
    private FrictionClutch _launch = null!;
    private FrictionClutch _variator = null!;
    private FrictionClutch _forward = null!;
    private FrictionClutch _reverse = null!;

    /// <summary>Current variator ratio primary/secondary.</summary>
    private float _ratio;
    private float _ratioTarget;
    private float _variatorValueBefore;
    private float _launchValueBefore;

    private bool _launchLocked;
    private bool _launchPhase;
    private TransmissionDirection _engagedDirection = TransmissionDirection.Neutral;
    private bool _directionChanging;

    private float _oilTemperatureC = 25f;
    private float _oilDerate = 1f;
    private float _oilHeatStepJ;
    private double _variatorInLifetime;
    private double _variatorDissipationLifetime;

    /// <summary>Maximum output-shaft speed (rad/s) at which a D↔R change is allowed (near standstill).</summary>
    public float DirectionChangeMaxOutputOmega = 3.2f;

    /// <summary>Test/debug hook: force the variator target ratio (clamped to the valid range).</summary>
    public float? DebugRatioTargetOverride { get; set; }

    /// <summary>Test/debug hook: set the lumped oil temperature directly (°C).</summary>
    public float DebugOilTemperatureC {
        get => _oilTemperatureC;
        set => _oilTemperatureC = Math.Clamp(value, -40f, 250f);
    }

    public CvtModel(TransmissionDefinition definition) : base(definition) {
        _cvt = definition.Cvt
               ?? throw new TransmissionConfigurationException($"{definition.Id}: missing cvt block");
        if (definition.Engine == null) {
            throw new TransmissionConfigurationException($"{definition.Id}: cvt requires an engine block");
        }
        Kind = TransmissionKind.Cvt;
        Initialize();
        ResetModel();
    }

    // ---- public diagnostics / telemetry ---------------------------------------------------------

    /// <summary>Current variator ratio (primary/secondary), in [RatioMin, RatioMax].</summary>
    public float CvtRatio => _ratio;

    /// <summary>Controller target variator ratio for this step.</summary>
    public float TargetCvtRatio => _ratioTarget;

    /// <summary>Launch clutch state after the last measured slip (full capacity).</summary>
    public bool LaunchClutchLocked => _launchLocked;

    public float EngineOmegaRadPerSec => EngineBody?.Omega ?? 0f;

    public float PrimaryOmegaRadPerSec => _primary.Omega;

    public float SecondaryOmegaRadPerSec => _secondary.Omega;

    public float OutputOmegaRadPerSec => OutputBody.Omega;

    public float OilTemperatureC => _oilTemperatureC;

    /// <summary>Capacity multiplier from the oil temperature model (1 = cold/normal, &lt;1 = derated).</summary>
    public float OilDerateFactor => _oilDerate;

    /// <summary>Variator actuator energy entering the ratio constraint, J (positive = into the variator).</summary>
    public double VariatorWorkJ => _variatorInLifetime;

    /// <summary>Belt/ratio-constraint energy dissipated as heat, J (positive).</summary>
    public double VariatorDissipationJ => _variatorDissipationLifetime;

    // ---- construction ---------------------------------------------------------------------------

    protected override void Build() {
        EngineDefinition engine = Definition.Engine!;
        float primaryInertia = MathF.Max(_cvt.PrimaryInertiaKgM2, 1e-4f);
        float secondaryInertia = MathF.Max(_cvt.SecondaryInertiaKgM2, 1e-4f);

        _engineBody = System.AddBody("engine", MathF.Max(engine.InertiaKgM2, 0.1f));
        EngineBody = _engineBody;
        Engine = new CoreEngine(engine, _engineBody, true);

        _primary = System.AddBody("primary", primaryInertia);
        _secondary = System.AddBody("secondary", secondaryInertia);
        OutputBody = System.AddBody("output", MathF.Max(Definition.OutputInertiaKgM2, 1e-4f));

        _launch = System.AddClutch(_engineBody, _primary, 1f, "C1_launch");
        _variator = System.AddClutch(_primary, _secondary, Math.Clamp(_cvt.RatioMax, 0.05f, 20f),
            "variator");
        _forward = System.AddClutch(_secondary, OutputBody, 1f, "D_direction");
        _reverse = System.AddClutch(_secondary, OutputBody, -1f, "R_direction");

        ConfigureClutchThermal(_launch, _cvt.OilThermalMassJPerK, _cvt.OilCoolingWPerK,
            _cvt.MaxOilTemperatureC);
        ConfigureClutchThermal(_variator, _cvt.OilThermalMassJPerK, _cvt.OilCoolingWPerK,
            _cvt.MaxOilTemperatureC);
        ConfigureClutchThermal(_forward, _cvt.OilThermalMassJPerK, _cvt.OilCoolingWPerK,
            _cvt.MaxOilTemperatureC);
        ConfigureClutchThermal(_reverse, _cvt.OilThermalMassJPerK, _cvt.OilCoolingWPerK,
            _cvt.MaxOilTemperatureC);

        float launchCapacity = MathF.Max(_cvt.LaunchClutchCapacityNm, 1f);
        _launchActuator.RatePerSecond = launchCapacity / 0.15f;
        _launchActuator.FirstOrderTauSeconds = 0.02f;
        float directionCapacity = MathF.Max(_cvt.DirectionClutchCapacityNm, 1f);
        float engage = MathF.Max(_cvt.DirectionEngageSeconds, 0.02f);
        _forwardActuator.RatePerSecond = directionCapacity / engage;
        _forwardActuator.FirstOrderTauSeconds = 0.01f;
        _reverseActuator.RatePerSecond = directionCapacity / engage;
        _reverseActuator.FirstOrderTauSeconds = 0.01f;
        _launchPid.Configure(_cvt.LaunchPid, launchCapacity);

        _ratio = Math.Clamp(_cvt.RatioMax, 0.05f, 20f);
        _ratioTarget = _ratio;
        SetVariatorRatio(_ratio);
        _oilTemperatureC = 25f;
    }

    protected override void ResetModel() {
        _ratio = Math.Clamp(_cvt.RatioMax, 0.05f, 20f);
        _ratioTarget = _ratio;
        SetVariatorRatio(_ratio);
        _launchLocked = false;
        _launchPhase = false;
        _engagedDirection = TransmissionDirection.Neutral;
        _directionChanging = false;
        _oilTemperatureC = 25f;
        _oilDerate = 1f;
        _oilHeatStepJ = 0f;
        _variatorInLifetime = 0d;
        _variatorDissipationLifetime = 0d;
        _launchActuator.Reset(0f);
        _forwardActuator.Reset(0f);
        _reverseActuator.Reset(0f);
        _launchPid.Reset();
        _launch.CapacityNm = 0f;
        _launch.EffectiveCapacityNm = 0f;
        _variator.CapacityNm = 0f;
        _variator.EffectiveCapacityNm = 0f;
        _forward.CapacityNm = 0f;
        _forward.EffectiveCapacityNm = 0f;
        _reverse.CapacityNm = 0f;
        _reverse.EffectiveCapacityNm = 0f;
        Engine?.Reset(true);
    }

    /// <summary>
    /// Changes the aim of the variator ratio constraint. The constraint row coefficient must match
    /// <see cref="RotationalConstraint.Value"/> exactly, otherwise the solver would apply an impulse
    /// derived from the old ratio and the ledger would silently gain/lose energy.
    /// </summary>
    private void SetVariatorRatio(float ratio) {
        _variator.Ratio = ratio;
        if (_variator.Row.Count >= 2) {
            _variator.Row[1] = new RotationalRowTerm(_secondary, -ratio);
        }
    }

    protected override void AlignInitialState(in TransmissionStepInput input) {
        // The output boundary is already configured by the base; make the internal shafts consistent
        // with it so the first substep does not inject a spurious coupling impulse.
        float outputOmega = input.OutputAngularVelocityRadPerSec;
        float secondaryOmega = input.Direction == TransmissionDirection.Reverse ? -outputOmega : outputOmega;
        _secondary.Omega = secondaryOmega;
        _primary.Omega = _ratio * secondaryOmega;
        _launch.CapacityNm = 0f;
        _launch.EffectiveCapacityNm = 0f;
    }

    // ---- outer-step controller ------------------------------------------------------------------

    protected override void BeginOuterStep(in TransmissionStepInput input) {
        float dt = MathF.Max(input.Dt, 1e-5f);
        _oilHeatStepJ = 0f;

        UpdateDirectionState(input);

        if (_engagedDirection == TransmissionDirection.Neutral) {
            _ratioTarget = _ratio;
        } else {
            _ratioTarget = ComputeTargetRatio(input);
        }
        float maxDelta = MathF.Max(_cvt.RatioRatePerSec, 0f) * dt;
        _ratio = TransmissionMath.MoveTowards(_ratio, _ratioTarget, maxDelta);
        _ratio = Math.Clamp(_ratio, MathF.Min(_cvt.RatioMin, _cvt.RatioMax),
            MathF.Max(_cvt.RatioMin, _cvt.RatioMax));
        SetVariatorRatio(_ratio);

        Result.Phase = _directionChanging
            ? TransmissionPhase.DirectionChange
            : (_engagedDirection == TransmissionDirection.Neutral
                ? TransmissionPhase.Neutral
                : TransmissionPhase.Steady);
    }

    /// <summary>
    /// Direction mechanism: D and R are separate friction clutches after the variator. A D↔R reversal
    /// requires a near-standstill output and fully released direction clutches; the path is opened
    /// (capacity 0) while the gate is not satisfied, so the positive ratio is never flipped negative.
    /// </summary>
    private void UpdateDirectionState(in TransmissionStepInput input) {
        TransmissionDirection requested = input.Direction;
        float directionCapacity = MathF.Max(_cvt.DirectionClutchCapacityNm, 1f);

        if (requested == TransmissionDirection.Neutral) {
            _engagedDirection = TransmissionDirection.Neutral;
            _directionChanging = false;
            _launchLocked = false;
            _launchPhase = false;
            _launchPid.Pause();
            _forwardActuator.Command = 0f;
            _reverseActuator.Command = 0f;
            _launchActuator.Command = 0f;
            return;
        }

        if (requested == _engagedDirection) {
            _directionChanging = false;
            _forwardActuator.Command =
                requested == TransmissionDirection.Drive ? directionCapacity : 0f;
            _reverseActuator.Command =
                requested == TransmissionDirection.Reverse ? directionCapacity : 0f;
            return;
        }

        if (_engagedDirection == TransmissionDirection.Neutral) {
            // Engaging from neutral is allowed when the output is at rest, or already rolling in the
            // requested direction; rolling the other way is a direction reversal and must pass the
            // near-zero-speed gate too (never tie the variator to a reversed output).
            float outputOmega = OutputBody.Omega;
            bool sameDirection = requested == TransmissionDirection.Drive
                ? outputOmega >= -DirectionChangeMaxOutputOmega
                : outputOmega <= DirectionChangeMaxOutputOmega;
            if (MathF.Abs(outputOmega) <= DirectionChangeMaxOutputOmega || sameDirection) {
                _engagedDirection = requested;
                _directionChanging = false;
                _launchLocked = false;
                _launchPhase = true;
                _forwardActuator.Command =
                    requested == TransmissionDirection.Drive ? directionCapacity : 0f;
                _reverseActuator.Command =
                    requested == TransmissionDirection.Reverse ? directionCapacity : 0f;
            } else {
                _directionChanging = true;
                _launchLocked = false;
                _launchPhase = false;
                _launchActuator.Command = 0f;
                _forwardActuator.Command = 0f;
                _reverseActuator.Command = 0f;
            }
            return;
        }

        // D ↔ R: open everything first, then wait for the near-zero-speed gate.
        _launchLocked = false;
        _launchPhase = true;
        _launchPid.Pause();
        _launchActuator.Command = 0f;
        _forwardActuator.Command = 0f;
        _reverseActuator.Command = 0f;
        bool released = _forwardActuator.Current <= 1f && _reverseActuator.Current <= 1f;
        if (MathF.Abs(OutputBody.Omega) <= DirectionChangeMaxOutputOmega && released) {
            _engagedDirection = requested;
            _directionChanging = false;
            _forwardActuator.Command =
                requested == TransmissionDirection.Drive ? directionCapacity : 0f;
            _reverseActuator.Command =
                requested == TransmissionDirection.Reverse ? directionCapacity : 0f;
        } else {
            _directionChanging = true;
        }
    }

    private float ComputeTargetRatio(in TransmissionStepInput input) {
        if (DebugRatioTargetOverride.HasValue) {
            return Math.Clamp(DebugRatioTargetOverride.Value, _cvt.RatioMin, _cvt.RatioMax);
        }
        float secondaryAbs = MathF.Abs(_secondary.Omega);
        // Standstill: the launch clutch decouples the engine; do not divide by zero. Hold the ratio
        // (it starts at RatioMax, the launch ratio) until the vehicle is actually moving.
        if (secondaryAbs < 3f) {
            return _ratio;
        }
        float targetRpm = _cvt.TargetEngineRpm(input.ForwardSpeedMs, input.Throttle);
        float targetOmega = TransmissionMath.RpmToRadPerSec(targetRpm);
        return Math.Clamp(targetOmega / MathF.Max(secondaryAbs, 1e-3f), _cvt.RatioMin, _cvt.RatioMax);
    }

    private void UpdateOilDerate() {
        float maxTemperature = MathF.Max(_cvt.MaxOilTemperatureC, 1f);
        if (_oilTemperatureC <= maxTemperature) {
            _oilDerate = 1f;
            return;
        }
        float over = _oilTemperatureC - maxTemperature;
        _oilDerate = Math.Clamp(1f - over / 30f, 0.15f, 1f);
    }

    // ---- substep physics ------------------------------------------------------------------------

    protected override void PrepareSubstep(float dt) {
        bool pathEngaged = _engagedDirection != TransmissionDirection.Neutral && !_directionChanging;
        bool enginePresent = Input.EnginePresent;

        Engine!.TorqueScale = 1f;
        Engine.Step(dt, Input.Throttle, Input.ExhaustBrakeRequested, enginePresent,
            Input.EngineStartRequest, Input.EngineStopRequest);

        // Direction clutches. The profile capacity is the nominal output-side capacity at RatioMin; the
        // belt multiplies torque by r, so the clutch must scale with the current ratio to stay locked.
        float directionNominal = MathF.Max(_cvt.DirectionClutchCapacityNm, 1f);
        float directionCapacity = directionNominal * MathF.Max(1f, _ratio);
        if (_directionChanging) {
            // Safety gate: a D↔R request that is not allowed yet opens the path immediately (never a
            // residual direction torque during the gate).
            _forward.CapacityNm = 0f;
            _forward.EffectiveCapacityNm = 0f;
            _reverse.CapacityNm = 0f;
            _reverse.EffectiveCapacityNm = 0f;
            _forwardActuator.Reset(0f);
            _reverseActuator.Reset(0f);
        } else {
            _forwardActuator.Command = _forwardActuator.Command > 0f ? directionCapacity : 0f;
            _reverseActuator.Command = _reverseActuator.Command > 0f ? directionCapacity : 0f;
            _forward.CapacityNm = _forwardActuator.Step(dt);
            _forward.EffectiveCapacityNm = Derate(_forward);
            _reverse.CapacityNm = _reverseActuator.Step(dt);
            _reverse.EffectiveCapacityNm = Derate(_reverse);
        }

        // Launch clutch: slip PID that targets an engine speed just above idle (LaunchSlipRpm boost),
        // then locks to full capacity once the vehicle rolls and the slip has converged.
        float launchCapacity = MathF.Max(_cvt.LaunchClutchCapacityNm, 1f);
        if (!pathEngaged || !enginePresent) {
            _launchActuator.Command = 0f;
            _launchLocked = false;
            _launchPhase = false;
            _launchPid.Pause();
        } else {
            float slip = _engineBody.Omega - _primary.Omega;
            float absSlip = MathF.Abs(slip);
            float idleOmega = TransmissionMath.RpmToRadPerSec(
                MathF.Max(Engine.Definition.IdleRpm, 1f));
            float launchBoostOmega = TransmissionMath.RpmToRadPerSec(
                MathF.Max(_cvt.LaunchSlipRpm, 0f)) * Math.Clamp(Input.Throttle, 0.15f, 1f);
            float launchTargetOmega = idleOmega + launchBoostOmega;
            // Slip target: keep the engine at the launch target while the output is still slow; once the
            // primary catches up the target slip goes to zero and the clutch locks.
            float targetSlipOmega = MathF.Max(0f, launchTargetOmega - _primary.Omega);
            bool launching = !_launchLocked
                             && (MathF.Abs(OutputBody.Omega) < LaunchSpeedThresholdOmega
                                 || absSlip > targetSlipOmega + LockSlipOmega);
            _launchPhase = launching;
            if (launching) {
                float error = slip - targetSlipOmega;
                float feedForward = MathF.Abs(Engine.NetTorqueNm);
                float command = _launchPid.Update(error, feedForward, _launch.EffectiveCapacityNm, dt);
                // Anti-stall guard: never ask for more clutch torque than the engine can sustain while
                // it is below idle (the governor needs headroom to recover).
                float engineRpm = Engine.Rpm;
                float idleRpm = MathF.Max(Engine.Definition.IdleRpm, 1f);
                if (engineRpm < idleRpm) {
                    command *= Math.Clamp(engineRpm / idleRpm, 0.35f, 1f);
                }
                _launchActuator.Command = Math.Clamp(command, 0f, launchCapacity);
                bool moving = MathF.Abs(OutputBody.Omega) > LaunchLockMinOutputOmega;
                if (absSlip <= LockSlipOmega && moving) {
                    _launchLocked = true;
                    _launchPhase = false;
                    _launchActuator.Command = launchCapacity;
                    _launchPid.Reset();
                }
            } else {
                _launchLocked = true;
                _launchActuator.Command = launchCapacity;
            }
        }
        _launch.CapacityNm = _launchActuator.Step(dt);
        _launch.EffectiveCapacityNm = Derate(_launch);

        // Variator: the capacity depends on the current ratio (belt clamp force) and on oil temperature.
        float variatorCapacity = MathF.Max(_cvt.ClampCapacity(_ratio), 0f) * _oilDerate;
        _variator.CapacityNm = variatorCapacity;
        _variator.EffectiveCapacityNm = variatorCapacity;

        // Mechanical losses as real drag torques: the engine-driven oil pump plus the driveline mesh
        // loss on the primary shaft (booked as parasitic work by the base). The estimate must use the
        // engine torque, not the clutch element's per-substep accumulated torque, otherwise the loss
        // would scale with SubstepCount.
        float transmitted = MathF.Abs(Engine.NetTorqueNm);
        ApplyDragTorque(_engineBody, MathF.Max(_cvt.OilPumpTorqueNm, 0f), dt);
        ApplyDragTorque(_primary, (1f - Math.Clamp(Definition.Efficiency, 0f, 1f)) * transmitted, dt);
        _oilHeatStepJ += MathF.Max(_cvt.OilPumpTorqueNm, 0f) * MathF.Abs(_engineBody.Omega) * dt;

        // Constraint values before the solve (post external-torque integration), used to attribute
        // the ratio-change work exactly like the solver does: W = λ·(C_before + C_after)/2.
        _variatorValueBefore = PostIntegrationOmega(_primary, dt) - _ratio * PostIntegrationOmega(_secondary, dt);
        _launchValueBefore = PostIntegrationOmega(_engineBody, dt) - PostIntegrationOmega(_primary, dt);
    }

    /// <summary>Velocity a non-boundary body will have after the external-torque integration step.</summary>
    private static float PostIntegrationOmega(RotationalBody body, float dt) {
        if (body.SpeedBoundary) {
            return body.Omega;
        }
        return body.Omega + body.ExternalTorque * body.InvInertia * dt;
    }

    protected override void AfterSubstep(float dt) {
        Engine!.ClampReverseRotation();

        // Attribute the variator constraint work: positive work is actuator energy fed into the ratio
        // mechanism (booked as the variator port), negative work is belt/ratio dissipation (oil heat).
        float variatorWork = _variator.AccumulatedImpulse * 0.5f
                             * (_variatorValueBefore + _variator.Value());
        if (variatorWork > 0f) {
            _variatorInLifetime += variatorWork;
        } else if (variatorWork < 0f) {
            float dissipated = -variatorWork;
            _variatorDissipationLifetime += dissipated;
            _oilHeatStepJ += dissipated;
        }
        float launchWork = _launch.AccumulatedImpulse * 0.5f * (_launchValueBefore + _launch.Value());
        if (launchWork < 0f) {
            _oilHeatStepJ += -launchWork;
        }
    }

    private float Derate(FrictionClutch clutch) {
        return MathF.Max(ClampCapacityForTemperature(clutch), 0f) * _oilDerate;
    }

    // ---- reporting ------------------------------------------------------------------------------

    protected override float InputShaftOmega() => _primary.Omega;

    protected override float TurbineOmega() => _primary.Omega;

    protected override void PublishResult() {
        // Oil thermal model: lumped heat capacity, heating from slip/pump work, cooling to ambient.
        float dtOuter = MathF.Max(Input.Dt, 1e-5f);
        float thermalMass = MathF.Max(_cvt.OilThermalMassJPerK, 1f);
        float cooling = MathF.Max(_cvt.OilCoolingWPerK, 1e-3f);
        float tau = thermalMass / cooling;
        _oilTemperatureC += _oilHeatStepJ / thermalMass;
        _oilTemperatureC += (MathF.Max(AmbientC, -60f) - _oilTemperatureC)
                            * (1f - MathF.Exp(-dtOuter / MathF.Max(tau, 1e-3f)));
        if (_oilTemperatureC < AmbientC) {
            _oilTemperatureC = AmbientC;
        }
        _oilHeatStepJ = 0f;
        UpdateOilDerate();
        if (_oilTemperatureC > _cvt.MaxOilTemperatureC) {
            RaiseFault(TransmissionFault.OverTemperature,
                $"CVT oil {_oilTemperatureC:0.0} C above {_cvt.MaxOilTemperatureC:0.0} C (capacity derated)");
        }

        // Reclassify the variator port in the inherited ledger. The solver books the physical friction
        // heat (|T·slip|·dt, already non-negative) separately from the discrete constraint work in the
        // numerical term; the positive part of the variator constraint work is actuator energy fed into
        // the ratio mechanism, so move exactly that much from numerical into the variator port. The
        // residual identity is unchanged: +V - (Num + V) = -Num.
        TransmissionEnergyLedger ledger = Result.Energy;
        ledger.VariatorWorkJ = _variatorInLifetime;
        ledger.NumericalJ = LifetimeNumerical + _variatorInLifetime;
        ledger.ResidualJ = ledger.CloseWindow();

        Result.EngagedGear = _engagedDirection switch {
            TransmissionDirection.Drive => 1,
            TransmissionDirection.Reverse => -1,
            _ => 0,
        };
        Result.TargetGear = Result.EngagedGear; // continuous ratio: no discrete target
        Result.PreselectedGear = 0;
        Result.Ratio = MathF.Abs(OutputBody.Omega) > 1e-4f
            ? _primary.Omega / OutputBody.Omega
            : 0f;
        Result.CvtRatio = _ratio;
        Result.C1Locked = _launchLocked && _launch.EffectiveCapacityNm > 1f;
        Result.TorqueInterruptionActive = _engagedDirection == TransmissionDirection.Neutral
                                          || _directionChanging;
        Result.Phase = Result.Fault == TransmissionFault.OverTemperature
            ? TransmissionPhase.Fault
            : _directionChanging
                ? TransmissionPhase.DirectionChange
                : (_engagedDirection == TransmissionDirection.Neutral
                    ? TransmissionPhase.Neutral
                    : TransmissionPhase.Steady);

        PublishShaft(_engineBody, Engine?.NetTorqueNm ?? 0f);
        PublishShaft(_primary, _variator.TorqueNm);
        PublishShaft(_secondary);
        PublishShaft(OutputBody);
        PublishClutch(_launch);
        PublishClutch(_variator);
        PublishClutch(_forward);
        PublishClutch(_reverse);
    }

    protected override float ComputeDriveTorqueCapacity() {
        if (_engagedDirection == TransmissionDirection.Neutral || _directionChanging) {
            return 0f;
        }
        float inputCapacity = MathF.Min(_launch.EffectiveCapacityNm, _variator.EffectiveCapacityNm);
        if (inputCapacity < 1f) {
            return 0f;
        }
        // Ratio constraint reaction: a primary torque limit maps to ratio × torque at the secondary.
        float outputCapacity = inputCapacity * _ratio * Math.Clamp(Definition.Efficiency, 0f, 1f);
        float directionCapacity = _engagedDirection == TransmissionDirection.Drive
            ? _forward.EffectiveCapacityNm
            : _reverse.EffectiveCapacityNm;
        outputCapacity = MathF.Min(outputCapacity, directionCapacity);
        return MathF.Max(outputCapacity, 0f);
    }

    protected override float ComputeRegenTorqueCapacity() {
        if (_engagedDirection == TransmissionDirection.Neutral || _directionChanging) {
            return 0f;
        }
        float inputCapacity = MathF.Min(_launch.EffectiveCapacityNm, _variator.EffectiveCapacityNm);
        if (inputCapacity < 1f) {
            return 0f;
        }
        float outputCapacity = inputCapacity * _ratio
                               * Math.Clamp(Definition.ReverseEfficiency, 0f, 1f);
        float directionCapacity = _engagedDirection == TransmissionDirection.Drive
            ? _forward.EffectiveCapacityNm
            : _reverse.EffectiveCapacityNm;
        outputCapacity = MathF.Min(outputCapacity, directionCapacity);
        return MathF.Max(outputCapacity, 0f);
    }

    protected override bool ComputePathConnected() {
        if (_engagedDirection == TransmissionDirection.Neutral || _directionChanging) {
            return false;
        }
        return _launch.EffectiveCapacityNm > 1f
               && _variator.EffectiveCapacityNm > 1f
               && (_engagedDirection == TransmissionDirection.Drive
                   ? _forward.EffectiveCapacityNm > 1f
                   : _reverse.EffectiveCapacityNm > 1f);
    }
}
