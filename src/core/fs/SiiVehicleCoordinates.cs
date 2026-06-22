using Godot;

namespace BusDriver.Core.fs;

/// <summary>
/// Maps SCS/Omsi SII camera coordinates to vehicle body space (+Z forward, +X right, +Y up).
/// Same transform as <see cref="BusDriver.Vehicle.VehicleCoordinateFix.ModelPointToVehicle"/>.
/// </summary>
public static class SiiVehicleCoordinates {
    public static Vector3 PointToVehicle(Vector3 sii) => new(-sii.X, sii.Y, -sii.Z);

    public static Vector3 DirectionToVehicle(Vector3 sii) {
        Vector3 vehicle = PointToVehicle(sii);
        return vehicle.LengthSquared() > 1e-8f ? vehicle.Normalized() : Vector3.Forward;
    }

    public static SiiPlacement? TransformPlacement(SiiPlacement? placement) {
        if (placement == null) {
            return null;
        }

        SiiPlacement source = placement.Value;
        Quaternion rotation = source.HasRotation
            ? new Basis(Vector3.Up, Mathf.Pi).GetRotationQuaternion() * source.Rotation
            : Quaternion.Identity;

        return new SiiPlacement {
            Position = PointToVehicle(source.Position),
            Rotation = rotation,
            HasRotation = source.HasRotation,
        };
    }
}
