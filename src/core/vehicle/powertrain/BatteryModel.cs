using System;

namespace BusDriver.Core.Vehicle.Powertrain;

/// <summary>
/// Engine-independent traction battery model: usable energy window, sign-dependent efficiency,
/// temperature-dependent power limits, lumped thermal mass and an unfulfilled-request audit.
///
/// Sign convention (implementation contract §2): <b>terminal power is positive when the battery
/// discharges</b> (energy leaves the pack towards the DC bus) and negative while charging.
/// Energy is only ever advanced by a positive simulated <c>dt</c>; <c>dt &lt;= 0</c> is a paused step.
/// All state is per instance; there is no static mutable state and no time source.
/// </summary>
public sealed class BatteryModel {
    const double SecondsPerHour = 3600.0;
    const float MinEfficiency = 1e-4f;

    readonly BatteryDefinition _definition;
    double _energyKwh;
    double _temperatureC;
    double _totalDischargedKwh;
    double _totalChargedKwh;
    double _totalLossKwh;

    public BatteryModel(BatteryDefinition definition) {
        _definition = definition ?? throw new ArgumentNullException(nameof(definition));
        double soc = Clamp01(_definition.InitialSoc);
        _energyKwh = soc * _definition.UsableCapacityKwh;
        _temperatureC = _definition.AmbientTempC;
        AmbientTempC = _definition.AmbientTempC;
    }

    public BatteryDefinition Definition => _definition;

    /// <summary>Ambient temperature used for pack cooling, °C. Updated by the controller from the step request.</summary>
    public float AmbientTempC { get; set; }

    /// <summary>Usable energy window size, kWh.</summary>
    public float UsableCapacityKwh => MathF.Max(0f, _definition.UsableCapacityKwh);

    /// <summary>Normalized remaining energy inside the usable window, [0,1].</summary>
    public float Soc => UsableCapacityKwh > 0f ? (float)(_energyKwh / UsableCapacityKwh) : 0f;

    /// <summary>Remaining energy inside the usable window, kWh.</summary>
    public float EnergyKwh => (float)_energyKwh;

    /// <summary>Is the battery maintained at the initial temperature?</summary>
    public float TemperatureC => (float)_temperatureC;

    /// <summary>Lowest energy the energy strategy allows for traction, kWh.</summary>
    public float MinOperatingEnergyKwh => (float)(Clamp01(_definition.MinOperatingSoc) * UsableCapacityKwh);

    /// <summary>Highest energy the energy strategy allows for charging, kWh.</summary>
    public float MaxOperatingEnergyKwh => (float)(Clamp01(_definition.MaxOperatingSoc) * UsableCapacityKwh);

    /// <summary>Energy that may still be discharged before the lower operating boundary, kWh.</summary>
    public float AvailableDischargeEnergyKwh {
        get {
            // Computed in double with the same expression used to initialize the energy so that an
            // operating-point exactly on the boundary reads as exactly zero.
            double available = _energyKwh - Clamp01(_definition.MinOperatingSoc) * UsableCapacityKwh;
            return available > 0.0 ? (float)available : 0f;
        }
    }

    /// <summary>Energy that may still be charged before the upper operating boundary, kWh.</summary>
    public float AvailableChargeEnergyKwh {
        get {
            double available = Clamp01(_definition.MaxOperatingSoc) * UsableCapacityKwh - _energyKwh;
            return available > 0.0 ? (float)available : 0f;
        }
    }

    /// <summary>Discharge power limit after the high-temperature derate, kW (0 while empty).</summary>
    public float AvailableDischargePowerKw => AvailableDischargeEnergyKwh > 0f
        ? MathF.Max(0f, _definition.MaxDischargePowerKw) * DischargeTemperatureFactor
        : 0f;

    /// <summary>Charge power limit after low/high-temperature derates, kW (0 while full).</summary>
    public float AvailableChargePowerKw => AvailableChargeEnergyKwh > 0f
        ? MathF.Max(0f, _definition.MaxChargePowerKw) * ChargeTemperatureFactor
        : 0f;

    /// <summary>High-temperature discharge derate factor, [0,1].</summary>
    public float DischargeTemperatureFactor {
        get {
            float t = (float)_temperatureC;
            if (t <= _definition.DischargeDerateStartC) {
                return 1f;
            }

            if (t >= _definition.DischargeDerateEndC) {
                return 0f;
            }

            return (_definition.DischargeDerateEndC - t) /
                   MathF.Max(1e-3f, _definition.DischargeDerateEndC - _definition.DischargeDerateStartC);
        }
    }

