using System;

namespace BusDriver.Core.Vehicle.Powertrain;

/// <summary>
/// Battery-electric powertrain facade (P0): owns the authoritative runtime state for one vehicle
/// (HV state machine, battery SOC/temperature, motor temperature, accessory/compressor state and
/// the energy ledger) and exposes a two-phase step.
///
/// <para><b>BeginStep</b> advances timers (HV, charging session, compressor hysteresis, torque
/// response) and returns the actuator proposal. It never deducts energy.</para>
/// <para><b>CommitStep</b> settles energy from the <i>actually executed</i> motor-shaft mechanical
/// work reported by the wheel layer. Each <c>StepIndex</c> is accepted at most once; duplicate or
/// stale commits return <c>Accepted = false</c> and change nothing.</para>
///
/// Determinism: all timing uses the <c>dt</c> passed in the request; <c>dt &lt;= 0</c> (or
/// <c>Paused</c>) freezes timers and energy. No wall clock, randomness, IO or static mutable state.
/// </summary>
public sealed class ElectrifiedPowertrainController {
    const double JPerKwh = 3.6e6;
    const double SecondsPerHour = 3600.0;
    const float MinEfficiency = 1e-4f;

    readonly ElectricPowertrainDefinition _definition;
    readonly BatteryModel _battery;
    readonly ElectricMotorModel _motor;
    readonly HighVoltageController _hv;
    readonly ElectricTractionController _traction;
    readonly AccessoryLoadModel _accessories;
    readonly ChargingModel _chargingModel;

    PowertrainProposal? _proposal;
    PowertrainStepResult? _lastResult;
    bool _hasBegun;
    long _begunStepIndex = long.MinValue;
    bool _begunPaused;
    float _begunDt;
    float _begunAmbientTempC;
    bool _begunGrounded;
    bool _begunMechanicalPath;
    bool _begunHvClosed;
    bool _begunReady;
    bool _begunDrivePermitted;
    float _begunForwardSpeedMs;
    float _begunAxleAngularVelocityRadPerSec;
    float _begunAuxKw;
    float _begunCompressorKw;
    bool _begunCompressorRunning;
    float _begunChargerPowerKw;
    float _begunMaxDriveTorqueNm;
    float _begunMaxRegenTorqueNm;
    float _begunMotorOmega;

    bool _hasCommitted;
    long _lastCommittedStepIndex = long.MinValue;
    double _distanceM;
    double _rangeEnergyKwh;
    double _totalRegenKwh;
    double _totalAuxKwh;
    double _totalCompressorKwh;

    bool _externalChargeApplied;
    long _externalChargeStepIndex = long.MinValue;
    double _externalTerminalKwh;
    double _externalStoredKwh;
    double _externalLossKwh;
    double _externalUnfulfilledKwh;

    readonly InductionMotorVvvfModel? _vvvf;
    readonly TractionProgramController? _driveProgram;
    ElectricDriveState _begunDriveState;
    float _begunVvvfLossKw;

    public ElectrifiedPowertrainController(ElectricPowertrainDefinition definition) {
        _definition = definition ?? throw new ArgumentNullException(nameof(definition));
        _battery = new BatteryModel(_definition.Battery);
        _motor = new ElectricMotorModel(_definition.Motor);
        _hv = new HighVoltageController(_definition.HighVoltage);
        _traction = new ElectricTractionController(_definition.Traction, _definition.Drivetrain.ReductionRatio);
        _accessories = new AccessoryLoadModel(_definition.Accessories);
        _chargingModel = new ChargingModel(_definition.Charging, _definition.Battery);
        _battery.AmbientTempC = _definition.Battery.AmbientTempC;
        if (_definition.Motor.DriveModel == MotorDriveModel.ImVvvf) {
            _vvvf = new InductionMotorVvvfModel(_definition.Motor);
        }

        if (_definition.TractionProgram != null && _definition.Motor.DriveModel == MotorDriveModel.ImVvvf) {
            string? statusMessage = string.IsNullOrWhiteSpace(_definition.TractionProgramStatusMessage)
                ? null
                : _definition.TractionProgramStatusMessage;
            _driveProgram = new TractionProgramController(_definition.TractionProgram, statusMessage);
        }
    }

    /// <summary>Profile this instance was built from (shared read-only configuration).</summary>
    public ElectricPowertrainDefinition Definition => _definition;

    /// <summary>Declared topology of the profile.</summary>
    public PowertrainKind Kind => _definition.Kind;

    /// <summary>Parameter provenance note from the profile.</summary>
    public string SourceNote => _definition.SourceNote;

    /// <summary>Battery model (diagnostics; authoritative energy state).</summary>
    public BatteryModel Battery => _battery;

    /// <summary>Motor model (diagnostics; authoritative torque/temperature state).</summary>
    public ElectricMotorModel Motor => _motor;

    /// <summary>High-voltage state machine.</summary>
    public HighVoltageController Hv => _hv;

    /// <summary>DC charging model (P3; shared with the depot charging state machine).</summary>
    public ChargingModel ChargingModel => _chargingModel;

    /// <summary>
    /// Per-vehicle traction-program runtime (null when no valid program is attached: the legacy
    /// carrier path runs). The compiled program itself is shared and immutable.
    /// </summary>
    public TractionProgramController? DriveProgram => _driveProgram;

    /// <summary>Last accepted end-of-step snapshot, or null before the first commit.</summary>
    public PowertrainStepResult? LastResult => _lastResult;

    /// <summary>Battery energy inside the usable window, kWh.</summary>
    public float EnergyKwh => _battery.EnergyKwh;

