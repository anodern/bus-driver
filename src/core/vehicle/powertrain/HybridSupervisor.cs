using System;

namespace BusDriver.Core.Vehicle.Powertrain;

/// <summary>Per-step input for <see cref="HybridSupervisor"/> (implementation contract §3.5).</summary>
public struct HybridInput {
    /// <summary>Step duration, s. Non-positive = paused: no timer or mode advance.</summary>
    public float dt;

    /// <summary>Drive pedal, [0,1].</summary>
    public float Throttle;

    /// <summary>Brake pedal, [0,1].</summary>
    public float BrakePedal;

    /// <summary>Vehicle forward speed, m/s (positive forward).</summary>
    public float ForwardSpeedMs;

    /// <summary>Driven-axle mean angular velocity, rad/s.</summary>
    public float DrivenAxleAngularVelocityRadPerSec;

    /// <summary>Battery SOC inside the usable window, [0,1].</summary>
    public float Soc;

    /// <summary>Auxiliary electric load, kW (may justify running/charging the engine).</summary>
    public float AuxLoadKw;

    /// <summary>Reservoir pressure, bar (air reserve trigger / stop inhibitor).</summary>
    public float ReservoirPressureBar;

    /// <summary>Whole-vehicle ground contact.</summary>
    public bool Grounded;

    /// <summary>ABS active on a driven axle (blocks regen).</summary>
    public bool AbsActive;

    /// <summary>Door open (drive interlock).</summary>
    public bool DoorOpen;

    /// <summary>Charging plug inserted (blocks engine start; requests stop).</summary>
    public bool ChargingPlugInserted;

    /// <summary>Vehicle parked (no traction demand).</summary>
    public bool Parked;

    /// <summary>HVAC request.</summary>
    public bool HvacOn;

    /// <summary>Motor/inverter temperature, °C.</summary>
    public float MotorTempC;

    /// <summary>Engine speed feedback, rpm.</summary>
    public float EngineRpm;

    /// <summary>Engine running feedback (adapter/model). Adopted when it reports an external start.</summary>
    public bool EngineRunning;

    /// <summary>Current mechanical gear (0 = neutral / Kgear open).</summary>
    public int MechanicalGear;

    /// <summary>Adapter reports a shift already in progress (torque interrupt).</summary>
    public bool ShiftInProgress;

    /// <summary>
    /// One-shot adapter command (P2 extension beyond §3.5): StartEngine forces a start (still blocked
    /// by the charging plug), StopEngine forces a stop, Shift starts an AMT torque-interrupt phase.
    /// </summary>
    public HybridToggle Toggle;
}

/// <summary>
/// Deterministic parallel-hybrid supervisor (P2): energy management, engine start/stop with minimum
/// run/off timers + SOC hysteresis, C0 clutch engagement (slip target) and AMT torque-interrupt mode.
///
/// It owns only policy state (no energy, no torque execution). The adapter executes the outputs
/// through the common electric ledger and reports actual motor-shaft work back through
/// <see cref="PowertrainExecution"/>. All timers advance only with a positive <c>dt</c>; there is no
/// randomness, wall clock or shared mutable state.
/// </summary>
public sealed class HybridSupervisor {
    const float PedalEpsilon = 0.02f;
    const float ChargeDemandEpsilon = 0.05f;

    readonly HybridDefinition _definition;

    bool _engineRunning;
    bool _starting;
    bool _stopping;
    bool _shifting;
    bool _c0Engaged;

    double _crankSeconds;
    double _engageSeconds;
    double _runSeconds;
    double _offSeconds;
    double _stopSeconds;
    double _shiftSeconds;

    float _slipTarget = 1f;
    float _lastSteadyFraction;

    HybridMode _mode = HybridMode.Ready;
    bool _engineStartRequested;
    bool _engineStopRequested;
    bool _amtShiftRequested;
    float _engineTorqueFraction;
    float _motorAssistTorqueNm;
    float _generatorTorqueNm;

    public HybridSupervisor(HybridDefinition definition) {
        _definition = definition ?? throw new ArgumentNullException(nameof(definition));
        Reset();
    }

    public HybridDefinition Definition => _definition;

    /// <summary>Current supervisory mode.</summary>
    public HybridMode Mode => _mode;

