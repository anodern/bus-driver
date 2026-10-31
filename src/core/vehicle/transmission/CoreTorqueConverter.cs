using System;

namespace BusDriver.Core.Vehicle.Transmission;

/// <summary>
/// Lumped torque converter with a lock-up clutch (TCC). The pump/capacity model produces a real
/// engine load, so stall speed is the equilibrium of the engine torque curve and C·ω², not a
/// prescribed rpm. The TCC is a separate bounded-capacity friction path (owned by the model), so
/// lock-up is engaged by capacity, not by a timer.
/// </summary>
public sealed class CoreTorqueConverter {
    public readonly ConverterDefinition Definition;

    public float PumpTorqueNm;
    public float TurbineTorqueNm;
    public float TorqueRatio = 1f;
    public float SlipRatio;
    public float HeatJ;
    public float OilTemperatureC = 80f;

    /// <summary>Lock-up capacity fraction [0,1]; the model maps it to the TCC friction capacity.</summary>
    public float LockupFraction;
    public bool LockupRequested;
    public bool Locked;

    private float _lockupTimer;

    public CoreTorqueConverter(ConverterDefinition definition) {
        Definition = definition;
        OilTemperatureC = 80f;
    }

    public float TccCapacityNm => Definition.LockupCapacityNm * LockupFraction;

    public void Reset() {
        PumpTorqueNm = TurbineTorqueNm = 0f;
        TorqueRatio = 1f;
        SlipRatio = 0f;
        HeatJ = 0f;
        OilTemperatureC = 80f;
        LockupFraction = 0f;
        LockupRequested = false;
        Locked = false;
        _lockupTimer = 0f;
    }

    /// <summary>
    /// Computes pump/turbine torques and advances the lock-up capacity ramp. Call once per substep
    /// before the solver step; the model applies the returned torques as external body torques.
    /// </summary>
    public void Step(float dt, float engineOmega, float turbineOmega, float throttle,
        float vehicleSpeedMs, bool lockupAllowed) {
        float pumpOmega = MathF.Max(engineOmega, 0f);
        float sr = pumpOmega > 1f ? turbineOmega / pumpOmega : 0f;
        SlipRatio = sr;

        // Lock-up request: speed-ratio / speed / throttle window with hysteresis.
        float releaseRatio = MathF.Max(Definition.LockupSpeedRatio - 0.04f, 0f);
        float releaseSpeed = MathF.Max(Definition.LockupMinSpeedMs - 1f, 0f);
        bool want = lockupAllowed
                    && DefinesLockup(throttle, sr, vehicleSpeedMs)
                    && OilTemperatureC < Definition.MaxOilTemperatureC + 15f;
        if (LockupRequested && (!want || sr < releaseRatio || MathF.Abs(vehicleSpeedMs) < releaseSpeed)) {
            LockupRequested = false;
        } else if (want) {
            LockupRequested = true;
        }
        float rate = LockupRequested ? 1f / MathF.Max(Definition.LockupEngageSeconds, 1e-3f)
                                     : -1f / MathF.Max(Definition.LockupReleaseSeconds, 1e-3f);
        LockupFraction = Math.Clamp(LockupFraction + rate * dt, 0f, 1f);
        if (LockupFraction <= 0f) {
            LockupFraction = 0f;
        }
        _lockupTimer = LockupRequested ? _lockupTimer + dt : 0f;

        float unlock = 1f - LockupFraction;
        if (unlock < 0.02f) {
            // Fully locked: no hydraulic torque transfer; only a small churning loss.
            HeatJ = MathF.Abs(pumpOmega) * 2f * dt;
            PumpTorqueNm = 0f;
            TurbineTorqueNm = 0f;
            TorqueRatio = 1f;
            OilTemperatureC += HeatJ / MathF.Max(Definition.OilThermalMassJPerK, 1f);
            return;
        }

        if (sr <= 1f) {
            // Real converters lose capacity as the speed ratio rises (the flow incidence changes),
            // which lets the engine speed climb continuously instead of pinning an exact stall
            // plateau for the whole launch. The factor stays close to 1 near stall.
            float capacityFactor = Definition.CapacityFactor * Math.Clamp(1f - 0.45f * MathF.Max(sr, 0f), 0.35f, 1f);
            float capacity = capacityFactor * pumpOmega * pumpOmega * unlock;
            float tr = Definition.TorqueRatio(MathF.Max(sr, 0f));
            PumpTorqueNm = capacity;
            TurbineTorqueNm = tr * capacity;
            TorqueRatio = tr;
            // Multiplication cannot create power; any surplus is dissipated in the fluid.
            float power = PumpTorqueNm * pumpOmega - TurbineTorqueNm * turbineOmega;
            HeatJ = MathF.Max(power, 0f) * dt;
        } else {
            // Overrun/coupling: turbine drives the pump. The drag opposes the slip, so the turbine
            // loses torque and the engine gains it (power always flows pump <- turbine).
            float slip = turbineOmega - pumpOmega;
            float magnitude = Definition.CapacityFactor * pumpOmega * MathF.Abs(slip) * unlock;
            float sign = slip >= 0f ? 1f : -1f;
            PumpTorqueNm = sign * magnitude;
            TurbineTorqueNm = -sign * magnitude;
            TorqueRatio = 1f;
            float power = PumpTorqueNm * pumpOmega + TurbineTorqueNm * turbineOmega;
            HeatJ = MathF.Max(-power, 0f) * dt;
        }

        OilTemperatureC += HeatJ / MathF.Max(Definition.OilThermalMassJPerK, 1f);
        float tau = MathF.Max(Definition.OilThermalMassJPerK / MathF.Max(Definition.OilCoolingWPerK, 1e-3f), 1f);
        OilTemperatureC += (25f - OilTemperatureC) * (1f - MathF.Exp(-dt / tau));
    }

    private bool DefinesLockup(float throttle, float speedRatio, float vehicleSpeedMs) {
        if (!LockupRequested) {
            return speedRatio >= Definition.LockupSpeedRatio
                   && MathF.Abs(vehicleSpeedMs) >= Definition.LockupMinSpeedMs
                   && throttle <= Definition.LockupMaxThrottle;
        }
        // Hysteresis while locked: stay engaged until the release thresholds are crossed.
        return speedRatio >= MathF.Max(Definition.LockupSpeedRatio - 0.04f, 0f)
               && MathF.Abs(vehicleSpeedMs) >= MathF.Max(Definition.LockupMinSpeedMs - 1f, 0f)
               && throttle <= Definition.LockupMaxThrottle + 0.02f;
    }
}