    /// <summary>Battery SOC inside the usable window, [0,1].</summary>
    public float Soc => _battery.Soc;

    /// <summary>Cumulative distance travelled by committed steps, m.</summary>
    public float DistanceTravelledM => (float)_distanceM;

    /// <summary>Range estimate from recent net consumption, km (0 = unavailable).</summary>
    public float RangeKmEstimate {
        get {
            double distanceKm = _distanceM / 1000.0;
            if (distanceKm <= 0.1 || _rangeEnergyKwh <= 0.0) {
                return 0f;
            }

            double consumptionKwhPerKm = _rangeEnergyKwh / distanceKm;
            if (consumptionKwhPerKm <= 1e-6) {
                return 0f;
            }

            double remainingKwh = Math.Max(0.0, _battery.EnergyKwh - _battery.MinOperatingEnergyKwh);
            return (float)(remainingKwh / consumptionKwhPerKm);
        }
    }

    /// <summary>Seconds the charging plug has been engaged in the current session.</summary>
    public float ChargingSessionSeconds => _chargingModel.SessionSeconds;

    /// <summary>Cumulative battery terminal energy discharged (traction/aux/compressor/crank), kWh.</summary>
    public float TotalConsumedKwh => _battery.TotalDischargedKwh;

    /// <summary>Cumulative regen mechanical work at the motor shaft, kWh.</summary>
    public float TotalRegenKwh => (float)_totalRegenKwh;

    /// <summary>Cumulative battery terminal energy charged (regen/generator/charger), kWh.</summary>
    public float TotalChargedKwh => _battery.TotalChargedKwh;

    /// <summary>Cumulative auxiliary load energy (excluding compressor), kWh.</summary>
    public float TotalAuxKwh => (float)_totalAuxKwh;

    /// <summary>Cumulative air-compressor energy, kWh.</summary>
    public float TotalCompressorKwh => (float)_totalCompressorKwh;

