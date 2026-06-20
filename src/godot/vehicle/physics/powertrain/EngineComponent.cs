using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Engine model. RPM follows the drivetrain when the clutch is engaged and free-revs toward the
/// throttle target when slipping/disengaged, smoothed by flywheel inertia. Produces drive torque
/// from the throttle and the torque curve, and resistive engine-braking torque when off-throttle.
/// </summary>
public sealed class EngineComponent : PowertrainComponent {
    private readonly EnginePreset _preset;

    public float Rpm { get; private set; }
    public float OutputTorque { get; private set; }

    public EngineComponent(EnginePreset preset) {
        _preset = preset ?? new EnginePreset();
        Rpm = _preset.IdleRpm;
        Name = "Engine";
    }

    public override float Inertia => _preset.Inertia;
    public float IdleRpm => _preset.IdleRpm;
    public float MaxRpm => _preset.MaxRpm;

    /// <summary>
    /// Updates engine RPM and output torque.
    /// </summary>
    /// <param name="throttle">Throttle [0..1].</param>
    /// <param name="drivetrainRpm">RPM the engine would spin at if locked to the drivetrain.</param>
    /// <param name="clutchEngagement">Clutch lock factor [0..1].</param>
    /// <param name="dt">Physics delta.</param>
    public void Update(float throttle, float drivetrainRpm, float clutchEngagement, float dt) {
        float idle = _preset.IdleRpm;
        float max = _preset.MaxRpm;

        float coupledRpm = Mathf.Max(idle, drivetrainRpm);
        float freeRevRpm = Mathf.Lerp(idle, max, Mathf.Clamp(throttle, 0f, 1f));
        float targetRpm = Mathf.Lerp(freeRevRpm, coupledRpm, clutchEngagement);
        targetRpm = Mathf.Clamp(targetRpm, idle, max);

        // Flywheel smoothing: larger inertia -> slower RPM response.
        float responseRate = 1f - Mathf.Exp(-dt / Mathf.Max(0.05f, _preset.Inertia * 0.08f));
        Rpm = Mathf.Lerp(Rpm, targetRpm, responseRate);
        AngularVelocity = Rpm * Mathf.Tau / 60f;

        float available = _preset.GetTorqueAtRpm(Rpm);
        float driveTorque = Mathf.Clamp(throttle, 0f, 1f) * available;

        // Engine braking grows with RPM above idle when off-throttle.
        float overIdle = Mathf.Max(0f, Rpm - idle) * Mathf.Tau / 60f;
        float engineBraking = (1f - Mathf.Clamp(throttle, 0f, 1f)) * overIdle * _preset.EngineBrakingCoeff;

        OutputTorque = driveTorque - engineBraking;
    }
}
