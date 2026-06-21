using BusDriver.Vehicle;
using Godot;

namespace BusDriver;

/// <summary>Builds PMG wheel visuals for attachment to <see cref="WheelController"/>.</summary>
public static class VehicleWheelVisualBuilder {
    public static Node3D BuildWheelVisual(string pmdPath) => BuildWheelVisual(pmdPath, out _);

    public static Node3D BuildWheelVisual(string pmdPath, out PmgMeshBuilder.BuildReport report) {
        var root = PmgMeshBuilder.BuildWithReport(pmdPath, flipZ: false, out report);
        VehicleCoordinateFix.ApplyModelYawCorrection(root);
        return root;
    }
}
