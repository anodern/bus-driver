using System.Collections.Generic;
using BusDriver.Core.Vehicle.Powertrain;

namespace BusDriver.Core.Vehicle.Transmission;

/// <summary>
/// Frozen per-step input for every transmission model. Values are SI unless the name says otherwise.
/// The model keeps no reference to the caller: it copies what it needs, so a paused/duplicated step
/// cannot advance internal state twice.
/// </summary>
public struct TransmissionStepInput {
    /// <summary>Monotonic step index. A repeated index is idempotent for Commit bookkeeping.</summary>
    public long StepIndex;

    /// <summary>Outer physics step, seconds. <c>&lt;= 0</c> is a paused step.</summary>
    public float Dt;

    /// <summary>Number of internal solver substeps (>= 1). Control runs once per outer step.</summary>
    public int SubstepCount;

    /// <summary>Drive pedal, [0,1].</summary>
    public float Throttle;

    /// <summary>
    /// Driver clutch pedal travel, [0,1], matching the vehicle's <c>Input.Clutch</c>:
    /// <c>0</c> = pedal fully released (clutch engaged), <c>1</c> = pedal pressed to the floor (clutch
    /// fully disengaged). Only the manual (MT) model uses it: it drives the launch/shift clutch capacity
    /// directly through the pedal bite curve, and a range change is only accepted while the pedal is
    /// depressed. Automatically shifted models ignore it (the adapter may leave it at 0).
    /// </summary>
    public float ClutchPedal;

    /// <summary>Vehicle forward speed, m/s (positive forward). Used by the shift schedule.</summary>
    public float ForwardSpeedMs;

    /// <summary>Driver direction request.</summary>
    public TransmissionDirection Direction;

    /// <summary>Manual up-shift edge (one step wide).</summary>
    public bool ManualUpshift;

    /// <summary>Manual down-shift edge (one step wide).</summary>
    public bool ManualDownshift;

    /// <summary>
    /// Output shaft angular velocity boundary, rad/s (positive forward), derived by the adapter from
    /// the driven wheel speed and the final drive. Ignored when <see cref="OutputInertiaKgM2"/> &gt; 0.
    /// </summary>
    public float OutputAngularVelocityRadPerSec;

    /// <summary>
    /// Output-shaft inertia, kg·m². Zero means "speed boundary" (whole-vehicle adapter mode);
    /// &gt; 0 means the model integrates the output body itself (bench/stand-alone mode).
    /// </summary>
    public float OutputInertiaKgM2;

    /// <summary>External load torque on the output shaft, N·m (negative opposes forward rotation).</summary>
    public float OutputLoadTorqueNm;

    /// <summary>Whether the model owns an internal combustion engine on its input side.</summary>
    public bool EnginePresent;

    /// <summary>Engine start request (hybrid stop-start). Ignored when the engine is already running.</summary>
    public bool EngineStartRequest;

    /// <summary>Engine stop request (hybrid stop-start).</summary>
    public bool EngineStopRequest;

    /// <summary>Exhaust brake switch (diesel); only acts on overrun above idle.</summary>
    public bool ExhaustBrakeRequested;

    /// <summary>
    /// Motor torque at its own shaft, N·m (signed: positive drives forward). For the P2 hybrid this
    /// is applied to the common shaft (between C0 and C1); for the BEV it is the traction motor.
    /// </summary>
    public float MotorTorqueNm;

    /// <summary>Hydraulic/actuator oil or ambient temperature for the lumped thermal model, °C.</summary>
    public float AmbientTemperatureC;

    /// <summary>Parking brake engaged. The model does not use it as a clutch substitute; it only limits creep requests.</summary>
    public bool ParkingBrakeEngaged;

    /// <summary>Explicit pause; equivalent to <c>Dt &lt;= 0</c>.</summary>
    public bool Paused;
}

/// <summary>
/// Result of one outer step. The instance is owned and reused by the model; callers must not retain
/// it across steps (copy what they need). This keeps the steady-state step allocation-free.
/// </summary>
public sealed class TransmissionStepResult {
    public long StepIndex;

    /// <summary>Delivered torque at the transmission output shaft, N·m (positive = forward drive).</summary>
    public float OutputTorqueNm;

    /// <summary>Current maximum forward output torque the engaged path can transmit, N·m (&gt;= 0).</summary>
    public float DriveTorqueCapacityNm;

    /// <summary>Current maximum reverse (regenerative) output torque magnitude, N·m (&gt;= 0).</summary>
    public float RegenTorqueCapacityNm;

    /// <summary>Whether a mechanical path connects the input side to the output shaft.</summary>
    public bool PathConnected;

