using System;
using System.Runtime.CompilerServices;
using BusDriver.Core.Vehicle.Transmission;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Read-only HUD/debug snapshot of one vehicle's physical transmission
/// (docs/transmission-development-plan.md §6: 正常 HUD 只显示 D/N/R、实际挡位或 CVT；开发 HUD/CSV 才显示
/// 目标挡/阶段/轴速/滑差/容量/温度/中断/残差).
///
/// <para>This is a consumer-side mirror, never a second source of truth. The transmission model /
/// vehicle adapter publishes the step-end result through <see cref="TransmissionDisplay.Set"/>; the
/// dashboard and the debug HUD only read it. When nothing is published the HUD behaves exactly as
/// before (legacy diesel path, no invented gear).</para>
/// </summary>
public sealed class TransmissionDisplayState {
    public TransmissionKind Kind;
    public string KindId = "";
    public string DefinitionId = "";
    public string DisplayName = "";

    /// <summary>
    /// Driver direction for display: +1 = D, 0 = N, -1 = R.
    /// <para>This is the display convention, not the raw <see cref="TransmissionDirection"/> enum
    /// (whose <c>Reverse</c> member is 2). Use <see cref="ToDriverDirection"/> to convert; passing the
    /// raw enum value made every reversing vehicle render as "D" (2026-11-01 fix).</para>
    /// </summary>
    public int DriverDirection;

    /// <summary>Engaged gear: -1 reverse, 0 neutral, 1..N forward (CVT: direction only).</summary>
    public int EngagedGear;
    public int TargetGear;
    public int PreselectedGear;

    public TransmissionPhase Phase;
    public TransmissionFault Fault;

    public float InputShaftRpm;
    public float TurbineRpm;
    public float SlipRpm;
    public float TemperatureC;
    public bool TorqueInterruptionActive;

    public bool ConverterLocked;
    public float ConverterSlipRatio;

    public float CvtRatio;
    public float DriveCapacityNm;
    public float RegenCapacityNm;

    public double EnergyResidualJ;

    public bool IsCvt => Kind == TransmissionKind.Cvt;
    public bool IsSingleSpeed => Kind == TransmissionKind.SingleSpeed;

    /// <summary>
    /// Normal-HUD gear text. Physical mechanisms show D/N/R plus the actual gear (CVT shows the
    /// continuous direction as <c>D CVT</c>; a fixed-reduction BEV just shows D/R). A disengaged
    /// mechanical path shows N so the driver never sees a "phantom" gear.
    /// </summary>
    public string GearLabel() {
        if (DriverDirection == 0 || EngagedGear == 0) {
            return "N";
        }
        if (DriverDirection < 0) {
            // Reverse has a single ratio on every supported mechanism; a real dashboard shows "R",
            // never "R1" (the engaged gear is -1 for the physical reverse path). A variator still
            // advertises its mechanism, mirroring the forward "D CVT" text.
            return IsCvt ? "R CVT" : "R";
        }

        string direction = "D";
        if (IsCvt) {
            return $"{direction} CVT";
        }
        if (IsSingleSpeed) {
            return direction;
        }
        int gear = Math.Abs(EngagedGear);
        return gear <= 0 ? direction : $"{direction}{gear}";
    }

    /// <summary>Compact line for the dashboard status strip (only shown while data is published).</summary>
    public string StatusLine() {
        string kind = KindId.Length > 0 ? KindId.ToUpperInvariant() : Kind.ToString().ToUpperInvariant();
        string gear = GearLabel();
        string shift = TargetGear != 0 && TargetGear != EngagedGear ? $"->{TargetGear}" : "";
        string phase = Phase == TransmissionPhase.Steady ? "" : $" {Phase}";
        return $"{kind} {gear}{shift}{phase}";
    }

    /// <summary>Multi-field line for the development HUD.</summary>
    public string DebugLine() {
        string gear = DriverDirection < 0 ? "R" : DriverDirection > 0 ? "D" : "N";
        string pre = PreselectedGear != 0 ? $" pre {PreselectedGear}" : "";
        string cvt = IsCvt ? $" | CVT {CvtRatio:0.000}" : "";
        string tcc = Kind == TransmissionKind.PlanetaryAt
            ? $" | TCC {(ConverterLocked ? "LOCK" : "open")} slip {ConverterSlipRatio:0.000}"
            : "";
        string fault = Fault != TransmissionFault.None ? $" | FAULT {Fault}" : "";
        return $"Trans: {KindId}/{DefinitionId} | {gear} gear {EngagedGear}->{TargetGear}{pre} | {Phase} | " +
               $"in {InputShaftRpm:0} rpm | slip {SlipRpm:0} rpm | temp {TemperatureC:0} C | " +
               $"interrupt {(TorqueInterruptionActive ? "Y" : "n")} | residual {EnergyResidualJ:0.0} J" +
               cvt + tcc + fault;
    }

