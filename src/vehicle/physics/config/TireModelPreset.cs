using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Realistic tyre model settings shared by all wheels of a vehicle. Kept separate from
/// <see cref="WheelPreset"/> so a single preset can describe the vehicle's tyre behaviour
/// (load sensitivity, force buildup, rolling resistance) without duplicating numbers per wheel.
///
/// <para>Reference frame: forces are tyre forces in the contact patch; loads are Newtons per wheel.
/// The defaults describe a heavy-vehicle highway tyre on dry tarmac.</para>
/// </summary>
[GlobalClass]
public partial class TireModelPreset : Resource {
    /// <summary>Nominal wheel load (N) used as the reference for load sensitivity, e.g. 30000 N.</summary>
    [Export] public float NominalLoad = 30000f;

    /// <summary>
    /// Friction drop per +100% load relative to <see cref="NominalLoad"/> (tyre load sensitivity).
    /// Real tyres lose ~10–20% μ when the load doubles; 0 disables the effect.
    /// </summary>
    [Export(PropertyHint.Range, "0,0.5,0.01")] public float LoadSensitivity = 0.12f;

    /// <summary>Lower bound of the load-sensitive μ multiplier (keeps a fully unloaded tyre sane).</summary>
    [Export(PropertyHint.Range, "0.2,1,0.01")] public float MinLoadFactor = 0.6f;

    /// <summary>Upper bound of the load-sensitive μ multiplier.</summary>
    [Export] public float MaxLoadFactor = 1.15f;

    /// <summary>
    /// Lateral relaxation length (m): distance a tyre rolls before the lateral force reaches the
    /// steady-state value. Adds the characteristic lag/self-stabilising feel; 0 disables it.
    /// </summary>
    [Export(PropertyHint.Range, "0,2,0.01")] public float LateralRelaxationLength = 0.6f;

    /// <summary>Longitudinal relaxation length (m) used by the combined-slip weighting.</summary>
    [Export(PropertyHint.Range, "0,2,0.01")] public float LongitudinalRelaxationLength = 0.3f;

    /// <summary>Rolling-resistance coefficient (Crr, per unit load). 0.007–0.012 for truck tyres.</summary>
    [Export(PropertyHint.Range, "0,0.05,0.0005")] public float RollingResistanceCoefficient = 0.008f;

    /// <summary>Speed (m/s) where rolling resistance is 50% higher than the Crr nominal value.</summary>
    [Export] public float RollingResistanceSpeedReference = 30f;
}