    /// <summary>Charge derate factor from both the cold and the hot side, [0,1].</summary>
    public float ChargeTemperatureFactor =>
        ChargingModel.ChargeTemperatureDerateFactor(_definition, (float)_temperatureC);

    /// <summary>Cumulative terminal energy discharged, kWh.</summary>
    public float TotalDischargedKwh => (float)_totalDischargedKwh;

    /// <summary>Cumulative terminal energy charged, kWh.</summary>
    public float TotalChargedKwh => (float)_totalChargedKwh;

    /// <summary>Cumulative internal (charge/discharge inefficiency) loss, kWh.</summary>
    public float TotalLossKwh => (float)_totalLossKwh;

    /// <summary>
    /// Settle one step of terminal power. Positive <paramref name="terminalPowerKw"/> discharges.
    /// The returned value is the actually delivered terminal power after power, energy-window and
    /// temperature clamping. <paramref name="storePowerKw"/> is the signed stored-power flow and
    /// <paramref name="unfulfilledKwh"/> the terminal energy that could not be settled.
    /// </summary>
    public float Step(float dt, float terminalPowerKw, out float storePowerKw, out float unfulfilledKwh) {
        storePowerKw = 0f;
        unfulfilledKwh = 0f;
        if (!IsLiveStep(dt) || !float.IsFinite(terminalPowerKw)) {
            return 0f;
        }

        double dtSeconds = dt;
        double requestKw = terminalPowerKw;
        double acceptedTerminalKw = 0.0;
        double acceptedStoreKw = 0.0;
        double unfulfilled = 0.0;
        double efficiency;
        double secondaryLoss = 0.0;

        if (requestKw > 0.0) {
            efficiency = Efficiency(_definition.DischargeEfficiency);
            double energyPerTerminalKwh = dtSeconds / SecondsPerHour;
            double powerEnergyLimitKw = AvailableDischargeEnergyKwh * efficiency / energyPerTerminalKwh;
            double maxTerminalKw = Math.Min(Math.Max(0f, AvailableDischargePowerKw), powerEnergyLimitKw);
            acceptedTerminalKw = Math.Min(requestKw, Math.Max(0.0, maxTerminalKw));
            acceptedStoreKw = acceptedTerminalKw / efficiency;
            unfulfilled = (requestKw - acceptedTerminalKw) * energyPerTerminalKwh;
        } else {
            efficiency = Efficiency(_definition.ChargeEfficiency);
            double requestMagnitudeKw = -requestKw;
            double energyPerTerminalKwh = dtSeconds / SecondsPerHour;
            double headroom = AvailableChargeEnergyKwh;
            double powerEnergyLimitKw = headroom / (efficiency * energyPerTerminalKwh);
            double maxTerminalKw = Math.Min(Math.Max(0f, AvailableChargePowerKw), powerEnergyLimitKw);
            double acceptedMagnitudeKw = Math.Min(requestMagnitudeKw, Math.Max(0.0, maxTerminalKw));
            acceptedTerminalKw = -acceptedMagnitudeKw;
            acceptedStoreKw = acceptedTerminalKw * efficiency;
            unfulfilled = (requestMagnitudeKw - acceptedMagnitudeKw) * energyPerTerminalKwh;
        }

        double terminalEnergyKwh = acceptedTerminalKw * dtSeconds / SecondsPerHour;
        double storeEnergyKwh = acceptedStoreKw * dtSeconds / SecondsPerHour;
        secondaryLoss = storeEnergyKwh - terminalEnergyKwh; // positive in both directions

        _energyKwh -= storeEnergyKwh;
        if (_energyKwh < 0.0) {
            _energyKwh = 0.0;
        } else if (_energyKwh > UsableCapacityKwh) {
            _energyKwh = UsableCapacityKwh;
        }

        if (acceptedStoreKw >= 0.0) {
            _totalDischargedKwh += terminalEnergyKwh;
        } else {
            _totalChargedKwh += -terminalEnergyKwh;
        }

        _totalLossKwh += secondaryLoss;
        UpdateTemperature(dtSeconds, secondaryLoss);

        storePowerKw = (float)acceptedStoreKw;
        unfulfilledKwh = (float)unfulfilled;
        return (float)acceptedTerminalKw;
    }

