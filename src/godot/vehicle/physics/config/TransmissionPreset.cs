using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Gearbox and final drive parameters. Heavy trucks use many closely-spaced gears and a high
/// final drive ratio.
/// </summary>
[GlobalClass]
public partial class TransmissionPreset : Resource {
    /// <summary>Forward gear ratios (gear 1 .. N). Higher == more torque, lower speed.</summary>
    [Export] public float[] ForwardGearRatios = { 11.0f, 8.2f, 6.0f, 4.4f, 3.2f, 2.3f, 1.6f, 1.0f };

    /// <summary>Reverse gear ratio (positive magnitude).</summary>
    [Export] public float ReverseGearRatio = 9.0f;

    /// <summary>Final drive (differential) ratio.</summary>
    [Export] public float FinalDriveRatio = 3.4f;

    /// <summary>Driveline mechanical efficiency [0..1].</summary>
    [Export(PropertyHint.Range, "0.5,1,0.01")] public float Efficiency = 0.9f;

    /// <summary>Automatic upshift / downshift thresholds (RPM).</summary>
    [Export] public float UpshiftRpm = 1700f;
    [Export] public float DownshiftRpm = 950f;

    /// <summary>Time spent with clutch open during an automatic shift, seconds.</summary>
    [Export] public float ShiftTime = 0.4f;

    /// <summary>Minimum interval between automatic shifts, seconds.</summary>
    [Export] public float PostShiftBan = 0.6f;

    /// <summary>Minimum forward speed (m/s) required before an upshift is allowed.</summary>
    [Export] public float MinUpshiftSpeed = 1.5f;

    /// <summary>When true the gearbox shifts automatically.</summary>
    [Export] public bool Automatic = true;

    public int ForwardGearCount => ForwardGearRatios?.Length ?? 0;
}
