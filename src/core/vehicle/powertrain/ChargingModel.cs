using System;

namespace BusDriver.Core.Vehicle.Powertrain;

/// <summary>Outcome of applying the charger to a battery for one step (P3).</summary>
public struct ChargingStepResult {
    /// <summary>Charger power requested after the CC-CV curve and temperature derate, kW (&gt;= 0).</summary>
    public float RequestedPowerKw;

    /// <summary>Terminal power actually accepted by the battery, kW (&gt;= 0).</summary>
    public float AcceptedPowerKw;

    /// <summary>Terminal energy actually accepted this step, kWh (&gt;= 0).</summary>
    public float AcceptedEnergyKwh;

    /// <summary>Requested terminal energy the battery could not accept, kWh (&gt;= 0).</summary>
    public float UnfulfilledEnergyKwh;
}

/// <summary>
/// Reusable DC charging model (P3): CC-CV style taper against SOC, battery temperature charge
/// derate, plug/session timers and an "apply to battery" helper for depot / standalone charging.
///
/// The HV state machine and interlock gates stay in the caller. All timers advance only with a
/// positive simulated <c>dt</c>; no wall clock, randomness or file IO.
/// </summary>
public sealed class ChargingModel {
    const double SecondsPerHour = 3600.0;
    const float MinTaperExponent = 0.05f;

    readonly ChargingDefinition _definition;
    readonly BatteryDefinition _batteryDefinition;
    double _sessionSeconds;

    public ChargingModel(ChargingDefinition chargingDefinition, BatteryDefinition batteryDefinition) {
        _definition = chargingDefinition ?? throw new ArgumentNullException(nameof(chargingDefinition));
        _batteryDefinition = batteryDefinition ?? throw new ArgumentNullException(nameof(batteryDefinition));
    }

    public ChargingDefinition Definition => _definition;

    /// <summary>Seconds the charging session timer has been running (plug inserted and HV charging).</summary>
    public float SessionSeconds => (float)_sessionSeconds;

    /// <summary>Configured plug-in delay before charger power may flow, s.</summary>
    public float PlugInSeconds => MathF.Max(0f, _definition.PlugInSeconds);

    /// <summary>Session timer progress in [0,1].</summary>
    public float PlugInFraction => PlugInSeconds > 0f
        ? (float)Math.Clamp(_sessionSeconds / PlugInSeconds, 0.0, 1.0)
        : (_sessionSeconds > 0.0 ? 1f : 0f);

    /// <summary>True once the plug-in session delay has elapsed and charger power may flow.</summary>
    public bool SessionReady => _sessionSeconds >= MathF.Max(0f, _definition.PlugInSeconds);

    /// <summary>Clear the charging session timer (unplug, departure, respawn).</summary>
    public void ResetSession() {
        _sessionSeconds = 0.0;
    }

    /// <summary>
    /// Advance the charging session timer. It only accumulates while the plug is inserted and the HV
    /// system is in its Charging state; any other situation (or a paused step) resets/freezes it.
    /// </summary>
    public void StepSession(float dt, bool chargingPlugInserted, bool hvCharging, bool paused) {
        if (paused || !(dt > 0f) || !float.IsFinite(dt)) {
            return;
        }

        if (chargingPlugInserted && hvCharging) {
            _sessionSeconds += dt;
        } else {
            _sessionSeconds = 0.0;
        }
    }

    /// <summary>
    /// CC-CV shape only: full <c>MaxChargePowerKw</c> up to <c>PlateauSoc</c>, then a power taper
    /// <c>((CutoffSoc-SOC)/(CutoffSoc-PlateauSoc))^TaperExponent</c> down to zero at the cutoff SOC.
    /// </summary>
    public float CurvePowerKw(float soc) {
        float maxPowerKw = MathF.Max(0f, _definition.MaxChargePowerKw);
        float cutoff = _definition.CutoffSoc;
        float plateau = _definition.PlateauSoc;
        if (!(soc < cutoff)) {
            return 0f;
        }

        if (soc <= plateau) {
            return maxPowerKw;
        }

        float span = cutoff - plateau;
        if (span <= 1e-6f) {
            return 0f;
        }

        float normalized = Math.Clamp((cutoff - soc) / span, 0f, 1f);
        float taper = MathF.Pow(normalized, MathF.Max(MinTaperExponent, _definition.TaperExponent));
        return maxPowerKw * taper;
    }

