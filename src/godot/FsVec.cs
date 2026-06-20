using BusDriver.Core;
using Godot;

namespace BusDriver;

public static class FsVec {
    public static Vector3 ToGodot(Vec3 v) => new(v.x, v.y, v.z);
}
