using System;

namespace BusDriver.Core.Vehicle.Powertrain;

/// <summary>Per-step depot charging input from the vehicle adapter (P3).</summary>
public struct DepotChargingInput {
    /// <summary>Vehicle is parked at the depot.</summary>
    public bool Parked;

    /// <summary>Vehicle is stopped (no meaningful speed).</summary>
    public bool Stopped;

    /// <summary>Parking brake engaged.</summary>
    public bool ParkingBrakeEngaged;

    /// <summary>Charging plug physically inserted.</summary>
    public bool ChargingPlugInserted;

    /// <summary>Driver requests departure: stop charging and allow unplugging/release.</summary>
    public bool DepartureRequested;

    /// <summary>Depot charger supply available.</summary>
    public bool ChargerPowerAvailable;

    /// <summary>HV system ready / charging allowed.</summary>
    public bool HvReady;

    /// <summary>Target SOC for this depot stop, [0,1]. &lt;= 0 selects the controller default.</summary>
    public float TargetSoc;
}

/// <summary>Result of one depot charging step.</summary>
public struct DepotChargingStepResult {
    /// <summary>State machine state after this step.</summary>
    public DepotChargingState State;

    /// <summary>True while charge power is flowing.</summary>
    public bool Charging;

    /// <summary>Charging plug connected.</summary>
    public bool PlugConnected;

    /// <summary>True while plugged: the vehicle must not accept drive torque.</summary>
    public bool DriveInhibited;

    /// <summary>Terminal power accepted by the battery this step, kW (&gt;= 0).</summary>
    public float AcceptedPowerKw;

    /// <summary>Terminal energy accepted by the battery this step, kWh (&gt;= 0).</summary>
    public float AcceptedEnergyKwh;

    /// <summary>Requested terminal energy the battery could not accept, kWh (&gt;= 0).</summary>
    public float UnfulfilledEnergyKwh;

    /// <summary>Battery SOC after this step.</summary>
    public float Soc;
}

/// <summary>
/// Depot top-up state machine (P3): parked + stopped + parking brake + plug + charger supply →
/// plug-in delay → charge to a target SOC → Complete (charger off) → unplug. A departure request
/// stops charge power safely while keeping the plug interlocks; the charger/plug is never bypassed.
/// Deterministic: all timers use the passed <c>dt</c>; no wall clock/IO.
/// </summary>
public sealed class DepotChargingController {
    /// <summary>Fallback target SOC when the input does not specify one.</summary>
    public const float DefaultTargetSoc = 0.90f;

    const float TargetSocEpsilon = 1e-4f;

    readonly ChargingModel _chargingModel;

    public DepotChargingController(ChargingModel chargingModel) {
        _chargingModel = chargingModel ?? throw new ArgumentNullException(nameof(chargingModel));
    }

    public ChargingModel ChargingModel => _chargingModel;

    /// <summary>Current state-machine state.</summary>
    public DepotChargingState State { get; private set; } = DepotChargingState.Idle;

    /// <summary>True while the charging plug is inserted (drive is inhibited).</summary>
    public bool PlugConnected { get; private set; }

    /// <summary>True while plugged: no drive torque may be produced.</summary>
    public bool DriveInhibited => PlugConnected;

    /// <summary>True while charge power flows.</summary>
    public bool Charging => State == DepotChargingState.Charging;

    /// <summary>Target SOC of the last step, [0,1].</summary>
    public float TargetSoc { get; private set; } = DefaultTargetSoc;

    /// <summary>Last accepted terminal power, kW.</summary>
    public float AcceptedPowerKw { get; private set; }

    /// <summary>Last accepted terminal energy, kWh.</summary>
    public float AcceptedEnergyKwh { get; private set; }

    /// <summary>Last unfulfilled charge energy, kWh.</summary>
    public float UnfulfilledEnergyKwh { get; private set; }

    /// <summary>Return to Idle and clear the plug/session state (respawn, teleport, new session).</summary>
    public void Reset() {
        State = DepotChargingState.Idle;
        PlugConnected = false;
        TargetSoc = DefaultTargetSoc;
        AcceptedPowerKw = 0f;
        AcceptedEnergyKwh = 0f;
        UnfulfilledEnergyKwh = 0f;
        _chargingModel.ResetSession();
    }

