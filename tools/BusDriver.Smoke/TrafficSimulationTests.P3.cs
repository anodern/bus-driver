using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.traffic.jobs;
using BusDriver.Core.traffic.simulation;

namespace BusDriver.Smoke;

/// <summary>
/// Headless P3 regression: parallel executor equivalence (workers 1/2/4 produce identical state and
/// identical event order), deterministic range partitioning, allocation behaviour and stage timing.
/// Run with <c>--traffic-sim-tests</c>.
/// </summary>
internal static partial class TrafficSimulationTests {
    private const float P3Dt = 1f / 30f;

    public static void RunParallelTests() {
        TestExecutorSelection();
        TestRangePartitioning();
        TestStageTiming();
        TestSequentialZeroAllocation();
        TestParallelAllocationReport();
        TestParallelEquivalenceRing();
        TestParallelEquivalenceJunction();
    }

    // ------------------------------------------------------------------ executor selection

    private static void TestExecutorSelection() {
        Console.WriteLine("[p3-executor-selection]");
        var sequentialSettings = NewSettings();
        sequentialSettings.Workers = 1;
        var sequential = new TrafficWorld(SyntheticGraphs.Straight(400f, 25f), sequentialSettings);
        Check("workers1-is-sequential", !sequential.ParallelExecution && sequential.WorkerCount == 1,
            $"parallel={sequential.ParallelExecution} workers={sequential.WorkerCount}");

        var parallelSettings = NewSettings();
        parallelSettings.Workers = 4;
        var parallel = new TrafficWorld(SyntheticGraphs.Straight(400f, 25f), parallelSettings);
        Check("workers4-is-parallel", parallel.ParallelExecution && parallel.WorkerCount == 4,
            $"parallel={parallel.ParallelExecution} workers={parallel.WorkerCount}");

        int auto = TrafficJobExecutors.AutoWorkerCount();
        int expected = Math.Min(4, Math.Max(1, Environment.ProcessorCount - 2));
        Check("auto-workers", auto == expected, $"auto={auto} expected={expected} cores={Environment.ProcessorCount}");

        var autoSettings = NewSettings();
        var autoWorld = new TrafficWorld(SyntheticGraphs.Straight(400f, 25f), autoSettings);
        Check("auto-settings-default", autoWorld.WorkerCount == expected,
            $"workers={autoWorld.WorkerCount} expected={expected}");
    }

    // ------------------------------------------------------------------ range partitioning

    private sealed class RangeProbe : ITrafficRangeBody {
        public int Calls;
        public int Covered;
        public int Overlaps;
        public readonly int[] Visits = new int[4096];

        public void Execute(int start, int end) {
            Interlocked.Increment(ref Calls);
            if (start < 0 || end < start || end > Visits.Length) {
                Interlocked.Increment(ref Overlaps);
                return;
            }
            for (int i = start; i < end; i++) {
                if (Visits[i] != 0) {
                    Interlocked.Increment(ref Overlaps);
                }
                Visits[i]++;
                Interlocked.Increment(ref Covered);
            }
        }
    }

    private static void TestRangePartitioning() {
        Console.WriteLine("[p3-range-partitioning]");
        var sequential = new RangeProbe();
        SequentialTrafficJobExecutor.Instance.Range(1000, sequential);
        Check("seq-single-call", sequential.Calls == 1 && sequential.Covered == 1000,
            $"calls={sequential.Calls} covered={sequential.Covered}");

        var parallel = new ParallelTrafficJobExecutor(4, 256);
        var probe = new RangeProbe();
        parallel.Range(2000, probe);
        Check("par-covers-every-slot-once", probe.Covered == 2000 && probe.Overlaps == 0,
            $"calls={probe.Calls} covered={probe.Covered} overlaps={probe.Overlaps} chunks={parallel.LastChunkCount}");
        Check("par-chunk-count-in-range", probe.Calls >= 4 && probe.Calls <= 64,
            $"calls={probe.Calls} chunks={parallel.LastChunkCount}");

        var smallProbe = new RangeProbe();
        parallel.Range(100, smallProbe);
        Check("par-below-threshold-inline", smallProbe.Calls == 1 && smallProbe.Covered == 100,
            $"calls={smallProbe.Calls} covered={smallProbe.Covered} threshold=256");

        var exactProbe = new RangeProbe();
        parallel.Range(256, exactProbe);
        Check("par-threshold-boundary", exactProbe.Covered == 256 && exactProbe.Overlaps == 0,
            $"calls={exactProbe.Calls} covered={exactProbe.Covered}");

        var single = new ParallelTrafficJobExecutor(1, 256);
        var singleProbe = new RangeProbe();
        single.Range(2000, singleProbe);
        Check("par-one-worker-inline", singleProbe.Calls == 1 && singleProbe.Covered == 2000,
            $"calls={singleProbe.Calls} covered={singleProbe.Covered}");
    }

