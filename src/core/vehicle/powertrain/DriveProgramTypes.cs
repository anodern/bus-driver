namespace BusDriver.Core.Vehicle.Powertrain;

// ---------------------------------------------------------------------------------------------
// TP1-TP3 traction-program data contracts (docs/vvvf-traction-program-design.md §4-§6).
//
// These are engine-independent, allocation-free plain values shared between the physical layer
// (TractionProgramController / InductionMotorVvvfModel / ElectrifiedPowertrainController), the audio
// layer (MotorSynthControl / ElectricMotorAudioFrame) and diagnostics (HUD / transition log).
//
// Layering: the *physical* layer is the only authority for the real-vehicle program, stage,
// carrier and synchronization state. The audio layer only maps StageId / AcousticMapId to timbre
// and must never select a real-vehicle stage on its own.
//
// String fields in the per-step snapshot only ever reference shared immutable strings owned by a
// compiled program (never assembled per step), so publishing them allocates nothing.
// ---------------------------------------------------------------------------------------------

/// <summary>Carrier relation of one modulation stage (§4.1).</summary>
public enum MotorCarrierRelation : byte {
    /// <summary>No carrier modulation (inverter disabled / not applicable).</summary>
    NotApplicable = 0,

    /// <summary>Asynchronous PWM: carrier is independent of the fundamental frequency.</summary>
    Asynchronous = 1,

    /// <summary>Synchronous PWM: carrier is an integer pulse ratio times the fundamental.</summary>
    Synchronous = 2,
}

/// <summary>Carrier frequency law of one modulation stage (§4.1: fixed, curve, piecewise).</summary>
public enum MotorCarrierLaw : byte {
    /// <summary>No carrier law (synchronous stages or disabled modulation).</summary>
    NotApplicable = 0,

    /// <summary>Fixed switching frequency.</summary>
    Fixed = 1,

    /// <summary>Carrier frequency as a function of |f_e| (linear-clamped curve).</summary>
    Curve = 2,

    /// <summary>Piecewise carrier bands selected by |f_e| with hysteresis.</summary>
    Piecewise = 3,
}

/// <summary>Modulation region. Only <see cref="Linear"/> is implemented in this round.</summary>
public enum MotorModulationRegion : byte {
    Linear = 0,

    /// <summary>Not implemented; configurations requesting it are rejected at compile time.</summary>
    Overmodulation = 1,

    /// <summary>Not implemented; configurations requesting it are rejected at compile time.</summary>
    SixStep = 2,
}

/// <summary>Drive control strategy. Only the legacy average V/f strategy is implemented.</summary>
public enum MotorControlStrategy : byte {
    LegacyAverageVf = 0,
}

/// <summary>PWM waveform family. Only the legacy average-PWM description is implemented.</summary>
public enum MotorWaveformFamily : byte {
    LegacyAveragePwm = 0,
    Spwm = 1,
    Svpwm = 2,
    Dpwm = 3,
    SixStep = 4,
}

/// <summary>Idle (no torque request) policy. Only the existing legacy excitation is implemented.</summary>
public enum MotorIdlePolicy : byte {
    LegacyExcitation = 0,
    Disabled = 1,
}

/// <summary>Branch of the traction program (independent motoring / regen / coasting stage tables).</summary>
public enum TractionBranchKind : byte {
    Motoring = 0,
    Regenerating = 1,
    Coasting = 2,
}

/// <summary>Requested / effective operating mode (§2). Independent of the modulation stage.</summary>
public enum ElectricOperatingMode : byte {
    Disabled = 0,
    ExcitedIdle = 1,
    Motoring = 2,
    Coasting = 3,
    Regenerating = 4,
    Faulted = 5,
}

/// <summary>Realized power flow after execution feedback (CommitStep).</summary>
public enum ElectricPowerFlow : byte {
    None = 0,
    Discharging = 1,
    Charging = 2,
}

