using BusDriver.Core.traffic.simulation;

namespace BusDriver.TrafficBench;

/// <summary>
/// One benchmark workload over the synthetic lane graph. The workloads are pure algorithms (no Godot,
/// no I/O): uniform ring following, dense stop-and-go queue, four-way junction throughput with
/// respawn, long-body cross-segment churn and frequent spawn/despawn. "Lane change contention" is
/// intentionally absent: the P2/P3 scope fixes each vehicle to one lane (design doc §5.5 second
/// version feature, marked N/A in the P3 doc).
/// </summary>
internal sealed class BenchScenario {
    public required string Name { get; init; }

    public required ITrafficGraphSource Graph { get; init; }

    /// <summary>Maximum number of vehicles the scenario ever places (capacity + spawn count).</summary>
    public required int Capacity { get; init; }

    /// <summary>Initial placement. Must succeed for every vehicle up to <see cref="Capacity"/>.</summary>
    public required Action<TrafficWorld, int> Populate { get; init; }

    /// <summary>Deterministic per-tick maintenance (respawn / despawn churn); null for a closed set.</summary>
    public Action<TrafficWorld, int, int>? Maintain { get; init; }

    public string Note { get; init; } = "";

    public static BenchScenario Create(string name, int vehicles) => name switch {
        "ring" => UniformRing(vehicles),
        "queue" => DenseQueue(vehicles),
        "junction" => JunctionThroughput(vehicles),
        "chain" => CrossSegmentChain(vehicles),
        "churn" => SpawnDespawnChurn(vehicles),
        _ => throw new ArgumentException($"unknown scenario '{name}' (ring|queue|junction|chain|churn)"),
    };

    // ------------------------------------------------------------------ workloads

    private const float Dt = 1f / 30f;

    /// <summary>Uniform free-flow ring: every vehicle follows at a comfortable 9 m spacing.</summary>
    private static BenchScenario UniformRing(int vehicles) {
        int segments = Math.Max(60, (int)Math.Ceiling(vehicles * 9.0 / 150.0));
        float segmentLength = 150f;
        float circumference = segments * segmentLength;
        float spacing = circumference / Math.Max(1, vehicles);
        ITrafficGraphSource graph = SyntheticGraphs.Ring(segments, segmentLength, 25f);
        return new BenchScenario {
            Name = "ring",
            Graph = graph,
            Capacity = vehicles + 64,
            Note = $"ring segments={segments} circ={circumference:F0}m spacing={spacing:F2}m",
            Populate = (world, count) => {
                for (int i = 0; i < count; i++) {
                    float along = i * spacing;
                    int lane = (int)(along / segmentLength);
                    if (lane >= segments) {
                        lane = segments - 1;
                    }
                    float s = along - lane * segmentLength;
                    Spawn(world, lane, s, 12f, 4.5f, skipGapCheck: true);
                }
            },
        };
    }

    /// <summary>Dense queue: spacing at exactly body + min gap, all stopped, IDM jam behaviour.</summary>
    private static BenchScenario DenseQueue(int vehicles) {
        const float spacing = 6.75f;
        float circumference = Math.Max(2000f, vehicles * spacing * 1.02f);
        int segments = Math.Max(20, (int)Math.Ceiling(circumference / 150.0));
        float segmentLength = circumference / segments;
        float actualSpacing = segments * segmentLength / Math.Max(1, vehicles);
        ITrafficGraphSource graph = SyntheticGraphs.Ring(segments, segmentLength, 12f);
        return new BenchScenario {
            Name = "queue",
            Graph = graph,
            Capacity = vehicles + 64,
            Note = $"ring segments={segments} spacing={actualSpacing:F2}m (jam)",
            Populate = (world, count) => {
                for (int i = 0; i < count; i++) {
                    float along = i * actualSpacing;
                    int lane = (int)(along / segmentLength);
                    if (lane >= segments) {
                        lane = segments - 1;
                    }
                    float s = along - lane * segmentLength;
                    Spawn(world, lane, s, 0f, 4.5f, skipGapCheck: true);
                }
            },
        };
    }

