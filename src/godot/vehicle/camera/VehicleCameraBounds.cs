using BusDriver;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>Resolves vehicle-local bounds for camera pivot and distance scaling.</summary>
public static class VehicleCameraBounds {
    public static bool TryGetLocalBounds(VehicleController vehicle, out Aabb bounds) {
        bounds = default;
        if (vehicle == null) {
            return false;
        }

        CollisionShape3D collider = vehicle.GetNodeOrNull<CollisionShape3D>("BodyCollider");
        if (collider?.Shape is BoxShape3D box && box.Size.LengthSquared() > 1e-8f) {
            Vector3 half = box.Size * 0.5f;
            bounds = new Aabb(collider.Position - half, box.Size);
            return true;
        }

        if (vehicle.Preset != null && vehicle.Preset.BodyColliderExtents.LengthSquared() > 1e-8f) {
            Vector3 size = vehicle.Preset.BodyColliderExtents * 2f;
            Vector3 half = size * 0.5f;
            bounds = new Aabb(vehicle.Preset.BodyColliderOffset - half, size);
            return true;
        }

        Node3D visualBody = vehicle.GetNodeOrNull<Node3D>("VisualBody");
        if (visualBody != null && VehicleWheelVisualBuilder.TryComputeMeshAabbInRootSpace(visualBody, out Aabb visual)) {
            bounds = visual;
            return true;
        }

        return false;
    }

    public static Vector3 GetOrbitPivotLocal(VehicleController vehicle) {
        if (!TryGetLocalBounds(vehicle, out Aabb bounds)) {
            return new Vector3(0f, 1.5f, 0f);
        }

        Vector3 pivot = bounds.Position + bounds.Size * 0.5f;
        pivot.Y = bounds.Position.Y + bounds.Size.Y * 0.35f;
        return pivot;
    }

    public static float GetVehicleLength(VehicleController vehicle) {
        if (!TryGetLocalBounds(vehicle, out Aabb bounds)) {
            return 10f;
        }

        return Mathf.Max(bounds.Size.Z, 4f);
    }
}