    /// <summary>Starter request: true for the whole crank/engagement phase (HybridMode.EngineStarting).</summary>
    public bool EngineStartRequested => _engineStartRequested;

    /// <summary>Engine stop request: true while the engine torque is ramped down (stopping phase).</summary>
    public bool EngineStopRequested => _engineStopRequested;

    /// <summary>Share of the engine's available torque requested for traction, [0,1].</summary>
    public float EngineTorqueFraction => _engineTorqueFraction;

    /// <summary>Motor shaft torque request for engine cranking / electric assist, N·m (&gt;= 0).</summary>
    public float MotorAssistTorqueNm => _motorAssistTorqueNm;

    /// <summary>Generator load torque at the motor shaft, N·m (negative = generating).</summary>
    public float GeneratorTorqueNm => _generatorTorqueNm;

    /// <summary>True when C0 is locked (engine and motor/common shaft rigidly connected).</summary>
    public bool C0Engaged => _c0Engaged;

    /// <summary>C0 slip target: 0 = locked, 1 = fully slipping/open (crank / disengage ramp).</summary>
    public float C0SlipTarget => _slipTarget;

    /// <summary>AMT torque-interrupt request (mode AmtShift).</summary>
    public bool AmtShiftRequested => _amtShiftRequested;

    /// <summary>Supervisor view of the engine run state (matches the start/stop phases).</summary>
    public bool EngineRunning => _engineRunning;

    /// <summary>Seconds the engine has been running since the last start.</summary>
    public float EngineRunSeconds => (float)_runSeconds;

    /// <summary>Seconds the engine has been off since the last stop.</summary>
    public float EngineOffSeconds => (float)_offSeconds;

    /// <summary>True while an AMT torque-interrupt phase is active.</summary>
    public bool ShiftInProgress => _shifting;

    /// <summary>Return to the engine-off / standstill state (respawn, teleport, save-game load).</summary>
    public void Reset() {
        _engineRunning = false;
        _starting = false;
        _stopping = false;
        _shifting = false;
        _c0Engaged = false;
        _crankSeconds = 0.0;
        _engageSeconds = 0.0;
        _runSeconds = 0.0;
        _offSeconds = Math.Max(0f, _definition.MinEngineOffSeconds);
        _stopSeconds = 0.0;
        _shiftSeconds = 0.0;
        _slipTarget = 1f;
        _lastSteadyFraction = 0f;
        _mode = HybridMode.Ready;
        _engineStartRequested = false;
        _engineStopRequested = false;
        _amtShiftRequested = false;
        _engineTorqueFraction = 0f;
        _motorAssistTorqueNm = 0f;
        _generatorTorqueNm = 0f;
    }