/// <summary>Motor working region, determined from the implemented electrical operating point.</summary>
public enum ElectricPowerRegion : byte {
    Unknown = 0,
    LowSpeedCompensation = 1,
    ConstantFlux = 2,
    FieldWeakening = 3,
    HighSpeedLimited = 4,
}

/// <summary>Signed rotation direction (reverse is a direction, not a regen mode).</summary>
public enum RotationDirection : byte {
    Standstill = 0,
    Forward = 1,
    Reverse = 2,
}

/// <summary>
/// Synchronization state of the carrier. Only <see cref="Locked"/> claims an exact average
/// <c>f_c = q·f_e</c> relation; a clamped carrier is reported as <see cref="Limited"/>.
/// </summary>
public enum SynchronizationState : byte {
    /// <summary>Stage is asynchronous (or no modulation model): no synchronization relation.</summary>
    NotApplicable = 0,

    /// <summary>Bounded capture in progress; exact ratio not established yet.</summary>
    Capturing = 1,

    /// <summary>Average carrier follows <c>q·|f_e|</c> inside the configured tolerance and range.</summary>
    Locked = 2,

    /// <summary>Requested relation is not satisfyable within the carrier range; the carrier is clamped.</summary>
    Limited = 3,

    /// <summary>Lock was lost (or capture timed out); the declared lost-lock policy applies.</summary>
    Lost = 4,

    /// <summary>Legacy (non-program) synchronous mode: the old slew/clamp approximation is kept.</summary>
    LegacyApproximation = 5,
}

/// <summary>Kind of a program transition, used by the audio crossfade and the transition log.</summary>
public enum TractionTransitionKind : byte {
    None = 0,
    Initialize = 1,
    BranchEntry = 2,
    Synchronize = 3,
    ReleaseSynchronization = 4,
    ChangePulseRatio = 5,
    CarrierChange = 6,
    Redispatch = 7,
    SafetyFallback = 8,
    CaptureLost = 9,
    Fallback = 10,
    StageChange = 11,
}

/// <summary>Why a transition happened (guard, entry dispatch, sync loss, safety...).</summary>
public enum TractionTransitionReason : byte {
    None = 0,
    InitialEntry = 1,
    BranchChange = 2,
    OperatingPointChange = 3,
    Reset = 4,
    GuardSatisfied = 5,
    MinHoldElapsed = 6,
    SyncCaptured = 7,
    SyncLost = 8,
    CarrierLimited = 9,
    Reentry = 10,
    Safety = 11,
    ProgramFallback = 12,
    VoltageDemandIncompatible = 13,
    ScheduleInputUnavailable = 14,
}

/// <summary>Observable status of a configured drive program (never silently claims Loaded).</summary>
public enum DriveProgramStatus : byte {
    /// <summary>No drive program: the verified legacy fixed/synchronous/segmented carrier path runs.</summary>
    Legacy = 0,

    /// <summary>Program was loaded, compiled and hardware-validated.</summary>
    Loaded = 1,

    /// <summary>An explicit program reference exists but failed to load/compile; legacy path runs.</summary>
    InvalidFallback = 2,

    /// <summary>Program loaded but a runtime constraint limits modulation; reasons are published.</summary>
    Limited = 3,
}

/// <summary>Where the carrier command came from this step.</summary>
public enum CarrierCommandSource : byte {
    /// <summary>No carrier (inverter not modulating).</summary>
    None = 0,

    /// <summary>Legacy motor-definition carrier mode (fixed / synchronous / segmented).</summary>
    LegacyDefinition = 1,

    /// <summary>Drive program stage command (the only authority when a program is loaded).</summary>
    Program = 2,
}

/// <summary>Schedule axis of a v2 program (v1 programs always schedule on |electrical Hz|).</summary>
public enum TractionScheduleAxis : byte {
    /// <summary>Absolute stator electrical frequency, Hz (v1 default and program A).</summary>
    ElectricalHzAbs = 0,

    /// <summary>Absolute longitudinal ground speed, km/h (program B; not a motor-rpm estimate).</summary>
    VehicleSpeedKphAbs = 1,
}

