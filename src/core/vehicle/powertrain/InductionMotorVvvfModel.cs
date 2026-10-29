using System;

namespace BusDriver.Core.Vehicle.Powertrain;

/// <summary>
/// Engine-independent average model of a three-phase induction motor fed by a simplified V/f inverter
/// (P4 / VVVF + TP2 traction-program execution). Every quantity is a quasi-static estimate: there is
/// no field solve, no per-switch physics and no PWM waveform — only the average electrical operating
/// point plus a carrier-frequency command used by diagnostics and the VVVF audio backend.
///
/// <para><b>Measurement axis</b>: motor shaft. Inputs are torques (N·m), shaft speed (rad/s) and the
/// DC-bus voltage (V). Outputs are a per-step <see cref="StepResult"/>: drive/regen boundary scales,
/// the VVVF-only extra loss and an <see cref="ElectricDriveState"/> snapshot.</para>
///
/// <para><b>Formulas</b> (all intermediate values are clamped and kept finite):</para>
/// <list type="bullet">
/// <item>Rotor mechanical frequency: <c>f_rotor = |omega| · PolePairs / (2π)</c>.</item>
/// <item>Per-unit torque demand: <c>Tq = clamp(max(driveReq, regenReq) / PeakTorque, 0, 1)</c>.</item>
/// <item>Slip estimate: <c>|slip| = clamp(RatedSlip · (Tq / 0.6), 0, BreakdownSlip)</c>; positive while
/// motoring, negative while regenerating.</item>
/// <item>Electrical frequency: <c>f_e = f_rotor / (1 - slip)</c> plus a low-speed/standstill
/// excitation term <c>|slip| · BaseFrequency</c> blended in below
/// <see cref="StandstillExcitationBlendRotorHz"/> of rotor frequency, so a stationary machine still
/// publishes a non-zero exciting frequency instead of a false 0 Hz.</item>
/// <item>V/f: below base frequency <c>V = BaseVoltage · f_e / BaseFrequency</c> (constant V/f), above
/// it <c>V = BaseVoltage</c> (field weakening); in both cases <c>V</c> is capped at
/// <c>0.45 · DC bus</c> (line-to-line RMS). The unclamped request and available voltage are published
/// separately, and <c>VoltageUtilization = request / available</c> may exceed 1.</item>
/// <item>Flux: <c>fluxPu = (V / f_e) / (BaseVoltage / BaseFrequency)</c>, clamped to
/// [0.1, 1.2].</item>
/// <item>Slip derate: full torque boundary up to a knee, then a linear collapse to 0 at
/// <c>BreakdownSlip</c>; the drive/regen scales are <c>clamp(fluxPu² · derate, 0, 1)</c>.</item>
/// <item>Iron loss: <c>IronLossKwAtBase · (f_e / BaseFrequency)^1.5 · fluxPu²</c>. Switching loss:
/// <c>SwitchingLossKwAtNominalCarrier · (carrier / CarrierNominal) · currentPu²</c>, where
/// <c>currentPu = clamp(Tq / fluxPu, 0, 1.5)</c> is the same normalized quantity used for the stator
/// current estimate. Only iron + switching loss is reported: the generic motor model already owns the
/// copper/conversion loss, so this must not be double counted.</item>
/// <item>Load: <c>Load01 = clamp(max(|request| / PeakTorque, |T · omega| / 1000 / PeakPower), 0, 1)</c>.</item>
/// </list>
///
/// <para><b>Carrier state machine</b>. Without a drive program (legacy path, unchanged): fixed
/// (<c>clamp(CarrierNominalHz, min, max)</c>), synchronous
/// (<c>clamp(SynchronousPulseRatio · f_e, min, max)</c>) or segmented (three bands selected at
/// <c>SegmentEdgeLowHz</c> / <c>SegmentEdgeHighHz</c> with ±<c>SegmentHysteresisHz</c>). With a drive
/// program (<see cref="DriveProgramCommand.Active"/>), the program stage is the single authority for
/// the carrier relation/law/target: fixed, curve, piecewise (stateful bands) or synchronous pulse
/// ratio. A locked synchronous carrier tracks <c>q·f_e</c> directly (no slew that would break the
/// ratio); a clamped target is reported as <see cref="DriveProgramState.CarrierLimited"/> and never as
/// an exact q. Legacy synchronous mode keeps the old slew/clamp approximation and is tagged
/// <see cref="SynchronizationState.LegacyApproximation"/>.</para>
///
/// <para><b>Determinism</b>: only the caller-supplied <c>dt</c> and inputs advance state. No wall
/// clock, randomness, IO, <c>System.Console</c> or static mutable state; <see cref="Step"/> does not
/// allocate managed memory (it reuses one internal result object).</para>
/// </summary>
public sealed class InductionMotorVvvfModel {
    /// <summary>
    /// Reference peak torque used when the model is built from an <see cref="InductionMotorDefinition"/>
    /// only. It matches <see cref="ElectricMotorDefinition.PeakTorqueNm"/>'s dev-profile default; the
    /// <see cref="ElectricMotorDefinition"/> constructor overload supplies the profile's real rating
    /// and should be preferred by the adapter.
    /// </summary>
    public const float FallbackPeakTorqueNm = 2400f;

    /// <summary>
    /// Reference peak power used when the model is built from an <see cref="InductionMotorDefinition"/>
    /// only (matches <see cref="ElectricMotorDefinition.PeakPowerKw"/>'s dev-profile default).
    /// </summary>
    public const float FallbackPeakPowerKw = 250f;

    /// <summary>
    /// Rotor mechanical frequency (Hz) below which the standstill excitation frequency is blended into
    /// the electrical-frequency estimate; above it the pure synchronous estimate is used.
    /// </summary>
    public const float StandstillExcitationBlendRotorHz = 8f;

    /// <summary>Fraction of the reference peak torque at which the machine sits at <c>RatedSlip</c>.</summary>
    const float RatedSlipTorqueFraction = 0.6f;

    /// <summary>DC-bus utilization assumed to be available as line-to-line RMS stator voltage.</summary>
    const float DcBusVoltageUtilization = 0.45f;

    /// <summary>Lower flux clamp (a de-fluxed machine still has a small estimate).</summary>
    const float MinFluxPu = 0.1f;

    /// <summary>Upper flux clamp (saturation headroom above the base-flux point).</summary>
    const float MaxFluxPu = 1.2f;

    /// <summary>Upper clamp on the normalized stator current (magnetizing + load estimate).</summary>
    const float MaxCurrentPu = 1.5f;

    /// <summary>
    /// Numerical guard on |slip|: the synchronous denominator <c>1 - slip</c> must stay positive even
    /// for a nonsensical <c>BreakdownSlip</c> configuration.
    /// </summary>
    const float MaxSlipGuardPu = 0.95f;

    const float Epsilon = 1e-6f;
    const float MinSynchronousDenominator = 0.05f;

    const int BandLow = 0;
    const int BandMid = 1;
    const int BandHigh = 2;

    readonly InductionMotorDefinition _definition;
    readonly float _referencePeakTorqueNm;
    readonly float _referencePeakPowerKw;
    readonly float _maxSpeedRadPerSec;
    readonly StepResult _result = new();

    float _carrierHz;
    double _electricalPhaseRad;
    int _segmentBand;
    int _programStageIndex = -1;
    int _programSegmentBand;