    /// <summary>
    /// Phase 1-2: advance HV/charging/accessory/temperature timers and motor boundaries, then return
    /// the drive/regen proposal. Idempotent for a repeated <c>StepIndex</c>: timers advance once and
    /// the cached proposal is returned again. No energy is deducted here.
    /// </summary>
    public PowertrainProposal BeginStep(in PowertrainStepRequest request) {
        if (_hasBegun && request.StepIndex <= _begunStepIndex) {
            return _proposal!;
        }

        bool pendingExternal = _externalChargeStepIndex == request.StepIndex;
        long pendingStep = _externalChargeStepIndex;
        _externalChargeApplied = false;
        _externalChargeStepIndex = long.MinValue;
        _externalTerminalKwh = 0.0;
        _externalStoredKwh = 0.0;
        _externalLossKwh = 0.0;
        _externalUnfulfilledKwh = 0.0;

        _hasBegun = true;
        _begunStepIndex = request.StepIndex;
        _begunDt = float.IsFinite(request.Dt) && request.Dt > 0f ? request.Dt : 0f;
        _begunPaused = request.Paused || _begunDt <= 0f;
        _begunAmbientTempC = request.AmbientTempC;
        _begunGrounded = request.Grounded;
        _begunMechanicalPath = request.MechanicalPathEngaged;
        _begunForwardSpeedMs = request.ForwardSpeedMs;
        _begunAxleAngularVelocityRadPerSec = request.DrivenAxleAngularVelocityRadPerSec;
        _battery.AmbientTempC = request.AmbientTempC;

        if (pendingExternal) {
            _externalChargeApplied = true;
            _externalChargeStepIndex = pendingStep;
        }

        float dt = _begunDt;
        _hv.Step(dt, request.PowerOnRequested, request.PowerOffRequested,
                 request.ChargingPlugInserted, fault: false, paused: _begunPaused);

        _begunHvClosed = _hv.State is HighVoltageState.Ready or HighVoltageState.Charging;
        _begunReady = _hv.State == HighVoltageState.Ready;

        _accessories.Update(dt, request, _begunHvClosed, _begunReady,
                            _battery.TemperatureC, _motor.TemperatureC, _begunPaused,
                            out _begunAuxKw, out _begunCompressorKw);
        _begunCompressorRunning = _accessories.CompressorRunning;

        _chargingModel.StepSession(dt, request.ChargingPlugInserted,
                                   _hv.State == HighVoltageState.Charging, _begunPaused);

        _begunChargerPowerKw = ComputeChargerPowerKw(request);

        float reduction = _definition.Drivetrain.ReductionRatio;
        if (!(reduction > 0f)) {
            reduction = 1f;
        }

        float motorOmega = request.DrivenAxleAngularVelocityRadPerSec * reduction;
        if (!float.IsFinite(motorOmega)) {
            motorOmega = 0f;
        }

        _begunMotorOmega = motorOmega;
        _motor.SetSpeed(motorOmega);

        _begunDrivePermitted = _begunReady &&
                               !request.DoorOpen &&
                               !request.ChargingPlugInserted &&
                               request.MechanicalPathEngaged &&
                               !request.ShiftInProgress;

        var driveLimit = TorqueLimitReason.None;
        var regenLimit = RegenLimitReason.None;
        if (!request.Grounded) {
            driveLimit |= TorqueLimitReason.Airborne;
            regenLimit |= RegenLimitReason.Airborne;
        }

        if (request.AbsActive) {
            regenLimit |= RegenLimitReason.AbsActive;
        }

        if (!request.MechanicalPathEngaged) {
            driveLimit |= TorqueLimitReason.Interlock;
            regenLimit |= RegenLimitReason.NoMechanicalPath;
        }

        if (request.ShiftInProgress) {
            driveLimit |= TorqueLimitReason.Interlock;
            regenLimit |= RegenLimitReason.NoMechanicalPath;
        }

        if (!_begunDrivePermitted) {
            driveLimit |= TorqueLimitReason.Interlock;
        }

        float peakTorque = MathF.Max(0f, _definition.Motor.PeakTorqueNm);
        float absOmega = MathF.Abs(motorOmega);
        float motorDriveBoundary = _motor.MaxDriveTorqueNm;
        float motorRegenBoundary = _motor.MaxRegenTorqueNm;

        if (_battery.AvailableDischargeEnergyKwh <= 1e-9f) {
            driveLimit |= TorqueLimitReason.SocLow;
        }

        if (_battery.DischargeTemperatureFactor < 0.999f) {
            driveLimit |= TorqueLimitReason.Hot;
        }

        if (_motor.TemperatureDerateFactor < 0.999f) {
            driveLimit |= TorqueLimitReason.Hot;
        }

        float maxSpeedRad = _motor.MaxSpeedRadPerSec;
        if (maxSpeedRad > 0f && absOmega >= maxSpeedRad) {
            driveLimit |= TorqueLimitReason.RpmLimit;
            regenLimit |= RegenLimitReason.PowerLimit;
        } else if (absOmega > 1e-3f && motorDriveBoundary < peakTorque - 1e-3f) {
            driveLimit |= TorqueLimitReason.PowerLimit;
        }

        float dischargePowerKw = _battery.AvailableDischargePowerKw;
        float driveByBattery = float.MaxValue;
        if (dischargePowerKw <= 0f) {
            driveByBattery = 0f;
            if (_battery.DischargeTemperatureFactor <= 1e-3f) {
                driveLimit |= TorqueLimitReason.Hot;
            } else {
                driveLimit |= TorqueLimitReason.SocLow;
            }
        } else if (absOmega > 1e-3f) {
            float etaDrive = Math.Clamp(_definition.Motor.DriveEfficiency, MinEfficiency, 1f);
            driveByBattery = dischargePowerKw * etaDrive * 1000f / absOmega;
            if (driveByBattery < motorDriveBoundary - 1e-3f) {
                driveLimit |= TorqueLimitReason.PowerLimit;
            }
        }

        float maxDrive = MathF.Max(0f, MathF.Min(motorDriveBoundary, driveByBattery));

        if (_battery.AvailableChargeEnergyKwh <= 1e-9f) {
            regenLimit |= RegenLimitReason.SocFull;
        }

        if (_battery.ChargeTemperatureFactor < 0.999f) {
            float packTemp = _battery.TemperatureC;
            if (packTemp <= _definition.Battery.ChargeDerateEndLowC) {
                regenLimit |= RegenLimitReason.Cold;
            } else {
                regenLimit |= RegenLimitReason.Hot;
            }
        }

        if (request.ForwardSpeedMs < _definition.Traction.RegenMinSpeedMs &&
            request.ForwardSpeedMs > -_definition.Traction.RegenMinSpeedMs) {
            regenLimit |= RegenLimitReason.SpeedTooLow;
        }

        float chargePowerKw = _battery.AvailableChargePowerKw;
        float regenByBattery = float.MaxValue;
        if (chargePowerKw <= 0f) {
            regenByBattery = 0f;
        } else if (absOmega > 1e-3f) {
            float etaRegen = Math.Clamp(_definition.Motor.RegenEfficiency, MinEfficiency, 1f);
            float tractionPowerKw = MathF.Max(0f, _definition.Traction.MaxRegenPowerKw);
            float mechanicalPowerLimitNm = tractionPowerKw > 0f
                ? tractionPowerKw * 1000f / absOmega
                : float.MaxValue;
            float dcPowerLimitNm = chargePowerKw * 1000f / (absOmega * etaRegen);
            regenByBattery = MathF.Min(mechanicalPowerLimitNm, dcPowerLimitNm);
            if (regenByBattery < motorRegenBoundary - 1e-3f) {
                regenLimit |= RegenLimitReason.PowerLimit;
            }
        }

        float maxRegen = MathF.Max(0f, MathF.Min(motorRegenBoundary, regenByBattery));

        TractionOutput traction = default;
        float driveRequestMagnitude;
        float regenRequestMagnitude;
        var manualDriveLimit = TorqueLimitReason.None;
        var manualRegenLimit = RegenLimitReason.None;

        if (request.ManualTorqueControl) {
            // P2 hybrid adapter path: the adapter owns pedal/creep/regen shaping and the engine
            // torque split; the core still enforces HV/thermal/interlock/energy boundaries.
            bool neutral = request.Selector == DriveSelector.Neutral;
            float manualDrive = float.IsFinite(request.ManualDriveTorqueNm)
                ? MathF.Max(0f, request.ManualDriveTorqueNm)
                : 0f;
            float manualRegen = float.IsFinite(request.ManualRegenTorqueNm)
                ? MathF.Max(0f, request.ManualRegenTorqueNm)
                : 0f;

            if (neutral) {
                manualDriveLimit |= TorqueLimitReason.DirectionGate;
                manualDrive = 0f;
            }

            if (!_begunDrivePermitted) {
                manualDriveLimit |= TorqueLimitReason.Interlock;
                manualDrive = 0f;
            }

            if (manualDrive > maxDrive) {
                manualDriveLimit |= TorqueLimitReason.PowerLimit;
                manualDrive = maxDrive;
            }

            bool regenPath = _begunGrounded && request.MechanicalPathEngaged && !request.AbsActive;
            if (!_begunGrounded) {
                manualRegenLimit |= RegenLimitReason.Airborne;
            }

            if (!request.MechanicalPathEngaged) {
                manualRegenLimit |= RegenLimitReason.NoMechanicalPath;
            }

            if (request.AbsActive) {
                manualRegenLimit |= RegenLimitReason.AbsActive;
            }

            if (!regenPath) {
                manualRegen = 0f;
            }

            if (manualRegen > maxRegen) {
                manualRegenLimit |= RegenLimitReason.PowerLimit;
                manualRegen = maxRegen;
            }

            traction.TargetMotorTorqueNm =
                request.Selector == DriveSelector.Reverse ? -manualDrive : manualDrive;
            traction.DriveLimit = manualDriveLimit;
            traction.RegenLimit = manualRegenLimit;
            driveRequestMagnitude = manualDrive;
            regenRequestMagnitude = manualRegen;
        } else {
            var tractionInput = new TractionInput {
                Dt = _begunPaused ? 0f : dt,
                Throttle = request.Throttle,
                BrakePedal = request.BrakePedal,
                Selector = request.Selector,
                DrivePermitted = _begunDrivePermitted,
                ParkingBrakeEngaged = request.ParkingBrakeEngaged,
                Grounded = request.Grounded,
                MechanicalPathEngaged = request.MechanicalPathEngaged,
                AbsActive = request.AbsActive,
                ShiftInProgress = request.ShiftInProgress,
                ForwardSpeedMs = request.ForwardSpeedMs,
                DrivenAxleAngularVelocityRadPerSec = request.DrivenAxleAngularVelocityRadPerSec,
                MaxDriveTorqueNm = maxDrive,
                MaxRegenTorqueNm = maxRegen,
                ReductionRatio = reduction,
                MaxRegenPowerKw = _definition.Traction.MaxRegenPowerKw,
            };

            traction = _traction.Compute(tractionInput);
            driveRequestMagnitude = MathF.Abs(traction.MotorTorqueNm);
            regenRequestMagnitude = traction.RegenTorqueNm;
        }

        float driveScale = 1f;
        float regenScale = 1f;
        float dcBusVoltageV = EstimateDcBusVoltage();
        float previousResolvedCarrierHz = _begunDriveState.CarrierFrequencyHz;
        DriveProgramCommand programCommand = default;
        DriveProgramInput programInput = default;
        if (_driveProgram != null && _vvvf != null) {
            // Pure candidate point (no state advance): the program selects the stage from the same
            // operating point the average model is about to execute, so command and execution agree.
            InductionMotorVvvfModel.CandidatePoint candidate = _vvvf.EstimateOperatingPoint(
                motorOmega, driveRequestMagnitude, regenRequestMagnitude, dcBusVoltageV);
            InductionMotorDefinition induction = _definition.Motor.Induction ?? new InductionMotorDefinition();
            programInput = new DriveProgramInput {
                StepIndex = request.StepIndex,
                Dt = _begunPaused ? 0f : dt,
                ElectricalHz = candidate.ElectricalFrequencyHz,
                MotoringRequestNm = driveRequestMagnitude,
                RegeneratingRequestNm = regenRequestMagnitude,
                Load01 = candidate.Load01,
                PreviousResolvedCarrierHz = previousResolvedCarrierHz,
                VehicleSpeedKphAbs = MathF.Abs(request.ForwardSpeedMs) * 3.6f,
                VehicleSpeedValid = float.IsFinite(request.ForwardSpeedMs),
                BrakePedal01 = request.BrakePedal,
                MechanicalRpm = PowertrainConversions.RadPerSecToRpm(motorOmega),
                DcBusVoltageV = dcBusVoltageV,
                BaseFrequencyHz = induction.BaseFrequencyHz,
                CarrierMinHz = induction.CarrierMinHz,
                CarrierMaxHz = induction.CarrierMaxHz,
                MaxSpeedRadPerSec = MaxSpeedRadPerSec(),
                HvReady = _begunHvClosed,
                DrivePermitted = _begunDrivePermitted,
                Grounded = request.Grounded,
                MechanicalPathEngaged = request.MechanicalPathEngaged,
                AbsActive = request.AbsActive,
                ShiftInProgress = request.ShiftInProgress,
                SafetyFault = false,
            };
            programCommand = _driveProgram.BeginStep(programInput);
        }

        if (_vvvf != null) {
            // Average induction V/f model: it only shapes the torque boundary and adds model losses;
            // the torque response, efficiency and thermal state still come from ElectricMotorModel,
            // so the energy ledger stays single-source (no second accounting path).
            InductionMotorVvvfModel.StepResult vvvf = _vvvf.Step(
                _begunPaused ? 0f : dt,
                motorOmega,
                driveRequestMagnitude,
                regenRequestMagnitude,
                dcBusVoltageV,
                _begunHvClosed,
                _begunDrivePermitted,
                request.Grounded,
                programCommand);
            driveScale = Math.Clamp(vvvf.DriveTorqueScale, 0f, 1f);
            regenScale = Math.Clamp(vvvf.RegenTorqueScale, 0f, 1f);
            _begunDriveState = vvvf.State;
            _begunVvvfLossKw = _begunPaused ? 0f : MathF.Max(0f, vvvf.ExtraLossKw);
            driveRequestMagnitude *= driveScale;
            regenRequestMagnitude *= regenScale;
            if (driveScale < 0.999f) {
                driveLimit |= TorqueLimitReason.PowerLimit;
            }
            if (regenScale < 0.999f) {
                regenLimit |= RegenLimitReason.PowerLimit;
            }

            if (_driveProgram != null) {
                // Record the resolved implementation (actual carrier / voltage utilization / working
                // region) and publish the controller's authoritative program state.
                _driveProgram.ObserveImplementation(vvvf.State, _begunPaused);
                _begunDriveState.Program = _driveProgram.State;
            } else {
                // Legacy path: still publish the observable program status (Legacy / InvalidFallback)
                // and id so a broken explicit reference is visible instead of silently "loaded".
                DriveProgramState legacy = _begunDriveState.Program;
                legacy.Status = _definition.TractionProgramStatus;
                legacy.ProgramId = NullIfEmpty(_definition.Motor.Induction?.DriveProgram);
                legacy.StatusMessage = NullIfEmpty(_definition.TractionProgramStatusMessage);
                _begunDriveState.Program = legacy;
            }
        } else {
            _begunVvvfLossKw = 0f;
            _begunDriveState = new ElectricDriveState {
                Available = true,
                Model = MotorDriveModel.Generic,
                PolePairs = 4,
                Load01 = Math.Clamp(
                    MathF.Max(
                        MathF.Abs(driveRequestMagnitude) / MathF.Max(1f, _definition.Motor.PeakTorqueNm),
                        MathF.Abs(regenRequestMagnitude) / MathF.Max(1f, _definition.Motor.PeakTorqueNm)),
                    0f,
                    1f),
                ExcitationEnabled = _begunHvClosed,
                CurrentProvenance = MotorCurrentProvenance.Unavailable,
                Program = new DriveProgramState {
                    Status = _definition.TractionProgramStatus,
                    ProgramId = NullIfEmpty(_definition.Motor.Induction?.DriveProgram),
                    StatusMessage = NullIfEmpty(_definition.TractionProgramStatusMessage),
                },
            };
        }

        _motor.Step(_begunPaused ? 0f : dt, motorOmega, driveRequestMagnitude,
                    regenRequestMagnitude, 1f, out float driveTorqueNm, out float regenTorqueNm);
        if (!_begunDrivePermitted) {
            // Drive interlocks (HV not READY, door open, plug inserted, selector/path/shift gate) are
            // hard cuts: drop the torque response so the proposal can never carry stale torque.
            _motor.ResetTorque();
            driveTorqueNm = 0f;
        }

        // The proposal must never exceed the authority boundary, even while the torque response is
        // still decaying from a previous operating point (e.g. entering overspeed or SOC derate).
        driveTorqueNm = MathF.Min(driveTorqueNm, maxDrive * driveScale);
        regenTorqueNm = MathF.Min(regenTorqueNm, maxRegen * regenScale);

        float driveSign = request.Selector == DriveSelector.Reverse ? -1f : 1f;

        var proposal = new PowertrainProposal {
            StepIndex = request.StepIndex,
            MotorTorqueNm = driveSign * driveTorqueNm,
            RegenTorqueNm = regenTorqueNm,
            TargetMotorTorqueNm = traction.TargetMotorTorqueNm,
            MaxDriveTorqueNm = maxDrive * driveScale,
            MaxRegenTorqueNm = maxRegen * regenScale,
            MotorRpm = PowertrainConversions.RadPerSecToRpm(motorOmega),
            MotorAngularVelocityRadPerSec = motorOmega,
            BatterySoc = _battery.Soc,
            BatteryEnergyKwh = _battery.EnergyKwh,
            BatteryTempC = _battery.TemperatureC,
            MotorTempC = _motor.TemperatureC,
            AuxLoadKw = _begunAuxKw,
            CompressorKw = _begunCompressorKw,
            CompressorRunning = _begunCompressorRunning,
            DrivePermitted = _begunDrivePermitted,
            Ready = _begunReady,
            HvState = _hv.State,
            DriveLimit = driveLimit | traction.DriveLimit,
            RegenLimit = regenLimit | traction.RegenLimit,
            ChargerPowerKw = _begunChargerPowerKw,
            Drive = _begunDriveState,
        };

        _begunMaxDriveTorqueNm = proposal.MaxDriveTorqueNm;
        _begunMaxRegenTorqueNm = proposal.MaxRegenTorqueNm;
        _proposal = proposal;
        return proposal;
    }

