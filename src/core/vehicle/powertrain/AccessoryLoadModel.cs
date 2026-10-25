using System;

namespace BusDriver.Core.Vehicle.Powertrain;

/// <summary>
/// Accessory bus computation (low-voltage DC-DC equivalent, power steering, HVAC, cooling fan) plus
/// the electric air-compressor pressure hysteresis. Internal to the core facade.
/// </summary>
internal sealed class AccessoryLoadModel {
    readonly AccessoryDefinition _definition;
    bool _compressorRunning;

    internal AccessoryLoadModel(AccessoryDefinition definition) {
        _definition = definition ?? throw new ArgumentNullException(nameof(definition));
    }

    internal bool CompressorRunning => _compressorRunning;

    internal void Reset() {
        _compressorRunning = false;
    }

    /// <summary>
    /// Compute this step's accessory load. <paramref name="hvClosed"/> means the contactors are
    /// closed (READY or Charging); <paramref name="ready"/> additionally gates the steering assist
    /// and the compressor's HV requirement. A paused step never changes the compressor hysteresis.
    /// </summary>
    internal void Update(float dt, in PowertrainStepRequest request, bool hvClosed, bool ready,
                         float batteryTempC, float motorTempC, bool paused,
                         out float auxLoadKw, out float compressorKw) {
        bool liveStep = !paused && dt > 0f && float.IsFinite(dt);
        bool compressorSupply = request.CompressorPowerAvailable &&
                                (!_definition.CompressorRequiresHv || ready);

        if (!compressorSupply) {
            _compressorRunning = false;
        } else if (liveStep) {
            float pressure = request.ReservoirPressureBar;
            if (_compressorRunning) {
                if (pressure >= _definition.CompressorOffPressureBar) {
                    _compressorRunning = false;
                }
            } else if (pressure < _definition.CompressorOnPressureBar) {
                _compressorRunning = true;
            }
        }

        compressorKw = _compressorRunning ? MathF.Max(0f, _definition.AirCompressorKw) : 0f;

        auxLoadKw = 0f;
        if (!hvClosed) {
            return;
        }

        auxLoadKw += MathF.Max(0f, _definition.SteadyLowVoltageKw);
        if (ready) {
            auxLoadKw += MathF.Max(0f, _definition.PowerSteeringKw);
        }

        bool hvacRequested = _definition.HvacAlwaysOn || request.HvacOn;
        if (hvacRequested) {
            if (request.AmbientTempC < _definition.HvacHeatingBelowC) {
                // Cold ambience: the heat pump / electric heater draws instead of the cooling load.
                auxLoadKw += MathF.Max(0f, _definition.HvacHeatingKw);
            } else {
                auxLoadKw += MathF.Max(0f, _definition.HvacKw);
            }
        }

        if (request.AmbientTempC < _definition.BatteryHeaterBelowC) {
            auxLoadKw += MathF.Max(0f, _definition.BatteryHeaterKw);
        }

        float heatAboveAmbient = MathF.Max(0f, MathF.Max(batteryTempC, motorTempC) - request.AmbientTempC);
        auxLoadKw += MathF.Max(0f, _definition.CoolingFanBaseKw) +
                     MathF.Max(0f, _definition.CoolingFanPerKelvinKw) * heatAboveAmbient;
    }
}
