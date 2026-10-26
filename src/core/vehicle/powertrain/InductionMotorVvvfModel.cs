using System;

namespace BusDriver.Core.Vehicle.Powertrain;

/// <summary>
/// Engine-independent average model of a three-phase induction motor fed by a simplified V/f inverter
/// (P4 / VVVF). Every quantity is a quasi-static estimate: there is no field solve, no per-switch
/// physics and no PWM waveform — only the average electrical operating point plus a carrier-frequency
/// command used by diagnostics and the VVVF audio backend.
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
/// <c>0.45 · DC bus</c> (line-to-line RMS).</item>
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
/// <para><b>Carrier state machine</b>: fixed (<c>clamp(CarrierNominalHz, min, max)</c>), synchronous
/// (<c>clamp(SynchronousPulseRatio · f_e, min, max)</c>) or segmented (three bands selected at
/// <c>SegmentEdgeLowHz</c> / <c>SegmentEdgeHighHz</c> with ±<c>SegmentHysteresisHz</c>). The commanded
/// carrier is slew-limited at <c>CarrierSlewHzPerSecond</c>, so no mode or band change can step the
/// switching frequency. The band is stateful and only changes after an edge plus hysteresis is
/// crossed; <see cref="Reset"/> restores the initial (low) band and the clamped nominal carrier.</para>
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
    readonly StepResult _result = new();

    float _carrierHz;
    int _segmentBand;

    /// <summary>
    /// Build the model from the induction-motor parameters alone. Because an
    /// <see cref="InductionMotorDefinition"/> has no torque/power rating, per-unit normalization falls
    /// back to <see cref="FallbackPeakTorqueNm"/> / <see cref="FallbackPeakPowerKw"/>; prefer
    /// <see cref="InductionMotorVvvfModel(ElectricMotorDefinition)"/> when the profile's real rating is
    /// available.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> is null.</exception>
    public InductionMotorVvvfModel(InductionMotorDefinition definition)
        : this(definition, FallbackPeakTorqueNm, FallbackPeakPowerKw) { }

    /// <summary>
    /// Build the model from the owning motor definition, which supplies both the induction parameters
    /// and the reference peak torque/power used for per-unit normalization. A missing
    /// <see cref="ElectricMotorDefinition.Induction"/> falls back to a fresh
    /// <see cref="InductionMotorDefinition"/> (dev-profile defaults) instead of throwing.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="motorDefinition"/> is null.</exception>
    public InductionMotorVvvfModel(ElectricMotorDefinition motorDefinition)
        : this(InductionOf(motorDefinition), PeakTorqueOf(motorDefinition), PeakPowerOf(motorDefinition)) { }

    InductionMotorVvvfModel(InductionMotorDefinition definition, float peakTorqueNm, float peakPowerKw) {
        _definition = definition ?? throw new ArgumentNullException(nameof(definition));
        _referencePeakTorqueNm = PositiveOr(peakTorqueNm, FallbackPeakTorqueNm);
        _referencePeakPowerKw = PositiveOr(peakPowerKw, FallbackPeakPowerKw);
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

    /// <summary>Induction-motor parameters this model was built from.</summary>
    public InductionMotorDefinition Definition => _definition;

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
    /// Restore the initial carrier state (lowest segmented band, clamped nominal carrier) and clear the
    /// published result. Calling <see cref="Reset"/> between identical input sequences makes the output
    /// sequence reproducible bit-for-bit.
    /// </summary>
    public void Reset() {
        _segmentBand = BandLow;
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
        };
    }

    /// <summary>
    /// Advance the electrical model by <paramref name="dt"/> seconds.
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
    public StepResult Step(float dt, float motorOmegaRadPerSec, float driveRequestNm, float regenRequestNm,
                           float dcBusVoltageV, bool hvReady, bool drivePermitted, bool grounded) {
        InductionMotorDefinition def = _definition;
        bool dtValid = float.IsFinite(dt) && dt > 0f;
        float omega = float.IsFinite(motorOmegaRadPerSec) ? motorOmegaRadPerSec : 0f;
        float driveRequest = Magnitude(driveRequestNm);
        float regenRequest = Magnitude(regenRequestNm);

        int polePairs = def.PolePairs > 0 ? def.PolePairs : 0;
        float baseFrequencyHz = MathF.Max(1e-3f, NonNegative(def.BaseFrequencyHz));
        float baseVoltageV = NonNegative(def.BaseVoltageV);
        float breakdownSlip = Math.Clamp(NonNegative(def.BreakdownSlip), 0f, MaxSlipGuardPu);
        float ratedSlip = MathF.Min(Math.Clamp(NonNegative(def.RatedSlip), 0f, MaxSlipGuardPu), breakdownSlip);

        float referencePeakTorqueNm = MathF.Max(1e-3f, _referencePeakTorqueNm);
        float referencePeakPowerKw = MathF.Max(1e-3f, _referencePeakPowerKw);

        // ---- Quasi-static slip estimate: the larger request wins; regen keeps a negative sign. ----
        float requestMagnitude = MathF.Max(driveRequest, regenRequest);
        float torquePu = Math.Clamp(requestMagnitude / referencePeakTorqueNm, 0f, 1f);
        bool regenDominant = regenRequest > driveRequest;
        float driveSlip = SlipFor(driveRequest / referencePeakTorqueNm, ratedSlip, breakdownSlip);
        float regenSlip = SlipFor(regenRequest / referencePeakTorqueNm, ratedSlip, breakdownSlip);
        float slip = regenDominant ? -regenSlip : driveSlip;
        float slipMagnitude = MathF.Abs(slip);

        // ---- Rotor mechanical frequency -> stator electrical frequency (slip + standstill excitation). ----
        float rotorHz = polePairs > 0
            ? MathF.Abs(omega) * polePairs / (2f * MathF.PI)
            : 0f;
        if (!float.IsFinite(rotorHz) || rotorHz < 0f) {
            rotorHz = 0f;
        }

        float synchronousHz = rotorHz / MathF.Max(MinSynchronousDenominator, 1f - slip);
        float standstillExcitationHz = slipMagnitude * baseFrequencyHz;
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
        float fluxPu = (statorVoltageV / MathF.Max(electricalHz, Epsilon)) / MathF.Max(baseFluxRatio, Epsilon);
        fluxPu = Math.Clamp(float.IsFinite(fluxPu) ? fluxPu : MinFluxPu, MinFluxPu, MaxFluxPu);

        // ---- Carrier command (state advances only while the inverter modulates on a live step). ----
        bool hvModulating = hvReady && dtValid;
        bool knownCarrierMode = def.CarrierMode is MotorModulationMode.FixedCarrier
            or MotorModulationMode.SynchronousPwm
            or MotorModulationMode.SegmentedCarrier;
        if (hvModulating && knownCarrierMode) {
            AdvanceCarrier(def, dt, electricalHz);
        }

        // A paused/interlocked step still reports the current (frozen) carrier command; only a missing
        // HV bus disables modulation outright.
        bool carrierAvailable = hvReady && knownCarrierMode;
        float carrierHz = carrierAvailable ? _carrierHz : 0f;
        MotorModulationMode modulation = carrierAvailable
            ? def.CarrierMode
            : MotorModulationMode.None;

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
            float currentPu = StatorCurrentPu(torquePu, fluxPu);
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

        // ---- Normalized load estimate for audio/diagnostics. ----
        float mechanicalPowerKw = MathF.Abs(requestMagnitude * omega) / 1000f;
        float load01 = Math.Clamp(
            MathF.Max(requestMagnitude / referencePeakTorqueNm, mechanicalPowerKw / referencePeakPowerKw),
            0f, 1f);
        if (!float.IsFinite(load01)) {
            load01 = 0f;
        }

        // ---- Stator-current estimate (magnetizing + load approximation, provenance-tagged). ----
        float statorCurrentArms = 0f;
        MotorCurrentProvenance currentProvenance = MotorCurrentProvenance.Unavailable;
        if (def.EstimateStatorCurrent) {
            statorCurrentArms = NonNegative(def.StatorCurrentReferenceArms) *
                                StatorCurrentPu(torquePu, fluxPu);
            if (!float.IsFinite(statorCurrentArms) || statorCurrentArms < 0f) {
                statorCurrentArms = 0f;
            }

            currentProvenance = MotorCurrentProvenance.Estimated;
        }

        _result.DriveTorqueScale = driveTorqueScale;
        _result.RegenTorqueScale = regenTorqueScale;
        _result.ExtraLossKw = extraLossKw;
        _result.State = new ElectricDriveState {
            Available = true,
            Model = MotorDriveModel.ImVvvf,
            PolePairs = polePairs,
            ElectricalFrequencyHz = electricalHz,
            Slip = slip,
            StatorVoltageV = statorVoltageV,
            FluxPerUnit = fluxPu,
            CarrierFrequencyHz = carrierHz,
            Modulation = modulation,
            ExcitationEnabled = hvModulating,
            Load01 = load01,
            StatorCurrentArms = statorCurrentArms,
            CurrentProvenance = currentProvenance,
            ExtraLossKw = extraLossKw,
        };
        return _result;
    }

    /// <summary>
    /// Advance the stateful carrier command one step: segmented band selection with hysteresis, target
    /// for the active modulation scheme, then slew limiting and range clamping.
    /// </summary>
    void AdvanceCarrier(InductionMotorDefinition def, float dt, float electricalHz) {
        float minHz = CarrierMin(def);
        float maxHz = CarrierMax(def);
        float target = CarrierTarget(def, electricalHz, minHz, maxHz);

        float slewHzPerSecond = NonNegative(def.CarrierSlewHzPerSecond);
        float maxDelta = slewHzPerSecond * dt;
        if (!float.IsFinite(maxDelta) || maxDelta < 0f) {
            maxDelta = 0f;
        }

        float delta = Math.Clamp(target - _carrierHz, -maxDelta, maxDelta);
        _carrierHz = Math.Clamp(_carrierHz + delta, minHz, maxHz);
        if (!float.IsFinite(_carrierHz)) {
            _carrierHz = Math.Clamp(target, minHz, maxHz);
        }
    }

    /// <summary>
    /// Carrier command target for the configured modulation mode, clamped to
    /// [<see cref="InductionMotorDefinition.CarrierMinHz"/>,
    /// <see cref="InductionMotorDefinition.CarrierMaxHz"/>].
    /// </summary>
    float CarrierTarget(InductionMotorDefinition def, float electricalHz, float minHz, float maxHz) {
        float target;
        switch (def.CarrierMode) {
            case MotorModulationMode.SynchronousPwm:
                target = NonNegative(def.SynchronousPulseRatio) * electricalHz;
                break;
            case MotorModulationMode.SegmentedCarrier:
                UpdateSegmentBand(def, electricalHz);
                target = _segmentBand switch {
                    BandMid => def.SegmentCarrierMidHz,
                    BandHigh => def.SegmentCarrierHighHz,
                    _ => def.SegmentCarrierLowHz,
                };
                break;
            default:
                target = def.CarrierNominalHz;
                break;
        }

        return Math.Clamp(NonNegative(target), minHz, maxHz);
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