    /// <summary>Four-way junction: approaches stay saturated, one permit holder at a time.</summary>
    private static BenchScenario JunctionThroughput(int vehicles) {
        // One shared junction with long approaches so any population fits on the approaches; the point
        // of the workload is arbitration + queue perception under saturation, not throughput fairness.
        int perApproach = Math.Max(8, vehicles / 4 + 8);
        float approachLength = Math.Max(120f, perApproach * 11f + 20f);
        float exitLength = Math.Max(200f, perApproach * 6f);
        ITrafficGraphSource graph = SyntheticGraphs.CrossJunction(approachLength, 14f, exitLength, 20f, 900);
        return new BenchScenario {
            Name = "junction",
            Graph = graph,
            Capacity = vehicles + 256,
            Note = $"4 approaches ({approachLength:F0}m) -> shared junction 900 -> exits, saturated with respawn",
            Populate = (world, count) => {
                int[] approaches = { 0, 3, 6, 9 };
                int perLane = Math.Max(1, count / approaches.Length);
                int placed = 0;
                for (int a = 0; a < approaches.Length && placed < count; a++) {
                    for (int k = 0; k < perLane && placed < count; k++) {
                        float s = 6f + k * 11f;
                        if (s > approachLength - 6f) {
                            break;
                        }
                        if (Spawn(world, approaches[a], s, 8f, 4.5f, skipGapCheck: true)) {
                            placed++;
                        }
                    }
                }
            },
            Maintain = (world, target, tick) => {
                // Keep the approaches saturated; a rejected spawn simply means the entrance is busy.
                if (world.ActiveVehicleCount >= target) {
                    return;
                }
                int[] approaches = { 0, 3, 6, 9 };
                int lane = approaches[tick & 3];
                Spawn(world, lane, 5f + (tick % 7), 8f, 4.5f, skipGapCheck: false);
            },
        };
    }

    /// <summary>Long 12 m bodies crossing segment seams every few seconds, all moving.</summary>
    private static BenchScenario CrossSegmentChain(int vehicles) {
        const float spacing = 16f;
        int segments = Math.Max(30, (int)Math.Ceiling(vehicles * spacing / 100.0));
        float segmentLength = 100f;
        float total = segments * segmentLength;
        float actual = total / Math.Max(1, vehicles);
        ITrafficGraphSource graph = SyntheticGraphs.Chain(segments, segmentLength, 25f);
        return new BenchScenario {
            Name = "chain",
            Graph = graph,
            Capacity = vehicles + 64,
            Note = $"chain segments={segments} total={total:F0}m spacing={actual:F2}m body=12m",
            Populate = (world, count) => {
                for (int i = 0; i < count; i++) {
                    float along = i * actual;
                    int lane = (int)(along / segmentLength);
                    if (lane >= segments) {
                        lane = segments - 1;
                    }
                    float s = along - lane * segmentLength;
                    Spawn(world, lane, s, 9f, 12f, skipGapCheck: true);
                }
            },
        };
    }

    /// <summary>Frequent spawn/despawn churn on top of a uniformly flowing chain (lifecycle cost).</summary>
    private static BenchScenario SpawnDespawnChurn(int vehicles) {
        const float segmentLength = 100f;
        int segments = Math.Max(60, (int)Math.Ceiling(vehicles * 14.0 / segmentLength));
        float total = segments * segmentLength;
        float spacing = total / Math.Max(1, vehicles);
        ITrafficGraphSource graph = SyntheticGraphs.Chain(segments, segmentLength, 25f);
        var ids = new List<TrafficId>();
        return new BenchScenario {
            Name = "churn",
            Graph = graph,
            Capacity = vehicles + 256,
            Note = $"chain segments={segments} + 2% retire / 2% respawn per tick",
            Populate = (world, count) => {
                // Pre-size the id snapshot list: growing it during the sampled ticks would show up as
                // harness garbage next to the core's allocation numbers.
                ids.Capacity = Math.Max(ids.Capacity, count + 256);
                ids.Clear();
                world.FillActiveIds(ids);
                for (int i = 0; i < count; i++) {
                    float along = i * spacing;
                    int lane = (int)(along / segmentLength);
                    if (lane >= segments) {
                        lane = segments - 1;
                    }
                    float s = along - lane * segmentLength;
                    Spawn(world, lane, s, 10f, 4.5f, skipGapCheck: true);
                }
            },
            Maintain = (world, target, tick) => {
                // Deterministic 2% retire + 2% respawn per tick, same sequence for every worker count.
                int retireBudget = Math.Max(1, target / 50);
                ids.Clear();
                world.FillActiveIds(ids);
                for (int i = 0; i < retireBudget && ids.Count > 0; i++) {
                    int pick = (int)((uint)(tick * 2654435761u + (uint)i * 40503u) % (uint)ids.Count);
                    world.RequestDespawn(ids[pick]);
                }
                int spawnBudget = Math.Max(1, target / 50);
                for (int i = 0; i < spawnBudget; i++) {
                    uint r = (uint)(tick * 747796405u + (uint)i * 2891336453u);
                    int lane = (int)(r % (uint)segments);
                    float s = 8f + (r >> 8) % 80u;
                    Spawn(world, lane, s, 10f, 4.5f, skipGapCheck: false);
                }
            },
        };
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>Spawns one body and returns false when the core rejects the placement.</summary>
    public static bool Spawn(TrafficWorld world, int lane, float s, float speed, float length, bool skipGapCheck) {
        var request = SpawnRequest.Create(lane, s, speed);
        request.Length = length;
        request.SkipGapCheck = skipGapCheck;
        return world.Spawn(request) >= 0;
    }
}
