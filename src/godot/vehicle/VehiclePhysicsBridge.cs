using BusDriver.Core.fs;
using BusDriver.Core.fs.units;
using Godot;

namespace BusDriver.Godot;

/// <summary>
/// Phase 5 bridge: reads driveable_vehicle_data from SiiNunit for future VehicleBody3D setup.
/// </summary>
public partial class VehiclePhysicsBridge : Node {
    [Export] public string VehicleSiiPath = "";

    public DriveableVehicleData? VehicleData { get; private set; }

    public override void _Ready() {
        if (string.IsNullOrWhiteSpace(VehicleSiiPath)) {
            return;
        }

        var doc = new SiiNunit(VehicleSiiPath);
        foreach (var unit in doc.unitMap.Values) {
            if (unit is DriveableVehicleData dvd) {
                VehicleData = dvd;
                GD.Print($"Vehicle loaded: model={dvd.model} wheel_mass={dvd.wheelMass}");
                break;
            }
        }
    }
}
