using System;

namespace BusDriver.Core.Vehicle.Powertrain;

/// <summary>
/// Engine-independent motor + inverter model: speed-dependent torque/power boundaries, first-order
/// torque response, direction-dependent efficiency, standstill (zero-speed) loss and a lumped
/// thermal model. Measurement axis: motor shaft.
///
/// The model never uses <c>System.Console</c>, wall-clock time, randomness or shared mutable state;
/// torque response and temperature only advance for <c>dt &gt; 0</c>.
/// </summary>
public sealed class ElectricMotorModel {
    /// <summary>Speed (rad/s) at which the standstill loss approximation fades out completely.</summary>
    public const float StandstillFadeSpeedRadPerSec = 5f;

    const float MinEfficiency = 1e-4f;

    readonly ElectricMotorDefinition _definition;
    double _temperatureC;
    float _torqueNm;
    float _speedRadPerSec;

    public ElectricMotorModel(ElectricMotorDefinition definition) {
        _definition = definition ?? throw new ArgumentNullException(nameof(definition));
        _temperatureC = definition.AmbientTempC;
    }

    public ElectricMotorDefinition Definition => _definition;

    /// <summary>Winding/inverter temperature, °C.</summary>
    public float TemperatureC => (float)_temperatureC;

    /// <summary>Current motor shaft torque, N·m; positive = drive, negative = regen.</summary>
    public float TorqueNm => _torqueNm;

    /// <summary>Last speed passed to <see cref="Step"/> or <see cref="SetSpeed"/>, rad/s.</summary>
    public float SpeedRadPerSec => _speedRadPerSec;

    /// <summary>Hard maximum motor speed, rad/s.</summary>
    public float MaxSpeedRadPerSec => MathF.Max(0f, _definition.MaxSpeedRpm) * (MathF.PI / 30f);

    /// <summary>Temperature derate factor, [0,1]; 1 below <c>DerateStartC</c>, 0 at <c>DerateEndC</c>.</summary>
    public float TemperatureDerateFactor {
        get {
            float t = (float)_temperatureC;
            if (t <= _definition.DerateStartC) {
                return 1f;
            }

            if (t >= _definition.DerateEndC) {
                return 0f;
            }

            return (_definition.DerateEndC - t) /
                   MathF.Max(1e-3f, _definition.DerateEndC - _definition.DerateStartC);
        }
    }

    /// <summary>Drive torque boundary at the current speed after temperature derating, N·m.</summary>
    public float MaxDriveTorqueNm {
        get {
            float speed = MathF.Abs(_speedRadPerSec);
            float peakTorque = MathF.Max(0f, _definition.PeakTorqueNm);
            float peakPowerW = MathF.Max(0f, _definition.PeakPowerKw) * 1000f;
            if (peakTorque <= 0f || peakPowerW <= 0f) {
                return 0f;
            }

            float derate = TemperatureDerateFactor;
            if (derate <= 0f) {
                return 0f;
            }

            if (_definition.MaxSpeedRpm > 0f && speed >= MaxSpeedRadPerSec) {
                return 0f;
            }

            float peakLimit = speed <= peakPowerW / peakTorque
                ? peakTorque
                : peakPowerW / MathF.Max(speed, 1e-3f);

            if (derate < 1f) {
                float continuous = MathF.Max(0f, _definition.ContinuousTorqueNm);
                if (continuous > 0f) {
                    float continuousLimit = MathF.Min(continuous, peakPowerW / MathF.Max(speed, 1e-3f));
                    return MathF.Min(peakLimit, continuousLimit) * derate;
                }
            }

            return peakLimit;
        }
    }

    /// <summary>Regen torque boundary at the current speed after temperature derating, N·m (&gt;= 0).</summary>
    public float MaxRegenTorqueNm {
        get {
            float derate = TemperatureDerateFactor;
            if (derate <= 0f) {
                return 0f;
            }

            float speed = MathF.Abs(_speedRadPerSec);
            if (_definition.MaxSpeedRpm > 0f && speed >= MaxSpeedRadPerSec) {
                return 0f;
            }

            float peakPowerW = MathF.Max(0f, _definition.PeakPowerKw) * 1000f;
            float powerLimit = speed > 1e-3f ? peakPowerW / speed : float.MaxValue;
            return MathF.Min(MathF.Max(0f, _definition.MaxRegenTorqueNm), powerLimit) * derate;
        }
    }

    /// <summary>Set the current speed without advancing the torque response (for boundary queries).</summary>
    public void SetSpeed(float speedRadPerSec) {
        _speedRadPerSec = float.IsFinite(speedRadPerSec) ? speedRadPerSec : 0f;
    }

    /// <summary>Drop the torque response state immediately (safety interlock / respawn).</summary>
    public void ResetTorque() {
        _torqueNm = 0f;
    }