    /// <summary>
    /// Builds a display state from one committed model result (values are copied; the model reuses its
    /// result object every step). The definition supplies the mechanism/definition identity.
    /// <para>The driver direction is taken from <see cref="TransmissionStepResult.Direction"/> and
    /// converted to the display convention (-1 = R) here, so callers cannot accidentally pass the raw
    /// enum value (whose Reverse member is 2) and render reverse as "D".</para>
    /// </summary>
    public static TransmissionDisplayState FromResult(
        TransmissionStepResult result,
        TransmissionDefinition definition) {
        if (result == null) {
            throw new ArgumentNullException(nameof(result));
        }
        if (definition == null) {
            throw new ArgumentNullException(nameof(definition));
        }

        float maxTemperature = 0f;
        float maxSlipRadPerSec = 0f;
        foreach (TransmissionElementState element in result.Elements) {
            if (float.IsFinite(element.TemperatureC)) {
                maxTemperature = MathF.Max(maxTemperature, element.TemperatureC);
            }
            if (float.IsFinite(element.SlipRadPerSec)) {
                maxSlipRadPerSec = MathF.Max(maxSlipRadPerSec, MathF.Abs(element.SlipRadPerSec));
            }
        }

        return new TransmissionDisplayState {
            Kind = result.Kind,
            KindId = TransmissionKindIds.ToId(result.Kind),
            DefinitionId = definition.Id,
            DisplayName = definition.DisplayName,
            DriverDirection = ToDriverDirection(result.Direction),
            EngagedGear = result.EngagedGear,
            TargetGear = result.TargetGear,
            PreselectedGear = result.PreselectedGear,
            Phase = result.Phase,
            Fault = result.Fault,
            InputShaftRpm = result.InputShaftRpm,
            TurbineRpm = result.TurbineRpm,
            SlipRpm = maxSlipRadPerSec * 60f / (2f * MathF.PI),
            TemperatureC = maxTemperature,
            TorqueInterruptionActive = result.TorqueInterruptionActive,
            ConverterLocked = result.ConverterLocked,
            ConverterSlipRatio = result.ConverterSlipRatio,
            CvtRatio = result.CvtRatio,
            DriveCapacityNm = result.DriveTorqueCapacityNm,
            RegenCapacityNm = result.RegenTorqueCapacityNm,
            EnergyResidualJ = result.Energy.ResidualJ,
        };
    }

    /// <summary>
    /// Converts the physics enum to the display convention (+1 = D, 0 = N, -1 = R). Keep this the only
    /// place that converts: <see cref="TransmissionDirection.Reverse"/> is 2, so a raw cast renders as
    /// "D" in every direction-aware display.
    /// </summary>
    public static int ToDriverDirection(TransmissionDirection direction) => direction switch {
        TransmissionDirection.Drive => 1,
        TransmissionDirection.Reverse => -1,
        _ => 0,
    };
}

/// <summary>
/// Per-vehicle publication point for the transmission HUD mirror. Keyed by the vehicle object so a
/// HUD always reads the snapshot of the vehicle it is displaying; keyed weakly so a freed vehicle does
/// not keep a stale snapshot alive. No gameplay/physics code may write here — only the adapter that
/// already owns the model result.
/// </summary>
public static class TransmissionDisplay {
    private static readonly ConditionalWeakTable<VehicleController, TransmissionDisplayState> States = new();

    /// <summary>Publishes (or clears, with null) the step-end transmission snapshot for a vehicle.</summary>
    public static void Set(VehicleController? vehicle, TransmissionDisplayState? state) {
        if (vehicle == null || !GodotObject.IsInstanceValid(vehicle)) {
            return;
        }
        if (state == null) {
            States.Remove(vehicle);
            return;
        }
        States.AddOrUpdate(vehicle, state);
    }

    /// <summary>Reads the last published snapshot; false when the vehicle has no physical transmission.</summary>
    public static bool TryGet(VehicleController? vehicle, out TransmissionDisplayState state) {
        state = null!;
        if (vehicle == null || !GodotObject.IsInstanceValid(vehicle)) {
            return false;
        }
        if (!States.TryGetValue(vehicle, out TransmissionDisplayState? found) || found == null) {
            return false;
        }
        state = found;
        return true;
    }

    /// <summary>True when this vehicle currently publishes a physical transmission snapshot.</summary>
    public static bool Has(VehicleController? vehicle) => TryGet(vehicle, out _);

    /// <summary>Removes a snapshot explicitly (vehicle switch / teardown).</summary>
    public static void Clear(VehicleController? vehicle) {
        if (vehicle == null) {
            return;
        }
        if (GodotObject.IsInstanceValid(vehicle)) {
            States.Remove(vehicle);
        }
    }
}
