namespace BusDriver.Vehicle;

/// <summary>
/// Base class for powertrain elements (engine, clutch, transmission, differential, wheel link).
/// Mirrors the NWH PowertrainComponent role: each element can report its angular velocity and
/// accept a forward torque step. The concrete chain is coordinated by <see cref="Powertrain"/>.
/// </summary>
public abstract class PowertrainComponent {
    public string Name = "Component";

    /// <summary>Angular velocity at this component's input shaft, rad/s.</summary>
    public float AngularVelocity;

    /// <summary>Rotational inertia of this component, kg*m^2.</summary>
    public virtual float Inertia => 1f;

    public virtual void Reset() {
        AngularVelocity = 0f;
    }
}