    /// <summary>
    /// Phase 5-6: settle energy from the actual executed motor-shaft work. Accepts exactly one commit
    /// per <c>StepIndex</c>; duplicates, stale indices and commits for a step that was not begun return
    /// <c>Accepted = false</c> without touching state, temperature or the energy ledger.
    /// </summary>
    public PowertrainStepResult CommitStep(in PowertrainExecution execution) {
        if (!_hasBegun ||
            execution.StepIndex != _begunStepIndex ||
            (_hasCommitted && execution.StepIndex <= _lastCommittedStepIndex)) {
            return BuildStateOnlyResult(execution.StepIndex, accepted: false);
        }

        _lastCommittedStepIndex = execution.StepIndex;
        _hasCommitted = true;

        if (_begunPaused) {
            var paused = BuildStateOnlyResult(execution.StepIndex, accepted: true);
            _lastResult = paused;
            return paused;
        }

        float dt = _begunDt;
        double dtSeconds = dt;

        float driveWorkJ = SanitizeWork(execution.MotorDriveWorkJ);
        float regenWorkJ = SanitizeWork(execution.MotorRegenWorkJ);
        float generatorWorkJ = SanitizeWork(execution.MotorGeneratorWorkJ);
        float crankWorkJ = SanitizeWork(execution.MotorCrankWorkJ);
        // Settlement trusts the measured executed work. Per-wheel ABS exits already appear as zero
        // executed regen work, so a whole-vehicle AbsActive latch must NOT discard real regen energy.
        bool regenAllowed = _begunGrounded && _begunMechanicalPath && !execution.Airborne;
        if (!regenAllowed) {
            regenWorkJ = 0f;
        }

        if (execution.Airborne) {
            driveWorkJ = 0f;
            regenWorkJ = 0f;
        }

        double driveWorkKwh = driveWorkJ / JPerKwh;
        double regenWorkKwh = regenWorkJ / JPerKwh;
        double generatorWorkKwh = generatorWorkJ / JPerKwh;
        double crankWorkKwh = crankWorkJ / JPerKwh;
        double netMechanicalKwh = driveWorkKwh + crankWorkKwh - regenWorkKwh - generatorWorkKwh;

        float etaDrive = Math.Clamp(_definition.Motor.DriveEfficiency, MinEfficiency, 1f);
        float etaRegen = Math.Clamp(_definition.Motor.RegenEfficiency, MinEfficiency, 1f);
        double motorDcKwh = (driveWorkKwh + crankWorkKwh) / etaDrive -
                            (regenWorkKwh + generatorWorkKwh) * etaRegen;

        float averageMotorTorqueNm = float.IsFinite(execution.AverageMotorTorqueNm)
            ? execution.AverageMotorTorqueNm
            : 0f;
        float averageMotorSpeed = float.IsFinite(execution.MotorSpeedRadPerSec)
            ? execution.MotorSpeedRadPerSec
            : 0f;

        double idleKwh = _begunHvClosed
            ? MathF.Max(0f, _definition.Motor.IdleElectronicsKw) * dtSeconds / SecondsPerHour
            : 0.0;
        double standstillLossKw = _motor.StandstillLossKw(averageMotorTorqueNm, averageMotorSpeed);
        double standstillKwh = standstillLossKw * dtSeconds / SecondsPerHour;
        double vvvfLossKwh = _begunVvvfLossKw * dtSeconds / SecondsPerHour;
        double motorConversionLossKwh = motorDcKwh - netMechanicalKwh;

        double auxKwh = _begunAuxKw * dtSeconds / SecondsPerHour;
        double compressorKwh = _begunCompressorKw * dtSeconds / SecondsPerHour;

        bool externalApplied = _externalChargeApplied && _externalChargeStepIndex == execution.StepIndex;
        double externalTerminalKwh = externalApplied ? _externalTerminalKwh : 0.0;
        double externalStoredKwh = externalApplied ? _externalStoredKwh : 0.0;
        double externalLossKwh = externalApplied ? _externalLossKwh : 0.0;
        double externalUnfulfilledKwh = externalApplied ? _externalUnfulfilledKwh : 0.0;
        double chargerCommitKwh = externalApplied
            ? 0.0
            : _begunChargerPowerKw * dtSeconds / SecondsPerHour;

        double terminalRequestKwh = motorDcKwh + idleKwh + standstillKwh + vvvfLossKwh + auxKwh +
                                    compressorKwh - chargerCommitKwh;
        float terminalRequestKw = (float)(terminalRequestKwh * SecondsPerHour / dtSeconds);
        float actualTerminalKw = _battery.Step(dt, terminalRequestKw, out float storePowerKw,
                                               out float batteryUnfulfilledKwh);
        double actualTerminalKwh = actualTerminalKw * dtSeconds / SecondsPerHour;
        double storeKwh = storePowerKw * dtSeconds / SecondsPerHour;
        double batteryLossKwh = storeKwh - actualTerminalKwh;

        double busLossKwh = motorConversionLossKwh + idleKwh + standstillKwh + vvvfLossKwh + auxKwh +
                            compressorKwh;
        double lossKwh = busLossKwh + batteryLossKwh + externalLossKwh;
        double netDepletionKwh = storeKwh - externalStoredKwh;
        double chargerInputKwh = chargerCommitKwh + externalTerminalKwh;
        double residualKwh = netDepletionKwh - (netMechanicalKwh + lossKwh) + chargerInputKwh;

        double motorHeatKj = (motorConversionLossKwh + idleKwh + standstillKwh + vvvfLossKwh) * 3600.0;
        _motor.AddLossKj((float)motorHeatKj, dt);
        _motor.Cool(dt, _begunAmbientTempC);

        float distanceSpeed = MathF.Abs(_begunForwardSpeedMs);
        if (distanceSpeed < 1e-4f) {
            distanceSpeed = MathF.Abs(_begunAxleAngularVelocityRadPerSec) *
                            MathF.Max(0f, _definition.Drivetrain.WheelRadiusM);
        }

        double stepDistanceM = distanceSpeed * dtSeconds;
        _distanceM += stepDistanceM;
        _rangeEnergyKwh += Math.Max(0.0, netDepletionKwh);
        _totalRegenKwh += regenWorkKwh;
        _totalAuxKwh += auxKwh;
        _totalCompressorKwh += compressorKwh;

        float proposedDrive = MathF.Max(0f, _proposal?.MotorTorqueNm ?? 0f);
        float proposedRegen = MathF.Max(0f, _proposal?.RegenTorqueNm ?? 0f);
        float actualDrive = MathF.Max(0f, averageMotorTorqueNm);
        float actualRegen = MathF.Max(0f, -averageMotorTorqueNm);
        float unfulfilledDrive = MathF.Max(0f, proposedDrive - actualDrive);
        float unfulfilledRegen = MathF.Max(0f, proposedRegen - actualRegen);
        float unfulfilledEnergyKwh = MathF.Abs(batteryUnfulfilledKwh) + (float)externalUnfulfilledKwh;

        double chargerTotalKwh = chargerCommitKwh + externalTerminalKwh;
        double terminalNetKwh = actualTerminalKwh - externalTerminalKwh;

        var result = BuildStateOnlyResult(execution.StepIndex, accepted: true);
        result.MotorRpm = PowertrainConversions.RadPerSecToRpm(averageMotorSpeed);
        result.MotorTorqueNm = averageMotorTorqueNm;
        result.MotorMechanicalPowerKw = (float)(netMechanicalKwh * SecondsPerHour / dtSeconds);
        result.MotorDcPowerKw = (float)((motorDcKwh + idleKwh + standstillKwh + vvvfLossKwh) *
                                        SecondsPerHour / dtSeconds);
        result.AuxPowerKw = _begunAuxKw;
        result.CompressorPowerKw = _begunCompressorKw;
        result.ChargerPowerKw = (float)(chargerTotalKwh * SecondsPerHour / dtSeconds);
        result.GeneratorPowerKw = (float)(generatorWorkKwh * etaRegen * SecondsPerHour / dtSeconds);
        result.CrankPowerKw = (float)(crankWorkKwh / etaDrive * SecondsPerHour / dtSeconds);
        result.TerminalPowerKw = (float)(terminalNetKwh * SecondsPerHour / dtSeconds);
        result.BatteryStorePowerKw = (float)(netDepletionKwh * SecondsPerHour / dtSeconds);
        result.UnfulfilledDriveTorqueNm = unfulfilledDrive;
        result.UnfulfilledRegenTorqueNm = unfulfilledRegen;
        result.UnfulfilledEnergyKwh = unfulfilledEnergyKwh;
        result.RegenBrakeWorkKwh = (float)regenWorkKwh;
        result.DriveWorkKwh = (float)driveWorkKwh;
        result.GeneratorWorkKwh = (float)generatorWorkKwh;
        result.CrankWorkKwh = (float)crankWorkKwh;
        result.LossKwh = (float)lossKwh;
        result.EnergyResidualKwh = (float)residualKwh;
        result.DistanceTravelledM = (float)stepDistanceM;
        result.RangeKmEstimate = RangeKmEstimate;

        // Realized power flow comes from the committed execution work, not from the requested branch:
        // an interlock-blocked regen request must not be reported as charging.
        ElectricPowerFlow realizedFlow = ClassifyRealizedPowerFlow(
            driveWorkKwh, regenWorkKwh, generatorWorkKwh, crankWorkKwh);
        ElectricDriveState driveState = result.Drive;
        driveState.Program.RealizedPowerFlow = realizedFlow;
        result.Drive = driveState;

        _lastResult = result;
        return result;
    }