    /// <summary>
    /// Build the model from the induction-motor parameters alone. Because an
    /// <see cref="InductionMotorDefinition"/> has no torque/power rating, per-unit normalization falls
    /// back to <see cref="FallbackPeakTorqueNm"/> / <see cref="FallbackPeakPowerKw"/>; prefer
    /// <see cref="InductionMotorVvvfModel(ElectricMotorDefinition)"/> when the profile's real rating is
    /// available.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> is null.</exception>
    public InductionMotorVvvfModel(InductionMotorDefinition definition)
        : this(definition, FallbackPeakTorqueNm, FallbackPeakPowerKw, 0f) { }

    /// <summary>
    /// Build the model from the owning motor definition, which supplies both the induction parameters
    /// and the reference peak torque/power used for per-unit normalization. A missing
    /// <see cref="ElectricMotorDefinition.Induction"/> falls back to a fresh
    /// <see cref="InductionMotorDefinition"/> (dev-profile defaults) instead of throwing.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="motorDefinition"/> is null.</exception>
    public InductionMotorVvvfModel(ElectricMotorDefinition motorDefinition)
        : this(InductionOf(motorDefinition), PeakTorqueOf(motorDefinition), PeakPowerOf(motorDefinition),
               MaxSpeedRadOf(motorDefinition)) { }

    InductionMotorVvvfModel(InductionMotorDefinition definition, float peakTorqueNm, float peakPowerKw,
                            float maxSpeedRadPerSec) {
        _definition = definition ?? throw new ArgumentNullException(nameof(definition));
        _referencePeakTorqueNm = PositiveOr(peakTorqueNm, FallbackPeakTorqueNm);
        _referencePeakPowerKw = PositiveOr(peakPowerKw, FallbackPeakPowerKw);
        _maxSpeedRadPerSec = float.IsFinite(maxSpeedRadPerSec) && maxSpeedRadPerSec > 0f
            ? maxSpeedRadPerSec
            : 0f;
        Reset();
    }

    static InductionMotorDefinition InductionOf(ElectricMotorDefinition motorDefinition) {
        if (motorDefinition == null) {
            throw new ArgumentNullException(nameof(motorDefinition));
        }

        return motorDefinition.Induction ?? new InductionMotorDefinition();
    }

    static float PeakTorqueOf(ElectricMotorDefinition motorDefinition) => motorDefinition.PeakTorqueNm;

    static float PeakPowerOf(ElectricMotorDefinition motorDefinition) => motorDefinition.PeakPowerKw;

    static float MaxSpeedRadOf(ElectricMotorDefinition motorDefinition) {
        float rpm = motorDefinition.MaxSpeedRpm;
        return float.IsFinite(rpm) && rpm > 0f ? rpm * (2f * MathF.PI) / 60f : 0f;
    }

    /// <summary>Induction-motor parameters this model was built from.</summary>
    public InductionMotorDefinition Definition => _definition;

    /// <summary>Pure candidate operating point (no carrier/state advance).</summary>
    public struct CandidatePoint {
        /// <summary>Estimated stator electrical frequency |f_e|, Hz.</summary>
        public float ElectricalFrequencyHz;

        /// <summary>Estimated slip (positive = motoring, negative = regen).</summary>
        public float Slip;

        /// <summary>Normalized load estimate [0,1].</summary>
        public float Load01;

        /// <summary>Estimated flux per unit (of the base-flux point).</summary>
        public float FluxPerUnit;

        /// <summary>Unclamped V/f voltage request, V.</summary>
        public float VoltageRequestV;

        /// <summary>Available stator voltage (0.45·Vdc), V.</summary>
        public float AvailableVoltageV;
    }

    /// <summary>
    /// Compute the candidate electrical point for the program controller without advancing any model
    /// state (design §6: the candidate point is a pure calculation). Uses exactly the same formulas as
    /// <see cref="Step(float,float,float,float,float,bool,bool,bool,in DriveProgramCommand)"/>, so the
    /// command and the executed point agree.
    /// </summary>
    public CandidatePoint EstimateOperatingPoint(float motorOmegaRadPerSec, float driveRequestNm,
                                                 float regenRequestNm, float dcBusVoltageV) {
        PointEstimate point = ComputePoint(motorOmegaRadPerSec, driveRequestNm, regenRequestNm,
                                           dcBusVoltageV);
        return new CandidatePoint {
            ElectricalFrequencyHz = point.ElectricalHz,
            Slip = point.Slip,
            Load01 = point.Load01,
            FluxPerUnit = point.FluxPu,
            VoltageRequestV = point.VfVoltageV,
            AvailableVoltageV = point.VoltageLimitV,
        };
    }

    /// <summary>
    /// One step of the average model. The returned instance is owned by the model and is overwritten by
    /// the next <see cref="Step"/> call (this keeps <see cref="Step"/> allocation-free); copy
    /// <see cref="State"/> and the scale fields if a caller needs to retain a snapshot.
    /// </summary>
    public sealed class StepResult {
        /// <summary>Multiplier [0,1] the controller applies to the drive torque boundary this step.</summary>
        public float DriveTorqueScale;

        /// <summary>Multiplier [0,1] the controller applies to the regen torque boundary this step.</summary>
        public float RegenTorqueScale;

        /// <summary>VVVF-only extra loss (iron + switching) for this step, kW (&gt;= 0).</summary>
        public float ExtraLossKw;

        /// <summary>Electrical state estimate for this step (always <c>Available = true</c> here).</summary>
        public ElectricDriveState State;
    }

    /// <summary>
    /// Restore the initial carrier state (lowest segmented band, clamped nominal carrier), clear the
    /// program carrier band state and clear the published result. Calling <see cref="Reset"/> between
    /// identical input sequences makes the output sequence reproducible bit-for-bit.
    /// </summary>
    public void Reset() {
        _carrierHz = 0f;
        _electricalPhaseRad = 0.0;
        _segmentBand = BandLow;
        _programStageIndex = -1;
        _programSegmentBand = BandLow;
        float minHz = CarrierMin(_definition);
        float maxHz = CarrierMax(_definition);
        _carrierHz = Math.Clamp(NonNegative(_definition.CarrierNominalHz), minHz, maxHz);
        if (!float.IsFinite(_carrierHz)) {
            _carrierHz = minHz;
        }

        _result.DriveTorqueScale = 0f;
        _result.RegenTorqueScale = 0f;
        _result.ExtraLossKw = 0f;
        _result.State = new ElectricDriveState {
            Available = true,
            Model = MotorDriveModel.ImVvvf,
            PolePairs = _definition.PolePairs > 0 ? _definition.PolePairs : 0,
            ElectricalFrequencyHz = 0f,
            Slip = 0f,
            StatorVoltageV = 0f,
            FluxPerUnit = MinFluxPu,
            CarrierFrequencyHz = 0f,
            Modulation = MotorModulationMode.None,
            ExcitationEnabled = false,
            Load01 = 0f,
            StatorCurrentArms = 0f,
            CurrentProvenance = MotorCurrentProvenance.Unavailable,
            ExtraLossKw = 0f,
            PowerRegion = ElectricPowerRegion.Unknown,
            RotationDirection = RotationDirection.Standstill,
        };
    }

    /// <summary>
    /// Advance the electrical model by <paramref name="dt"/> seconds using the legacy carrier mode
    /// from <see cref="InductionMotorDefinition.CarrierMode"/> (no drive program).
    /// </summary>
    public StepResult Step(float dt, float motorOmegaRadPerSec, float driveRequestNm, float regenRequestNm,
                           float dcBusVoltageV, bool hvReady, bool drivePermitted, bool grounded) =>
        Step(dt, motorOmegaRadPerSec, driveRequestNm, regenRequestNm, dcBusVoltageV, hvReady,
             drivePermitted, grounded, default);

