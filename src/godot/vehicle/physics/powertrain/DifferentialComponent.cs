using Godot;

namespace BusDriver.Vehicle;

public enum DifferentialType {
    /// <summary>Free split (50/50 torque), wheels spin independently.</summary>
    Open,
    /// <summary>Spool/locked: both wheels strongly coupled to the same speed.</summary>
    Locked,
    /// <summary>Limited slip: partial coupling proportional to speed difference.</summary>
    LimitedSlip,
}

/// <summary>
/// Splits drive torque between the two wheels of an axle. Open differentials split torque evenly;
/// locked/LSD types add a coupling torque proportional to the wheel speed difference to drag the
/// faster wheel toward the slower one (approximates a true locking constraint without a solver).
/// </summary>
public sealed class DifferentialComponent : PowertrainComponent {
    public DifferentialType Type = DifferentialType.Open;
    public WheelComponent OutputA;
    public WheelComponent OutputB;

    /// <summary>Coupling stiffness for locked/LSD, Nm per rad/s of speed difference.</summary>
    public float LockStiffness = 400f;

    public DifferentialComponent(WheelComponent a, WheelComponent b, DifferentialType type) {
        OutputA = a;
        OutputB = b;
        Type = type;
        Name = "Differential";
    }

    public override float Inertia => 0.5f * (OutputA.Inertia + OutputB.Inertia);

    public float AverageAngularVelocity => 0.5f * (OutputA.WheelAngularVelocity + OutputB.WheelAngularVelocity);

    /// <summary>Distributes <paramref name="inputTorque"/> (Nm at the wheels) to both outputs.</summary>
    public void Distribute(float inputTorque) {
        float half = inputTorque * 0.5f;
        float wA = OutputA.WheelAngularVelocity;
        float wB = OutputB.WheelAngularVelocity;
        float diff = wA - wB;

        float coupling = 0f;
        switch (Type) {
            case DifferentialType.Locked:
                coupling = -diff * LockStiffness;
                break;
            case DifferentialType.LimitedSlip:
                coupling = -diff * LockStiffness * 0.4f;
                break;
        }

        OutputA.ApplyMotorTorque(half + coupling);
        OutputB.ApplyMotorTorque(half - coupling);
    }
}