    /// <summary>
    /// Capture an engine-independent serializable session snapshot (P3). <paramref name="simTimeSeconds"/>
    /// is the caller's simulated clock (never wall-clock time); <paramref name="paused"/> records the
    /// pause state so a reload can restore it.
    /// </summary>
    public ElectrifiedSessionState CaptureSession(float simTimeSeconds, bool paused) => new() {
        SchemaVersion = ElectrifiedSessionState.CurrentSchemaVersion,
        EnergyKwh = _battery.EnergyKwh,
        Soc = _battery.Soc,
        DistanceTravelledM = DistanceTravelledM,
        TotalConsumedKwh = TotalConsumedKwh,
        TotalRegenKwh = TotalRegenKwh,
        TotalChargedKwh = TotalChargedKwh,
        TotalAuxKwh = TotalAuxKwh,
        TotalCompressorKwh = TotalCompressorKwh,
        Paused = paused,
        SimTimeSeconds = float.IsFinite(simTimeSeconds) && simTimeSeconds > 0f ? simTimeSeconds : 0f,
    };

    /// <summary>
    /// Restore energy/distance/totals from a session snapshot (save load, respawn, teleport). Energy is
    /// authoritative and preserved; distance is restored verbatim so a teleport/reposition adds no
    /// travel. Call between physics steps, not between BeginStep and CommitStep. The commit protocol is
    /// reset so the next step can start at any StepIndex.
    /// </summary>
    public void RestoreSession(ElectrifiedSessionState state) {
        if (state == null) {
            throw new ArgumentNullException(nameof(state));
        }

        if (state.SchemaVersion != ElectrifiedSessionState.CurrentSchemaVersion) {
            throw new ArgumentException(
                $"unsupported session schema version {state.SchemaVersion} " +
                $"(expected {ElectrifiedSessionState.CurrentSchemaVersion})", nameof(state));
        }

        _battery.RestoreState(state.EnergyKwh, _battery.TemperatureC, state.TotalConsumedKwh,
                              state.TotalChargedKwh, _battery.TotalLossKwh);
        _distanceM = Math.Max(0f, state.DistanceTravelledM);
        _totalRegenKwh = Math.Max(0f, state.TotalRegenKwh);
        _totalAuxKwh = Math.Max(0f, state.TotalAuxKwh);
        _totalCompressorKwh = Math.Max(0f, state.TotalCompressorKwh);
        _rangeEnergyKwh = 0.0;
        _proposal = null;
        _lastResult = null;
        _hasBegun = false;
        _hasCommitted = false;
        _lastCommittedStepIndex = long.MinValue;
        _externalChargeApplied = false;
        _externalChargeStepIndex = long.MinValue;
        _chargingModel.ResetSession();
        _driveProgram?.Reset();
    }