    /// <summary>
    /// Advance the electrical model by <paramref name="dt"/> seconds and execute the drive-program
    /// carrier command (TP2). Parameters as in the legacy overload;
    /// <paramref name="command"/> with <see cref="DriveProgramCommand.Active"/> = false keeps the exact
    /// legacy behaviour.
    /// </summary>
    /// <param name="dt">Step duration, s. <c>&lt;= 0</c> or non-finite freezes carrier state, reports no
    /// excitation and returns zero scales / zero extra loss.</param>
    /// <param name="motorOmegaRadPerSec">Motor shaft angular velocity, rad/s (sign = rotation direction;
    /// the electrical frequency uses the magnitude).</param>
    /// <param name="driveRequestNm">Drive torque request magnitude, N·m (&lt;= 0 / non-finite = 0).</param>
    /// <param name="regenRequestNm">Regen torque request magnitude, N·m (&lt;= 0 / non-finite = 0).</param>
    /// <param name="dcBusVoltageV">Actual DC-bus voltage, V. Non-positive/non-finite falls back to
    /// <see cref="InductionMotorDefinition.DcBusNominalV"/>.</param>
    /// <param name="hvReady">HV bus closed / READY (inverter may modulate and excite the machine).</param>
    /// <param name="drivePermitted">Facade interlock: traction torque permitted this step.</param>
    /// <param name="grounded">Whole-vehicle ground contact (no boundary torque while airborne).</param>
    /// <param name="command">Drive-program stage/carrier command for this step.</param>
    public StepResult Step(float dt, float motorOmegaRadPerSec, float driveRequestNm, float regenRequestNm,
                           float dcBusVoltageV, bool hvReady, bool drivePermitted, bool grounded,
                           in DriveProgramCommand command) {
        InductionMotorDefinition def = _definition;
        bool dtValid = float.IsFinite(dt) && dt > 0f;
        float omega = float.IsFinite(motorOmegaRadPerSec) ? motorOmegaRadPerSec : 0f;
        float driveRequest = Magnitude(driveRequestNm);
        float regenRequest = Magnitude(regenRequestNm);

        int polePairs = def.PolePairs > 0 ? def.PolePairs : 0;
        float baseFrequencyHz = MathF.Max(1e-3f, NonNegative(def.BaseFrequencyHz));

        float referencePeakTorqueNm = MathF.Max(1e-3f, _referencePeakTorqueNm);
        float referencePeakPowerKw = MathF.Max(1e-3f, _referencePeakPowerKw);

        PointEstimate point = ComputePoint(motorOmegaRadPerSec, driveRequestNm, regenRequestNm,
                                           dcBusVoltageV);
        if (command.Active && command.Pattern != null &&
            command.Pattern.Kind != ModulationKind.LegacyCarrier) {
            return StepWithReferencePattern(dt, omega, dcBusVoltageV, hvReady, drivePermitted,
                                            grounded, in command, in point, polePairs);
        }

        float electricalHz = point.ElectricalHz;
        float fluxPu = point.FluxPu;
        float driveSlip = point.DriveSlip;
        float regenSlip = point.RegenSlip;
        float ratedSlip = point.RatedSlip;
        float breakdownSlip = point.BreakdownSlip;

        // ---- Carrier command (state advances only while the inverter modulates on a live step). ----
        bool hvModulating = hvReady && dtValid;
        bool legacyMode = def.CarrierMode is MotorModulationMode.FixedCarrier
            or MotorModulationMode.SynchronousPwm
            or MotorModulationMode.SegmentedCarrier;
        bool programActive = command.Active;
        bool carrierAvailable = hvReady && (programActive || legacyMode);

        float requestedCarrierHz = 0f;
        bool carrierLimited = false;
        MotorCarrierRelation relation = MotorCarrierRelation.NotApplicable;
        MotorCarrierLaw law = MotorCarrierLaw.NotApplicable;
        CarrierCommandSource carrierSource = CarrierCommandSource.None;
        SynchronizationState synchronization = SynchronizationState.NotApplicable;
        MotorModulationMode modulation = MotorModulationMode.None;

        if (programActive) {
            relation = command.CarrierRelation;
            law = command.CarrierLaw;
            carrierSource = hvReady ? CarrierCommandSource.Program : CarrierCommandSource.None;
            modulation = hvReady ? ModulationFor(relation, law) : MotorModulationMode.None;
            synchronization = command.SynchronizationState;
            if (hvModulating) {
                AdvanceProgramCarrier(def, dt, electricalHz, in command, out requestedCarrierHz,
                                      out carrierLimited);
            } else {
                requestedCarrierHz = ProgramRequestedCarrier(in command, electricalHz);
                if (!hvReady) {
                    carrierLimited = false;
                }
            }
        } else if (legacyMode) {
            relation = def.CarrierMode == MotorModulationMode.SynchronousPwm
                ? MotorCarrierRelation.Synchronous
                : MotorCarrierRelation.Asynchronous;
            law = def.CarrierMode == MotorModulationMode.SegmentedCarrier
                ? MotorCarrierLaw.Piecewise
                : MotorCarrierLaw.Fixed;
            carrierSource = hvReady ? CarrierCommandSource.LegacyDefinition : CarrierCommandSource.None;
            modulation = hvReady ? def.CarrierMode : MotorModulationMode.None;
            if (def.CarrierMode == MotorModulationMode.SynchronousPwm) {
                synchronization = SynchronizationState.LegacyApproximation;
            }

            if (hvModulating) {
                AdvanceLegacyCarrier(def, dt, electricalHz, out requestedCarrierHz, out carrierLimited);
            } else {
                requestedCarrierHz = _carrierHz;
            }
        }

        // A paused/interlocked step still reports the current (frozen) carrier command; only a missing
        // HV bus disables modulation outright.
        float carrierHz = carrierAvailable ? _carrierHz : 0f;
        if (!carrierAvailable) {
            modulation = MotorModulationMode.None;
            synchronization = SynchronizationState.NotApplicable;
        }

        float requestedPulseRatio = relation == MotorCarrierRelation.Synchronous
            ? (programActive ? NonNegative(command.PulseRatio) : NonNegative(def.SynchronousPulseRatio))
            : 0f;
        float resolvedPulseRatio = electricalHz > 0.1f && carrierHz > 0f
            ? carrierHz / electricalHz
            : 0f;

        float voltageUtilization = point.VoltageLimitV > 1e-3f
            ? point.VfVoltageV / point.VoltageLimitV
            : 0f;
        bool voltageUtilizationAvailable = point.VoltageLimitV > 1e-3f &&
                                          float.IsFinite(voltageUtilization);
        ElectricPowerRegion powerRegion = ClassifyPowerRegion(
            point, omega, baseFrequencyHz, hvReady, _maxSpeedRadPerSec);
        RotationDirection rotation = omega > 0.1f
            ? RotationDirection.Forward
            : omega < -0.1f
                ? RotationDirection.Reverse
                : RotationDirection.Standstill;

        // ---- Boundary scales: only with HV ready, drive permitted, on the ground and a live step. ----
        bool torqueAuthorized = hvReady && drivePermitted && grounded && dtValid;
        float driveTorqueScale = 0f;
        float regenTorqueScale = 0f;
        if (torqueAuthorized) {
            float fluxSquared = fluxPu * fluxPu;
            driveTorqueScale = Math.Clamp(fluxSquared * DerateFromSlip(driveSlip, ratedSlip, breakdownSlip), 0f, 1f);
            regenTorqueScale = Math.Clamp(fluxSquared * DerateFromSlip(regenSlip, ratedSlip, breakdownSlip), 0f, 1f);
        }

        // ---- VVVF-only extra loss (iron + switching; copper/conversion stays in ElectricMotorModel). ----
        float extraLossKw = 0f;
        bool inverterActive = hvReady && drivePermitted && dtValid;
        if (inverterActive) {
            float currentPu = StatorCurrentPu(point.TorquePu, fluxPu);
            float frequencyPu = electricalHz / baseFrequencyHz;
            float ironLossKw = NonNegative(def.IronLossKwAtBase) *
                               MathF.Pow(MathF.Max(0f, frequencyPu), 1.5f) *
                               fluxPu * fluxPu;
            float nominalCarrierHz = MathF.Max(1f, NonNegative(def.CarrierNominalHz));
            float switchingLossKw = NonNegative(def.SwitchingLossKwAtNominalCarrier) *
                                    (carrierHz / nominalCarrierHz) *
                                    currentPu * currentPu;
            extraLossKw = ironLossKw + switchingLossKw;
            if (!float.IsFinite(extraLossKw) || extraLossKw < 0f) {
                extraLossKw = 0f;
            }
        }

        // ---- Stator-current estimate (magnetizing + load approximation, provenance-tagged). ----
        float statorCurrentArms = 0f;
        MotorCurrentProvenance currentProvenance = MotorCurrentProvenance.Unavailable;
        if (def.EstimateStatorCurrent) {
            statorCurrentArms = NonNegative(def.StatorCurrentReferenceArms) *
                                StatorCurrentPu(point.TorquePu, fluxPu);
            if (!float.IsFinite(statorCurrentArms) || statorCurrentArms < 0f) {
                statorCurrentArms = 0f;
            }

            currentProvenance = MotorCurrentProvenance.Estimated;
        }

        DriveProgramState programState = default;
        programState.Status = DriveProgramStatus.Legacy;
        programState.CarrierRelation = relation;
        programState.CarrierLaw = law;
        programState.CarrierSource = carrierSource;
        programState.CarrierAvailable = carrierAvailable && modulation != MotorModulationMode.None;
        programState.CarrierLimited = carrierLimited;
        programState.RequestedCarrierHz = requestedCarrierHz;
        programState.ResolvedCarrierHz = carrierHz;
        programState.RequestedPulseRatio = requestedPulseRatio;
        programState.ResolvedPulseRatio = resolvedPulseRatio;
        programState.SynchronizationState = synchronization;
        programState.VoltageRequestV = point.VfVoltageV;
        programState.AvailableVoltageV = point.VoltageLimitV;
        programState.VoltageUtilizationAvailable = voltageUtilizationAvailable;
        programState.VoltageUtilization = voltageUtilizationAvailable ? voltageUtilization : 0f;
        programState.PowerRegion = powerRegion;
        programState.RotationDirection = rotation;
        programState.ExcitationEnabled = hvModulating;

        _result.DriveTorqueScale = driveTorqueScale;
        _result.RegenTorqueScale = regenTorqueScale;
        _result.ExtraLossKw = extraLossKw;
        _result.State = new ElectricDriveState {
            Available = true,
            Model = MotorDriveModel.ImVvvf,
            PolePairs = polePairs,
            ElectricalFrequencyHz = electricalHz,
            Slip = point.Slip,
            StatorVoltageV = point.StatorVoltageV,
            FluxPerUnit = fluxPu,
            CarrierFrequencyHz = carrierHz,
            Modulation = modulation,
            ExcitationEnabled = hvModulating,
            Load01 = point.Load01,
            StatorCurrentArms = statorCurrentArms,
            CurrentProvenance = currentProvenance,
            ExtraLossKw = extraLossKw,
            PowerRegion = powerRegion,
            RotationDirection = rotation,
            RequestedCarrierHz = requestedCarrierHz,
            CarrierLimited = carrierLimited,
            RequestedPulseRatio = requestedPulseRatio,
            ResolvedPulseRatio = resolvedPulseRatio,
            VoltageRequestV = point.VfVoltageV,
            AvailableVoltageV = point.VoltageLimitV,
            VoltageUtilizationAvailable = voltageUtilizationAvailable,
            VoltageUtilization = voltageUtilizationAvailable ? voltageUtilization : 0f,
            Program = programState,
        };
        return _result;
    }

