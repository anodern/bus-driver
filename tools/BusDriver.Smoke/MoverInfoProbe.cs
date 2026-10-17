using System;
using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver.Smoke;

/// <summary>
/// Dumps one Mover origin's raw record (nodes, tangents, speed, delay, flags) next to the world position
/// of every node it references, plus the motion the shipped <see cref="MoverPath"/> produces for it.
///
/// <para>Written to settle two reported defects: a plane whose nose pointed against its travel direction,
/// and a <c>speed = 0</c> plane that kept drifting instead of standing still at its node. Both depend on
/// the order of <c>nodeIndexs</c> and on how a zero speed is treated, which this dump makes explicit.</para>
/// </summary>
internal static class MoverInfoProbe {
    public static int Run(uint originIndex) {
        GamePaths.MountGameData();
        if (!GamePaths.ValidateBase(out string mountMessage)) {
            Console.WriteLine($"Mover info: game data not available ({mountMessage})");
            return 1;
        }

        var mbd = new MbdFile("/map/bus1.mbd");
        if (originIndex == uint.MaxValue) {
            return List(mbd);
        }

        if (originIndex >= mbd.origins.Length) {
            Console.WriteLine($"Mover info: origin {originIndex} is out of range ({mbd.origins.Length} origins)");
            return 2;
        }

        if (mbd.origins[originIndex] is not MbdFile.Mover mover) {
            Console.WriteLine($"Mover info: origin {originIndex} is {mbd.origins[originIndex]?.nodeType}, not a Mover");
            return 3;
        }

        Console.WriteLine($"origin {originIndex}: moverNum={mover.moverNum} nodeCount={mover.nodeCount} " +
                          $"tangentCount={mover.tangentCount} speed={mover.speed:F4} delay={mover.delay:F4} " +
                          $"flag=0x{mover.flag:X}");

        // The origin's bounding box: for a static prop this is the object's own extent, so its centre is a
        // candidate placement — compare it against the route nodes (which is what we currently stand on).
        var b1 = mover.dataHead.bound1;
        var b2 = mover.dataHead.bound2;
        var boxCenter = new Vec3((b1.x + b2.x) * 0.5f, (b1.y + b2.y) * 0.5f, (b1.z + b2.z) * 0.5f);
        Console.WriteLine($"  dataHead bound1=({b1.x:F2},{b1.y:F2},{b1.z:F2}) bound2=({b2.x:F2},{b2.y:F2},{b2.z:F2})");
        Console.WriteLine($"  dataHead centre=({boxCenter.x:F2},{boxCenter.y:F2},{boxCenter.z:F2}) " +
                          $"size=({b2.x - b1.x:F2},{b2.y - b1.y:F2},{b2.z - b1.z:F2})");

        Console.WriteLine("  nodeIndexs:");
        for (int i = 0; i < mover.nodeIndexs.Length; i++) {
            uint index = mover.nodeIndexs[i];
            string position = index < mbd.nodes.Length
                ? $"({mbd.nodes[index].position.x:F2}, {mbd.nodes[index].position.y:F2}, {mbd.nodes[index].position.z:F2})"
                : "<out of range>";
            Console.WriteLine($"    [{i}] node {index} @ {position}");
        }

        Console.WriteLine("  tangents: " + (mover.tangents.Length == 0 ? "-" : string.Join(", ", mover.tangents)));

        // The shipped motion path, exactly as the world loader builds it (nodes in record order).
        var points = new Vec3[mover.nodeIndexs.Length];
        for (int i = 0; i < points.Length; i++) {
            uint index = mover.nodeIndexs[i];
            points[i] = index < mbd.nodes.Length ? mbd.nodes[index].position : new Vec3(0, 0, 0);
        }

        var path = MoverPath.FromMoverRecord(mover.moverNum, points, mover.tangents, mover.speed, mover.delay,
            (mover.flag & (uint)MbdFile.Mover.Flag.UseCurve) != 0,
            (mover.flag & (uint)MbdFile.Mover.Flag.BounceAtEnd) != 0);
        Console.WriteLine($"  MoverPath: length={path.PathLength:F3} speed={path.Speed:F4} parked={path.IsParked} " +
                          $"initial={Format(path.Position)} yaw={Yaw(path):F1} (nose along travel)");

        Vec3 after1 = path.Advance(1f);
        Vec3 after10 = path.Advance(9f);
        Console.WriteLine($"  after 1 s: {Format(after1)}   after 10 s: {Format(after10)}  " +
                          $"moved={Distance(path.Points[0], after10):F3}");

        // Simulate a full cycle (two legs for a round-trip mover) and report the turnarounds.
        const float dt = 1f / 60f;
        float legTime = path.Speed > 0f ? path.PathLength / path.Speed : 0f;
        float simulate = MathF.Min(legTime * 2.2f + path.Delay * 4f, 900f);
        int flips = 0;
        int previousDirection = path.Direction;
        float lastFlip = 0f;
        for (float t = 0f; t < simulate; t += dt) {
            path.Advance(dt);
            if (path.Direction != previousDirection) {
                previousDirection = path.Direction;
                flips++;
                lastFlip = t;
            }
        }

        Console.WriteLine($"  cycle sim {simulate:F1}s (1 leg = {legTime:F1}s): direction flips={flips}" +
                          (flips > 0 ? $" (last at t={lastFlip:F1}s)" : "") +
                          $", legs={path.Legs}, end={Format(path.Position)} yaw={Yaw(path):F1} " +
                          $"-> {(flips > 0 ? "ROUND-TRIP (turns around at the ends)" : path.IsParked ? "parked" : "one-way (wraps)")}");
        return 0;

        static string Format(Vec3 v) => $"({v.x:F2}, {v.y:F2}, {v.z:F2})";

        static float Yaw(MoverPath path) {
            Vec3 f = path.Forward;
            // Same convention as the world handler: the model's -Z front is aimed along the travel direction.
            return MathF.Atan2(-f.x, -f.z) * (180f / MathF.PI);
        }

        static float Distance(Vec3 a, Vec3 b) {
            float dx = a.x - b.x, dy = a.y - b.y, dz = a.z - b.z;
            return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
        }
    }

