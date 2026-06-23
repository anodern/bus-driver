namespace BusDriver.World;

/// <summary>Named 3D physics layers for world geometry and vehicles.</summary>
public static class WorldPhysicsLayers {
    public const uint Road = 1;
    public const uint Terrain = 2;
    public const uint Vehicle = 4;
    public const uint Trigger = 8;
    public const uint VehicleGroundMask = Road | Terrain;
}