    /// <summary>
    /// Charging-only energy path for a plugged-in vehicle that is not using the driving loop. Applies
    /// the charger power through the battery (with charge efficiency and thermal update) and marks the
    /// step so <see cref="CommitStep"/> does not settle the same charger energy a second time.
    /// Requires <see cref="BeginStep"/> for the same step to have been called first (the charging
    /// session timer lives in <c>BeginStep</c>).
    /// </summary>
    public void ApplyExternalCharging(float dt, in PowertrainStepRequest request) {
        if (!(dt > 0f) || !float.IsFinite(dt)) {
            return;
        }

        if (!_hasBegun || request.StepIndex != _begunStepIndex) {
            return;
        }

        if (_externalChargeApplied && _externalChargeStepIndex == _begunStepIndex) {
            return;
        }

        if (!request.ChargingPlugInserted || _hv.State != HighVoltageState.Charging || !_hv.Charging) {
            return;
        }

        float chargerPowerKw = ComputeChargerPowerKw(request);
        if (!(chargerPowerKw > 0f)) {
            return;
        }

        float actualTerminalKw = _battery.Step(dt, -chargerPowerKw, out float storePowerKw,
                                               out float unfulfilledKwh);
        double terminalKwh = -actualTerminalKw * dt / SecondsPerHour;
        double storedKwh = -storePowerKw * dt / SecondsPerHour;
        _externalChargeApplied = true;
        _externalChargeStepIndex = _begunStepIndex;
        _externalTerminalKwh = Math.Max(0.0, terminalKwh);
        _externalStoredKwh = Math.Max(0.0, storedKwh);
        _externalLossKwh = Math.Max(0.0, terminalKwh - storedKwh);
        _externalUnfulfilledKwh = unfulfilledKwh;
    }

