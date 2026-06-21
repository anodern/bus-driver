using Godot;

namespace BusDriver.Vehicle;

/// <summary>Runtime wheel mount derived from PMG locators or preset defaults.</summary>
public sealed class AxleGeometry {
    public string Name = "Axle";
    public float PositionZ;
    public float MountHeight;
    public float TrackWidth;
    public bool IsSteering;
    public bool IsPowered;
    public Vector3 LeftPosition;
    public Vector3 RightPosition;
    public string LeftLocatorName = "";
    public string RightLocatorName = "";
}