    /// <summary>
    /// Charge acceptance derate from pack temperature (cold + hot sides), mirroring the battery
    /// model's charge derate so standalone charging and the driving ledger agree on one formula.
    /// </summary>
    public float TemperatureDerateFactor(float batteryTempC) =>
        ChargeTemperatureDerateFactor(_batteryDefinition, batteryTempC);

    /// <summary>Static single source of truth for the battery charge temperature derate, [0,1].</summary>
    public static float ChargeTemperatureDerateFactor(BatteryDefinition definition, float batteryTempC) {
        float t = batteryTempC;
        float high = 1f;
        if (t >= definition.ChargeDerateEndC) {
            high = 0f;
        } else if (t > definition.ChargeDerateStartC) {
            high = (definition.ChargeDerateEndC - t) /
                   MathF.Max(1e-3f, definition.ChargeDerateEndC - definition.ChargeDerateStartC);
        }

        float low = 1f;
        if (t <= definition.ChargeDerateStartLowC) {
            low = 0f;
        } else if (t < definition.ChargeDerateEndLowC) {
            low = (t - definition.ChargeDerateStartLowC) /
                  MathF.Max(1e-3f, definition.ChargeDerateEndLowC - definition.ChargeDerateStartLowC);
        }

        return MathF.Min(Math.Clamp(high, 0f, 1f), Math.Clamp(low, 0f, 1f));
    }

    /// <summary>
    /// Combined charger power for this instant: curve × temperature derate, capped by the battery's
    /// currently available charge power (energy window + pack temperature). kW, &gt;= 0.
    /// </summary>
    public float ComputePowerKw(float soc, float batteryTempC, float batteryAvailableChargePowerKw) {
        float batteryCapKw = MathF.Max(0f, _batteryDefinition.MaxChargePowerKw) *
                             TemperatureDerateFactor(batteryTempC);
        float powerKw = MathF.Min(CurvePowerKw(soc), batteryCapKw);
        powerKw = MathF.Min(powerKw, MathF.Max(0f, batteryAvailableChargePowerKw));
        return float.IsFinite(powerKw) ? MathF.Max(0f, powerKw) : 0f;
    }

    /// <summary>
    /// Apply the charger to a battery for one step (standalone / depot path). This settles the
    /// terminal energy through <see cref="BatteryModel.Step"/> (efficiency + thermal update included)
    /// and reports the accepted energy and any unfulfilled request. The session timer is not advanced
    /// here; call <see cref="StepSession"/> first.
    /// </summary>
    public ChargingStepResult ApplyToBattery(BatteryModel battery, float dt) {
        var result = new ChargingStepResult();
        if (battery == null) {
            throw new ArgumentNullException(nameof(battery));
        }

        if (!(dt > 0f) || !float.IsFinite(dt) || !SessionReady) {
            return result;
        }

        float requestedPowerKw = ComputePowerKw(battery.Soc, battery.TemperatureC,
                                                battery.AvailableChargePowerKw);
        result.RequestedPowerKw = requestedPowerKw;
        if (!(requestedPowerKw > 0f)) {
            return result;
        }

        float actualTerminalKw = battery.Step(dt, -requestedPowerKw, out _,
                                              out float unfulfilledKwh);
        double acceptedEnergyKwh = -actualTerminalKw * dt / SecondsPerHour;
        result.AcceptedPowerKw = MathF.Max(0f, -actualTerminalKw);
        result.AcceptedEnergyKwh = (float)Math.Max(0.0, acceptedEnergyKwh);
        result.UnfulfilledEnergyKwh = unfulfilledKwh;
        return result;
    }
}