    /// <summary>
    /// Apply external charging energy directly to the pack (positive = energy into the battery,
    /// terminal side of the charger). The caller is responsible for step-power limits; this method
    /// clamps to the upper operating window, applies the charge efficiency and reports leftovers.
    /// Returns true when the whole requested energy was accepted.
    /// </summary>
    public bool TryApplyExternalEnergyKwh(float energyKwh, out float unfulfilledKwh) {
        unfulfilledKwh = 0f;
        if (!float.IsFinite(energyKwh) || energyKwh <= 0f) {
            return energyKwh <= 0f;
        }

        double efficiency = Efficiency(_definition.ChargeEfficiency);
        double headroomTerminalKwh = AvailableChargeEnergyKwh / efficiency;
        double acceptedTerminalKwh = Math.Min(energyKwh, headroomTerminalKwh);
        double storedKwh = acceptedTerminalKwh * efficiency;
        _energyKwh += storedKwh;
        if (_energyKwh > UsableCapacityKwh) {
            _energyKwh = UsableCapacityKwh;
        }

        _totalChargedKwh += acceptedTerminalKwh;
        _totalLossKwh += acceptedTerminalKwh - storedKwh;
        unfulfilledKwh = (float)Math.Max(0.0, energyKwh - acceptedTerminalKwh);
        return unfulfilledKwh <= 1e-9f;
    }

    /// <summary>Reset the operating point after a respawn / save-game load. Totals are cleared.</summary>
    public void Reset(float soc, float temperatureC) {
        _energyKwh = Clamp01(soc) * UsableCapacityKwh;
        _temperatureC = temperatureC;
        _totalDischargedKwh = 0.0;
        _totalChargedKwh = 0.0;
        _totalLossKwh = 0.0;
    }

    /// <summary>
    /// Restore a serialized operating point (session load / respawn): energy, temperature and the
    /// cumulative terminal-energy counters. Energy is clamped into the usable window.
    /// </summary>
    public void RestoreState(float energyKwh, float temperatureC, float totalDischargedKwh,
                             float totalChargedKwh, float totalLossKwh) {
        _energyKwh = Math.Clamp(float.IsFinite(energyKwh) ? energyKwh : 0f, 0f, UsableCapacityKwh);
        _temperatureC = float.IsFinite(temperatureC) ? temperatureC : AmbientTempC;
        ClampTemperature();
        _totalDischargedKwh = Math.Max(0f, float.IsFinite(totalDischargedKwh) ? totalDischargedKwh : 0f);
        _totalChargedKwh = Math.Max(0f, float.IsFinite(totalChargedKwh) ? totalChargedKwh : 0f);
        _totalLossKwh = Math.Max(0f, float.IsFinite(totalLossKwh) ? totalLossKwh : 0f);
    }

    /// <summary>Apply external thermal load to the pack (used by external charger paths), kJ.</summary>
    public void AddLossKj(float lossKj, float dt) {
        if (!IsLiveStep(dt) || !float.IsFinite(lossKj) || lossKj <= 0f) {
            return;
        }

        _temperatureC += lossKj / MathF.Max(1f, _definition.ThermalCapacityKjPerKelvin);
        ClampTemperature();
    }

    void UpdateTemperature(double dtSeconds, double lossEnergyKwh) {
        double lossKw = lossEnergyKwh / (dtSeconds / SecondsPerHour);
        double coolingKw = MathF.Max(0f, _definition.CoolingKwPerKelvin) * (_temperatureC - AmbientTempC);
        double deltaC = (lossKw - coolingKw) * dtSeconds /
                        MathF.Max(1f, _definition.ThermalCapacityKjPerKelvin);
        _temperatureC += deltaC;
        ClampTemperature();
    }

    void ClampTemperature() {
        _temperatureC = Math.Clamp(_temperatureC, -40.0, 200.0);
    }

    static double Efficiency(float configured) => Math.Clamp(configured, MinEfficiency, 1f);

    static double Clamp01(double value) => Math.Clamp(value, 0.0, 1.0);

    static bool IsLiveStep(float dt) => dt > 0f && float.IsFinite(dt);
}