    /// <summary>
    /// Execute a schema-v2 reference modulation pattern: stage waveform capability sets the actual
    /// fundamental voltage/flux (not just a UI field), carrier applicability and event rates are
    /// published, and the shared electrical phase is integrated from signed f_e. The averaged torque/
    /// loss path still uses this single BeginStep step; CommitStep remains the only energy ledger.
    /// </summary>
    StepResult StepWithReferencePattern(float dt, float omega, float dcBusVoltageV, bool hvReady,
                                        bool drivePermitted, bool grounded,
                                        in DriveProgramCommand command, in PointEstimate point,
                                        int polePairs) {
        InductionMotorDefinition def = _definition;
        bool dtValid = float.IsFinite(dt) && dt > 0f;
        float baseFrequencyHz = MathF.Max(1e-3f, NonNegative(def.BaseFrequencyHz));
        float baseVoltageV = NonNegative(def.BaseVoltageV);
        float baseFluxRatio = MathF.Max(baseVoltageV / baseFrequencyHz, Epsilon);
        float busVoltageV = float.IsFinite(dcBusVoltageV) && dcBusVoltageV > 0f
            ? dcBusVoltageV
            : MathF.Max(1e-3f, NonNegative(def.DcBusNominalV));
        ModulationPattern pattern = command.Pattern!;
        float foldAngle = float.IsFinite(command.FoldAngleRad)
            ? Math.Clamp(command.FoldAngleRad, 0f, ModulationReference.MaxCornerFoldAngleRad)
            : 0f;
        float electricalHz = point.ElectricalHz;
        float demandV = point.VfVoltageV;

        // ---- Voltage/flux capability of the actual waveform ----
        float capabilityRatio = pattern.FundamentalRatioAt(foldAngle);
        if (pattern.VoltageLaw == ModulationVoltageLaw.LinearSineTriangle) {
            // Reference linear sine-triangle capability must not exceed its theoretical limit even if
            // a coarse sampled synchronous pattern measures slightly above it.
            capabilityRatio = MathF.Min(capabilityRatio, ModulationReference.SineTriangleLinearRatio);
        }

        float capabilityV = MathF.Max(0f, capabilityRatio * busVoltageV);
        var limit = ModulationLimitReason.None;
        float actualV;
        bool incompatible = false;
        switch (pattern.VoltageLaw) {
            case ModulationVoltageLaw.SixStepFixed:
            case ModulationVoltageLaw.CornerFoldFixed:
                // A fixed waveform amplitude is imposed by Vdc; it is not scaled down to fake a low
                // V/f demand. The compatibility criterion is physical: the resulting flux must stay
                // inside the machine limit. If it would over-flux, report incompatibility (the
                // controller falls back); the voltage itself is not silently reduced.
                actualV = capabilityV;
                if (demandV > actualV + 1e-3f) {
                    limit |= ModulationLimitReason.VoltageLimitedFieldWeakening;
                }

                break;
            default:
                actualV = MathF.Min(demandV, capabilityV);
                if (demandV > capabilityV + 1e-3f) {
                    limit |= ModulationLimitReason.VoltageLimitedFieldWeakening;
                }

                break;
        }

        float rawFluxPu = (actualV / MathF.Max(electricalHz, Epsilon)) / baseFluxRatio;
        if (!float.IsFinite(rawFluxPu)) {
            rawFluxPu = MinFluxPu;
        }

        if (pattern.VoltageLaw is ModulationVoltageLaw.SixStepFixed or ModulationVoltageLaw.CornerFoldFixed) {
            if (rawFluxPu > MaxFluxPu + 1e-3f) {
                incompatible = true;
                limit |= ModulationLimitReason.VoltageDemandIncompatible;
            }
        }

        float fluxPu = Math.Clamp(rawFluxPu, MinFluxPu, MaxFluxPu);

        bool hvModulating = hvReady && dtValid;
        // ---- Carrier / event reference ----
        bool carrierApplicable = pattern.CarrierApplicable;
        bool carrierAvailable = hvReady && carrierApplicable;
        float requestedCarrierHz = 0f;
        float carrierHz = 0f;
        bool carrierLimited = false;
        MotorModulationMode modulation;
        if (carrierApplicable) {
            if (command.CarrierRelation == MotorCarrierRelation.Synchronous) {
                float target = NonNegative(command.PulseRatio) * electricalHz;
                requestedCarrierHz = target;
                float minHz = CarrierMin(def);
                float maxHz = CarrierMax(def);
                carrierLimited = target < minHz - 0.5f || target > maxHz + 0.5f;
                carrierHz = Math.Clamp(target, minHz, maxHz);
                if (hvModulating) {
                    // Phase-locked v2 synchronous patterns do not use a free-running carrier slew.
                    _carrierHz = carrierHz;
                }

                modulation = MotorModulationMode.SynchronousPwm;
            } else {
                float target;
                if (command.CarrierLaw == MotorCarrierLaw.Piecewise) {
                    UpdateProgramSegmentBand(in command, electricalHz);
                    target = ProgramSegmentTarget(in command);
                } else {
                    target = float.IsFinite(command.RequestedCarrierHz)
                        ? NonNegative(command.RequestedCarrierHz)
                        : _carrierHz;
                }

                requestedCarrierHz = target;
                float minHz = CarrierMin(def);
                float maxHz = CarrierMax(def);
                carrierLimited = target < minHz - 0.5f || target > maxHz + 0.5f;
                carrierHz = Math.Clamp(target, minHz, maxHz);
                if (hvModulating) {
                    if (command.CarrierTransition == CarrierTransitionKind.Step ||
                        command.CarrierTransition == CarrierTransitionKind.PhaseBoundary) {
                        // Intentional program jump (e.g. 500 -> 175 Hz) must not be smoothed away by
                        // the physical slew limit. Audio de-clicks with gain/timbre only.
                        _carrierHz = carrierHz;
                    } else {
                        SlewCarrier(def, dt, carrierHz);
                    }

                    carrierHz = _carrierHz;
                }

                modulation = command.CarrierLaw switch {
                    MotorCarrierLaw.Curve => MotorModulationMode.AsynchronousCurve,
                    MotorCarrierLaw.Piecewise => MotorModulationMode.SegmentedCarrier,
                    _ => MotorModulationMode.FixedCarrier,
                };
            }
        } else {
            modulation = pattern.Kind == ModulationKind.SixStep
                ? MotorModulationMode.SixStep
                : MotorModulationMode.CornerFold;
            carrierAvailable = false;
            _carrierHz = 0f;
            carrierHz = 0f;
            requestedCarrierHz = 0f;
            carrierLimited = false;
            limit |= ModulationLimitReason.CarrierRangeLimited;
            // Not a limitation per se; clear the flag for a legal no-carrier terminal.
            limit &= ~ModulationLimitReason.CarrierRangeLimited;
        }

        // ---- Shared electrical phase (signed by rotation direction) ----
        if (hvModulating && electricalHz > 1e-6f) {
            int sign = omega < 0f ? -1 : 1;
            _electricalPhaseRad += sign * 2.0 * Math.PI * electricalHz * dt;
            if (_electricalPhaseRad >= 2.0 * Math.PI || _electricalPhaseRad < 0.0) {
                _electricalPhaseRad %= 2.0 * Math.PI;
                if (_electricalPhaseRad < 0.0) {
                    _electricalPhaseRad += 2.0 * Math.PI;
                }
            }
        }

        float phase = (float)_electricalPhaseRad;
        PatternLockState patternLock = !hvReady
            ? PatternLockState.NotLocked
            : pattern.Kind == ModulationKind.AsynchronousPwm
                ? PatternLockState.NotApplicable
                : PatternLockState.PhaseAnchored;
        if (!carrierApplicable && !hvReady) {
            patternLock = PatternLockState.NotLocked;
        }

        int pulsesPerCycle = carrierApplicable && pattern.Kind == ModulationKind.SynchronousPwm
            ? pattern.PulsesPerCycle
            : pattern.PulsesPerCycleAt(foldAngle);
        int edgesPerLegPerCycle = carrierApplicable
            ? (pattern.Kind == ModulationKind.SynchronousPwm ? pattern.EdgesPerLegPerCycle : 0)
            : pattern.EdgesPerLegPerCycleAt(foldAngle);
        float edgesPerLegHz = 0f;
        if (hvModulating) {
            edgesPerLegHz = carrierApplicable
                ? (pattern.Kind == ModulationKind.SynchronousPwm
                    ? edgesPerLegPerCycle * electricalHz
                    : 2f * carrierHz)
                : edgesPerLegPerCycle * electricalHz;
        }

        // ---- Torque boundary scales (same single-segment flux/slip model) ----
        bool torqueAuthorized = hvReady && drivePermitted && grounded && dtValid;
        float driveTorqueScale = 0f;
        float regenTorqueScale = 0f;
        if (torqueAuthorized) {
            float fluxSquared = fluxPu * fluxPu;
            driveTorqueScale = Math.Clamp(fluxSquared * DerateFromSlip(point.DriveSlip, point.RatedSlip,
                                                                    point.BreakdownSlip), 0f, 1f);
            regenTorqueScale = Math.Clamp(fluxSquared * DerateFromSlip(point.RegenSlip, point.RatedSlip,
                                                                    point.BreakdownSlip), 0f, 1f);
        }

        if (incompatible) {
            // A fixed waveform that would over-flux the machine must not be executed with torque while
            // the controller falls back on the next bounded step.
            driveTorqueScale = 0f;
            regenTorqueScale = 0f;
        }

        // ---- Losses: iron + harmonic + event-based switching, accounted once in CommitStep ----
        float extraLossKw = 0f;
        bool inverterActive = hvReady && drivePermitted && dtValid;
        if (inverterActive) {
            float currentPu = StatorCurrentPu(point.TorquePu, fluxPu);
            float frequencyPu = electricalHz / baseFrequencyHz;
            float harmonicFactor = 1f + 0.25f * pattern.HarmonicDistortionAt(foldAngle);
            float ironLossKw = NonNegative(def.IronLossKwAtBase) *
                               MathF.Pow(MathF.Max(0f, frequencyPu), 1.5f) *
                               fluxPu * fluxPu * harmonicFactor;
            float nominalCarrierHz = MathF.Max(1f, NonNegative(def.CarrierNominalHz));
            // Edges per leg per second / 2 is the equivalent carrier for switching loss; the legacy
            // formula is unchanged for asynchronous/synchronous carrier stages (2·fc edges/leg/s).
            float equivalentCarrierHz = edgesPerLegHz * 0.5f;
            float switchingLossKw = NonNegative(def.SwitchingLossKwAtNominalCarrier) *
                                    (equivalentCarrierHz / nominalCarrierHz) *
                                    currentPu * currentPu;
            extraLossKw = ironLossKw + switchingLossKw;
            if (!float.IsFinite(extraLossKw) || extraLossKw < 0f) {
                extraLossKw = 0f;
            }
        }

        float statorCurrentArms = 0f;
        MotorCurrentProvenance currentProvenance = MotorCurrentProvenance.Unavailable;
        if (def.EstimateStatorCurrent) {
            statorCurrentArms = NonNegative(def.StatorCurrentReferenceArms) *
                                StatorCurrentPu(point.TorquePu, fluxPu);
            if (!float.IsFinite(statorCurrentArms) || statorCurrentArms < 0f) {
                statorCurrentArms = 0f;
            }

            currentProvenance = MotorCurrentProvenance.Estimated;
        }

        PointEstimate adjusted = point;
        adjusted.FluxPu = fluxPu;
        adjusted.StatorVoltageV = actualV;
        ElectricPowerRegion powerRegion = ClassifyPowerRegion(adjusted, omega, baseFrequencyHz,
                                                              hvReady, _maxSpeedRadPerSec);
        RotationDirection rotation = omega > 0.1f
            ? RotationDirection.Forward
            : omega < -0.1f
                ? RotationDirection.Reverse
                : RotationDirection.Standstill;
        float voltageUtilization = capabilityV > 1e-3f ? demandV / capabilityV : 0f;
        bool voltageUtilizationAvailable = capabilityV > 1e-3f && float.IsFinite(voltageUtilization);
        float modulationIndex = capabilityRatio > 1e-6f
            ? Math.Clamp(actualV / (capabilityRatio * busVoltageV), 0f, 2f)
            : 0f;

        var program = new DriveProgramState {
            CarrierRelation = command.CarrierRelation,
            CarrierLaw = command.CarrierLaw,
            CarrierSource = hvReady ? CarrierCommandSource.Program : CarrierCommandSource.None,
            CarrierAvailable = carrierAvailable,
            CarrierLimited = carrierLimited,
            RequestedCarrierHz = requestedCarrierHz,
            ResolvedCarrierHz = carrierHz,
            RequestedPulseRatio = pattern.Kind == ModulationKind.SynchronousPwm
                ? pattern.PulseNumberNominal
                : 0f,
            ResolvedPulseRatio = electricalHz > 0.1f && carrierHz > 0f
                ? carrierHz / electricalHz
                : 0f,
            SynchronizationState = command.CarrierRelation == MotorCarrierRelation.Synchronous
                ? (carrierLimited ? SynchronizationState.Limited : SynchronizationState.Locked)
                : SynchronizationState.NotApplicable,
            VoltageRequestV = demandV,
            AvailableVoltageV = capabilityV,
            VoltageUtilizationAvailable = voltageUtilizationAvailable,
            VoltageUtilization = voltageUtilizationAvailable ? voltageUtilization : 0f,
            PowerRegion = powerRegion,
            RotationDirection = rotation,
            ExcitationEnabled = hvModulating,
            ModulationKind = pattern.Kind,
            Pattern = pattern,
            PatternId = pattern.PatternId,
            ModulationAlgorithm = pattern.Algorithm,
            PatternLock = patternLock,
            PulseNumber = pulsesPerCycle,
            EdgesPerLegPerCycle = edgesPerLegPerCycle,
            EdgesPerLegHz = edgesPerLegHz,
            TotalEdgesHz = edgesPerLegHz * 3f,
            ElectricalPhaseRad = phase,
            FoldAngleRad = foldAngle,
            VoltageDemandV = demandV,
            AvailableFundamentalV = capabilityV,
            ActualFundamentalV = actualV,
            ModulationIndex = modulationIndex,
            ModulationLimit = limit,
            VoltageIncompatible = incompatible,
            CarrierTransition = command.CarrierTransition,
        };

        _result.DriveTorqueScale = driveTorqueScale;
        _result.RegenTorqueScale = regenTorqueScale;
        _result.ExtraLossKw = extraLossKw;
        _result.State = new ElectricDriveState {
            Available = true,
            Model = MotorDriveModel.ImVvvf,
            PolePairs = polePairs,
            ElectricalFrequencyHz = electricalHz,
            Slip = point.Slip,
            StatorVoltageV = actualV,
            FluxPerUnit = fluxPu,
            CarrierFrequencyHz = carrierHz,
            Modulation = modulation,
            ExcitationEnabled = hvModulating,
            Load01 = point.Load01,
            StatorCurrentArms = statorCurrentArms,
            CurrentProvenance = currentProvenance,
            ExtraLossKw = extraLossKw,
            PowerRegion = powerRegion,
            RotationDirection = rotation,
            RequestedCarrierHz = requestedCarrierHz,
            CarrierLimited = carrierLimited,
            RequestedPulseRatio = program.RequestedPulseRatio,
            ResolvedPulseRatio = program.ResolvedPulseRatio,
            VoltageRequestV = demandV,
            AvailableVoltageV = capabilityV,
            VoltageUtilizationAvailable = voltageUtilizationAvailable,
            VoltageUtilization = voltageUtilizationAvailable ? voltageUtilization : 0f,
            Program = program,
        };
        return _result;
    }

