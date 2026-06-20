using System;

namespace BusDriver.Vehicle;

/// <summary>
/// Two-slope (slow/fast) bump and rebound damper. Ported from NWH WheelController3D Damper.
/// Produces a force opposing compression velocity. Positive compression velocity == bump.
/// </summary>
public sealed class Damper {
    /// <summary>Damping coefficient for slow bump (low compression speed), Ns/m.</summary>
    public float BumpSlow = 7000f;

    /// <summary>Damping coefficient for fast bump (high compression speed), Ns/m.</summary>
    public float BumpFast = 4000f;

    /// <summary>Damping coefficient for slow rebound (extension), Ns/m.</summary>
    public float ReboundSlow = 9000f;

    /// <summary>Damping coefficient for fast rebound (extension), Ns/m.</summary>
    public float ReboundFast = 5000f;

    /// <summary>Velocity (m/s) at which the response switches from the slow to the fast slope.</summary>
    public float DivisionVelocity = 0.3f;

    /// <summary>Current damper force in Newtons.</summary>
    public float Force;

    public float CalculateDamperForce(float compressionVelocity) {
        float absVel = compressionVelocity < 0f ? -compressionVelocity : compressionVelocity;
        bool isBump = compressionVelocity >= 0f;

        float slowCoeff = isBump ? BumpSlow : ReboundSlow;
        float fastCoeff = isBump ? BumpFast : ReboundFast;

        float div = DivisionVelocity < 1e-4f ? 1e-4f : DivisionVelocity;
        float force;
        if (absVel <= div) {
            force = absVel * slowCoeff;
        } else {
            float slowPart = div * slowCoeff;
            float fastPart = (absVel - div) * fastCoeff;
            force = slowPart + fastPart;
        }

        Force = force * (isBump ? 1f : -1f);
        return Force;
    }
}
