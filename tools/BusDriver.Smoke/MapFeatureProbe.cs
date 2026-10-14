using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver.Smoke;

static class MapFeatureProbe {
    static readonly HashSet<uint> RockModels = [37, 38, 96, 153];

    public static void Run(MbdFile mbd) {
        var rocks = new List<(uint origin, Vec3 position, uint model)>();
        var roads = new List<(uint origin, Vec3 center)>();
        var waters = new List<(uint origin, Vec3 center, string kind)>();

        for (uint i = 0; i < mbd.originCount; i++) {
            switch (mbd.origins[i]) {
                case MbdFile.Model model when RockModels.Contains(model.modelNum):
                    rocks.Add((i, mbd.nodes[model.nodeIndex].position, model.modelNum));
                    break;
                case MbdFile.Road road: {
                    Vec3 a = mbd.nodes[road.startIndex].position;
                    Vec3 b = mbd.nodes[road.endIndex].position;
                    Vec3 center = new(
                        (a.x + b.x) * 0.5f,
                        (a.y + b.y) * 0.5f,
                        (a.z + b.z) * 0.5f);
                    roads.Add((i, center));
                    if (road.dataLeft.terrMatNum is 29 or 30 || road.dataRight.terrMatNum is 29 or 30) {
                        waters.Add((i, center, $"road L{road.dataLeft.terrMatNum}/R{road.dataRight.terrMatNum}"));
                    }
                    break;
                }
                case MbdFile.Prefab prefab: {
                    Vec3 center = mbd.nodes[prefab.nodeIndex].position;
                    if (prefab.terrain.Any(t => t.terrMatNum is 29 or 30)) {
                        waters.Add((i, center, "prefab water"));
                    }
                    break;
                }
            }
        }

        Console.WriteLine($"MapFeatureProbe: rocks={rocks.Count} waterOrigins={waters.Count}");
        foreach (var water in waters) {
            var nearbyRocks = rocks
                .Select(r => (rock: r, distance: DistanceXZ(r.position, water.center)))
                .Where(x => x.distance < 350f)
                .OrderBy(x => x.distance)
                .ToArray();
            var nearestRoads = roads
                .Select(r => (road: r, distance: DistanceXZ(r.center, water.center)))
                .OrderBy(x => x.distance)
                .Take(5);
            Console.WriteLine($"water origin={water.origin} kind={water.kind} pos={Format(water.center)} nearbyRocks={nearbyRocks.Length}");
            Console.WriteLine("  rocks " + string.Join(", ", nearbyRocks.Take(8).Select(x => $"{x.rock.origin}/m{x.rock.model}@{x.distance:F0}")));
            Console.WriteLine("  roads " + string.Join(", ", nearestRoads.Select(x => $"{x.road.origin}@{x.distance:F0}")));
        }
    }

    static float DistanceXZ(Vec3 a, Vec3 b) {
        float dx = a.x - b.x;
        float dz = a.z - b.z;
        return MathF.Sqrt(dx * dx + dz * dz);
    }

    static string Format(Vec3 value) => $"({value.x:F0},{value.y:F0},{value.z:F0})";
}