    /// <summary>Advance one simulated step and update all outputs.</summary>
    public void Step(in HybridInput input) {
        _engineStartRequested = false;
        _engineStopRequested = false;
        _amtShiftRequested = false;

        if (!(input.dt > 0f) || !float.IsFinite(input.dt)) {
            // Paused step: hold the current outputs and all timers.
            return;
        }

        float dt = input.dt;
        HybridToggle toggle = input.Toggle;

        // Adopt an external engine start (adapter/model fires the engine itself).
        if (input.EngineRunning && !_engineRunning && !_starting && !_stopping) {
            _engineRunning = true;
            _c0Engaged = true;
            _slipTarget = 0f;
            _runSeconds = 0.0;
        }

        // ---- Advance in-progress phases. ----
        if (_starting) {
            if (!_engineRunning) {
                _crankSeconds += dt;
                if (_crankSeconds >= MathF.Max(0f, _definition.EngineStartSeconds)) {
                    _engineRunning = true;
                    _runSeconds = 0.0;
                }
            } else {
                _engageSeconds += dt;
                float ramp = MathF.Max(1e-3f, _definition.AmtTorqueRampSeconds);
                _slipTarget = Math.Clamp(1f - (float)(_engageSeconds / ramp), 0f, 1f);
                if (_slipTarget <= 0f) {
                    _slipTarget = 0f;
                    _starting = false;
                    _c0Engaged = true;
                }
            }
        } else if (_stopping) {
            _stopSeconds += dt;
            float stopRamp = MathF.Max(1e-3f, _definition.EngineStopSeconds);
            _slipTarget = Math.Clamp((float)(_stopSeconds / stopRamp), 0f, 1f);
            if (_stopSeconds >= stopRamp) {
                _stopping = false;
                _engineRunning = false;
                _c0Engaged = false;
                _slipTarget = 1f;
                _offSeconds = 0.0;
                _lastSteadyFraction = 0f;
            }
        } else {
            if (_engineRunning) {
                _runSeconds += dt;
            } else {
                _offSeconds += dt;
            }

            if (_shifting) {
                _shiftSeconds += dt;
                if (_shiftSeconds >= MathF.Max(0f, _definition.AmtShiftSeconds)) {
                    _shifting = false;
                    _shiftSeconds = 0.0;
                }
            }
        }

        // ---- Begin an AMT torque interrupt (explicit command only; gear choice lives in the AMT). ----
        if (!_starting && !_stopping && !_shifting && _engineRunning &&
            toggle == HybridToggle.Shift) {
            _shifting = true;
            _shiftSeconds = 0.0;
        }

        // ---- Engine start decision. ----
        if (!_starting && !_stopping && !_engineRunning) {
            bool forceStart = input.Soc < _definition.SocForceStartBelow;
            bool socStart = input.Soc < _definition.SocStartEngineBelow;
            bool loadStart = input.Throttle >= 0.75f;
            bool speedLoadStart = MathF.Abs(input.ForwardSpeedMs) > _definition.EngineStartMinSpeedMs &&
                                  input.Throttle >= 0.35f;
            bool airReserve = input.ReservoirPressureBar < _definition.Accessories.CompressorOnPressureBar;
            bool auxLoad = input.AuxLoadKw >= 8f;
            bool commandedStart = toggle == HybridToggle.StartEngine;

            bool startWanted = forceStart || socStart || loadStart || speedLoadStart || airReserve ||
                               auxLoad || commandedStart;
            bool offTimerElapsed = _offSeconds >= MathF.Max(0f, _definition.MinEngineOffSeconds);
            if (startWanted && !input.ChargingPlugInserted && (forceStart || commandedStart || offTimerElapsed)) {
                _starting = true;
                _crankSeconds = 0.0;
                _engageSeconds = 0.0;
                _engineRunning = false;
                _c0Engaged = false;
                _slipTarget = 1f;
                _offSeconds = 0.0;
            }
        }

        // ---- Engine stop decision. ----
        if (!_starting && !_stopping && _engineRunning) {
            bool forceStop = toggle == HybridToggle.StopEngine || input.ChargingPlugInserted;
            bool socStop = input.Soc > _definition.SocStopEngineAbove;
            bool runTimerElapsed = _runSeconds >= MathF.Max(0f, _definition.MinEngineRunSeconds);
            bool pressureOk = input.ReservoirPressureBar >= _definition.Accessories.CompressorOnPressureBar;
            bool lowDemand = input.Throttle <= 0.4f;
            bool autoStop = socStop && runTimerElapsed && pressureOk && lowDemand;
            if (forceStop || autoStop) {
                _stopping = true;
                _stopSeconds = 0.0;
            }
        }

        // ---- Outputs / mode. ----
        if (_shifting || input.ShiftInProgress) {
            _mode = HybridMode.AmtShift;
            _amtShiftRequested = _shifting;
            _engineTorqueFraction = 0f;
            _motorAssistTorqueNm = 0f;
            _generatorTorqueNm = 0f;
            _c0Engaged = false;
            _slipTarget = 1f;
            return;
        }

        if (_starting) {
            _mode = HybridMode.EngineStarting;
            _engineStartRequested = true;
            _engineTorqueFraction = 0f;
            _motorAssistTorqueNm = MathF.Max(0f, _definition.EngineCrankTorqueNm);
            _generatorTorqueNm = 0f;
            _c0Engaged = false;
            _slipTarget = _engineRunning ? _slipTarget : 1f;
            return;
        }

        if (_stopping) {
            _mode = MathF.Abs(input.ForwardSpeedMs) > 0.1f || input.Throttle > PedalEpsilon
                ? HybridMode.ElectricLaunch
                : HybridMode.Ready;
            _engineStopRequested = true;
            float stopRamp = MathF.Max(1e-3f, _definition.EngineStopSeconds);
            float ramp = Math.Clamp((float)(_stopSeconds / stopRamp), 0f, 1f);
            _engineTorqueFraction = _lastSteadyFraction * (1f - ramp);
            _motorAssistTorqueNm = 0f;
            _generatorTorqueNm = 0f;
            _c0Engaged = false;
            _slipTarget = ramp;
            return;
        }

        if (!_engineRunning) {
            bool regen = IsRegenActive(input);
            _mode = regen
                ? HybridMode.Regeneration
                : (IsTractionDemand(input) ? HybridMode.ElectricLaunch : HybridMode.Ready);
            _engineTorqueFraction = 0f;
            _motorAssistTorqueNm = 0f;
            _generatorTorqueNm = 0f;
            _c0Engaged = false;
            _slipTarget = 1f;
            return;
        }

        // Engine running with C0 locked.
        _c0Engaged = true;
        _slipTarget = 0f;
        float chargeDemand = ComputeChargeDemand(input);
        if (input.ChargingPlugInserted || input.DoorOpen || input.Parked) {
            _mode = HybridMode.Ready;
            _engineTorqueFraction = 0f;
            _motorAssistTorqueNm = 0f;
            _generatorTorqueNm = 0f;
        } else if (IsRegenActive(input)) {
            _mode = HybridMode.Regeneration;
            _engineTorqueFraction = 0f;
            _motorAssistTorqueNm = 0f;
            _generatorTorqueNm = 0f;
        } else if (chargeDemand > ChargeDemandEpsilon) {
            _mode = HybridMode.EngineDriveCharge;
            float capacity = MathF.Max(0f, _definition.C0CapacityNm);
            _generatorTorqueNm = -capacity * chargeDemand;
            _engineTorqueFraction = Math.Clamp(input.Throttle * (1f - 0.5f * chargeDemand), 0f, 1f);
            _motorAssistTorqueNm = 0f;
        } else if (input.Throttle > 0.75f && input.Soc > _definition.AssistSocFloor) {
            _mode = HybridMode.EngineAssist;
            float peak = MathF.Max(0f, _definition.Motor.PeakTorqueNm);
            _engineTorqueFraction = Math.Clamp(input.Throttle, 0f, 1f);
            _motorAssistTorqueNm = peak * Math.Clamp((input.Throttle - 0.5f) * 2f, 0f, 0.5f);
            _generatorTorqueNm = 0f;
        } else {
            _mode = HybridMode.EngineDrive;
            _engineTorqueFraction = Math.Clamp(input.Throttle, 0f, 1f);
            _motorAssistTorqueNm = 0f;
            _generatorTorqueNm = 0f;
        }

        _lastSteadyFraction = _engineTorqueFraction;
    }

