using System;
using BusDriver.Core.Vehicle.Powertrain;

namespace BusDriver.Core.Vehicle.Transmission;

/// <summary>
/// Shared plumbing for the physical models: step lifecycle (boundary <-> inertia mode), energy
/// bookkeeping, thermal updates, telemetry publishing and the idempotent commit contract.
/// Derived models build their own bodies/constraints and drive actuators in <see cref="PrepareSubstep"/>.
/// </summary>
public abstract class TransmissionModelBase : ITransmissionModel {
    protected readonly TransmissionDefinition Definition;
    protected readonly RotationalSystem System = new();

    public TransmissionStepResult Result { get; } = new();
    public TransmissionKind Kind { get; protected set; } = TransmissionKind.LegacyDiscrete;
    public string DefinitionId => Definition.Id;

    protected RotationalBody OutputBody = null!;
    protected RotationalBody? EngineBody;
    protected CoreEngine? Engine;
    protected float AmbientC = 25f;

    protected TransmissionStepInput Input;
    protected float SubstepDt = 1f / 240f;

    // Step accumulators (reset each outer step).
    protected double StepInputWork;
    protected double StepOutputWork;
    protected double StepHeat;
    protected double StepParasitic;
    protected double StepNumerical;
    protected double StepVariatorWork;
    protected double StepEngineWork;
    protected double StepMotorWork;
    protected float EngineOmegaBeforeSubstep;
    protected float MotorOmegaBeforeSubstep;

    protected double LifetimInputWork;
    protected double LifetimeOutputWork;
    protected double LifetimeHeat;
    protected double LifetimeParasitic;
    protected double LifetimeNumerical;
    protected double LifetimeVariatorWork;
    protected float InitialRotationalEnergy;
    protected float LastRotationalEnergy;

    private long _lastStepIndex = long.MinValue;
    private bool _hasStep;

    protected TransmissionModelBase(TransmissionDefinition definition) {
        Definition = definition ?? throw new ArgumentNullException(nameof(definition));
        // The planetary constraint graph is stiff (four coupled nodes, a speed-boundary output and
        // a long gear chain); it needs more sequential-impulse iterations than the parallel-shaft
        // models to reach the kinematic residual required by the bench (<0.1%).
        System.SolverIterations = definition.Kind switch {
            TransmissionKind.PlanetaryAt => 200,
            TransmissionKind.SingleSpeed => 4,
            _ => 24,
        };
    }

    protected abstract void Build();
    protected abstract void ResetModel();
    protected abstract void BeginOuterStep(in TransmissionStepInput input);
    protected abstract void PrepareSubstep(float dt);

    /// <summary>Post-solve hook for clamping/protection (called once per substep).</summary>
    protected virtual void AfterSubstep(float dt) { }

    protected abstract void PublishResult();

    /// <summary>Turbine/input speed source for telemetry (AT overrides with the converter turbine).</summary>
    protected virtual float TurbineOmega() => EngineBody?.Omega ?? 0f;

    /// <summary>Input shaft angular velocity used for schedule/rpm telemetry.</summary>
    protected abstract float InputShaftOmega();

    /// <summary>Forward drive-torque capacity at the output shaft, N·m (&gt;= 0).</summary>
    protected virtual float ComputeDriveTorqueCapacity() => 0f;

    /// <summary>Reverse (regenerative) capacity at the output shaft, N·m (&gt;= 0).</summary>
    protected virtual float ComputeRegenTorqueCapacity() => 0f;

    protected virtual bool ComputePathConnected() => Result.Ratio != 0f;

    protected void Initialize() {
        Build();
        System.ResetBodies();
        InitialRotationalEnergy = System.RotationalEnergy();
        LastRotationalEnergy = InitialRotationalEnergy;
        _prevRotEnergy = InitialRotationalEnergy;
        LifetimInputWork = LifetimeOutputWork = LifetimeHeat = 0d;
        LifetimeParasitic = LifetimeVariatorWork = 0d;
        LifetimeNumerical = 0d;
        Result.Energy.Clear();
    }