    // ------------------------------------------------------------------ stage timing

    private static void TestStageTiming() {
        Console.WriteLine("[p3-stage-timing]");
        var settings = NewSettings();
        settings.MaxVehicles = 600;
        settings.Workers = 4;
        settings.EnableStageTiming = true;
        var world = new TrafficWorld(SyntheticGraphs.Ring(60, 150f, 25f), settings);
        SpawnEvenly(world, 400, 9000f);

        var input = TrafficTickInput.Create();
        double sumTotal = 0, sumDecisions = 0, sumCommit = 0, sumOccupancy = 0;
        int ticks = 200;
        for (int tick = 1; tick <= ticks; tick++) {
            TrafficTickOutput output = Step(world, tick, ref input);
            TrafficStageTimes times = output.Times;
            sumTotal += times.Total;
            sumDecisions += times.Decisions;
            sumCommit += times.Commit;
            sumOccupancy += times.Occupancy;
        }
        double avgTotal = sumTotal / ticks;
        double avgDecisions = sumDecisions / ticks;
        double avgCommit = sumCommit / ticks;
        double avgOccupancy = sumOccupancy / ticks;
        Check("timing-total-nonzero", avgTotal > 0.0, $"avg total={avgTotal:F3}ms");
        Check("timing-decisions-nonzero", avgDecisions > 0.0, $"avg decisions={avgDecisions:F3}ms");
        Check("timing-commit-nonzero", avgCommit > 0.0, $"avg commit={avgCommit:F3}ms");
        Check("timing-occupancy-nonzero", avgOccupancy > 0.0, $"avg occupancy={avgOccupancy:F3}ms");
        Check("timing-parts-fit-total", avgDecisions + avgCommit + avgOccupancy <= avgTotal * 1.5 + 0.05,
            $"parts={avgDecisions + avgCommit + avgOccupancy:F3}ms total={avgTotal:F3}ms");
        Check("timing-total-plausible", avgTotal < 50.0, $"avg total={avgTotal:F3}ms (400 vehicles)");

        Check("timing-disabled-produces-zero", ZeroTimingWhenDisabled(), "EnableStageTiming=false -> Total==0");
    }

    private static bool ZeroTimingWhenDisabled() {
        var settings = NewSettings();
        settings.Workers = 1;
        var world = new TrafficWorld(SyntheticGraphs.Straight(400f, 25f), settings);
        SpawnAt(world, 0, 100f, 10f);
        var input = TrafficTickInput.Create();
        TrafficTickOutput output = Step(world, 1, ref input);
        return output.Times.Total == 0f && world.LastStageTimes.Decisions == 0f;
    }

    // ------------------------------------------------------------------ allocation