    /// <summary>Advance the depot charging state machine and settle accepted energy into the battery.</summary>
    public DepotChargingStepResult Step(float dt, BatteryModel battery, in DepotChargingInput input) {
        if (battery == null) {
            throw new ArgumentNullException(nameof(battery));
        }

        bool paused = !(dt > 0f) || !float.IsFinite(dt);
        if (paused) {
            // Paused step: freeze state machine, session timer and energy; only report the state.
            return new DepotChargingStepResult {
                State = State,
                Charging = State == DepotChargingState.Charging,
                PlugConnected = PlugConnected,
                DriveInhibited = DriveInhibited,
                AcceptedPowerKw = 0f,
                AcceptedEnergyKwh = 0f,
                UnfulfilledEnergyKwh = 0f,
                Soc = battery.Soc,
            };
        }

        float target = input.TargetSoc > 0f
            ? Math.Clamp(input.TargetSoc, 0f, 1f)
            : DefaultTargetSoc;
        TargetSoc = target;

        bool plug = input.ChargingPlugInserted;
        PlugConnected = plug;
        bool parkedAndStopped = input.Parked && input.Stopped && input.ParkingBrakeEngaged;
        bool supply = parkedAndStopped && plug && input.ChargerPowerAvailable && input.HvReady;

        if (plug) {
            _chargingModel.StepSession(dt, true, supply, paused: false);
        } else {
            _chargingModel.ResetSession();
        }

        if (input.DepartureRequested && plug &&
            State is DepotChargingState.PluggingIn or DepotChargingState.Charging or DepotChargingState.Complete) {
            State = DepotChargingState.Departing;
        }

        switch (State) {
            case DepotChargingState.Idle:
                if (supply) {
                    State = _chargingModel.SessionReady
                        ? DepotChargingState.Charging
                        : DepotChargingState.PluggingIn;
                }
                break;

            case DepotChargingState.PluggingIn:
                if (!plug || !supply) {
                    State = DepotChargingState.Idle;
                } else if (_chargingModel.SessionReady) {
                    State = DepotChargingState.Charging;
                }
                break;

            case DepotChargingState.Charging:
                if (!plug) {
                    State = DepotChargingState.Idle;
                } else if (!supply) {
                    State = DepotChargingState.Idle;
                } else if (battery.Soc >= target - TargetSocEpsilon) {
                    State = DepotChargingState.Complete;
                }
                break;

            case DepotChargingState.Complete:
                if (!plug) {
                    State = DepotChargingState.Idle;
                }
                break;

            case DepotChargingState.Departing:
                if (!plug) {
                    State = DepotChargingState.Idle;
                }
                break;
        }

        float acceptedPowerKw = 0f;
        float acceptedEnergyKwh = 0f;
        float unfulfilledKwh = 0f;
        if (State == DepotChargingState.Charging && supply && !paused) {
            var applied = _chargingModel.ApplyToBattery(battery, dt);
            acceptedPowerKw = applied.AcceptedPowerKw;
            acceptedEnergyKwh = applied.AcceptedEnergyKwh;
            unfulfilledKwh = applied.UnfulfilledEnergyKwh;
            if (battery.Soc >= target - TargetSocEpsilon) {
                State = DepotChargingState.Complete;
            }
        }

        AcceptedPowerKw = acceptedPowerKw;
        AcceptedEnergyKwh = acceptedEnergyKwh;
        UnfulfilledEnergyKwh = unfulfilledKwh;

        return new DepotChargingStepResult {
            State = State,
            Charging = State == DepotChargingState.Charging,
            PlugConnected = PlugConnected,
            DriveInhibited = DriveInhibited,
            AcceptedPowerKw = acceptedPowerKw,
            AcceptedEnergyKwh = acceptedEnergyKwh,
            UnfulfilledEnergyKwh = unfulfilledKwh,
            Soc = battery.Soc,
        };
    }
}