    /// <summary>Lists every Mover origin: slot, route size, speed, flags, and first/last node coordinates.</summary>
    static int List(MbdFile mbd) {
        Console.WriteLine($"{"origin",7} {"mover",5} {"nodes",5} {"speed",8} {"flags",-46} {"first node",22} {"last node",22} round-trip");
        int movers = 0, roundTrip = 0, parked = 0;
        for (uint i = 0; i < mbd.origins.Length; i++) {
            if (mbd.origins[i] is not MbdFile.Mover mover) {
                continue;
            }

            movers++;
            bool bounce = (mover.flag & (uint)MbdFile.Mover.Flag.BounceAtEnd) != 0;
            bool follow = (mover.flag & (uint)MbdFile.Mover.Flag.FollowDir) != 0;
            bool curve = (mover.flag & (uint)MbdFile.Mover.Flag.UseCurve) != 0;
            bool stopped = mover.speed <= 0f;
            roundTrip += bounce ? 1 : 0;
            parked += stopped ? 1 : 0;

            string flags = string.Join('|', new[] {
                curve ? "UseCurve" : "", follow ? "FollowDir" : "", bounce ? "BounceAtEnd" : "",
                (mover.flag & (uint)MbdFile.Mover.Flag.ActiveDay) != 0 ? "Day" : "",
                (mover.flag & (uint)MbdFile.Mover.Flag.ActiveNight) != 0 ? "Night" : "" }).Trim('|');

            Console.WriteLine($"{i,7} {mover.moverNum,5} {mover.nodeCount,5} {mover.speed,8:F2} {flags,-46} " +
                              $"{Node(mbd, mover.nodeIndexs[0]),22} {Node(mbd, mover.nodeIndexs[^1]),22} " +
                              $"{(bounce ? "YES" : "no")}{(stopped ? " (parked)" : "")}");
        }

        Console.WriteLine($"\n{movers} Mover origins: {roundTrip} round-trip (BounceAtEnd), {parked} parked (speed = 0)");
        return 0;

        static string Node(MbdFile mbd, uint index) =>
            index < mbd.nodes.Length
                ? $"({mbd.nodes[index].position.x:F0},{mbd.nodes[index].position.y:F0},{mbd.nodes[index].position.z:F0})"
                : "?";
    }
}
