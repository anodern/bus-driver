using BusDriver.Vehicle;
using Godot;

namespace BusDriver;

/// <summary>Builds PMG wheel visuals for attachment to <see cref="WheelController"/>.</summary>
public static class VehicleWheelVisualBuilder {
    public static Node3D BuildWheelVisual(string pmdPath, bool isLeftSide) =>
        BuildWheelVisual(pmdPath, isLeftSide, out _);

    /// <summary>
    /// Raw PMG wheel mesh. Body wheel locators carry mount-frame rotation (often Y ±90°) which must
    /// not be applied here — see legacy <c>VehicleLoader.gd</c> (position only, mirror right with Y π).
    /// </summary>
    public static Node3D BuildWheelVisual(string pmdPath, bool isLeftSide, out PmgMeshBuilder.BuildReport report) {
        var root = PmgMeshBuilder.BuildWithReport(pmdPath, flipZ: false, out report);
        if (!isLeftSide) {
            VehicleCoordinateFix.ApplyModelYawCorrection(root);
        }
        return root;
    }
}