    private static void TestSequentialZeroAllocation() {
        Console.WriteLine("[p3-allocation-sequential]");
        var settings = NewSettings();
        settings.MaxVehicles = 600;
        settings.Workers = 1;
        var world = new TrafficWorld(SyntheticGraphs.Ring(60, 150f, 25f), settings);
        SpawnEvenly(world, 400, 9000f);

        var input = TrafficTickInput.Create();
        for (int tick = 1; tick <= 60; tick++) {
            Step(world, tick, ref input);
        }

        int measuredTicks = 200;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < measuredTicks; i++) {
            Step(world, 0, ref input);
        }
        long after = GC.GetAllocatedBytesForCurrentThread();
        long perTick = (after - before) / measuredTicks;
        Check("seq-zero-alloc-steady-state", perTick == 0,
            $"allocated={(after - before)}B over {measuredTicks} ticks = {perTick}B/tick (400 vehicles, stage timing off)");
    }

    private static void TestParallelAllocationReport() {
        Console.WriteLine("[p3-allocation-parallel]");
        var settings = NewSettings();
        settings.MaxVehicles = 2100;
        settings.Workers = 4;
        var world = new TrafficWorld(SyntheticGraphs.Ring(140, 150f, 25f), settings);
        SpawnEvenly(world, 2000, 21000f);

        var input = TrafficTickInput.Create();
        for (int tick = 1; tick <= 120; tick++) {
            Step(world, tick, ref input);
        }

        int measuredTicks = 200;
        long before = GC.GetAllocatedBytesForCurrentThread();
        long totalBefore = GC.GetTotalAllocatedBytes(precise: true);
        for (int i = 0; i < measuredTicks; i++) {
            Step(world, 0, ref input);
        }
        long after = GC.GetAllocatedBytesForCurrentThread();
        long totalAfter = GC.GetTotalAllocatedBytes(precise: true);
        long currentThreadPerTick = (after - before) / measuredTicks;
        long processPerTick = (totalAfter - totalBefore) / measuredTicks;
        // The BCL Parallel.For machinery allocates a small amount per dispatch on worker threads; the
        // simulation's own scratch is preallocated, so this budget only covers the scheduler.
        Check("par-scheduler-alloc-bounded", processPerTick < 16_384,
            $"alloc current-thread={currentThreadPerTick}B/tick process={processPerTick}B/tick (2000 vehicles, workers=4)");
    }

    // ------------------------------------------------------------------ equivalence

    private static TrafficWorld NewEquivalentWorld(ITrafficGraphSource graph, int maxVehicles, int workers) {
        var settings = NewSettings();
        settings.MaxVehicles = maxVehicles;
        settings.Workers = workers;
        return new TrafficWorld(graph, settings);
    }

    private static void SpawnEvenly(TrafficWorld world, int count, float circumference) {
        float spacing = circumference / Math.Max(1, count);
        int laneCount = world.Lanes.LaneCount;
        for (int i = 0; i < count; i++) {
            float along = i * spacing;
            int lane = (int)(along / world.Lanes.LaneLength[0]);
            if (lane >= laneCount) {
                lane = laneCount - 1;
            }
            float s = along - lane * world.Lanes.LaneLength[lane];
            SpawnAt(world, lane, s, 10f);
        }
    }

    /// <summary>
    /// Runs the same ring scenario sequentially and with 2/4 workers, comparing the state hash and the
    /// full event stream (kind, id, lane) at every checkpoint. Proves the parallel stages are a pure
    /// re-timing of the sequential algorithm.
    /// </summary>
    private static void TestParallelEquivalenceRing() {
        Console.WriteLine("[p3-equivalence-ring]");
        ITrafficGraphSource graph = SyntheticGraphs.Ring(60, 150f, 25f);
        const int vehicleCount = 500;
        var worlds = new TrafficWorld[3];
        var inputs = new TrafficTickInput[3];
        int[] workerCounts = { 1, 2, 4 };
        for (int i = 0; i < worlds.Length; i++) {
            worlds[i] = NewEquivalentWorld(graph, 600, workerCounts[i]);
            SpawnEvenly(worlds[i], vehicleCount, 9000f);
            inputs[i] = TrafficTickInput.Create();
        }

        int ticks = 600;
        int divergences = 0;
        int eventMismatches = 0;
        int checkpoints = 0;
        for (int tick = 1; tick <= ticks; tick++) {
            for (int i = 0; i < worlds.Length; i++) {
                Step(worlds[i], tick, ref inputs[i]);
            }
            bool compare = tick % 50 == 0 || tick == ticks;
            if (!compare) {
                continue;
            }
            checkpoints++;
            ulong referenceHash = worlds[0].ComputeStateHash();
            int referenceEvents = worlds[0].Events.Length;
            for (int i = 1; i < worlds.Length; i++) {
                if (worlds[i].ComputeStateHash() != referenceHash) {
                    divergences++;
                }
                if (worlds[i].Events.Length != referenceEvents) {
                    eventMismatches++;
                    continue;
                }
                for (int e = 0; e < referenceEvents; e++) {
                    TrafficEvent a = worlds[0].Events[e];
                    TrafficEvent b = worlds[i].Events[e];
                    if (a.Kind != b.Kind || a.Id.Id != b.Id.Id || a.Id.Generation != b.Id.Generation || a.LaneId != b.LaneId) {
                        eventMismatches++;
                        break;
                    }
                }
            }
        }

        Check("workers-1-2-4-hashes-identical", divergences == 0,
            $"checkpoints={checkpoints} divergences={divergences} ticks={ticks} vehicles={vehicleCount}");
        Check("workers-1-2-4-events-identical", eventMismatches == 0,
            $"eventOrderMismatches={eventMismatches} checkpoints={checkpoints}");
        Check("ring-still-overlap-free", worlds[2].AuditOverlaps(out float minGap) == 0,
            $"workers=4 audit violations=0 minGap={minGap:F3}m");
        Check("ring-population-stable", worlds[2].VehicleCount == vehicleCount,
            $"entities={worlds[2].VehicleCount} expected={vehicleCount}");
        Console.WriteLine($"  hash(workers=1)={worlds[0].ComputeStateHash():X16} hash(workers=4)={worlds[2].ComputeStateHash():X16}");
    }

    /// <summary>Junction arbitration (stage D) is the one shared-writer stage; verify identical grants.</summary>
    private static void TestParallelEquivalenceJunction() {
        Console.WriteLine("[p3-equivalence-junction]");
        ITrafficGraphSource graph = SyntheticGraphs.CrossJunction(120f, 14f, 200f, 20f, 900);
        int[] workerCounts = { 1, 4 };
        var worlds = new TrafficWorld[2];
        var inputs = new TrafficTickInput[2];
        for (int i = 0; i < worlds.Length; i++) {
            worlds[i] = NewEquivalentWorld(graph, 600, workerCounts[i]);
            int[] approaches = { 0, 3, 6, 9 };
            for (int a = 0; a < approaches.Length; a++) {
                for (int k = 0; k < 20; k++) {
                    float s = 8f + k * 5.2f;
                    SpawnAt(worlds[i], approaches[a], s, 6f);
                }
            }
            inputs[i] = TrafficTickInput.Create();
        }

        int divergences = 0;
        int eventMismatches = 0;
        int grantTotal = 0;
        int maxConcurrent = 0;
        int concurrentGrants = 0;
        int[] concurrencyPerWorker = new int[worlds.Length];
        for (int i = 0; i < worlds.Length; i++) {
            concurrencyPerWorker[i] = 0;
        }
        for (int tick = 1; tick <= 900; tick++) {
            for (int i = 0; i < worlds.Length; i++) {
                TrafficTickOutput output = Step(worlds[i], tick, ref inputs[i]);
                if (output.Stats.JunctionMaxConcurrentHolders > concurrencyPerWorker[i]) {
                    concurrencyPerWorker[i] = output.Stats.JunctionMaxConcurrentHolders;
                }
            }
            grantTotal = worlds[0].LastStats.JunctionGrants;
            if (worlds[0].LastStats.JunctionMaxConcurrentHolders > maxConcurrent) {
                maxConcurrent = worlds[0].LastStats.JunctionMaxConcurrentHolders;
            }
            concurrentGrants += worlds[0].LastStats.JunctionConcurrentGrants;
            bool compare = tick % 25 == 0 || tick == 900;
            if (!compare) {
                continue;
            }
            ulong referenceHash = worlds[0].ComputeStateHash();
            int referenceEvents = worlds[0].Events.Length;
            if (worlds[1].ComputeStateHash() != referenceHash) {
                divergences++;
            }
            if (worlds[1].Events.Length != referenceEvents) {
                eventMismatches++;
            } else {
                for (int e = 0; e < referenceEvents; e++) {
                    TrafficEvent a = worlds[0].Events[e];
                    TrafficEvent b = worlds[1].Events[e];
                    if (a.Kind != b.Kind || a.Id.Id != b.Id.Id || a.LaneId != b.LaneId) {
                        eventMismatches++;
                        break;
                    }
                }
            }
        }

        Check("junction-workers-1-4-hashes-identical", divergences == 0,
            $"divergences={divergences} ticks=900 vehicles=80");
        Check("junction-workers-1-4-events-identical", eventMismatches == 0,
            $"eventOrderMismatches={eventMismatches}");
        Check("junction-concurrency-active", maxConcurrent >= 2,
            $"maxConcurrentHolders={maxConcurrent} concurrentGrants={concurrentGrants} held={worlds[1].LastStats.JunctionsHeld} lastGrants={grantTotal}");
        Check("junction-concurrency-worker-stable", concurrencyPerWorker[0] == concurrencyPerWorker[1],
            $"maxConcurrent per workers=[{concurrencyPerWorker[0]},{concurrencyPerWorker[1]}]");
        Check("junction-HoldersWithinCap", worlds[1].LastStats.JunctionHolders <= worlds[1].LastStats.JunctionMaxConcurrentHolders + worlds[1].Lanes.JunctionCount,
            $"holders={worlds[1].LastStats.JunctionHolders} junctions={worlds[1].Lanes.JunctionCount}");
        Check("junction-overlap-free", worlds[1].AuditOverlaps(out float minGap) == 0,
            $"violations=0 minGap={minGap:F3}m maxLane={worlds[0].Lanes.LaneCount}");
    }
}