    /// <summary>Whether the path is currently unable to carry drive torque (AMT synchronising, DCT same-shaft jump, ...).</summary>
    public bool TorqueInterruptionActive;

    public TransmissionKind Kind;
    public TransmissionPhase Phase;

    /// <summary>Driver-requested direction this step.</summary>
    public TransmissionDirection Direction;

    /// <summary>Engaged gear: -1 reverse, 0 neutral, 1..N forward (CVT reports its direction gear).</summary>
    public int EngagedGear;

    /// <summary>Gear the shift coordinator currently targets (0 when no shift is scheduled).</summary>
    public int TargetGear;

    /// <summary>DCT/CVT preselected or target ratio index; 0 when not applicable.</summary>
    public int PreselectedGear;

    /// <summary>Current physical input/output speed ratio (signed; negative in reverse).</summary>
    public float Ratio;

    /// <summary>CVT variator ratio (primary/secondary); 0 when not a CVT.</summary>
    public float CvtRatio;

    /// <summary>Engine speed, rpm (0 when no engine is present or it is off).</summary>
    public float EngineRpm;

    /// <summary>Net engine torque, N·m (positive drives).</summary>
    public float EngineTorqueNm;

    public EngineRunState EngineState;

    /// <summary>Transmission input shaft speed, rpm.</summary>
    public float InputShaftRpm;

    /// <summary>Torque converter turbine speed, rpm (AT only; equals input shaft otherwise).</summary>
    public float TurbineRpm;

    public bool ConverterLocked;
    public float ConverterTorqueRatio = 1f;
    public float ConverterSlipRatio;

    /// <summary>Detected/injected fault for this step (last one wins).</summary>
    public TransmissionFault Fault;
    public string? FaultDetail;

    /// <summary>Lumped friction-element telemetry for this step.</summary>
    public readonly List<TransmissionElementState> Elements = new();

    /// <summary>Rotating-body telemetry for this step.</summary>
    public readonly List<TransmissionShaftState> Shafts = new();

    /// <summary>Energy bookkeeping over the model's lifetime (window starts at Reset).</summary>
    public readonly TransmissionEnergyLedger Energy = new();

    /// <summary>Residual of the last outer step, J.</summary>
    public float StepResidualJ;

    // ---- hybrid bookkeeping (P2) ----
    /// <summary>Mechanical work delivered by the engine this step, J (can be negative while cranking).</summary>
    public float EngineWorkJ;

    /// <summary>Mechanical work delivered by the motor this step, J (positive = motor drives).</summary>
    public float MotorWorkJ;

    /// <summary>Motor shaft speed, rpm (P2 common shaft / BEV motor).</summary>
    public float MotorRpm;

    /// <summary>C0 state (engine disconnect clutch, P2).</summary>
    public bool C0Locked;

    /// <summary>C1 state (launch/shift clutch).</summary>
    public bool C1Locked;

    /// <summary>True when the oncoming element of a shift is within its lock window.</summary>
    public bool ShiftLockVerified;

    public void ClearStep() {
        OutputTorqueNm = 0f;
        DriveTorqueCapacityNm = 0f;
        RegenTorqueCapacityNm = 0f;
        PathConnected = false;
        TorqueInterruptionActive = false;
        Phase = TransmissionPhase.Steady;
        EngagedGear = 0;
        TargetGear = 0;
        PreselectedGear = 0;
        Ratio = 0f;
        CvtRatio = 0f;
        EngineRpm = 0f;
        EngineTorqueNm = 0f;
        InputShaftRpm = 0f;
        TurbineRpm = 0f;
        ConverterLocked = false;
        ConverterTorqueRatio = 1f;
        ConverterSlipRatio = 0f;
        Fault = TransmissionFault.None;
        FaultDetail = null;
        Elements.Clear();
        Shafts.Clear();
        StepResidualJ = 0f;
        EngineWorkJ = 0f;
        MotorWorkJ = 0f;
        MotorRpm = 0f;
        C0Locked = false;
        C1Locked = false;
        ShiftLockVerified = false;
    }
}

/// <summary>Unified transmission model contract. Implementations must be deterministic.</summary>
public interface ITransmissionModel {
    TransmissionKind Kind { get; }
    string DefinitionId { get; }

    /// <summary>Clears all integrator/energy/control state. Must be idempotent.</summary>
    void Reset();

    /// <summary>Advances one outer step and fills <see cref="Result"/>.</summary>
    TransmissionStepResult Step(in TransmissionStepInput input);

    /// <summary>Human-readable runtime configuration summary (binding/definition/validation).</summary>
    string Describe();
}