    public virtual void Reset() {
        foreach (RotationalBody body in System.Bodies) {
            body.Reset(0f);
            body.ExternalTorque = 0f;
            body.AppliedImpulse = 0f;
        }
        System.ResetBodies();
        ResetModel();
        InitialRotationalEnergy = System.RotationalEnergy();
        LastRotationalEnergy = InitialRotationalEnergy;
        _prevRotEnergy = InitialRotationalEnergy;
        LifetimInputWork = LifetimeOutputWork = LifetimeHeat = 0d;
        LifetimeParasitic = LifetimeVariatorWork = 0d;
        LifetimeNumerical = 0d;
        Result.Energy.Clear();
        Result.ClearStep();
        _hasStep = false;
        _lastStepIndex = long.MinValue;
        StepInputWork = StepOutputWork = StepHeat = StepParasitic = StepVariatorWork = 0d;
        StepNumerical = 0d;
        StepEngineWork = StepMotorWork = 0d;
    }

    public TransmissionStepResult Step(in TransmissionStepInput input) {
        if (input.Paused || !(input.Dt > 0f) || !float.IsFinite(input.Dt)) {
            // A paused step must not advance integrators, timers, control state or energy.
            Result.StepIndex = input.StepIndex;
            return Result;
        }

        if (_hasStep && input.StepIndex == _lastStepIndex) {
            // Repeated execution of the same step is idempotent.
            return Result;
        }

        Input = input;
        AmbientC = input.AmbientTemperatureC;

        ConfigureOutputBoundary(input);
        if (!_hasStep) {
            InitialRotationalEnergy = System.RotationalEnergy();
            _prevRotEnergy = InitialRotationalEnergy;
        }
        Result.ClearStep();
        Result.StepIndex = input.StepIndex;
        Result.Kind = Kind;
        Result.Direction = input.Direction;

        StepInputWork = StepOutputWork = StepHeat = StepParasitic = StepVariatorWork = 0d;
        StepNumerical = 0d;
        StepEngineWork = StepMotorWork = 0d;
        _outputImpulseSum = 0d;
        foreach (RotationalConstraint constraint in System.Constraints) {
            if (constraint is FrictionClutch clutch) {
                clutch.TorqueNm = 0f;
            }
        }

        BeginOuterStep(input);

        int substeps = Math.Clamp(input.SubstepCount <= 0 ? 8 : input.SubstepCount, 1, 64);
        SubstepDt = input.Dt / substeps;
        float dt = SubstepDt;

        for (int i = 0; i < substeps; i++) {
            OutputBody.ExternalTorque = Input.OutputLoadTorqueNm;
            CaptureSubstepStart();
            PrepareSubstep(dt);
            System.Step(dt, System.SolverIterations);
            AccumulateSubstepWork(dt);
            AfterSubstep(dt);
        }

        FinishOuterStep(input.Dt);
        _lastStepIndex = input.StepIndex;
        _hasStep = true;
        return Result;
    }

    private void ConfigureOutputBoundary(in TransmissionStepInput input) {
        if (input.OutputInertiaKgM2 > 1e-4f) {
            OutputBody.SpeedBoundary = false;
            OutputBody.InertiaKgM2 = input.OutputInertiaKgM2;
        } else {
            OutputBody.SpeedBoundary = true;
        }
        // Even in inertia mode the boundary value initialises the shaft speed for the first step
        // (and is honoured every step for a speed-boundary output).
        if (OutputBody.SpeedBoundary || !_hasStep) {
            OutputBody.Omega = input.OutputAngularVelocityRadPerSec;
        }
        if (!_hasStep) {
            AlignInitialState(input);
        }
        OutputBody.ExternalTorque = input.OutputLoadTorqueNm;
    }

    /// <summary>
    /// Called once, before the first step, to make the internal shafts consistent with the output
    /// boundary. Avoids a spurious constraint impulse (and unphysical energy transfer) at t=0.
    /// </summary>
    protected virtual void AlignInitialState(in TransmissionStepInput input) { }