    // ---------------------------------------------------------------------------------------------
    // Pure candidate point
    // ---------------------------------------------------------------------------------------------

    struct PointEstimate {
        public float RotorHz;
        public float Slip;
        public float DriveSlip;
        public float RegenSlip;
        public float RatedSlip;
        public float BreakdownSlip;
        public float TorquePu;
        public float ElectricalHz;
        public float VfVoltageV;
        public float VoltageLimitV;
        public float StatorVoltageV;
        public float FluxPu;
        public float Load01;
    }

    PointEstimate ComputePoint(float motorOmegaRadPerSec, float driveRequestNm, float regenRequestNm,
                               float dcBusVoltageV) {
        InductionMotorDefinition def = _definition;
        float omega = float.IsFinite(motorOmegaRadPerSec) ? motorOmegaRadPerSec : 0f;
        float driveRequest = Magnitude(driveRequestNm);
        float regenRequest = Magnitude(regenRequestNm);

        int polePairs = def.PolePairs > 0 ? def.PolePairs : 0;
        float baseFrequencyHz = MathF.Max(1e-3f, NonNegative(def.BaseFrequencyHz));
        float baseVoltageV = NonNegative(def.BaseVoltageV);
        float breakdownSlip = Math.Clamp(NonNegative(def.BreakdownSlip), 0f, MaxSlipGuardPu);
        float ratedSlip = MathF.Min(Math.Clamp(NonNegative(def.RatedSlip), 0f, MaxSlipGuardPu),
                                    breakdownSlip);
        float referencePeakTorqueNm = MathF.Max(1e-3f, _referencePeakTorqueNm);
        float referencePeakPowerKw = MathF.Max(1e-3f, _referencePeakPowerKw);

        // ---- Quasi-static slip estimate: the larger request wins; regen keeps a negative sign. ----
        float requestMagnitude = MathF.Max(driveRequest, regenRequest);
        float torquePu = Math.Clamp(requestMagnitude / referencePeakTorqueNm, 0f, 1f);
        bool regenDominant = regenRequest > driveRequest;
        float driveSlip = SlipFor(driveRequest / referencePeakTorqueNm, ratedSlip, breakdownSlip);
        float regenSlip = SlipFor(regenRequest / referencePeakTorqueNm, ratedSlip, breakdownSlip);
        float slip = regenDominant ? -regenSlip : driveSlip;

        // ---- Rotor mechanical frequency -> stator electrical frequency (slip + standstill excitation). ----
        float rotorHz = polePairs > 0
            ? MathF.Abs(omega) * polePairs / (2f * MathF.PI)
            : 0f;
        if (!float.IsFinite(rotorHz) || rotorHz < 0f) {
            rotorHz = 0f;
        }

        float synchronousHz = rotorHz / MathF.Max(MinSynchronousDenominator, 1f - slip);
        float standstillExcitationHz = MathF.Abs(slip) * baseFrequencyHz;
        float excitationBlend = Math.Clamp(1f - rotorHz / StandstillExcitationBlendRotorHz, 0f, 1f);
        float electricalHz = synchronousHz + standstillExcitationHz * excitationBlend;
        if (!float.IsFinite(electricalHz) || electricalHz < 0f) {
            electricalHz = 0f;
        }

        // ---- Average V/f with DC-bus voltage limit and field weakening above base frequency. ----
        float busVoltageV = float.IsFinite(dcBusVoltageV) && dcBusVoltageV > 0f
            ? dcBusVoltageV
            : NonNegative(def.DcBusNominalV);
        float voltageLimitV = busVoltageV * DcBusVoltageUtilization;
        float vfVoltageV = electricalHz <= baseFrequencyHz
            ? baseVoltageV * (electricalHz / baseFrequencyHz)
            : baseVoltageV;
        float statorVoltageV = MathF.Min(vfVoltageV, voltageLimitV);
        if (!float.IsFinite(statorVoltageV) || statorVoltageV < 0f) {
            statorVoltageV = 0f;
        }

        float baseFluxRatio = baseVoltageV / baseFrequencyHz;
        float fluxPu = (statorVoltageV / MathF.Max(electricalHz, Epsilon)) /
                       MathF.Max(baseFluxRatio, Epsilon);
        fluxPu = Math.Clamp(float.IsFinite(fluxPu) ? fluxPu : MinFluxPu, MinFluxPu, MaxFluxPu);

        // ---- Normalized load estimate for audio/diagnostics. ----
        float mechanicalPowerKw = MathF.Abs(requestMagnitude * omega) / 1000f;
        float load01 = Math.Clamp(
            MathF.Max(requestMagnitude / referencePeakTorqueNm, mechanicalPowerKw / referencePeakPowerKw),
            0f, 1f);
        if (!float.IsFinite(load01)) {
            load01 = 0f;
        }

        return new PointEstimate {
            RotorHz = rotorHz,
            Slip = slip,
            DriveSlip = driveSlip,
            RegenSlip = regenSlip,
            RatedSlip = ratedSlip,
            BreakdownSlip = breakdownSlip,
            TorquePu = torquePu,
            ElectricalHz = electricalHz,
            VfVoltageV = vfVoltageV,
            VoltageLimitV = voltageLimitV,
            StatorVoltageV = statorVoltageV,
            FluxPu = fluxPu,
            Load01 = load01,
        };
    }

