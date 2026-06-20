using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Computes a body origin height so all wheels sit on the ground at a nominal compression,
/// avoiding a free-fall landing that excites the suspension and chassis collider.
/// </summary>
public static class VehicleSpawnHelper {
    /// <summary>Target suspension compression at rest [0..1].</summary>
    public const float RestCompression = 0.35f;

    /// <summary>
    /// Body origin Y so the lowest wheel contact sits on <paramref name="groundY"/>
    /// with every axle at <see cref="RestCompression"/> compression.
    /// </summary>
    public static float ComputeRestBodyY(VehiclePreset preset, float groundY = 0f) {
        if (preset?.Axles == null || preset.Axles.Count == 0) {
            return groundY + 0.45f;
        }

        float bodyY = groundY;
        foreach (AxlePreset axle in preset.Axles) {
            WheelPreset wheel = axle.Wheel ?? new WheelPreset();
            float travel = Mathf.Max(wheel.SuspensionTravel, 1e-3f);
            float springLength = travel * (1f - RestCompression);
            float axleBodyY = groundY + wheel.Radius + springLength - axle.MountHeight;
            if (axleBodyY > bodyY) {
                bodyY = axleBodyY;
            }
        }
        return bodyY;
    }

    /// <summary>Places the vehicle at rest on the ground and clears velocities.</summary>
    public static void PlaceAtRest(VehicleController vehicle, float groundY = 0f) {
        if (vehicle?.Preset == null) {
            return;
        }
        Vector3 pos = vehicle.Position;
        pos.Y = ComputeRestBodyY(vehicle.Preset, groundY);
        vehicle.Position = pos;
        vehicle.LinearVelocity = Vector3.Zero;
        vehicle.AngularVelocity = Vector3.Zero;
    }
}