    private void CaptureSubstepStart() {
        EngineOmegaBeforeSubstep = EngineBody?.Omega ?? 0f;
        MotorOmegaBeforeSubstep = MotorShaftOmega();
        _outputOmegaBefore = OutputBody.Omega;
        _outputLoadTorqueBefore = OutputBody.ExternalTorque;
    }

    private float _outputOmegaBefore;
    private float _outputLoadTorqueBefore;

    /// <summary>Allows models with a motor shaft to include its work in the ledger.</summary>
    protected virtual float MotorShaftOmega() => 0f;

    protected virtual float MotorTorque() => Input.MotorTorqueNm;

    private void AccumulateSubstepWork(float dt) {
        float avgEngine = 0.5f * (EngineOmegaBeforeSubstep + (EngineBody?.Omega ?? 0f));
        StepEngineWork += Engine?.NetTorqueNm * avgEngine * dt ?? 0d;

        float motorOmega = MotorShaftOmega();
        float avgMotor = 0.5f * (MotorOmegaBeforeSubstep + motorOmega);
        StepMotorWork += MotorTorque() * avgMotor * dt;

        // Delivered torque at the output shaft is the internal constraint impulse. With a speed
        // boundary the shaft speed is constant; with an inertia body the mid-point speed is used.
        float outputImpulse = OutputBody.AppliedImpulse;
        _outputImpulseSum += outputImpulse;
        StepOutputWork += outputImpulse * 0.5f * (_outputOmegaBefore + OutputBody.Omega);
        if (!OutputBody.SpeedBoundary) {
            // In inertia mode the external load also exchanges work with the output shaft; the
            // torque delivered to the load is -T_load.
            StepOutputWork -= _outputLoadTorqueBefore * 0.5f * (_outputOmegaBefore + OutputBody.Omega) * dt;
        }

        StepHeat += System.LastFrictionHeatJ;
        StepNumerical += System.LastNumericalJ;
    }

    /// <summary>
    /// Applies a physical drag torque (bearings/seals/mesh loss) to a shaft and books the removed
    /// mechanical energy as parasitic loss. Models call this instead of accounting losses on paper,
    /// so the ledger closes against an actual torque and the output torque is reduced accordingly.
    /// </summary>
    protected void ApplyDragTorque(RotationalBody body, float dragTorqueNm, float dt) {
        if (!(dragTorqueNm > 0f) || !float.IsFinite(dragTorqueNm)) {
            return;
        }
        float omega = body.Omega;
        if (MathF.Abs(omega) < 1e-4f) {
            return;
        }
        body.ExternalTorque -= MathF.Sign(omega) * dragTorqueNm;
        StepParasitic += dragTorqueNm * MathF.Abs(omega) * dt;
    }