/// <summary>How a v2 program handles crossing multiple entry windows in one step.</summary>
public enum TractionRedispatchMode : byte {
    /// <summary>Only explicit guard transitions (v1 compatible; at most one transition per step).</summary>
    None = 0,

    /// <summary>
    /// Strict-window reference programs: re-dispatch directly to the stage for the current schedule
    /// value, skipping stages that were passed between physics steps (bounded to one dispatch/step).
    /// </summary>
    Window = 1,
}

/// <summary>Requested carrier transition policy for a stage (v2; v1 keeps the legacy slew).</summary>
public enum CarrierTransitionKind : byte {
    /// <summary>Slew-limit the carrier (legacy behaviour).</summary>
    Slew = 0,

    /// <summary>Step the carrier to the new target (intentional program jump, e.g. 500→175 Hz).</summary>
    Step = 1,

    /// <summary>Apply at an electrical phase boundary (recorded; average model applies at the step).</summary>
    PhaseBoundary = 2,
}

/// <summary>
/// Per-step input to <see cref="TractionProgramController"/>. All electrical values are pure
/// candidate-point estimates; passing them must not advance the motor model or the energy ledger.
/// </summary>
public struct DriveProgramInput {
    /// <summary>Monotonic simulation step index (mirrors <c>PowertrainStepRequest.StepIndex</c>).</summary>
    public long StepIndex;

    /// <summary>Step duration, s. <c>&lt;= 0</c> (paused) freezes residency/guard/sync timers.</summary>
    public float Dt;

    /// <summary>Candidate stator electrical frequency |f_e|, Hz.</summary>
    public float ElectricalHz;

    /// <summary>Drive torque request magnitude at the motor shaft, N·m (&gt;= 0).</summary>
    public float MotoringRequestNm;

    /// <summary>Regen torque request magnitude at the motor shaft, N·m (&gt;= 0).</summary>
    public float RegeneratingRequestNm;

    /// <summary>Normalized load estimate [0,1] (candidate point).</summary>
    public float Load01;

    /// <summary>
    /// Brake pedal fraction [0,1]. Only used to distinguish brake-demand regen (independent
    /// regenerating branch) from coast regen (coasting branch); never used to bypass safety.
    /// </summary>
    public float BrakePedal01;

    /// <summary>
    /// Carrier frequency actually resolved by the motor model on the previous step, Hz (0 when the
    /// inverter was not modulating). Used to make synchronization capture bounded and honest: a lock is
    /// only claimed after the *actual* carrier has reached the requested average ratio.
    /// </summary>
    public float PreviousResolvedCarrierHz;

    /// <summary>Absolute longitudinal ground speed, km/h (request.ForwardSpeedMs × 3.6).</summary>
    public float VehicleSpeedKphAbs;

    /// <summary>True when the vehicle speed input is finite/available (never treat missing as 0 km/h).</summary>
    public bool VehicleSpeedValid;

    /// <summary>Signed motor shaft speed, rpm.</summary>
    public float MechanicalRpm;

    /// <summary>Estimated DC-bus voltage, V.</summary>
    public float DcBusVoltageV;

    /// <summary>Motor base electrical frequency, Hz (working-region classification).</summary>
    public float BaseFrequencyHz;

    /// <summary>Hardware carrier lower limit, Hz.</summary>
    public float CarrierMinHz;

    /// <summary>Hardware carrier upper limit, Hz.</summary>
    public float CarrierMaxHz;

    /// <summary>Motor maximum speed, rad/s (0 = unknown; working-region classification).</summary>
    public float MaxSpeedRadPerSec;

    /// <summary>Inverter may modulate (HV closed, no fault).</summary>
    public bool HvReady;

    /// <summary>Facade interlock: traction torque permitted this step.</summary>
    public bool DrivePermitted;

    /// <summary>Whole-vehicle ground contact.</summary>
    public bool Grounded;

    /// <summary>Mechanical path engaged (gear/C0 path closed).</summary>
    public bool MechanicalPathEngaged;

