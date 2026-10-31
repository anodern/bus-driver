using System;
using System.Collections.Generic;

namespace BusDriver.Core.Vehicle.Transmission;

// Physical transmission types (docs/transmission-development-plan.md §3.1).
//
// A transmission *kind* describes the mechanical power path. Shift control (automatic vs.
// manual request) and the traction source (diesel / P2 hybrid / battery electric) are separate
// dimensions: an automatic shift schedule does not turn a planetary AT into an AMT, and a manual
// intervention does not turn it into a manual gearbox.

/// <summary>Mechanical transmission topology.</summary>
public enum TransmissionKind {
    /// <summary>
    /// Old discrete-ratio chain used before P3. Only reachable through the explicit migration
    /// switch <c>legacy_discrete</c>; it must never be reported as a physical model.
    /// </summary>
    LegacyDiscrete = 0,

    /// <summary>Planetary gear train with friction clutches/brakes and (optionally) a torque converter.</summary>
    PlanetaryAt = 1,

    /// <summary>Parallel-shaft automated manual gearbox with a launch/shift clutch and synchronisers.</summary>
    Amt = 2,

    /// <summary>Dual-clutch gearbox: two input shafts with preselection and torque hand-over.</summary>
    Dct = 3,

    /// <summary>Mechanical belt/chain CVT with a launch clutch and a separate direction mechanism.</summary>
    Cvt = 4,

    /// <summary>Fixed-ratio electric drive (single speed reduction); no gear changes.</summary>
    SingleSpeed = 5,

    /// <summary>
    /// Driver-operated manual gearbox (MT): the same parallel-shaft mechanics as the AMT (bounded C1,
    /// synchronisers, dog clutches) but the launch clutch is controlled by the driver's clutch pedal and
    /// the ranges are only changed by explicit driver requests while the clutch is depressed.
    /// </summary>
    Manual = 6,
}

public static class TransmissionKindIds {
    public static string ToId(TransmissionKind kind) => kind switch {
        TransmissionKind.LegacyDiscrete => "legacy_discrete",
        TransmissionKind.PlanetaryAt => "planetary_at",
        TransmissionKind.Amt => "amt",
        TransmissionKind.Dct => "dct",
        TransmissionKind.Cvt => "cvt",
        TransmissionKind.SingleSpeed => "single_speed",
        TransmissionKind.Manual => "manual",
        _ => "unknown",
    };

    public static bool TryParse(string? text, out TransmissionKind kind) {
        switch ((text ?? string.Empty).Trim().ToLowerInvariant()) {
            case "legacy":
            case "legacy_discrete":
                kind = TransmissionKind.LegacyDiscrete;
                return true;
            case "at":
            case "planetary_at":
            case "planetaryat":
                kind = TransmissionKind.PlanetaryAt;
                return true;
            case "amt":
                kind = TransmissionKind.Amt;
                return true;
            case "dct":
                kind = TransmissionKind.Dct;
                return true;
            case "cvt":
                kind = TransmissionKind.Cvt;
                return true;
            case "single":
            case "single_speed":
            case "singlespeed":
                kind = TransmissionKind.SingleSpeed;
                return true;
            case "manual":
            case "mt":
                kind = TransmissionKind.Manual;
                return true;
            default:
                kind = TransmissionKind.LegacyDiscrete;
                return false;
        }
    }
}

/// <summary>Who decides the target gear: the shift schedule or the driver's shift requests.</summary>
public enum ShiftControlMode {
    Automatic = 0,
    Manual = 1,
}

/// <summary>Driver direction request. Mechanical direction is derived by the model, never implied.</summary>
public enum TransmissionDirection {
    Neutral = 0,
    Drive = 1,
    Reverse = 2,
}

/// <summary>
/// Execution phase reported for telemetry and HUD. The phase is a consequence of measured element
/// state; it is never used to force a torque cut (see plan §4.3).
/// </summary>
public enum TransmissionPhase {
    Steady = 0,
    Neutral = 1,
    Fill = 2,
    TorqueTransfer = 3,
    InertiaPhase = 4,
    LockVerify = 5,
    TorqueReduction = 6,
    ClutchOpen = 7,
    Disengage = 8,
    Synchronize = 9,
    Engage = 10,
    ClutchClose = 11,
    TorqueRestore = 12,
    Preselect = 13,
    Handover = 14,
    DirectionChange = 15,
    Fault = 16,
}

/// <summary>Detected or injected shift/mechanism fault (diagnostics, never silent).</summary>
public enum TransmissionFault {
    None = 0,
    /// <summary>Input shaft speed rose above the target during an upshift (insufficient oncoming capacity).</summary>
    Flare = 1,
    /// <summary>Two paths fought each other: output torque collapsed while both capacities were applied.</summary>
    TieUp = 2,
    /// <summary>Synchroniser did not reach its speed window before the timeout.</summary>
    SyncTimeout = 3,
    /// <summary>Target element did not lock after the hand-over.</summary>
    LockTimeout = 4,
    /// <summary>Clutch/brake over temperature.</summary>
    OverTemperature = 5,
    /// <summary>Shaft over speed.</summary>
    OverSpeed = 6,
    /// <summary>Required capacity could not be reached (actuator saturation).</summary>
    CapacitySaturated = 7,
}