    private void FinishOuterStep(float dt) {
        // Friction heat and numerical constraint work are collected per substep by the solver.
        foreach (RotationalConstraint constraint in System.Constraints) {
            if (constraint is FrictionClutch clutch) {
                clutch.HeatJ = 0f;
                clutch.UpdateThermal(dt);
            }
        }

        LastRotationalEnergy = System.RotationalEnergy();
        StepHeat += ExtraHeatJ();
        StepParasitic += ExtraParasiticJ();
        double dRot = LastRotationalEnergy - InitialRotationalEnergy;

        LifetimInputWork += StepEngineWork + StepMotorWork;
        LifetimeOutputWork += StepOutputWork;
        LifetimeHeat += StepHeat;
        LifetimeParasitic += StepParasitic;
        LifetimeNumerical += StepNumerical;
        LifetimeVariatorWork += StepVariatorWork;

        TransmissionEnergyLedger ledger = Result.Energy;
        ledger.InputWorkJ = LifetimInputWork;
        ledger.OutputWorkJ = LifetimeOutputWork;
        ledger.HeatJ = LifetimeHeat;
        ledger.ParasiticJ = LifetimeParasitic;
        ledger.NumericalJ = LifetimeNumerical;
        ledger.VariatorWorkJ = LifetimeVariatorWork;
        ledger.RotationalEnergyDeltaJ = dRot;
        ledger.ResidualJ = ledger.CloseWindow();

        double stepResidual = (StepEngineWork + StepMotorWork + StepVariatorWork) - StepOutputWork
                              - StepHeat - StepParasitic
                              - (dRot - (_prevRotEnergy - InitialRotationalEnergy));
        _prevRotEnergy = LastRotationalEnergy;
        ledger.MaxStepResidualJ = Math.Max(ledger.MaxStepResidualJ, Math.Abs(stepResidual));

        Result.StepResidualJ = (float)stepResidual;
        Result.EngineWorkJ = (float)StepEngineWork;
        Result.MotorWorkJ = (float)StepMotorWork;
        Result.OutputTorqueNm = (float)(_outputImpulseSum / Math.Max(dt, 1e-6f));

        PublishResult();

        Result.Phase = Result.Phase == TransmissionPhase.Steady && Result.TorqueInterruptionActive
            ? TransmissionPhase.Neutral
            : Result.Phase;

        Result.PathConnected = ComputePathConnected();
        Result.DriveTorqueCapacityNm = ComputeDriveTorqueCapacity();
        Result.RegenTorqueCapacityNm = ComputeRegenTorqueCapacity();

        if (Engine != null) {
            Result.EngineRpm = Engine.Rpm;
            Result.EngineTorqueNm = Engine.NetTorqueNm;
            Result.EngineState = Engine.State;
        }
        Result.InputShaftRpm = TransmissionMath.RadPerSecToRpm(InputShaftOmega());
        if (EngineBody != null) {
            Result.TurbineRpm = TransmissionMath.RadPerSecToRpm(TurbineOmega());
        }
    }

    private float _prevRotEnergy;
    private double _outputImpulseSum;

    /// <summary>Additional heat generated this outer step by model-specific elements (converter, CVT belt).</summary>
    protected virtual float ExtraHeatJ() => 0f;

    /// <summary>Additional parasitic loss this outer step (oil pumps, seals), J.</summary>
    protected virtual float ExtraParasiticJ() => 0f;

    // ---- helpers for derived models ------------------------------------------------------------

    protected void PublishShaft(RotationalBody body, float torque = 0f) {
        Result.Shafts.Add(new TransmissionShaftState {
            Name = body.Name,
            AngularVelocityRadPerSec = body.Omega,
            TorqueNm = torque,
        });
    }

    protected void PublishClutch(FrictionClutch clutch) {
        Result.Elements.Add(new TransmissionElementState {
            Name = clutch.Name,
            CapacityNm = clutch.EffectiveCapacityNm,
            TorqueNm = clutch.TorqueNm,
            SlipRadPerSec = clutch.SlipRadPerSec,
            Locked = clutch.Locked,
            TemperatureC = clutch.TemperatureC,
            HeatJ = clutch.HeatJ,
        });
    }

    protected void ConfigureClutchThermal(FrictionClutch clutch, float thermalMass, float cooling,
        float maxTemperature) {
        clutch.ThermalMassJPerK = thermalMass;
        clutch.CoolingWPerK = cooling;
        clutch.MaxTemperatureC = maxTemperature;
        clutch.AmbientTemperatureC = AmbientC;
    }

    protected static float ClampCapacityForTemperature(FrictionClutch clutch) {
        if (clutch.TemperatureC <= clutch.MaxTemperatureC) {
            return clutch.CapacityNm;
        }
        float over = clutch.TemperatureC - clutch.MaxTemperatureC;
        float derate = Math.Clamp(1f - over / 40f, 0.15f, 1f);
        return clutch.CapacityNm * derate;
    }

    /// <summary>Reports a fault and enters the safe state (caller reduces capacity/open path).</summary>
    protected void RaiseFault(TransmissionFault fault, string detail) {
        if (Result.Fault == TransmissionFault.None) {
            Result.Fault = fault;
            Result.FaultDetail = detail;
            Result.Phase = TransmissionPhase.Fault;
        }
    }

    public string Describe() {
        return $"{Definition.Id} ({TransmissionKindIds.ToId(Kind)}, {Definition.DisplayName})";
    }
}