    /// <summary>
    /// Working region from the implemented operating point (never from the stage id alone): low-speed
    /// compensation/standstill excitation, voltage-limited field weakening, near-maximum speed, or the
    /// constant-flux region. The dev model does not claim an exact constant-power region.
    /// </summary>
    static ElectricPowerRegion ClassifyPowerRegion(in PointEstimate point, float omega,
                                                   float baseFrequencyHz, bool hvReady,
                                                   float maxSpeedRadPerSec) {
        if (!hvReady) {
            return ElectricPowerRegion.Unknown;
        }

        if (point.RotorHz < StandstillExcitationBlendRotorHz) {
            return ElectricPowerRegion.LowSpeedCompensation;
        }

        // Optional finer split: near the machine's maximum speed the model also reports the
        // high-speed-limited region instead of pretending the weak-field region is the same thing.
        if (maxSpeedRadPerSec > 0f && MathF.Abs(omega) >= 0.97f * maxSpeedRadPerSec) {
            return ElectricPowerRegion.HighSpeedLimited;
        }

        if (point.ElectricalHz > baseFrequencyHz + 0.01f || point.FluxPu < 0.98f) {
            return ElectricPowerRegion.FieldWeakening;
        }

        return ElectricPowerRegion.ConstantFlux;
    }

