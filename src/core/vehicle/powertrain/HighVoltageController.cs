using System;

namespace BusDriver.Core.Vehicle.Powertrain;

/// <summary>
/// High-voltage contactor / plug state machine:
/// <c>Off → Precharging → Ready</c> plus <c>Charging</c>, <c>Fault</c> and <c>Shutdown</c>.
///
/// All phases advance only with a positive simulated <c>dt</c> (paused steps do not move timers).
/// The state is per instance; the controller owns one instance per vehicle.
/// </summary>
public sealed class HighVoltageController {
    readonly HighVoltageDefinition _definition;
    HighVoltageState _state = HighVoltageState.Off;
    double _prechargeSeconds;
    double _phaseSeconds;
    double _plugEngagedSeconds;
    double _plugReleasedSeconds;
    bool _plugInserted;
    string _faultReason = "";

    public HighVoltageController(HighVoltageDefinition definition) {
        _definition = definition ?? throw new ArgumentNullException(nameof(definition));
    }

    /// <summary>Current state.</summary>
    public HighVoltageState State => _state;

    /// <summary>Precharge ramp progress in [0,1]; 0 outside the precharge phase.</summary>
    public float PrechargeFraction => _state == HighVoltageState.Precharging
        ? (float)Math.Clamp(_prechargeSeconds / Math.Max(1e-3, _definition.PrechargeSeconds), 0.0, 1.0)
        : 0f;

    /// <summary>True once the charging plug is engaged and charger power may flow.</summary>
    public bool Charging => _state == HighVoltageState.Charging &&
                            _plugInserted &&
                            _plugEngagedSeconds >= MathF.Max(0f, _definition.PlugEngageSeconds);

    /// <summary>Charging plug physically inserted at the last advance.</summary>
    public bool PlugInserted => _plugInserted;

    /// <summary>Plug engage progress in [0,1] while in the Charging state.</summary>
    public float PlugEngageFraction => _definition.PlugEngageSeconds > 0f
        ? (float)Math.Clamp(_plugEngagedSeconds / _definition.PlugEngageSeconds, 0.0, 1.0)
        : 1f;

    /// <summary>Last fault reason passed to <see cref="TriggerFault"/>.</summary>
    public string FaultReason => _faultReason;

    /// <summary>Traction is permitted only in the READY state.</summary>
    public bool DrivePermitted => _state == HighVoltageState.Ready;

    /// <summary>
    /// Advance the state machine by one simulated step. <paramref name="fault"/> latches a fault;
    /// <paramref name="paused"/> or a non-positive <paramref name="dt"/> freezes every timer.
    /// </summary>
    public void Step(float dt, bool powerOnRequested, bool powerOffRequested,
                     bool chargingPlugInserted, bool fault, bool paused) {
        if (paused || !(dt > 0f) || !float.IsFinite(dt)) {
            return;
        }

        _plugInserted = chargingPlugInserted;

        if (fault) {
            if (_state != HighVoltageState.Fault) {
                _faultReason = "fault input";
            }

            _state = HighVoltageState.Fault;
            _phaseSeconds = 0.0;
            _plugEngagedSeconds = 0.0;
            _plugReleasedSeconds = 0.0;
            return;
        }

        double step = dt;
        switch (_state) {
            case HighVoltageState.Off:
                _prechargeSeconds = 0.0;
                _phaseSeconds = 0.0;
                _plugEngagedSeconds = 0.0;
                _plugReleasedSeconds = 0.0;
                if (powerOnRequested && !powerOffRequested) {
                    _state = HighVoltageState.Precharging;
                }
                break;

            case HighVoltageState.Precharging:
                if (!powerOnRequested || powerOffRequested) {
                    EnterShutdown();
                    break;
                }

                _prechargeSeconds += step;
                if (_prechargeSeconds >= Math.Max(0f, _definition.PrechargeSeconds) + Math.Max(0f, _definition.ReadySeconds)) {
                    _state = chargingPlugInserted ? HighVoltageState.Charging : HighVoltageState.Ready;
                    _phaseSeconds = 0.0;
                    _plugEngagedSeconds = 0.0;
                    _plugReleasedSeconds = 0.0;
                }
                break;

            case HighVoltageState.Ready:
                if (powerOffRequested) {
                    EnterShutdown();
                } else if (chargingPlugInserted) {
                    _state = HighVoltageState.Charging;
                    _plugEngagedSeconds = 0.0;
                    _plugReleasedSeconds = 0.0;
                }
                break;

            case HighVoltageState.Charging:
                if (powerOffRequested) {
                    EnterShutdown();
                    break;
                }

                if (chargingPlugInserted) {
                    _plugEngagedSeconds += step;
                    _plugReleasedSeconds = 0.0;
                } else {
                    _plugEngagedSeconds = 0.0;
                    _plugReleasedSeconds += step;
                    if (_plugReleasedSeconds >= MathF.Max(0f, _definition.PlugReleaseSeconds)) {
                        _state = powerOnRequested ? HighVoltageState.Ready : HighVoltageState.Shutdown;
                        _phaseSeconds = 0.0;
                        _plugReleasedSeconds = 0.0;
                        _prechargeSeconds = Math.Max(_prechargeSeconds, 0.0);
                    }
                }
                break;

            case HighVoltageState.Shutdown:
                _phaseSeconds += step;
                if (_phaseSeconds >= MathF.Max(0f, _definition.ShutdownSeconds)) {
                    _state = HighVoltageState.Off;
                    _phaseSeconds = 0.0;
                    _prechargeSeconds = 0.0;
                    _plugEngagedSeconds = 0.0;
                    _plugReleasedSeconds = 0.0;
                }
                break;

            case HighVoltageState.Fault:
                _phaseSeconds += step;
                if (_phaseSeconds >= MathF.Max(0f, _definition.FaultResetSeconds)) {
                    _state = HighVoltageState.Off;
                    _phaseSeconds = 0.0;
                    _faultReason = "";
                    _prechargeSeconds = 0.0;
                    _plugEngagedSeconds = 0.0;
                    _plugReleasedSeconds = 0.0;
                }
                break;
        }
    }

    /// <summary>Latch a fault immediately (e.g. from the adapter's safety checks).</summary>
    public void TriggerFault(string reason) {
        _state = HighVoltageState.Fault;
        _phaseSeconds = 0.0;
        _plugEngagedSeconds = 0.0;
        _plugReleasedSeconds = 0.0;
        _faultReason = reason ?? "";
    }

    void EnterShutdown() {
        _state = HighVoltageState.Shutdown;
        _phaseSeconds = 0.0;
        _plugEngagedSeconds = 0.0;
    }
}
