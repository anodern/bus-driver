namespace BusDriver.Core.Vehicle.Powertrain;

/// <summary>Selectable motor sound backend (config choice; physics is unaffected).</summary>
public enum MotorAudioModel : byte {
    /// <summary>Existing generic motor synth (<c>ElectricMotorFallbackSynth</c>).</summary>
    Generic = 0,

    /// <summary>VVVF / induction-motor synth fed by the electrical drive state.</summary>
    Vvvf = 1,
}

/// <summary>
/// Selectable motor drive model. This is a control/model choice, not an energy topology: the
/// powertrain kind remains <see cref="PowertrainKind.BatteryElectric"/> or
/// <see cref="PowertrainKind.ParallelHybrid"/>.
/// </summary>
public enum MotorDriveModel : byte {
    /// <summary>Existing generic PMSM-like efficiency/torque-response model (no electrical state).</summary>
    Generic = 0,

    /// <summary>Three-phase induction motor with a simplified average V/f (constant V/f below base
    /// frequency, field weakening above it, slip-based torque estimate).</summary>
    ImVvvf = 1,
}

/// <summary>Carrier / modulation description published by the drive model for diagnostics and audio.</summary>
public enum MotorModulationMode : byte {
    /// <summary>No modulation model (generic drive model).</summary>
    None = 0,

    /// <summary>Fixed switching frequency.</summary>
    FixedCarrier = 1,

    /// <summary>Synchronous PWM: switching frequency is an integer pulse ratio times the fundamental.</summary>
    SynchronousPwm = 2,

    /// <summary>Segmented carrier: a few discrete carrier bands selected by fundamental frequency.</summary>
    SegmentedCarrier = 3,

    /// <summary>Program asynchronous carrier curve: carrier is a function of the fundamental frequency.</summary>
    AsynchronousCurve = 4,

    /// <summary>Single-pulse / square-wave six-step terminal (no triangular carrier).</summary>
    SixStep = 5,

    /// <summary>Reference corner-folded six-step (no triangular carrier; fold angle parameterized).</summary>
    CornerFold = 6,
}

/// <summary>Provenance of the published stator-current estimate.</summary>
public enum MotorCurrentProvenance : byte {
    /// <summary>No current model / not published (generic drive model, missing excitation state).</summary>
    Unavailable = 0,

    /// <summary>Estimated from the average model (torque/flux/slip approximation, not measured).</summary>
    Estimated = 1,

    /// <summary>Produced by a model that represents the stator current explicitly (reserved).</summary>
    Modeled = 2,
}

/// <summary>
/// Per-step electrical state of the traction motor. Published through
/// <see cref="PowertrainProposal.Drive"/> / <see cref="PowertrainStepResult.Drive"/> and consumed by
/// diagnostics and the audio layer. All quantities are average-model estimates (except where a
/// provenance tag says otherwise); they never feed back into the torque/energy decisions.
/// </summary>
public struct ElectricDriveState {
    /// <summary>True when an electrical model produced this state (generic drive models may set false).</summary>
    public bool Available;

    /// <summary>Drive model that produced the state.</summary>
    public MotorDriveModel Model;

    /// <summary>Motor pole pairs (0 when unknown).</summary>
    public int PolePairs;

    /// <summary>
    /// Stator electrical frequency estimate, Hz (&gt;= 0). Includes the slip frequency; for reverse
    /// rotation it is the magnitude while <see cref="Slip"/> keeps the motoring/regen sign.
    /// </summary>
    public float ElectricalFrequencyHz;

    /// <summary>Slip (per-unit of synchronous speed): positive when motoring, negative when regen.</summary>
    public float Slip;

    /// <summary>Estimated stator voltage, V RMS line-to-line.</summary>
    public float StatorVoltageV;

    /// <summary>Air-gap flux estimate, per-unit of the base-flux point (1.0 at/base below base speed).</summary>
    public float FluxPerUnit;

    /// <summary>Commanded carrier / switching frequency, Hz (0 when not modulated).</summary>
    public float CarrierFrequencyHz;

    /// <summary>Modulation scheme currently commanded.</summary>
    public MotorModulationMode Modulation;

    /// <summary>True while the inverter is enabled and the machine is excited (HV closed + no fault).</summary>
    public bool ExcitationEnabled;

    /// <summary>Normalized load estimate [0,1] used by audio (|torque| / continuous or |power| / peak).</summary>
    public float Load01;

    /// <summary>Stator current estimate, A RMS; valid only when <see cref="CurrentProvenance"/> is not Unavailable.</summary>
    public float StatorCurrentArms;

    /// <summary>Provenance of <see cref="StatorCurrentArms"/>.</summary>
    public MotorCurrentProvenance CurrentProvenance;

    /// <summary>Extra VVVF-specific loss (iron, carrier/switching), kW, added to the existing motor/DC ledger.</summary>
    public float ExtraLossKw;

    /// <summary>
    /// Working region determined from the implemented operating point (voltage/flux/speed), never from
    /// the stage id alone. Generic drive models leave this Unknown.
    /// </summary>
    public ElectricPowerRegion PowerRegion;

    /// <summary>Signed rotation direction (reverse is a direction, not a regen mode).</summary>
    public RotationDirection RotationDirection;

    /// <summary>Requested carrier before hardware range clamps, Hz (program target or legacy target).</summary>
    public float RequestedCarrierHz;

    /// <summary>True when the requested carrier was clamped by the hardware range.</summary>
    public bool CarrierLimited;

    /// <summary>Requested synchronous pulse ratio q (0 for asynchronous stages).</summary>
    public float RequestedPulseRatio;

    /// <summary>Resolved carrier / electrical frequency (0 when unavailable).</summary>
    public float ResolvedPulseRatio;

    /// <summary>Unclamped V/f voltage request, V RMS line-to-line.</summary>
    public float VoltageRequestV;

    /// <summary>Available stator voltage from the DC bus (0.45·Vdc), V RMS line-to-line.</summary>
    public float AvailableVoltageV;

    /// <summary>True when <see cref="VoltageUtilization"/> has a valid denominator.</summary>
    public bool VoltageUtilizationAvailable;

    /// <summary>Voltage request / available voltage; may exceed 1 and is never clamped to 1.</summary>
    public float VoltageUtilization;

    /// <summary>
    /// Drive-program / stage / synchronization snapshot. In the legacy path it carries
    /// <see cref="DriveProgramStatus.Legacy"/> plus the legacy carrier description, so consumers never
    /// have to guess whether a 0-Hz carrier is legal or missing.
    /// </summary>
    public DriveProgramState Program;
}