    // ---------------------------------------------------------------------------------------------
    // Carrier command: program path and legacy path
    // ---------------------------------------------------------------------------------------------

    static MotorModulationMode ModulationFor(MotorCarrierRelation relation, MotorCarrierLaw law) {
        if (relation == MotorCarrierRelation.Synchronous) {
            return MotorModulationMode.SynchronousPwm;
        }

        return law switch {
            MotorCarrierLaw.Curve => MotorModulationMode.AsynchronousCurve,
            MotorCarrierLaw.Piecewise => MotorModulationMode.SegmentedCarrier,
            _ => MotorModulationMode.FixedCarrier,
        };
    }

    float ProgramRequestedCarrier(in DriveProgramCommand command, float electricalHz) {
        if (command.CarrierRelation == MotorCarrierRelation.Synchronous) {
            return NonNegative(command.PulseRatio) * electricalHz;
        }

        if (command.CarrierLaw == MotorCarrierLaw.Piecewise) {
            UpdateProgramSegmentBand(in command, electricalHz);
            return ProgramSegmentTarget(in command);
        }

        return float.IsFinite(command.RequestedCarrierHz) ? NonNegative(command.RequestedCarrierHz) : 0f;
    }

    void AdvanceProgramCarrier(InductionMotorDefinition def, float dt, float electricalHz,
                               in DriveProgramCommand command, out float requested, out bool limited) {
        float minHz = CarrierMin(def);
        float maxHz = CarrierMax(def);
        if (command.CarrierRelation == MotorCarrierRelation.Synchronous) {
            requested = NonNegative(command.PulseRatio) * electricalHz;
            limited = requested < minHz - 0.5f || requested > maxHz + 0.5f;
            float resolvedTarget = Math.Clamp(requested, minHz, maxHz);
            if (!limited && command.SynchronizationState == SynchronizationState.Locked) {
                // Locked average synchronization: the carrier follows the fundamental directly, so no
                // independent carrier slew can break the declared q relation. f_e itself is continuous.
                _carrierHz = resolvedTarget;
            } else {
                SlewCarrier(def, dt, resolvedTarget);
            }

            return;
        }

        float target;
        if (command.CarrierLaw == MotorCarrierLaw.Piecewise) {
            UpdateProgramSegmentBand(in command, electricalHz);
            target = ProgramSegmentTarget(in command);
        } else {
            target = float.IsFinite(command.RequestedCarrierHz)
                ? NonNegative(command.RequestedCarrierHz)
                : _carrierHz;
        }

        requested = target;
        limited = target < minHz - 0.5f || target > maxHz + 0.5f;
        SlewCarrier(def, dt, Math.Clamp(target, minHz, maxHz));
    }