    float ComputeChargerPowerKw(in PowertrainStepRequest request) {
        if (_hv.State != HighVoltageState.Charging || !_hv.Charging ||
            !request.ChargingPlugInserted) {
            return 0f;
        }

        if (!_chargingModel.SessionReady) {
            return 0f;
        }

        return _chargingModel.ComputePowerKw(_battery.Soc, _battery.TemperatureC,
                                             _battery.AvailableChargePowerKw);
    }

    PowertrainStepResult BuildStateOnlyResult(long stepIndex, bool accepted) {
        var result = new PowertrainStepResult {
            StepIndex = stepIndex,
            Accepted = accepted,
            HvState = _hv.State,
            Ready = _hv.State == HighVoltageState.Ready,
            DrivePermitted = _begunDrivePermitted,
            BatterySoc = _battery.Soc,
            BatteryEnergyKwh = _battery.EnergyKwh,
            BatteryTempC = _battery.TemperatureC,
            MotorTempC = _motor.TemperatureC,
            MotorRpm = PowertrainConversions.RadPerSecToRpm(_begunMotorOmega),
            MotorTorqueNm = _motor.TorqueNm,
            DriveLimit = _proposal?.DriveLimit ?? TorqueLimitReason.None,
            RegenLimit = _proposal?.RegenLimit ?? RegenLimitReason.None,
            RangeKmEstimate = RangeKmEstimate,
            Drive = _begunDriveState,
        };

        if (_lastResult != null && !accepted) {
            result.HvState = _lastResult.HvState;
            result.Ready = _lastResult.Ready;
            result.DrivePermitted = _lastResult.DrivePermitted;
            result.MotorRpm = _lastResult.MotorRpm;
            result.MotorTorqueNm = _lastResult.MotorTorqueNm;
            result.DriveLimit = _lastResult.DriveLimit;
            result.RegenLimit = _lastResult.RegenLimit;
        }

        return result;
    }

