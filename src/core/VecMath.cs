using System.IO;

namespace BusDriver.Core;

public struct Vec2 {
    public float x, y;
    public Vec2(float x, float y) { this.x = x; this.y = y; }
    public static Vec2 Zero => new(0, 0);
}

public struct Vec3 {
    public float x, y, z;
    public Vec3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }
    public static Vec3 Zero => new(0, 0, 0);
    public static Vec3 One => new(1, 1, 1);
}

public struct Vec4 {
    public float x, y, z, w;
    public Vec4(float x, float y, float z, float w) { this.x = x; this.y = y; this.z = z; this.w = w; }
    public static Vec4 Zero => new(0, 0, 0, 0);
}