    /// <summary>
    /// Program piecewise-carrier band state machine with hysteresis. One band per step; the band is
    /// re-initialized when the program stage changes (stage is the carrier authority).
    /// </summary>
    void UpdateProgramSegmentBand(in DriveProgramCommand command, float electricalHz) {
        int segmentCount = command.SegmentCarrierHz?.Length ?? 0;
        if (segmentCount <= 0) {
            _programSegmentBand = 0;
            return;
        }

        if (command.StageIndex != _programStageIndex) {
            _programStageIndex = command.StageIndex;
            int band = 0;
            while (band < segmentCount - 1 &&
                   electricalHz > command.SegmentMaxElectricalHz![band]) {
                band++;
            }

            _programSegmentBand = band;
            return;
        }

        float hysteresis = MathF.Max(0f, command.SegmentHysteresisHz);
        while (_programSegmentBand < segmentCount - 1 &&
               electricalHz > command.SegmentMaxElectricalHz![_programSegmentBand] + hysteresis) {
            _programSegmentBand++;
        }

        while (_programSegmentBand > 0 &&
               electricalHz < command.SegmentMaxElectricalHz![_programSegmentBand - 1] - hysteresis) {
            _programSegmentBand--;
        }

        _programSegmentBand = Math.Clamp(_programSegmentBand, 0, segmentCount - 1);
    }

    float ProgramSegmentTarget(in DriveProgramCommand command) {
        int segmentCount = command.SegmentCarrierHz?.Length ?? 0;
        if (segmentCount <= 0) {
            return 0f;
        }

        return NonNegative(command.SegmentCarrierHz![Math.Clamp(_programSegmentBand, 0, segmentCount - 1)]);
    }

    /// <summary>Legacy carrier path (unchanged semantics): target from the induction definition's mode.</summary>
    void AdvanceLegacyCarrier(InductionMotorDefinition def, float dt, float electricalHz,
                              out float requested, out bool limited) {
        float minHz = CarrierMin(def);
        float maxHz = CarrierMax(def);
        requested = NonNegative(LegacyCarrierTarget(def, electricalHz));
        limited = requested < minHz - 0.5f || requested > maxHz + 0.5f;
        SlewCarrier(def, dt, Math.Clamp(NonNegative(requested), minHz, maxHz));
    }

    void SlewCarrier(InductionMotorDefinition def, float dt, float target) {
        float minHz = CarrierMin(def);
        float maxHz = CarrierMax(def);
        float slewHzPerSecond = NonNegative(def.CarrierSlewHzPerSecond);
        float maxDelta = slewHzPerSecond * dt;
        if (!float.IsFinite(maxDelta) || maxDelta < 0f) {
            maxDelta = 0f;
        }

        float safeTarget = Math.Clamp(NonNegative(target), minHz, maxHz);
        float delta = Math.Clamp(safeTarget - _carrierHz, -maxDelta, maxDelta);
        _carrierHz = Math.Clamp(_carrierHz + delta, minHz, maxHz);
        if (!float.IsFinite(_carrierHz)) {
            _carrierHz = safeTarget;
        }
    }

    /// <summary>
    /// Legacy carrier target for the configured modulation mode, before hardware range clamping.
    /// Segmented mode advances its own band/hysteresis state here.
    /// </summary>
    float LegacyCarrierTarget(InductionMotorDefinition def, float electricalHz) {
        switch (def.CarrierMode) {
            case MotorModulationMode.SynchronousPwm:
                return NonNegative(def.SynchronousPulseRatio) * electricalHz;
            case MotorModulationMode.SegmentedCarrier:
                UpdateSegmentBand(def, electricalHz);
                return _segmentBand switch {
                    BandMid => def.SegmentCarrierMidHz,
                    BandHigh => def.SegmentCarrierHighHz,
                    _ => def.SegmentCarrierLowHz,
                };
            default:
                return def.CarrierNominalHz;
        }
    }
    /// <summary>
    /// Segmented-carrier band state machine with hysteresis: a band is held until the fundamental
    /// crosses the adjacent edge by more than <c>SegmentHysteresisHz</c>. One band per step, so a large
    /// frequency jump walks through the intermediate band instead of skipping it.
    /// </summary>
    void UpdateSegmentBand(InductionMotorDefinition def, float electricalHz) {
        float edgeLowHz = NonNegative(def.SegmentEdgeLowHz);
        float edgeHighHz = MathF.Max(edgeLowHz, NonNegative(def.SegmentEdgeHighHz));
        float hysteresisHz = NonNegative(def.SegmentHysteresisHz);

        switch (_segmentBand) {
            case BandLow:
                if (electricalHz > edgeLowHz + hysteresisHz) {
                    _segmentBand = BandMid;
                }

                break;
            case BandMid:
                if (electricalHz > edgeHighHz + hysteresisHz) {
                    _segmentBand = BandHigh;
                } else if (electricalHz < edgeLowHz - hysteresisHz) {
                    _segmentBand = BandLow;
                }

                break;
            default:
                if (electricalHz < edgeHighHz - hysteresisHz) {
                    _segmentBand = BandMid;
                }

                break;
        }
    }

    static float CarrierMin(InductionMotorDefinition def) => NonNegative(def.CarrierMinHz);

    static float CarrierMax(InductionMotorDefinition def) =>
        MathF.Max(CarrierMin(def), NonNegative(def.CarrierMaxHz));

    /// <summary>
    /// Quasi-static slip magnitude for a normalized torque request: <c>RatedSlip · (Tq / 0.6)</c>,
    /// clamped to <c>[0, BreakdownSlip]</c>.
    /// </summary>
    static float SlipFor(float torqueRequestNormalized, float ratedSlip, float breakdownSlip) {
        float torquePu = Math.Clamp(
            float.IsFinite(torqueRequestNormalized) ? torqueRequestNormalized : 0f, 0f, 1f);
        float slip = ratedSlip * (torquePu / RatedSlipTorqueFraction);
        return Math.Clamp(slip, 0f, breakdownSlip);
    }

    /// <summary>
    /// Slip derate of the torque boundary: 1 up to the knee <c>min(2 · RatedSlip, 0.75 ·
    /// BreakdownSlip)</c>, then linear collapse to 0 at <c>BreakdownSlip</c> (pull-out torque collapse).
    /// </summary>
    static float DerateFromSlip(float slipMagnitude, float ratedSlip, float breakdownSlip) {
        if (!(breakdownSlip > 0f) || !float.IsFinite(slipMagnitude)) {
            return 1f;
        }

        float knee = MathF.Min(2f * ratedSlip, 0.75f * breakdownSlip);
        float slip = MathF.Abs(slipMagnitude);
        if (slip <= knee) {
            return 1f;
        }

        float span = breakdownSlip - knee;
        if (!(span > Epsilon)) {
            return slip >= breakdownSlip ? 0f : 1f;
        }

        return Math.Clamp(1f - (slip - knee) / span, 0f, 1f);
    }

    /// <summary>Normalized stator current: <c>clamp(Tq / fluxPu, 0, 1.5)</c> (magnetizing + load).</summary>
    static float StatorCurrentPu(float torquePu, float fluxPu) {
        float currentPu = torquePu / MathF.Max(fluxPu, 0.05f);
        if (!float.IsFinite(currentPu) || currentPu < 0f) {
            return 0f;
        }

        return Math.Clamp(currentPu, 0f, MaxCurrentPu);
    }

    static float Magnitude(float value) => float.IsFinite(value) ? MathF.Max(0f, value) : 0f;

    static float NonNegative(float value) => float.IsFinite(value) ? MathF.Max(0f, value) : 0f;

    static float PositiveOr(float value, float fallback) =>
        float.IsFinite(value) && value > 0f ? value : fallback;
}