    /// <summary>ABS active on a driven axle this step (forbids regen).</summary>
    public bool AbsActive;

    /// <summary>Mechanical shift in progress (forbids torque through the path).</summary>
    public bool ShiftInProgress;

    /// <summary>Upstream fault latch (safety must win over residency and stage transitions).</summary>
    public bool SafetyFault;
}

/// <summary>
/// Output of <see cref="TractionProgramController.BeginStep"/>: the modulation target the physical
/// motor model must execute this step. It is a command only — the model still clamps, slews and
/// settles torque/energy through the existing BeginStep/CommitStep path.
/// </summary>
public struct DriveProgramCommand {
    /// <summary>True when a compiled program is active and its stage commands the carrier.</summary>
    public bool Active;

    /// <summary>Active stage index into the compiled program.</summary>
    public int StageIndex;

    /// <summary>Active branch index (Motoring=0, Regenerating=1, Coasting=2).</summary>
    public int BranchIndex;

    /// <summary>Carrier relation of the active stage.</summary>
    public MotorCarrierRelation CarrierRelation;

    /// <summary>Carrier law of the active stage.</summary>
    public MotorCarrierLaw CarrierLaw;

    /// <summary>Requested carrier for fixed/curve stages, Hz. Synchronous stages use <see cref="PulseRatio"/>.</summary>
    public float RequestedCarrierHz;

    /// <summary>Synchronous pulse ratio q (carrier = q·|f_e|).</summary>
    public float PulseRatio;

    /// <summary>
    /// Synchronization state decided by the controller for this step. When <see cref="SynchronizationState.Locked"/>
    /// the model tracks <c>q·f_e</c> directly instead of running a carrier slew that would break the ratio.
    /// </summary>
    public SynchronizationState SynchronizationState;

    /// <summary>Inverter/excitation allowed (HV closed).</summary>
    public bool CarrierHardwareAvailable;

    /// <summary>Piecewise-carrier band upper edges (Hz), shared immutable array; null when unused.</summary>
    public float[] SegmentMaxElectricalHz;

    /// <summary>Piecewise-carrier band frequencies (Hz), shared immutable array; null when unused.</summary>
    public float[] SegmentCarrierHz;

    /// <summary>Piecewise-carrier band hysteresis, Hz.</summary>
    public float SegmentHysteresisHz;

    /// <summary>Program-declared audio crossfade duration for the published transition, s.</summary>
    public float AudioTransitionSeconds;

    /// <summary>Current schedule value on the compiled program axis (Hz or km/h).</summary>
    public float ScheduleValue;

    /// <summary>Reference modulation pattern of the active stage (shared immutable; null = legacy).</summary>
    public ModulationPattern? Pattern;

    /// <summary>Actual fold angle for a corner-fold stage (rad); 0 for other modes.</summary>
    public float FoldAngleRad;

    /// <summary>Carrier transition policy requested by the stage.</summary>
    public CarrierTransitionKind CarrierTransition;
}

/// <summary>
/// Read-only per-step snapshot of the program / stage / transition / synchronization state. Published
/// inside <see cref="ElectricDriveState"/> and forwarded to audio and diagnostics.
/// </summary>
public struct DriveProgramState {
    /// <summary>Observable program status (Legacy / Loaded / InvalidFallback / Limited).</summary>
    public DriveProgramStatus Status;

    /// <summary>Program id (shared immutable string), or null in the legacy path.</summary>
    public string ProgramId;

    /// <summary>Program content revision (FNV-1a of the source JSON): a reload changes it.</summary>
    public uint ProgramRevision;

    /// <summary>One-shot load/validation message for HUD/logs (shared string; null when clean).</summary>
    public string StatusMessage;

    /// <summary>Active branch id (null before the first dispatch).</summary>
    public string BranchId;

    /// <summary>Active stage id (null before the first dispatch).</summary>
    public string StageId;

    /// <summary>Acoustic map id consumed by the audio layer (never used to select a physical stage).</summary>
    public string AcousticMapId;