    /// <summary>
    /// Generator/charge demand in [0,1]: 0 at/above <c>SocStopEngineAbove</c>, 1 at/below
    /// <c>SocForceStartBelow</c>; boosted to 1 by the air-pressure reserve and 0.5 by a large aux load.
    /// </summary>
    public float ComputeChargeDemand(in HybridInput input) {
        float soc = Math.Clamp(input.Soc, 0f, 1f);
        if (soc > _definition.ChargeSocCeiling) {
            return 0f;
        }

        float span = _definition.SocStopEngineAbove - _definition.SocForceStartBelow;
        float socDemand = span > 1e-6f
            ? Math.Clamp((_definition.SocStopEngineAbove - soc) / span, 0f, 1f)
            : (soc < _definition.SocStopEngineAbove ? 1f : 0f);
        float airDemand = input.ReservoirPressureBar < _definition.Accessories.CompressorOnPressureBar
            ? 1f
            : 0f;
        float auxDemand = input.AuxLoadKw >= 8f ? 0.5f : 0f;
        return MathF.Max(socDemand, MathF.Max(airDemand, auxDemand));
    }

    bool IsRegenActive(in HybridInput input) {
        if (!input.Grounded || input.AbsActive) {
            return false;
        }

        if (MathF.Abs(input.ForwardSpeedMs) < _definition.Traction.RegenMinSpeedMs) {
            return false;
        }

        return input.BrakePedal > 0.05f || input.Throttle <= PedalEpsilon;
    }

    static bool IsTractionDemand(in HybridInput input) =>
        input.Throttle > PedalEpsilon || MathF.Abs(input.ForwardSpeedMs) > 0.1f;
}