    static float SanitizeWork(float workJ) =>
        float.IsFinite(workJ) && workJ > 0f ? workJ : 0f;

    /// <summary>
    /// Reset only the traction-program runtime state (branch/stage/guard/sync/transition log). Used on
    /// teleport, respawn and vehicle-pool reuse without touching the energy ledger.
    /// </summary>
    public void ResetDriveProgram() => _driveProgram?.Reset();

    static ElectricPowerFlow ClassifyRealizedPowerFlow(double driveKwh, double regenKwh,
                                                       double generatorKwh, double crankKwh) {
        double delivered = Math.Max(0.0, driveKwh) + Math.Max(0.0, crankKwh);
        double absorbed = Math.Max(0.0, regenKwh) + Math.Max(0.0, generatorKwh);
        const double epsilonKwh = 1e-12;
        if (delivered > absorbed + epsilonKwh) {
            return ElectricPowerFlow.Discharging;
        }

        if (absorbed > delivered + epsilonKwh) {
            return ElectricPowerFlow.Charging;
        }

        return ElectricPowerFlow.None;
    }

    static string? NullIfEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;

    float MaxSpeedRadPerSec() {
        float rpm = _definition.Motor.MaxSpeedRpm;
        return float.IsFinite(rpm) && rpm > 0f ? rpm * (2f * MathF.PI) / 60f : 0f;
    }

    /// <summary>
    /// DC-bus voltage estimate used only by the average VVVF model (no electrical network is
    /// simulated): nominal bus scaled mildly by SOC so field-weakening/voltage limiting responds to a
    /// depleted pack. Clamped to [0.80, 1.10] × nominal.
    /// </summary>
    float EstimateDcBusVoltage() {
        float nominal = _definition.Motor.Induction?.DcBusNominalV ?? 600f;
        if (!float.IsFinite(nominal) || nominal <= 0f) {
            nominal = 600f;
        }

        float soc = Math.Clamp(_battery.Soc, 0f, 1f);
        float factor = Math.Clamp(0.85f + 0.25f * soc, 0.80f, 1.10f);
        return nominal * factor;
    }
}