    /// <summary>Active branch index.</summary>
    public int BranchIndex;

    /// <summary>Active stage index.</summary>
    public int StageIndex;

    /// <summary>Step index this snapshot belongs to.</summary>
    public long StepIndex;

    /// <summary>Accumulated simulated program time, s (paused steps do not advance it).</summary>
    public float ProgramTimeSeconds;

    /// <summary>Mode requested by the driver/operating context (before realization).</summary>
    public ElectricOperatingMode RequestedOperatingMode;

    /// <summary>Effective mode after safety/interlock gating.</summary>
    public ElectricOperatingMode OperatingMode;

    /// <summary>Realized power flow from committed execution work (updated in CommitStep).</summary>
    public ElectricPowerFlow RealizedPowerFlow;

    /// <summary>Working region from the implemented electrical operating point.</summary>
    public ElectricPowerRegion PowerRegion;

    /// <summary>Signed rotation direction.</summary>
    public RotationDirection RotationDirection;

    /// <summary>Kind of the most recent transition (None = no transition yet).</summary>
    public TractionTransitionKind TransitionKind;

    /// <summary>Reason of the most recent transition.</summary>
    public TractionTransitionReason TransitionReason;

    /// <summary>Stage the last transition left (null before any transition).</summary>
    public string FromStageId;

    /// <summary>Stage the last transition entered (null before any transition).</summary>
    public string ToStageId;

    /// <summary>Progress of the published transition [0,1] (informational / audio crossfade).</summary>
    public float TransitionProgress;

    /// <summary>
    /// Program-declared audio crossfade duration for the published transition, s (only consumed by the
    /// audio layer; never drives the physical transition timing).
    /// </summary>
    public float AudioTransitionSeconds;

    /// <summary>Monotonic transition sequence number (0 = none yet).</summary>
    public uint TransitionSequence;

    /// <summary>Synchronization state of the active stage.</summary>
    public SynchronizationState SynchronizationState;

    /// <summary>Carrier relation of the active stage.</summary>
    public MotorCarrierRelation CarrierRelation;

    /// <summary>Carrier law of the active stage.</summary>
    public MotorCarrierLaw CarrierLaw;

    /// <summary>Carrier command source this step.</summary>
    public CarrierCommandSource CarrierSource;

    /// <summary>True when the inverter is modulating (a legal 0-Hz carrier is not "missing").</summary>
    public bool CarrierAvailable;

    /// <summary>True when the requested carrier was clamped by the hardware range.</summary>
    public bool CarrierLimited;

    /// <summary>Requested carrier before hardware clamps, Hz.</summary>
    public float RequestedCarrierHz;

    /// <summary>Actual resolved carrier, Hz (0 when not modulating).</summary>
    public float ResolvedCarrierHz;

    /// <summary>Requested pulse ratio q (synchronous stages; 0 otherwise).</summary>
    public float RequestedPulseRatio;

    /// <summary>Resolved carrier / electrical frequency (0 when f_e or carrier is unavailable).</summary>
    public float ResolvedPulseRatio;

    /// <summary>Unclamped V/f voltage request, V RMS line-to-line.</summary>
    public float VoltageRequestV;

    /// <summary>Available stator voltage from the DC bus (0.45·Vdc), V RMS line-to-line.</summary>
    public float AvailableVoltageV;

    /// <summary>True when <see cref="VoltageUtilization"/> has a valid denominator.</summary>
    public bool VoltageUtilizationAvailable;

    /// <summary>Voltage request / available voltage (can exceed 1; not clamped).</summary>
    public float VoltageUtilization;

    /// <summary>Inverter excitation enabled (HV closed).</summary>
    public bool ExcitationEnabled;

    /// <summary>True when safety/interlock gating (not the program) zeroed the torque this step.</summary>
    public bool SafetyOverride;

    // ---- TP4-TP6: schedule axis, requested vs effective stage, pattern / voltage capability ----