    /// <summary>
    /// Advance the torque response by <paramref name="dt"/>. Requests are magnitudes: drive positive,
    /// regen positive. When both are requested the larger one wins; the requested direction is chosen
    /// by the caller (reverse drive is expressed as a sign on the proposal, not on this request).
    /// </summary>
    public void Step(float dt, float speedRadPerSec, float driveRequestNm, float regenRequestNm,
                     float derateFactor, out float driveTorqueNm, out float regenTorqueNm) {
        SetSpeed(speedRadPerSec);
        float externalDerate = Math.Clamp(derateFactor, 0f, 1f);
        float driveMax = MaxDriveTorqueNm * externalDerate;
        float regenMax = MaxRegenTorqueNm * externalDerate;
        float driveRequest = float.IsFinite(driveRequestNm) ? MathF.Max(0f, driveRequestNm) : 0f;
        float regenRequest = float.IsFinite(regenRequestNm) ? MathF.Max(0f, regenRequestNm) : 0f;

        float target;
        if (driveRequest > 0f && driveRequest >= regenRequest) {
            target = MathF.Min(driveRequest, driveMax);
        } else if (regenRequest > 0f) {
            target = -MathF.Min(regenRequest, regenMax);
        } else {
            target = 0f;
        }

        if (dt > 0f && float.IsFinite(dt)) {
            float tau = MathF.Max(0f, _definition.TorqueResponseTauSeconds);
            if (tau <= 0f) {
                _torqueNm = target;
            } else {
                float alpha = 1f - MathF.Exp(-dt / tau);
                _torqueNm += (target - _torqueNm) * alpha;
            }

            if (MathF.Abs(_torqueNm) < 1e-5f) {
                _torqueNm = 0f;
            }
        }

        Split(out driveTorqueNm, out regenTorqueNm);
    }

    /// <summary>Split the internal signed torque into non-negative drive/regen magnitudes.</summary>
    public void Split(out float driveTorqueNm, out float regenTorqueNm) {
        float torque = _torqueNm;
        driveTorqueNm = torque > 0f ? torque : 0f;
        regenTorqueNm = torque < 0f ? -torque : 0f;
    }

    /// <summary>Motor mechanical power, kW. Positive = delivering work, negative = absorbing.</summary>
    public float MechanicalPowerKw(float torqueNm, float speedRadPerSec) =>
        torqueNm * speedRadPerSec / 1000f;

    /// <summary>
    /// Electrical loss for the given operating point, kW. Includes the conversion loss for the
    /// actual energy direction plus the zero-speed copper/inverter approximation. Does not include
    /// the controller idle electronics (reported separately by the facade).
    /// </summary>
    public float LossKw(float torqueNm, float speedRadPerSec) {
        float mechanicalKw = MechanicalPowerKw(torqueNm, speedRadPerSec);
        float magnitudeKw = MathF.Abs(mechanicalKw);
        float lossKw;
        if (mechanicalKw >= 0f) {
            lossKw = magnitudeKw * (1f / Efficiency(_definition.DriveEfficiency) - 1f);
        } else {
            lossKw = magnitudeKw * (1f - Efficiency(_definition.RegenEfficiency));
        }

        return lossKw + StandstillLossKw(torqueNm, speedRadPerSec);
    }

    /// <summary>DC-bus power at the given operating point, kW; positive = drawn from the bus.</summary>
    public float DcPowerKw(float torqueNm, float speedRadPerSec) =>
        MechanicalPowerKw(torqueNm, speedRadPerSec) + LossKw(torqueNm, speedRadPerSec);

    /// <summary>Zero-speed torque-proportional loss approximation, kW.</summary>
    public float StandstillLossKw(float torqueNm, float speedRadPerSec) {
        float peakTorque = MathF.Max(1e-3f, _definition.PeakTorqueNm);
        float normalizedTorque = MathF.Abs(torqueNm) / peakTorque;
        float fade = Math.Clamp(1f - MathF.Abs(speedRadPerSec) / StandstillFadeSpeedRadPerSec, 0f, 1f);
        return MathF.Max(0f, _definition.StandstillLossKwAtPeak) * normalizedTorque * normalizedTorque * fade;
    }

    /// <summary>Add loss heat to the winding/inverter thermal mass. No-op for a paused step.</summary>
    public void AddLossKj(float lossKj, float dt) {
        if (dt <= 0f || !float.IsFinite(dt) || !float.IsFinite(lossKj) || lossKj <= 0f) {
            return;
        }

        _temperatureC += lossKj / MathF.Max(1f, _definition.ThermalCapacityKjPerKelvin);
        ClampTemperature();
    }

    /// <summary>Cool the motor/inverter towards ambient. No-op for a paused step.</summary>
    public void Cool(float dt, float ambientTempC, float extraCoolingKw = 0f) {
        if (dt <= 0f || !float.IsFinite(dt) || !float.IsFinite(ambientTempC)) {
            return;
        }

        float coolingKw = MathF.Max(0f, _definition.CoolingKwPerKelvin) *
                          ((float)_temperatureC - ambientTempC) +
                          MathF.Max(0f, extraCoolingKw);
        _temperatureC -= coolingKw * dt / MathF.Max(1f, _definition.ThermalCapacityKjPerKelvin);
        ClampTemperature();
    }

    void ClampTemperature() {
        _temperatureC = Math.Clamp(_temperatureC, -40.0, 200.0);
    }

    static float Efficiency(float configured) => Math.Clamp(configured, MinEfficiency, 1f);
}