/// <summary>One telemetry row describing a friction element's actual state.</summary>
public struct TransmissionElementState {
    public string Name;
    /// <summary>Commanded/actual normal-force capacity, N·m.</summary>
    public float CapacityNm;
    /// <summary>Torque transmitted this step, N·m (signed, positive accelerates the "A" side).</summary>
    public float TorqueNm;
    /// <summary>Relative speed across the element, rad/s (positive = A faster than B).</summary>
    public float SlipRadPerSec;
    /// <summary>True when the element is within the static-friction speed window.</summary>
    public bool Locked;
    /// <summary>Friction plate temperature, °C (lumped).</summary>
    public float TemperatureC;
    /// <summary>Heat generated this step, J.</summary>
    public float HeatJ;
}

/// <summary>One telemetry row describing a rotating body (shaft/node).</summary>
public struct TransmissionShaftState {
    public string Name;
    public float AngularVelocityRadPerSec;
    /// <summary>Net external torque applied this step, N·m.</summary>
    public float TorqueNm;
}

/// <summary>Accumulated energy bookkeeping for one execution window (plan §4.1).</summary>
public sealed class TransmissionEnergyLedger {
    /// <summary>Mechanical work entering the transmission boundary, J (positive in).</summary>
    public double InputWorkJ;
    /// <summary>Mechanical work leaving the transmission boundary, J (positive out).</summary>
    public double OutputWorkJ;
    /// <summary>Actuator work (clutch/synchro/valve body), J (positive in).</summary>
    public double ActuatorWorkJ;
    /// <summary>Friction heat, J (always &gt;= 0).</summary>
    public double HeatJ;
    /// <summary>Parasitic losses (oil pump, seal drag, gears), J (always &gt;= 0).</summary>
    public double ParasiticJ;
    /// <summary>
    /// Work removed by the velocity-level bilateral constraint projection (numerical dissipation).
    /// Reported separately so the mechanical ledger stays auditable instead of hiding it in heat.
    /// </summary>
    public double NumericalJ;
    /// <summary>Variator/ratio-change work, J (positive in; used by the CVT).</summary>
    public double VariatorWorkJ;
    /// <summary>Change of rotational energy of all bodies, J (final - initial).</summary>
    public double RotationalEnergyDeltaJ;
    /// <summary>Residual: Input + Actuator + Variator - Output - Heat - Parasitic - dErot.</summary>
    public double ResidualJ;
    /// <summary>Largest single-step absolute residual observed, J (diagnostics).</summary>
    public double MaxStepResidualJ;

    public void Clear() {
        InputWorkJ = 0d;
        OutputWorkJ = 0d;
        ActuatorWorkJ = 0d;
        HeatJ = 0d;
        ParasiticJ = 0d;
        NumericalJ = 0d;
        VariatorWorkJ = 0d;
        RotationalEnergyDeltaJ = 0d;
        ResidualJ = 0d;
        MaxStepResidualJ = 0d;
    }

    /// <summary>Evaluates the residual for the accumulated window and returns it.</summary>
    public double CloseWindow() {
        ResidualJ = InputWorkJ + ActuatorWorkJ + VariatorWorkJ - OutputWorkJ - HeatJ - ParasiticJ
                    - RotationalEnergyDeltaJ;
        return ResidualJ;
    }
}

/// <summary>Thrown only for programming/config errors; runtime faults degrade through <see cref="TransmissionFault"/>.</summary>
public sealed class TransmissionConfigurationException : Exception {
    public TransmissionConfigurationException(string message) : base(message) { }
}

internal static class TransmissionMath {
    public const float TwoPi = (float)(Math.PI * 2.0);

    public static float RpmToRadPerSec(float rpm) => rpm * TwoPi / 60f;
    public static float RadPerSecToRpm(float radPerSec) => radPerSec * 60f / TwoPi;

    public static float SmoothStep01(float t) {
        t = Math.Clamp(t, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    public static float MoveTowards(float current, float target, float maxDelta) {
        if (MathF.Abs(target - current) <= maxDelta) {
            return target;
        }
        return current + MathF.Sign(target - current) * maxDelta;
    }

    public static float Lerp(float a, float b, float t) => a + (b - a) * Math.Clamp(t, 0f, 1f);

    public static bool IsFinite(float value) => float.IsFinite(value);
}

/// <summary>Small helpers shared by the catalogs.</summary>
internal static class TransmissionValidation {
    public static void RequireFinite(List<string> errors, string path, float value, float min, float max) {
        if (!float.IsFinite(value)) {
            errors.Add($"{path}: value is not finite");
            return;
        }
        if (value < min || value > max) {
            errors.Add($"{path}: {value} outside [{min}, {max}]");
        }
    }

    public static void RequirePositive(List<string> errors, string path, float value, float min = 1e-3f) {
        if (!float.IsFinite(value) || value < min) {
            errors.Add($"{path}: must be finite and >= {min} (got {value})");
        }
    }
}