    /// <summary>Program schema version (1 = legacy-compatible; 2 = schedule/axis/stage-modulation).</summary>
    public int SchemaVersion;

    /// <summary>Schedule axis used to select entry regions and guards.</summary>
    public TractionScheduleAxis ScheduleAxis;

    /// <summary>Schedule axis unit text ("Hz" or "km/h"), for HUD/logs.</summary>
    public string ScheduleUnit;

    /// <summary>Current schedule value on <see cref="ScheduleAxis"/>.</summary>
    public float ScheduleValue;

    /// <summary>True when the schedule input (electrical Hz or ground speed) is available this step.</summary>
    public bool ScheduleInputValid;

    /// <summary>Stage requested by the schedule/transition logic before any execution fallback.</summary>
    public string RequestedStageId;

    /// <summary>Why the effective stage differs from the requested stage (null when equal).</summary>
    public string StageDivergenceReason;

    /// <summary>Normalized modulation kind of the effective stage.</summary>
    public ModulationKind ModulationKind;

    /// <summary>Reference modulation pattern of the effective stage (shared immutable).</summary>
    public ModulationPattern? Pattern;

    /// <summary>Pattern id (shared string).</summary>
    public string PatternId;

    /// <summary>Reference algorithm id.</summary>
    public ModulationAlgorithm ModulationAlgorithm;

    /// <summary>Phase-lock evidence level (distinct from average carrier locking).</summary>
    public PatternLockState PatternLock;

    /// <summary>Actual pulse number per bridge leg per electrical cycle.</summary>
    public int PulseNumber;

    /// <summary>Measured state transitions per bridge leg per electrical cycle.</summary>
    public int EdgesPerLegPerCycle;

    /// <summary>Actual switching edge rate per bridge leg, Hz (edges per leg per second).</summary>
    public float EdgesPerLegHz;

    /// <summary>Total three-leg switching edge rate, Hz.</summary>
    public float TotalEdgesHz;

    /// <summary>Shared electrical phase anchor, rad [0, 2π). Derived from signed f_e and simulation dt.</summary>
    public float ElectricalPhaseRad;

    /// <summary>Actual fold angle, rad (0 for non-fold modes and for the six-step terminal).</summary>
    public float FoldAngleRad;

    /// <summary>Unclamped V/f voltage demand (fundamental line-line RMS), V.</summary>
    public float VoltageDemandV;

    /// <summary>Fundamental line-line RMS capability of the executed modulation at this Vdc, V.</summary>
    public float AvailableFundamentalV;

    /// <summary>Actual fundamental line-line RMS used for flux/torque, V.</summary>
    public float ActualFundamentalV;

    /// <summary>Actual fundamental / (waveform-dependent unity capability) or 0 when unavailable.</summary>
    public float ModulationIndex;

    /// <summary>Non-zero when the requested modulation could not be executed exactly.</summary>
    public ModulationLimitReason ModulationLimit;

    /// <summary>True when the stage's fixed waveform amplitude is incompatible with the demand/flux.</summary>
    public bool VoltageIncompatible;

    /// <summary>Requested/executed carrier transition policy.</summary>
    public CarrierTransitionKind CarrierTransition;

    /// <summary>True once a stage has been dispatched.</summary>
    public readonly bool HasStage => StageId != null;
}

/// <summary>One bounded transition-log entry (simulation step/time, never wall clock).</summary>
public struct TractionTransitionEvent {
    public long StepIndex;
    public float ProgramTimeSeconds;
    public string FromStageId;
    public string ToStageId;
    public TractionTransitionKind Kind;
    public TractionTransitionReason Reason;
    public bool GuardSatisfied;
    public bool BlockedByMinHold;
    public bool CarrierLimited;
    public SynchronizationState SynchronizationState;
    public float ElectricalHz;
    public float ScheduleValue;
    public string PatternId;
    public ModulationKind ModulationKind;
    public bool VoltageIncompatible;
    public float RequestedCarrierHz;
    public float ResolvedCarrierHz;
}
