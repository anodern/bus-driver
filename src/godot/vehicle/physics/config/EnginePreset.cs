using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Engine parameters for a heavy diesel. Torque is produced from a normalized torque curve scaled
/// by <see cref="MaxTorque"/>. When <see cref="TorqueCurve"/> is null a generic diesel shape is used.
/// </summary>
[GlobalClass]
public partial class EnginePreset : Resource {
    /// <summary>Peak torque in Nm (heavy trucks: ~1800-2600 Nm).</summary>
    [Export] public float MaxTorque = 2200f;

    [Export] public float IdleRpm = 600f;
    [Export] public float MaxRpm = 2200f;
    [Export] public float PeakTorqueRpm = 1200f;

    /// <summary>Engine braking torque coefficient (Nm per rad/s above idle when off-throttle).</summary>
    [Export] public float EngineBrakingCoeff = 1.2f;

    /// <summary>Flywheel rotational inertia, kg*m^2.</summary>
    [Export] public float Inertia = 2.5f;

    /// <summary>
    /// Optional torque curve: X axis is normalized RPM [0..1] over [Idle..Max], Y is torque fraction [0..1].
    /// </summary>
    [Export] public Curve TorqueCurve;

    /// <summary>Returns the available engine torque (Nm) at a given RPM, before throttle scaling.</summary>
    public float GetTorqueAtRpm(float rpm) {
        float idle = IdleRpm;
        float max = Mathf.Max(MaxRpm, idle + 1f);
        float t = Mathf.Clamp((rpm - idle) / (max - idle), 0f, 1f);

        float fraction;
        if (TorqueCurve != null) {
            fraction = TorqueCurve.Sample(t);
        } else {
            // Generic diesel: rises quickly to a broad plateau then tails off.
            float peakT = Mathf.Clamp((PeakTorqueRpm - idle) / (max - idle), 0.05f, 0.95f);
            if (t <= peakT) {
                fraction = Mathf.Lerp(0.6f, 1.0f, t / peakT);
            } else {
                fraction = Mathf.Lerp(1.0f, 0.7f, (t - peakT) / (1f - peakT));
            }
        }
        return fraction * MaxTorque;
    }
}
