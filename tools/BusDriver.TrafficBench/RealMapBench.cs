using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.traffic.graph;
using BusDriver.Core.traffic.simulation;

namespace BusDriver.TrafficBench;

/// <summary>
/// P4 gate: run the engine-free traffic core on the **real baked lane graph** of <c>/map/bus1.mbd</c>.
///
/// The bench mounts the game data through the normal VFS path, bakes the graph with the frozen P1
/// entry point (<see cref="TrafficGraphBuilder.Build(MbdFile)"/>), materialises the simulation SoA
/// through <see cref="TrafficLaneGraphSource"/> + <see cref="TrafficWorld(TrafficLaneGraph,TrafficSimSettings,ITrafficJobExecutor)"/>,
/// seeds a deterministic population over the largest enabled connected component, and runs a long
/// (default 20 simulated minutes) fixed-dt soak at workers=1/2/4 with an optional deterministic
/// respawn stream that stands in for the P4 TrafficDirector.
///
/// Gates printed at the end:
///   1. graph build + SoA materialisation &lt; 3 000 ms
///   2. 500 vehicles, 4 workers, core tick p95 &lt;= 2.0 ms
///   3. body overlap violations = 0 on every run
///   4. workers=1/2/4 state hash identical (same seed, same initial batch)
/// </summary>
internal static class RealMapBench {
    private const float Dt = 1f / 30f;
    private const int DefaultTicks = 36000; // 20 simulated minutes at 30 Hz

    public static int Run(string[] args) {
        RealMapBenchOptions options;
        try {
            options = RealMapBenchOptions.Parse(args);
        } catch (ArgumentException ex) {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 2;
        }
        if (options.Help) {
            Console.WriteLine(RealMapBenchOptions.Usage);
            return 0;
        }

        Console.WriteLine("BusDriver.TrafficBench — REAL baked map bench (P4 gate)");
        Console.WriteLine($"machine: {Environment.ProcessorCount} logical cores, {Environment.OSVersion}, sim={IntPtr.Size * 8}-bit, release build");
        Console.WriteLine($"vehicles=[{string.Join(",", options.Vehicles)}] workers=[{string.Join(",", options.Workers)}] ticks={options.Ticks} warmup={options.Warmup} seed=0x{options.Seed:X8} " +
                          $"respawn={options.Respawn} churnPerSecond={options.ChurnPerSecond} cleanedGraph={options.CleanedGraph} stageTiming={options.StageTiming} dt={Dt:F5}s");
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"junctionArbiter: wholeMutex={options.WholeJunctionMutex} conflictClearance={options.ConflictClearance:F2}m " +
            $"laneWidthThresholds={options.ConflictLaneWidths}"));
        Console.WriteLine();

        // ---------------------------------------------------------------- load + bake (frozen P1 entry points only)
        var loadWatch = Stopwatch.StartNew();
        GamePaths.MountGameData();
        if (!GamePaths.ValidateBase(out string reason)) {
            Console.Error.WriteLine("base missing: " + reason);
            return 1;
        }
        var mbd = new MbdFile("/map/bus1.mbd");
        RoadDefLoader.EnsureLoaded();
        Cache.PreLoadPrefabDef();
        loadWatch.Stop();

        var buildWatch = Stopwatch.StartNew();
        TrafficGraphBuildResult built = TrafficGraphBuilder.Build(mbd);
        buildWatch.Stop();
        TrafficLaneGraph graph = built.Graph;
        double graphBuildMs = buildWatch.Elapsed.TotalMilliseconds;

        Console.WriteLine($"map=/map/bus1.mbd loadMs={loadWatch.ElapsedMilliseconds} graphBuildMs={graphBuildMs:F1} " +
                          $"version={graph.Version} lanes={graph.LaneCount} samples={graph.Samples.Length} " +
                          $"road={built.Report.RoadLanes} connector={built.Report.ConnectorLanes} forbidden={built.Report.ForbiddenRoadLanes + built.Report.ForbiddenConnectorLanes}");

        // Optional "as-if the graph were clean" view: drops lanes whose samples run against their own forward
        // and prunes non-contiguous links, so the simulation gate can be evaluated on legal input while the raw
        // graph gate keeps reporting the baked-data defect.
        CleanedGraphSource? cleaned = options.CleanedGraph ? new CleanedGraphSource(graph) : null;
        if (cleaned is not null) {
            Console.WriteLine($"cleaned graph: keptLanes={cleaned.KeptLanes} droppedLanes={cleaned.DroppedLanes} " +
                              $"(forbidden or reversed-forward) prunedLinks={cleaned.PrunedLinks} " +
                              $"maxLinkGap={CleanedGraphSource.MaxLinkGap:F1}m");
            foreach ((int from, int to, float gap, char pruneReason) in cleaned.PrunedSamples) {
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"  pruned link: from={from} -> to={to} reason={pruneReason} endToStartGap={gap:F2}m"));
            }
        }

        RealMapPlan plan = RealMapPlan.Build(graph, cleaned, options.AvoidJunctionSpawns);
        Console.WriteLine($"plan: enabledLanes={plan.EnabledLanes} spawnableLanes(component)={plan.SpawnableLanes} " +
                          $"components={plan.ComponentCount} largestComponentEnabled={plan.LargestComponentEnabledLanes} totalSlots={plan.TotalSlots} " +
                          $"skippedJunctionLanes={plan.SpawnLanesSkippedJunction}");
        Console.WriteLine($"plan routing: connectorWithJunctionId={plan.ConnectorWithJunctionId} distinctJunctions={plan.DistinctJunctions} " +
                          $"lanesWithConnectorSuccessor={plan.LanesWithConnectorSuccessor} " +
                          $"lanesWhoseDefaultSuccessorIsConnector={plan.LanesWhoseDefaultSuccessorIsConnector}");
        Console.WriteLine($"plan junction coverage: connectorLanes={plan.ConnectorLanes} " +
                          $"junctionInteriorConnectorsWithoutId={plan.JunctionInteriorConnectorsWithoutId} " +
                          $"junctionsWithUnmarkedInteriorSegments={plan.JunctionsWithUnmarkedInteriorSegments}");
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"plan chain contiguity: links={plan.ChainLinks} mismatched(>1m)={plan.ChainLinkMismatches} " +
            $"maxEndToStartGap={plan.ChainLinkMaxGap:F2}m"));
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"plan sample orientation: reversedForwardLanes={plan.ReversedForwardLanes} " +
            $"reversedForwardSpawnable={plan.ReversedForwardSpawnable}"));
        for (int i = 0; i < plan.WorstChainLinks.Length; i++) {
            var link = plan.WorstChainLinks[i];
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  worst link #{i}: from={link.From}(len={link.FromLen}) -> to={link.To}(kind={(LaneKind)link.ToKind}) gap={link.Gap:F2}m"));
        }
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"plan spawn: allComponents={plan.SpawnableLanesAllComponents} componentsWithSpawnable={plan.ComponentsWithSpawnableLanes} " +
            $"outsideLargest={plan.SpawnableLanesOutsideLargest} usedLanes={plan.SpawnableLanes} " +
            $"spatialCells(200m)={plan.SpawnSpatialCells} lanesPerCellMax={plan.SpawnLanesPerCellMax} " +
            $"extentX={plan.SpawnExtentX:F0}m extentZ={plan.SpawnExtentZ:F0}m " +
            $"duplicateLanes={plan.DuplicateGeometryLanes} duplicateGroups={plan.DuplicateGeometryGroups} " +
            $"skippedDupSpawnLanes={plan.SpawnLanesSkippedDuplicate}"));
        foreach (int populated in options.Vehicles) {
            if (populated > plan.TotalSlots) {
                Console.WriteLine($"  ! requested N={populated} exceeds planned slots={plan.TotalSlots}; population will be clamped");
            }
        }
        Console.WriteLine();

        if (options.Inspect.Length > 0) {
            PrintLaneInspection(graph, options.Inspect);
            return 0;
        }

        // ---------------------------------------------------------------- configurations
        var rows = new List<RealMapRow>();
        double maxSoaMs = 0;
        bool failed = false;

        foreach (int vehicles in options.Vehicles) {
            RealMapBatch batch = RealMapPlan.CreateBatch(plan, graph, vehicles, options.Seed);
            Console.WriteLine($"[real-map] N={vehicles} planned={batch.Count} lanes={batch.LaneCount} " +
                              $"skippedOverlappingGeometry={batch.SkippedBySpacing}");
            ulong referenceHash = 0;
            int referenceWorkers = options.Workers[0];
            foreach (int workers in options.Workers) {
                RealMapRow row = RunOnce(graph, plan, batch, options, workers,
                    cleaned is null ? () => new TrafficLaneGraphSource(graph) : () => new CleanedGraphSource(graph),
                    out double soaMs);
                maxSoaMs = Math.Max(maxSoaMs, soaMs);
                row.EquivalentToReference = workers == referenceWorkers || row.Hash == referenceHash;
                if (workers == referenceWorkers) {
                    referenceHash = row.Hash;
                } else if (!row.EquivalentToReference) {
                    failed = true;
                }
                if (row.AuditViolations != 0) {
                    failed = true;
                }
                rows.Add(row);
                Console.WriteLine(FormatRow(row));
            }
            Console.WriteLine();
        }

        PrintTelemetry(rows);
        bool buildGate = graphBuildMs + maxSoaMs < 3000.0;
        bool perfGate = CheckPerformanceGate(rows, out RealMapRow? gateRow);
        bool overlapGate = rows.TrueForAll(r => r.AuditViolations == 0);
        bool hashGate = rows.TrueForAll(r => r.EquivalentToReference);
        PrintGates(graphBuildMs, maxSoaMs, buildGate, perfGate, gateRow, overlapGate, hashGate, failed);

        if (!string.IsNullOrEmpty(options.Out)) {
            string basePath = options.Out!;
            WriteCsv(basePath, rows);
            WriteJson(basePath, rows, options, plan, graphBuildMs, maxSoaMs,
                new[] { buildGate, perfGate, overlapGate, hashGate });
            Console.WriteLine($"wrote {basePath}.csv and {basePath}.json");
        }

        bool pass = buildGate && perfGate && overlapGate && hashGate && !failed;
        Console.WriteLine(pass ? "TrafficBench real-map PASS" : "TrafficBench real-map FAIL");
        return pass ? 0 : 1;
    }

    /// <summary>
    /// Dumps one lane's geometry, link endpoints and predecessor/successor gaps. Graph diagnosis only: it
    /// explains why a pair of lanes overlaps in world space even though the simulation treats them as a chain.
    /// </summary>
    private static void PrintLaneInspection(TrafficLaneGraph graph, int[] laneIds) {
        ReadOnlySpan<Lane> lanes = graph.Lanes;
        foreach (int laneId in laneIds) {
            if (!graph.TryGetLane(laneId, out Lane lane)) {
                Console.WriteLine($"lane {laneId}: not present");
                continue;
            }
            bool hasStart = graph.TryGetFrame(laneId, 0f, out LaneFrame start);
            bool hasEnd = graph.TryGetFrame(laneId, MathF.Max(0f, lane.Length - 0.01f), out LaneFrame end);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"lane {laneId}: kind={lane.Kind} len={lane.Length:F2} width={lane.Width:F2} limit={lane.SpeedLimit:F2} " +
                $"junction={lane.JunctionId} pddNode={lane.SourcePddNode} origin={lane.SourceOrigin} forbidden={lane.AiForbidden} " +
                $"look={lane.LookId} lateral={lane.LateralSide} succ={lane.SuccessorCount} pred={lane.PredecessorCount}"));
            if (hasStart && hasEnd) {
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"  start=({start.Position.x:F2},{start.Position.y:F2},{start.Position.z:F2}) " +
                    $"end=({end.Position.x:F2},{end.Position.y:F2},{end.Position.z:F2}) " +
                    $"fwd=({start.Forward.x:F3},{start.Forward.y:F3},{start.Forward.z:F3})"));
            }
            if (graph.TryGetSamples(laneId, out ReadOnlySpan<LaneSample> laneSamples)) {
                if (laneSamples.Length >= 2) {
                    LaneSample s0 = laneSamples[0];
                    LaneSample s1 = laneSamples[1];
                    Vec3 step = TrafficVec.Sub(s1.Position, s0.Position);
                    float dot = TrafficVec.Dot(step, s0.Forward);
                    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"  sample[0]: pos=({s0.Position.x:F2},{s0.Position.z:F2}) fwd=({s0.Forward.x:F3},{s0.Forward.z:F3}) s={s0.S:F2}; " +
                        $"sample[1]: pos=({s1.Position.x:F2},{s1.Position.z:F2}) fwd=({s1.Forward.x:F3},{s1.Forward.z:F3}) s={s1.S:F2}; " +
                        $"step·fwd0={dot:F3}"));
                }
                for (int k = 0; k <= 4; k++) {
                    float t = 0.25f * k;
                    if (!graph.TryGetFrame(laneId, lane.Length * t, out LaneFrame f)) {
                        continue;
                    }
                    string stepText = "n/a";
                    if (k > 0 && graph.TryGetFrame(laneId, lane.Length * (t - 0.05f), out LaneFrame prev)) {
                        Vec3 step = TrafficVec.Sub(f.Position, prev.Position);
                        stepText = (TrafficVec.Dot(step, f.Forward) >= 0f ? "aligned" : "OPPOSED");
                    }
                    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"  frame@{t:F2}: pos=({f.Position.x:F2},{f.Position.z:F2}) fwd=({f.Forward.x:F3},{f.Forward.z:F3}) stepVsFwd={stepText}"));
                }
            }
            if (graph.TryGetSuccessors(laneId, out ReadOnlySpan<int> successors)) {                for (int i = 0; i < successors.Length; i++) {
                    int next = successors[i];
                    if (!graph.TryGetLane(next, out Lane nextLane)) {
                        continue;
                    }
                    string gapText = "n/a";
                    if (hasEnd && graph.TryGetFrame(next, 0.01f, out LaneFrame nextStart)) {
                        gapText = TrafficVec.Length(TrafficVec.Sub(nextStart.Position, end.Position)).ToString("F2", CultureInfo.InvariantCulture);
                    }
                    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"  -> succ {next}: kind={nextLane.Kind} len={nextLane.Length:F2} junction={nextLane.JunctionId} " +
                        $"endToStartGap={gapText}m"));
                }
            }
            if (graph.TryGetPredecessors(laneId, out ReadOnlySpan<int> predecessors)) {
                for (int i = 0; i < predecessors.Length; i++) {
                    int prev = predecessors[i];
                    if (!graph.TryGetLane(prev, out Lane prevLane)) {
                        continue;
                    }
                    string gapText = "n/a";
                    if (hasStart && graph.TryGetFrame(prev, MathF.Max(0f, prevLane.Length - 0.01f), out LaneFrame prevEnd)) {
                        gapText = TrafficVec.Length(TrafficVec.Sub(start.Position, prevEnd.Position)).ToString("F2", CultureInfo.InvariantCulture);
                    }
                    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"  <- pred {prev}: kind={prevLane.Kind} len={prevLane.Length:F2} junction={prevLane.JunctionId} " +
                        $"endToStartGap={gapText}m"));
                }
            }
        }
    }

    // ------------------------------------------------------------------ one long run

    private static RealMapRow RunOnce(TrafficLaneGraph graph, RealMapPlan plan, RealMapBatch batch,
        RealMapBenchOptions options, int workers, Func<ITrafficGraphSource> createSource, out double soaMs) {
        var settings = new TrafficSimSettings {
            Seed = options.Seed,
            MaxVehicles = Math.Max(batch.Count + 256, 512),
            Workers = workers,
            MinVehiclesForParallel = 256,
            EnableStageTiming = options.StageTiming,
            ViewDistance = 0f, // benchmark has no player: never reject a spawn as "inside player view"
            AutoRecycleSink = true,
            WholeJunctionMutex = options.WholeJunctionMutex,
            JunctionConflictUsesLaneWidths = options.ConflictLaneWidths,
            JunctionConflictClearance = options.ConflictClearance,
        };

        // SoA materialisation: adapter snapshot + LaneTable columns + scratch buffers (the "graph -> sim"
        // cost the P4 bridge pays once per graph version).
        var soaWatch = Stopwatch.StartNew();
        ITrafficGraphSource source = createSource();
        var world = new TrafficWorld(source, settings);
        soaWatch.Stop();
        soaMs = soaWatch.Elapsed.TotalMilliseconds;

        // Optional signal cycle (diagnostic): BUSDRIVER_BENCH_SIGNALS=1 drives the prefab signal plans so the
        // green/red behaviour of the junction arbiter can be measured on the real map.
        TrafficSignalController? signals = null;
        if (Environment.GetEnvironmentVariable("BUSDRIVER_BENCH_SIGNALS") == "1" && graph.SignalPlans.Length > 0) {
            signals = new TrafficSignalController(graph.SignalPlans, 20f, 2f, 1f);
            Console.WriteLine($"signals: plans={signals.PlanCount} junctions={signals.SignalCount} cycle=20/2/1s");
        }

        if (workers == options.Workers[0]) {
            JunctionConflicts conflicts = world.Arbiter.Conflicts;
            int pairs = conflicts.ConflictingPairs + conflicts.NonConflictingPairs;
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"junction-conflicts: junctions={conflicts.JunctionCount} movements={conflicts.MovementCount} " +
                $"lanesPerJunctionMax={conflicts.MaxLanesPerJunction} pairs={pairs} conflicting={conflicts.ConflictingPairs} " +
                $"nonConflicting={conflicts.NonConflictingPairs} " +
                $"ratio={(pairs > 0 ? (double)conflicts.ConflictingPairs / pairs : 0):P1} " +
                $"serialisedJunctions={conflicts.FullySerialisedJunctions} concurrentJunctions={conflicts.ConcurrentJunctions} " +
                $"singleMovementJunctions={conflicts.SingleMovementJunctions} maxDegree={conflicts.MaxConflictDegree} " +
                $"clearance={conflicts.Clearance:F2}m usesLaneWidths={conflicts.UsesLaneWidths} " +
                $"buildMs={conflicts.BuildMs:F1}"));
            Console.WriteLine($"junction-conflicts degreeHistogram=[{string.Join(",", conflicts.DegreeHistogram)}] (index=conflict degree incl. self)");
        }
        var spawnWatch = Stopwatch.StartNew();
        int spawned = 0;
        var spawnRejects = new int[5];
        foreach (SpawnRequest request in batch.Requests) {
            int id = world.Spawn(request);
            if (id >= 0) {
                spawned++;
            } else if (id >= -4) {
                spawnRejects[-id]++;
            }
        }
        spawnWatch.Stop();

        var input = TrafficTickInput.Create();
        input.PlayerPosition = new Vec3(0f, 0f, -1_000_000f);
        input.ViewDistance = 0f;
        int tick = 0;

        for (int i = 0; i < options.Warmup; i++) {
            tick++;
            input.TickId = tick;
            input.GraphVersion = world.GraphVersion;
            if (signals is not null) {
                signals.Update(tick * Dt);
                input.Signals = signals.SignalsArray;
                input.SignalCount = signals.SignalCount;
            }
            world.Tick(input, Dt);
        }

        int sampleTicks = Math.Max(1, options.Ticks);
        var wall = new double[sampleTicks];
        var stageTotal = new double[sampleTicks];
        var stageStructure = new double[sampleTicks];
        var stageOccupancy = new double[sampleTicks];
        var stageIntents = new double[sampleTicks];
        var stageArbitration = new double[sampleTicks];
        var stageDecisions = new double[sampleTicks];
        var stageCommit = new double[sampleTicks];
        var stageRecycle = new double[sampleTicks];
        var stagePublish = new double[sampleTicks];

        var curve = new List<TelemetryPoint>(sampleTicks / Math.Max(1, options.ReportEvery) + 2);
        var speedBuffer = new List<float>(2048);
        int retired = 0;
        int respawned = 0;
        int respawnRejects = 0;
        int junctionGrants = 0;
        int junctionDenials = 0;
        int junctionHeldMax = 0;
        int junctionHoldersMax = 0;
        int junctionConcurrentGrants = 0;
        int junctionConflictDenials = 0;
        int junctionExitDenials = 0;
        int junctionBusyDenials = 0;
        int junctionUnknownDenials = 0;
        int greenConflictDenials = 0;
        int greenExitDenials = 0;
        int greenBusyDenials = 0;
        int greenUnknownDenials = 0;
        int greenStopLineWaitTicks = 0;
        int sameMovementConflictDenials = 0;
        int crossMovementConflictDenials = 0;
        StoppedComposition stoppedComposition = default;
        int emergencyTicks = 0;
        int obstacleBlockTicks = 0;
        int staleTicks = 0;
        int stalledTicks = 0;
        int maxStalledTicks = 0;
        ulong respawnState = TrafficRng.Seed(options.Seed, 0x5A17, 7);
        int target = spawned;
        int churnRequested = 0;
        double churnAccumulator = 0.0;
        ulong churnState = TrafficRng.Seed(options.Seed, 0x0C4B, 11);
        var activeIds = new List<TrafficId>(target + 64);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
        long threadAllocBefore = GC.GetAllocatedBytesForCurrentThread();

        for (int i = 0; i < sampleTicks; i++) {
            tick++;
            input.TickId = tick;
            input.GraphVersion = world.GraphVersion;
            if (signals is not null) {
                signals.Update(tick * Dt);
                input.Signals = signals.SignalsArray;
                input.SignalCount = signals.SignalCount;
            }
            long start = Stopwatch.GetTimestamp();
            TrafficTickOutput output = world.Tick(input, Dt);
            long end = Stopwatch.GetTimestamp();
            wall[i] = ToMs(end - start);

            TrafficStageTimes times = world.LastStageTimes;
            stageTotal[i] = times.Total;
            stageStructure[i] = times.Structure;
            stageOccupancy[i] = times.Occupancy;
            stageIntents[i] = times.Intents;
            stageArbitration[i] = times.Arbitration;
            stageDecisions[i] = times.Decisions;
            stageCommit[i] = times.Commit;
            stageRecycle[i] = times.Recycle;
            stagePublish[i] = times.Publish;

            retired += output.Stats.Retired;
            junctionGrants += output.Stats.JunctionGrants;
            junctionDenials += output.Stats.JunctionDenials;
            if (output.Stats.JunctionsHeld > junctionHeldMax) {
                junctionHeldMax = output.Stats.JunctionsHeld;
            }
            if (output.Stats.JunctionHolders > junctionHoldersMax) {
                junctionHoldersMax = output.Stats.JunctionHolders;
            }
            junctionConcurrentGrants += output.Stats.JunctionConcurrentGrants;
            junctionConflictDenials += output.Stats.JunctionConflictDenials;
            junctionExitDenials += output.Stats.JunctionExitDenials;
            junctionBusyDenials += output.Stats.JunctionBusyDenials;
            junctionUnknownDenials += output.Stats.JunctionUnknownOccupantDenials;
            greenConflictDenials += output.Stats.JunctionGreenConflictDenials;
            greenExitDenials += output.Stats.JunctionGreenExitDenials;
            greenBusyDenials += output.Stats.JunctionGreenBusyDenials;
            greenUnknownDenials += output.Stats.JunctionGreenUnknownOccupantDenials;
            greenStopLineWaitTicks += output.Stats.GreenStopLineWaitTicks;
            sameMovementConflictDenials += output.Stats.JunctionSameMovementConflictDenials;
            crossMovementConflictDenials += output.Stats.JunctionCrossMovementConflictDenials;
            if (output.Stats.EmergencyBrakes > 0) {
                emergencyTicks++;
            }
            if (output.Stats.ObstacleBlocks > 0) {
                obstacleBlockTicks++;
            }
            if (output.StaleEpoch) {
                staleTicks++;
            }

            // Gridlock probe: a tick whose fleet mean speed stays under 0.2 m/s is "stalled"; the longest
            // consecutive stalled stretch is the clearest signal that junction policy is not draining.
            if (output.Stats.ActiveVehicles > 0 && output.Stats.MeanSpeed < 0.2f) {
                stalledTicks++;
                if (stalledTicks > maxStalledTicks) {
                    maxStalledTicks = stalledTicks;
                }
            } else {
                stalledTicks = 0;
            }

            // Optional deterministic churn: despawn a seeded sample of active vehicles and let the
            // respawn stream below refill the population (exercises swap-remove + recycle on the real map).
            if (options.ChurnPerSecond > 0) {
                churnAccumulator += options.ChurnPerSecond * Dt;
                while (churnAccumulator >= 1.0) {
                    churnAccumulator -= 1.0;
                    activeIds.Clear();
                    world.FillActiveIds(activeIds);
                    if (activeIds.Count == 0) {
                        break;
                    }
                    int index = TrafficRng.RangeInt(ref churnState, 0, activeIds.Count);
                    if (world.RequestDespawn(activeIds[index])) {
                        churnRequested++;
                    }
                }
            }

            if (options.Respawn && world.ActiveVehicleCount < target) {
                int attempts = 0;
                while (world.ActiveVehicleCount < target && attempts < 8) {
                    SpawnRequest request = RealMapPlan.CreateRespawn(plan, graph, ref respawnState, allowVisible: true);
                    attempts++;
                    if (!HasWorldSpacing(world, graph, in request)) {
                        // The baked graph overlaps lane geometry here; a lane-topology gap check cannot see the
                        // neighbour, so reject in world space and try another candidate lane.
                        respawnRejects++;
                        continue;
                    }
                    int id = world.Spawn(request);
                    if (id >= 0) {
                        respawned++;
                    } else {
                        respawnRejects++;
                        break;
                    }
                }
            }

            if (tick % options.ReportEvery == 0) {
                SamplePoses(world, speedBuffer);
                AccumulateStoppedComposition(world, ref stoppedComposition);
                curve.Add(new TelemetryPoint {
                    Tick = tick,
                    Active = world.ActiveVehicleCount,
                    MeanSpeed = Mean(speedBuffer),
                    StoppedFraction = StoppedFraction(speedBuffer),
                    JunctionDenials = junctionDenials,
                });
            }
        }

        long allocAfter = GC.GetTotalAllocatedBytes(precise: true);
        long threadAllocAfter = GC.GetAllocatedBytesForCurrentThread();

        // ---------------------------------------------------------------- final audit
        var gapSamples = new List<float>(4096);
        int violations = world.AuditOverlaps(out float minGap, gapSamples);
        ulong hash = world.ComputeStateHash();
        if (violations > 0) {
            Console.WriteLine($"  ! overlap violations={violations} minGap={minGap:F3}m — pose-level diagnosis:");
            DiagnoseOverlaps(world, graph, 10);
        }
        SamplePoses(world, speedBuffer);
        float stoppedFraction = StoppedFraction(speedBuffer);
        double meanSpeed = Mean(speedBuffer);

        if (signals is not null) {
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  signals N={batch.Count,4} plans={signals.PlanCount} junctions={signals.SignalCount} " +
                $"greenDenials(conflict={greenConflictDenials,6} exit={greenExitDenials,6} busy={greenBusyDenials,5} " +
                $"unknown={greenUnknownDenials,5}) greenStopLineWaitTicks={greenStopLineWaitTicks,7} " +
                $"conflictSameMovement={sameMovementConflictDenials,7} conflictCross={crossMovementConflictDenials,7} " +
                $"denials={junctionDenials,7} grants={junctionGrants,7}"));
        }

        return new RealMapRow {
            Vehicles = batch.Count,
            Workers = world.WorkerCount,
            Parallel = world.ParallelExecution,
            Ticks = sampleTicks,
            Warmup = options.Warmup,
            Seed = options.Seed,
            Spawned = spawned,
            SpawnRejected = spawnRejects[1] + spawnRejects[2] + spawnRejects[3] + spawnRejects[4],
            SpawnSoaMs = soaMs,
            SpawnBatchMs = spawnWatch.Elapsed.TotalMilliseconds,
            SpawnedDuringRun = respawned,
            RespawnRejected = respawnRejects,
            RetiredDuringRun = retired,
            ChurnRequested = churnRequested,
            MaxStalledTicks = maxStalledTicks,
            ActiveVehicles = world.ActiveVehicleCount,
            Entities = world.VehicleCount,
            AuditViolations = violations,
            MinGap = float.IsFinite(minGap) ? minGap : 0f,
            Hash = hash,
            EquivalentToReference = true,
            AllocBytesPerTick = (allocAfter - allocBefore) / (double)sampleTicks,
            ThreadAllocBytesPerTick = (threadAllocAfter - threadAllocBefore) / (double)sampleTicks,
            MeanSpeed = meanSpeed,
            StoppedFraction = stoppedFraction,
            SpeedP10 = Percentile(speedBuffer, 0.10f),
            SpeedP50 = Percentile(speedBuffer, 0.50f),
            SpeedP90 = Percentile(speedBuffer, 0.90f),
            GapP10 = Percentile(gapSamples, 0.10f),
            GapP50 = Percentile(gapSamples, 0.50f),
            GapP90 = Percentile(gapSamples, 0.90f),
            JunctionGrants = junctionGrants,
            JunctionDenials = junctionDenials,
            JunctionHeldMax = junctionHeldMax,
            JunctionHoldersMax = junctionHoldersMax,
            JunctionConcurrentGrants = junctionConcurrentGrants,
            JunctionConflictDenials = junctionConflictDenials,
            JunctionExitDenials = junctionExitDenials,
            JunctionBusyDenials = junctionBusyDenials,
            JunctionUnknownDenials = junctionUnknownDenials,
            StoppedHolderShare = stoppedComposition.Active > 0
                ? (double)stoppedComposition.StoppedHolders / stoppedComposition.Active
                : 0,
            StoppedCandidateShare = stoppedComposition.Active > 0
                ? (double)stoppedComposition.StoppedCandidates / stoppedComposition.Active
                : 0,
            StoppedOtherShare = stoppedComposition.Active > 0
                ? (double)stoppedComposition.StoppedOther / stoppedComposition.Active
                : 0,
            EmergencyBrakeTicks = emergencyTicks,
            ObstacleBlockTicks = obstacleBlockTicks,
            StaleTicks = staleTicks,
            Curve = curve.ToArray(),
            Wall = TimingSummary.From(wall),
            Total = TimingSummary.From(stageTotal),
            Structure = TimingSummary.From(stageStructure),
            Occupancy = TimingSummary.From(stageOccupancy),
            Intents = TimingSummary.From(stageIntents),
            Arbitration = TimingSummary.From(stageArbitration),
            Decisions = TimingSummary.From(stageDecisions),
            Commit = TimingSummary.From(stageCommit),
            Recycle = TimingSummary.From(stageRecycle),
            Publish = TimingSummary.From(stagePublish),
        };
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>
    /// Pose-level overlap probe (diagnostics only): checks every body-box pair using each body's published
    /// position/forward and classifies the offenders so a lane-graph defect can be told apart from a
    /// safety-commit defect: same-chain pairs (B's lane reachable from A's lane via successors) are the ones
    /// that must never overlap, while crossing-branch pairs are intersection geometry.
    /// </summary>
    private static void DiagnoseOverlaps(TrafficWorld world, TrafficLaneGraph graph, int limit) {
        VehicleStore vehicles = world.Vehicles;
        ReadOnlySpan<Lane> lanes = graph.Lanes;
        ReadOnlySpan<int> successors = graph.Successors;
        int count = vehicles.Count;
        int sameChain = 0;
        int crossing = 0;
        int headOn = 0;
        int reported = 0;
        for (int i = 0; i < count; i++) {
            if (vehicles.State[i] != TrafficEntityState.Active && vehicles.State[i] != TrafficEntityState.Incident) {
                continue;
            }
            for (int j = 0; j < count; j++) {
                if (i == j) {
                    continue;
                }
                if (vehicles.State[j] != TrafficEntityState.Active && vehicles.State[j] != TrafficEntityState.Incident) {
                    continue;
                }
                Vec3 delta = TrafficVec.Sub(vehicles.Position[i], vehicles.Position[j]);
                float longitudinal = TrafficVec.Dot(delta, vehicles.Forward[i]);
                float along = MathF.Abs(longitudinal);
                Vec3 lateralVector = TrafficVec.Sub(delta, TrafficVec.Mul(vehicles.Forward[i], longitudinal));
                float lateral = TrafficVec.Length(lateralVector);
                float alongLimit = (vehicles.Length[i] + vehicles.Length[j]) * 0.5f - 0.02f;
                float lateralLimit = (vehicles.Width[i] + vehicles.Width[j]) * 0.5f - 0.02f;
                if (along >= alongLimit || lateral >= lateralLimit) {
                    continue;
                }

                int laneA = vehicles.FrontLane[i];
                int laneB = vehicles.FrontLane[j];
                bool chained = IsReachable(lanes, successors, laneA, laneB, 6) || IsReachable(lanes, successors, laneB, laneA, 6);
                float facing = TrafficVec.Dot(vehicles.Forward[i], vehicles.Forward[j]);
                string kind;
                if (chained) {
                    sameChain++;
                    kind = "SAME-CHAIN";
                } else if (facing < -0.5f) {
                    headOn++;
                    kind = "HEAD-ON";
                } else {
                    crossing++;
                    kind = "crossing";
                }
                if (reported < limit && (chained || (reported < 4))) {
                    float laneLenA = lanes[laneA].Length;
                    float laneLenB = lanes[laneB].Length;
                    float spillA = vehicles.FrontS[i] - laneLenA;
                    float spillB = vehicles.FrontS[j] - laneLenB;
                    float dist = TrafficVec.Length(delta);
                    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"    [{kind}] A=#{vehicles.Id[i]}g{vehicles.Generation[i]} lane={laneA}(len={laneLenA:F1},spill={spillA:F2}) s={vehicles.FrontS[i]:F2} v={vehicles.Speed[i]:F2} | " +
                        $"B=#{vehicles.Id[j]}g{vehicles.Generation[j]} lane={laneB}(len={laneLenB:F1},spill={spillB:F2}) s={vehicles.FrontS[j]:F2} v={vehicles.Speed[j]:F2} | " +
                        $"along={along:F2} lateral={lateral:F2} dist={dist:F2} facing={facing:F2}"));
                    reported++;
                }
            }
        }
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"    overlap classes: sameChain={sameChain} crossing={crossing} headOn={headOn}"));
    }

    private static bool IsReachable(ReadOnlySpan<Lane> lanes, ReadOnlySpan<int> successors, int from, int target, int maxDepth) {
        if (from == target) {
            return true;
        }
        Span<int> frontier = stackalloc int[64];
        Span<int> next = stackalloc int[64];
        int frontierCount = 1;
        frontier[0] = from;
        for (int depth = 0; depth < maxDepth; depth++) {
            int nextCount = 0;
            for (int k = 0; k < frontierCount; k++) {
                int lane = frontier[k];
                int first = lanes[lane].SuccessorStart;
                int end = first + lanes[lane].SuccessorCount;
                for (int s = first; s < end; s++) {
                    int to = successors[s];
                    if (to == target) {
                        return true;
                    }
                    if (nextCount < next.Length) {
                        next[nextCount++] = to;
                    }
                }
            }
            if (nextCount == 0) {
                return false;
            }
            Span<int> swap = frontier;
            frontier = next;
            next = swap;
            frontierCount = nextCount;
        }
        return false;
    }

    /// <summary>
    /// World-space placement test for a maintenance respawn. The baked graph contains overlapping lane
    /// geometry near prefab seams (a lane starting inside another lane's span), which the lane-topology gap
    /// check in <c>TrafficWorld.Spawn</c> cannot see, so a respawn there would place a body inside another one.
    /// Conflicts require both a short longitudinal gap and a small lateral clearance, so parallel lanes stay legal.
    /// </summary>
    private static bool HasWorldSpacing(TrafficWorld world, TrafficLaneGraph graph, in SpawnRequest request) {
        if (!graph.TryGetFrame(request.LaneId, request.S, out LaneFrame frame)) {
            return false;
        }
        Vec3 fwd = TrafficVec.Normalize(frame.Forward);
        Vec3 right = TrafficVec.RightFromForward(fwd, TrafficVec.WorldUp);
        ReadOnlySpan<PoseSnapshot> poses = world.Poses;
        for (int i = 0; i < poses.Length; i++) {
            PoseSnapshot pose = poses[i];
            if (pose.Flags != TrafficPoseFlags.None) {
                continue;
            }
            Vec3 delta = TrafficVec.Sub(pose.Position, frame.Position);
            float longitudinal = MathF.Abs(TrafficVec.Dot(delta, fwd));
            float lateral = MathF.Abs(TrafficVec.Dot(delta, right));
            if (longitudinal < RealMapPlan.MinLongitudinalSeparation && lateral < RealMapPlan.MinLateralSeparation) {
                return false;
            }
        }
        return true;
    }

    private static void SamplePoses(TrafficWorld world, List<float> speeds) {
        speeds.Clear();
        ReadOnlySpan<PoseSnapshot> poses = world.Poses;
        for (int i = 0; i < poses.Length; i++) {
            PoseSnapshot pose = poses[i];
            if (pose.Flags == TrafficPoseFlags.None) {
                speeds.Add(pose.Speed);
            }
        }
    }

    /// <summary>Which stopped cars are waiting for a junction permit vs stuck in a downstream queue.</summary>
    private struct StoppedComposition {
        public int Samples;
        public int Active;
        public int Stopped;
        public int StoppedHolders;
        public int StoppedCandidates;
        public int StoppedOther;
    }

    private static void AccumulateStoppedComposition(TrafficWorld world, ref StoppedComposition composition) {
        composition.Samples++;
        for (int slot = 0; slot < world.Vehicles.Count; slot++) {
            if (world.Vehicles.State[slot] != TrafficEntityState.Active) {
                continue;
            }
            composition.Active++;
            if (world.Vehicles.Speed[slot] >= 0.5f) {
                continue;
            }
            composition.Stopped++;
            if (world.Vehicles.JunctionHeld[slot] >= 0) {
                composition.StoppedHolders++;
            } else if (world.Vehicles.CandidateJunction[slot] >= 0) {
                composition.StoppedCandidates++;
            } else {
                composition.StoppedOther++;
            }
        }
    }

    private static double Mean(List<float> values) {
        if (values.Count == 0) {
            return 0;
        }
        double sum = 0;
        for (int i = 0; i < values.Count; i++) {
            sum += values[i];
        }
        return sum / values.Count;
    }

    private static float StoppedFraction(List<float> speeds) {
        if (speeds.Count == 0) {
            return 0f;
        }
        int stopped = 0;
        for (int i = 0; i < speeds.Count; i++) {
            if (speeds[i] < 0.15f) {
                stopped++;
            }
        }
        return stopped / (float)speeds.Count;
    }

    private static double Percentile(List<float> values, float percentile) {
        if (values.Count == 0) {
            return 0;
        }
        var sorted = values.ToArray();
        Array.Sort(sorted);
        double rank = percentile * (sorted.Length - 1);
        int lower = (int)Math.Floor(rank);
        int upper = Math.Min(sorted.Length - 1, lower + 1);
        double fraction = rank - lower;
        return sorted[lower] + (sorted[upper] - sorted[lower]) * fraction;
    }

    private static double ToMs(long timestampDelta) => timestampDelta * (1000.0 / Stopwatch.Frequency);

    private static bool CheckPerformanceGate(List<RealMapRow> rows, out RealMapRow? row) {
        foreach (RealMapRow candidate in rows) {
            if (candidate.Vehicles == 500 && candidate.Parallel && candidate.Workers == 4) {
                row = candidate;
                return candidate.Wall.P95 <= 2.0;
            }
        }
        row = null;
        return false;
    }

    // ------------------------------------------------------------------ reporting

    private static string FormatRow(RealMapRow row) => string.Create(CultureInfo.InvariantCulture,
        $"  N={row.Vehicles,5} workers={row.Workers} {(row.Parallel ? "par" : "seq")}  " +
        $"p50={row.Wall.P50,7:F3}ms p95={row.Wall.P95,7:F3}ms p99={row.Wall.P99,7:F3}ms max={row.Wall.Max,7:F3}ms  " +
        $"dec(p95)={row.Decisions.P95,6:F3} commit(p95)={row.Commit.P95,6:F3} occ(p95)={row.Occupancy.P95,6:F3}  " +
        $"alloc={row.AllocBytesPerTick,7:F1}B/tick  active={row.ActiveVehicles,5} hash={row.Hash:X16} " +
        $"{(row.EquivalentToReference ? "eq" : "DIVERGED")}  audit={row.AuditViolations} minGap={row.MinGap,6:F3}m");

    private static void PrintTelemetry(List<RealMapRow> rows) {
        Console.WriteLine("== real-map telemetry (workers=1, sequential reference runs) ==");
        foreach (RealMapRow row in rows) {
            if (row.Parallel) {
                continue;
            }
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  N={row.Vehicles,5} spawned={row.Spawned,5} rejected={row.SpawnRejected,4} " +
                $"active={row.ActiveVehicles,5} retired={row.RetiredDuringRun,5} respawned={row.SpawnedDuringRun,5} " +
                $"respawnRej={row.RespawnRejected,5} churn={row.ChurnRequested,5}"));
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"            speed mean={row.MeanSpeed,5:F2}m/s p10={row.SpeedP10,5:F2} p50={row.SpeedP50,5:F2} p90={row.SpeedP90,5:F2} " +
                $"stopped={row.StoppedFraction * 100f,5:F1}%  gap p10={row.GapP10,5:F2}p50={row.GapP50,5:F2} p90={row.GapP90,5:F2}m"));
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"            junction grants={row.JunctionGrants,7} denials={row.JunctionDenials,7} heldMax={row.JunctionHeldMax,3} " +
                $"holdersMax={row.JunctionHoldersMax,3} concurrentGrants={row.JunctionConcurrentGrants,7} " +
                $"conflictDenials={row.JunctionConflictDenials,7} exitDenials={row.JunctionExitDenials,7} " +
                $"busyDenials={row.JunctionBusyDenials,7} unknownDenials={row.JunctionUnknownDenials,5} " +
                $"emergencyTicks={row.EmergencyBrakeTicks,5} obstacleTicks={row.ObstacleBlockTicks,5} stale={row.StaleTicks} " +
                $"maxStalled={row.MaxStalledTicks}t"));
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"            stopped composition: holder={row.StoppedHolderShare * 100:F1}% " +
                $"waitingPermit={row.StoppedCandidateShare * 100:F1}% downstreamQueue={row.StoppedOtherShare * 100:F1}% " +
                $"(share of active vehicles)"));
            if (row.Curve.Length > 0) {
                var sb = new StringBuilder("            curve active: ");
                for (int i = 0; i < row.Curve.Length; i += Math.Max(1, row.Curve.Length / 10)) {
                    sb.Append(CultureInfo.InvariantCulture, $"{row.Curve[i].Active}@t{row.Curve[i].Tick} ");
                }
                Console.WriteLine(sb.ToString());
            }
        }
        Console.WriteLine();
    }

    private static void PrintGates(double graphBuildMs, double soaMs, bool buildGate, bool perfGate,
        RealMapRow? gateRow, bool overlapGate, bool hashGate, bool failed) {
        Console.WriteLine("== P4 real-map gates ==");
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"  graph build + SoA materialisation < 3000 ms: build={graphBuildMs:F1}ms soa={soaMs:F1}ms total={graphBuildMs + soaMs:F1}ms -> {(buildGate ? "PASS" : "MISS")}"));
        if (gateRow is null) {
            Console.WriteLine("  N=500 workers=4 core tick p95 <= 2.0 ms: (not sampled) -> MISS");
        } else {
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  N=500 workers=4 core tick p95 <= 2.0 ms: p95={gateRow.Wall.P95:F3}ms p99={gateRow.Wall.P99:F3}ms -> {(perfGate ? "PASS" : "MISS")}"));
        }
        Console.WriteLine($"  body overlap violations = 0 (all runs): -> {(overlapGate ? "PASS" : "MISS")}");
        Console.WriteLine($"  workers=1/2/4 state hash identical (per N): -> {(hashGate ? "PASS" : "MISS")}");
        Console.WriteLine();
    }

    // ------------------------------------------------------------------ persistence

    private static void WriteCsv(string basePath, List<RealMapRow> rows) {
        EnsureOutputDirectory(basePath);
        var sb = new StringBuilder(rows.Count * 480);
        sb.AppendLine("vehicles,workers,parallel,ticks,warmup,seed,spawned,spawn_rejected,soa_ms,spawn_batch_ms," +
                      "spawned_during_run,respawn_rejected,retired_during_run,churn_requested,active,entities,audit_violations,min_gap_m," +
                      "wall_p50_ms,wall_p95_ms,wall_p99_ms,wall_max_ms,stage_total_p95,stage_decisions_p95,stage_commit_p95," +
                      "stage_occupancy_p95,alloc_bytes_per_tick,thread_alloc_bytes_per_tick," +
                      "speed_mean,speed_p10,speed_p50,speed_p90,stopped_fraction,gap_p10,gap_p50,gap_p90," +
                      "junction_grants,junction_denials,junction_held_max,junction_holders_max,junction_concurrent_grants," +
                      "junction_conflict_denials,junction_exit_denials,junction_busy_denials,junction_unknown_denials," +
                      "stopped_holder_share,stopped_candidate_share,stopped_other_share," +
                      "emergency_ticks,obstacle_ticks,stale_ticks,max_stalled_ticks,hash,equivalent");
        foreach (RealMapRow r in rows) {
            sb.Append(r.Vehicles).Append(',')
              .Append(r.Workers).Append(',')
              .Append(r.Parallel ? 1 : 0).Append(',')
              .Append(r.Ticks).Append(',')
              .Append(r.Warmup).Append(',')
              .Append(r.Seed).Append(',')
              .Append(r.Spawned).Append(',')
              .Append(r.SpawnRejected).Append(',')
              .Append(F(r.SpawnSoaMs)).Append(',')
              .Append(F(r.SpawnBatchMs)).Append(',')
              .Append(r.SpawnedDuringRun).Append(',')
              .Append(r.RespawnRejected).Append(',')
              .Append(r.RetiredDuringRun).Append(',')
              .Append(r.ChurnRequested).Append(',')
              .Append(r.ActiveVehicles).Append(',')
              .Append(r.Entities).Append(',')
              .Append(r.AuditViolations).Append(',')
              .Append(F(r.MinGap)).Append(',')
              .Append(F(r.Wall.P50)).Append(',')
              .Append(F(r.Wall.P95)).Append(',')
              .Append(F(r.Wall.P99)).Append(',')
              .Append(F(r.Wall.Max)).Append(',')
              .Append(F(r.Total.P95)).Append(',')
              .Append(F(r.Decisions.P95)).Append(',')
              .Append(F(r.Commit.P95)).Append(',')
              .Append(F(r.Occupancy.P95)).Append(',')
              .Append(F(r.AllocBytesPerTick)).Append(',')
              .Append(F(r.ThreadAllocBytesPerTick)).Append(',')
              .Append(F(r.MeanSpeed)).Append(',')
              .Append(F(r.SpeedP10)).Append(',')
              .Append(F(r.SpeedP50)).Append(',')
              .Append(F(r.SpeedP90)).Append(',')
              .Append(F(r.StoppedFraction)).Append(',')
              .Append(F(r.GapP10)).Append(',')
              .Append(F(r.GapP50)).Append(',')
              .Append(F(r.GapP90)).Append(',')
              .Append(r.JunctionGrants).Append(',')
              .Append(r.JunctionDenials).Append(',')
              .Append(r.JunctionHeldMax).Append(',')
              .Append(r.JunctionHoldersMax).Append(',')
              .Append(r.JunctionConcurrentGrants).Append(',')
              .Append(r.JunctionConflictDenials).Append(',')
              .Append(r.JunctionExitDenials).Append(',')
              .Append(r.JunctionBusyDenials).Append(',')
              .Append(r.JunctionUnknownDenials).Append(',')
              .Append(F(r.StoppedHolderShare)).Append(',')
              .Append(F(r.StoppedCandidateShare)).Append(',')
              .Append(F(r.StoppedOtherShare)).Append(',')
              .Append(r.EmergencyBrakeTicks).Append(',')
              .Append(r.ObstacleBlockTicks).Append(',')
              .Append(r.StaleTicks).Append(',')
              .Append(r.MaxStalledTicks).Append(',')
              .Append('"').Append(r.Hash.ToString("X16")).Append("\",")
              .Append(r.EquivalentToReference ? 1 : 0)
              .AppendLine();
        }
        File.WriteAllText(basePath + ".csv", sb.ToString());
    }

    private static string F(double value) => value.ToString("F4", CultureInfo.InvariantCulture);

    private static void EnsureOutputDirectory(string basePath) {
        string? directory = Path.GetDirectoryName(Path.GetFullPath(basePath));
        if (!string.IsNullOrEmpty(directory)) {
            Directory.CreateDirectory(directory);
        }
    }

    private static void WriteJson(string basePath, List<RealMapRow> rows, RealMapBenchOptions options,
        RealMapPlan plan, double graphBuildMs, double soaMs, bool[] gates) {
        EnsureOutputDirectory(basePath);
        var document = new {
            generatedAtUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            machine = new {
                logicalCores = Environment.ProcessorCount,
                os = Environment.OSVersion.ToString(),
                framework = Environment.Version.ToString(),
            },
            map = new {
                path = "/map/bus1.mbd",
                graphBuildMs,
                soaMs,
                plan = new {
                    laneCount = plan.LaneCount,
                    enabledLanes = plan.EnabledLanes,
                    spawnableLanes = plan.SpawnableLanes,
                    components = plan.ComponentCount,
                    largestComponentEnabledLanes = plan.LargestComponentEnabledLanes,
                    totalSlots = plan.TotalSlots,
                    connectorWithJunctionId = plan.ConnectorWithJunctionId,
                    distinctJunctions = plan.DistinctJunctions,
                    lanesWithConnectorSuccessor = plan.LanesWithConnectorSuccessor,
                    lanesWhoseDefaultSuccessorIsConnector = plan.LanesWhoseDefaultSuccessorIsConnector,
                    spawnableLanesAllComponents = plan.SpawnableLanesAllComponents,
                    componentsWithSpawnableLanes = plan.ComponentsWithSpawnableLanes,
                    spawnableLanesOutsideLargest = plan.SpawnableLanesOutsideLargest,
                    spawnSpatialCells = plan.SpawnSpatialCells,
                    spawnLanesPerCellMax = plan.SpawnLanesPerCellMax,
                    spawnExtentX = plan.SpawnExtentX,
                    spawnExtentZ = plan.SpawnExtentZ,
                    duplicateGeometryLanes = plan.DuplicateGeometryLanes,
                    duplicateGeometryGroups = plan.DuplicateGeometryGroups,
                    spawnLanesSkippedDuplicate = plan.SpawnLanesSkippedDuplicate,
                },
            },
            config = new {
                ticks = options.Ticks,
                warmup = options.Warmup,
                seed = options.Seed,
                dt = Dt,
                respawn = options.Respawn,
                churnPerSecond = options.ChurnPerSecond,
                cleanedGraph = options.CleanedGraph,
                stageTiming = options.StageTiming,
                vehicles = options.Vehicles,
                workers = options.Workers,
            },
            gates = new {
                buildUnder3s = gates[0],
                n500w4P95Under2ms = gates[1],
                overlapFree = gates[2],
                hashEquivalent = gates[3],
            },
            rows = rows.Select(r => new {
                vehicles = r.Vehicles,
                workers = r.Workers,
                parallel = r.Parallel,
                ticks = r.Ticks,
                seed = r.Seed,
                spawned = r.Spawned,
                spawnRejected = r.SpawnRejected,
                soaMs = r.SpawnSoaMs,
                spawnBatchMs = r.SpawnBatchMs,
                spawnedDuringRun = r.SpawnedDuringRun,
                respawnRejected = r.RespawnRejected,
                retiredDuringRun = r.RetiredDuringRun,
                churnRequested = r.ChurnRequested,
                active = r.ActiveVehicles,
                entities = r.Entities,
                hash = r.Hash.ToString("X16"),
                equivalent = r.EquivalentToReference,
                auditViolations = r.AuditViolations,
                minGap = r.MinGap,
                allocBytesPerTick = r.AllocBytesPerTick,
                threadAllocBytesPerTick = r.ThreadAllocBytesPerTick,
                meanSpeed = r.MeanSpeed,
                stoppedFraction = r.StoppedFraction,
                speedP10 = r.SpeedP10,
                speedP50 = r.SpeedP50,
                speedP90 = r.SpeedP90,
                gapP10 = r.GapP10,
                gapP50 = r.GapP50,
                gapP90 = r.GapP90,
                junctionGrants = r.JunctionGrants,
                junctionDenials = r.JunctionDenials,
                junctionHeldMax = r.JunctionHeldMax,
                junctionHoldersMax = r.JunctionHoldersMax,
                junctionConcurrentGrants = r.JunctionConcurrentGrants,
                junctionConflictDenials = r.JunctionConflictDenials,
                junctionExitDenials = r.JunctionExitDenials,
                junctionBusyDenials = r.JunctionBusyDenials,
                junctionUnknownDenials = r.JunctionUnknownDenials,
                stoppedHolderShare = r.StoppedHolderShare,
                stoppedCandidateShare = r.StoppedCandidateShare,
                stoppedOtherShare = r.StoppedOtherShare,
                emergencyTicks = r.EmergencyBrakeTicks,
                obstacleTicks = r.ObstacleBlockTicks,
                staleTicks = r.StaleTicks,
                maxStalledTicks = r.MaxStalledTicks,
                wall = Summary(r.Wall),
                stages = new {
                    structure = Summary(r.Structure),
                    occupancy = Summary(r.Occupancy),
                    intents = Summary(r.Intents),
                    arbitration = Summary(r.Arbitration),
                    decisions = Summary(r.Decisions),
                    commit = Summary(r.Commit),
                    recycle = Summary(r.Recycle),
                    publish = Summary(r.Publish),
                    total = Summary(r.Total),
                },
                curve = r.Curve.Select(c => new { tick = c.Tick, active = c.Active, meanSpeed = c.MeanSpeed, stoppedFraction = c.StoppedFraction, junctionDenials = c.JunctionDenials }).ToArray(),
            }).ToArray(),
        };
        string json = JsonSerializer.Serialize(document, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(basePath + ".json", json);
    }

    private static object Summary(TimingSummary s) => new {
        p50 = s.P50,
        p95 = s.P95,
        p99 = s.P99,
        max = s.Max,
        mean = s.Mean,
    };

    // ------------------------------------------------------------------ row model

    internal struct TelemetryPoint {
        public int Tick;
        public int Active;
        public double MeanSpeed;
        public float StoppedFraction;
        public int JunctionDenials;
    }

    private sealed class RealMapRow {
        public int Vehicles;
        public int Workers;
        public bool Parallel;
        public int Ticks;
        public int Warmup;
        public int Seed;
        public int Spawned;
        public int SpawnRejected;
        public double SpawnSoaMs;
        public double SpawnBatchMs;
        public int SpawnedDuringRun;
        public int RespawnRejected;
        public int RetiredDuringRun;
        public int ChurnRequested;
        public int MaxStalledTicks;
        public int ActiveVehicles;
        public int Entities;
        public int AuditViolations;
        public float MinGap;
        public ulong Hash;
        public bool EquivalentToReference;
        public double AllocBytesPerTick;
        public double ThreadAllocBytesPerTick;
        public double MeanSpeed;
        public float StoppedFraction;
        public double SpeedP10;
        public double SpeedP50;
        public double SpeedP90;
        public double GapP10;
        public double GapP50;
        public double GapP90;
        public int JunctionGrants;
        public int JunctionDenials;
        public int JunctionHeldMax;
        public int JunctionHoldersMax;
        public int JunctionConcurrentGrants;
        public int JunctionConflictDenials;
        public int JunctionExitDenials;
        public int JunctionBusyDenials;
        public int JunctionUnknownDenials;
        public double StoppedHolderShare;
        public double StoppedCandidateShare;
        public double StoppedOtherShare;
        public int EmergencyBrakeTicks;
        public int ObstacleBlockTicks;
        public int StaleTicks;
        public TelemetryPoint[] Curve = [];
        public TimingSummary Wall = new();
        public TimingSummary Total = new();
        public TimingSummary Structure = new();
        public TimingSummary Occupancy = new();
        public TimingSummary Intents = new();
        public TimingSummary Arbitration = new();
        public TimingSummary Decisions = new();
        public TimingSummary Commit = new();
        public TimingSummary Recycle = new();
        public TimingSummary Publish = new();
    }

    private sealed class TimingSummary {
        public double P50;
        public double P95;
        public double P99;
        public double Max;
        public double Mean;

        public static TimingSummary From(double[] values) {
            if (values.Length == 0) {
                return new TimingSummary();
            }
            var sorted = (double[])values.Clone();
            Array.Sort(sorted);
            return new TimingSummary {
                P50 = Percentile(sorted, 0.50),
                P95 = Percentile(sorted, 0.95),
                P99 = Percentile(sorted, 0.99),
                Max = sorted[^1],
                Mean = MeanOf(values),
            };
        }

        private static double Percentile(double[] sorted, double p) {
            double rank = p * (sorted.Length - 1);
            int lower = (int)Math.Floor(rank);
            int upper = Math.Min(sorted.Length - 1, lower + 1);
            double fraction = rank - lower;
            return sorted[lower] + (sorted[upper] - sorted[lower]) * fraction;
        }

        private static double MeanOf(double[] values) {
            double sum = 0;
            for (int i = 0; i < values.Length; i++) {
                sum += values[i];
            }
            return sum / values.Length;
        }
    }
}

/// <summary>Command-line options for <c>--realmabench</c>.</summary>
internal sealed class RealMapBenchOptions {
    public const string Usage = """
        BusDriver.TrafficBench — real baked map bench (P4 gate)

        dotnet run --project tools/BusDriver.TrafficBench -c Release -- --realmabench [options]

          --vehicles 200,500,1000       population sizes (default: this list)
          --workers 1,2,4               executor worker counts (default: 1,2,4)
          --ticks 36000                 sampled ticks per run (default: 36000 = 20 simulated minutes)
          --warmup 300                  warmup ticks before sampling (default: 300)
          --report-every 600            telemetry interval in ticks (default: 600)
          --seed 1592939060             world seed (default 0x5EED1234)
          --out path                    output base path (.csv/.json); default bench-output/real-map-bench
          --no-respawn                  do not maintain the population with a deterministic respawn stream
          --churn 10                    despawn+respawn churn rate in vehicles per simulated second (default 0)
          --inspect 1694,1695           print lane link/geometry details and exit (graph diagnosis)
          --cleaned-graph               run on the filtered subgraph: drops lanes whose samples run against their
                                        forward and prunes links that are not geometrically contiguous
          --no-stage-timing             disable per-stage sampling (wall clock only)
          --mutex-junction              A/B: restore the old whole-junction single-holder arbiter
          --conflict-lanewidth          A/B: use the lane-width conflict threshold instead of the fixed clearance
          --conflict-clearance 2.0      lateral clearance (m) for the junction conflict test (default 2.0)
          --avoid-junction-spawns       do not seed the initial population on lanes inside a junction
          --help                        show this text
        """;

    public int[] Vehicles = { 200, 500, 1000 };
    public int[] Workers = { 1, 2, 4 };

    /// <summary>Lane ids to dump with <c>--inspect</c> (graph diagnosis only; the run exits after printing).</summary>
    public int[] Inspect = [];
    public int Ticks = 36000;
    public int Warmup = 300;
    public int ReportEvery = 600;
    public int Seed = 0x5EED_1234;
    public bool Respawn = true;
    public bool StageTiming = true;

    /// <summary>Despawn+respawn churn rate (vehicles per simulated second, 0 = off).</summary>
    public int ChurnPerSecond;

    /// <summary>Run on the cleaned subgraph instead of the raw baked graph (see <see cref="CleanedGraphSource"/>).</summary>
    public bool CleanedGraph;

    /// <summary>Restore the old whole-junction mutex (A/B for the conflict-aware arbiter).</summary>
    public bool WholeJunctionMutex;

    /// <summary>Use the lane-width-based conflict threshold instead of the fixed clearance (A/B).</summary>
    public bool ConflictLaneWidths;

    /// <summary>Lateral clearance for the junction conflict test (metres).</summary>
    public float ConflictClearance = 2f;

    /// <summary>Do not seed the initial population on junction connector lanes (they block the junction).</summary>
    public bool AvoidJunctionSpawns;

    public string? Out = "bench-output/real-map-bench";
    public bool Help;

    public static RealMapBenchOptions Parse(string[] args) {
        var options = new RealMapBenchOptions();
        for (int i = 0; i < args.Length; i++) {
            string arg = args[i];
            switch (arg) {
                case "--realmabench":
                case "--real-map-bench":
                    break; // subcommand token, already consumed by Program
                case "--help":
                case "-h":
                    options.Help = true;
                    break;
                case "--vehicles":
                    options.Vehicles = ParseInts(Next(args, ref i, arg), arg);
                    break;
                case "--workers":
                    options.Workers = ParseInts(Next(args, ref i, arg), arg);
                    break;
                case "--ticks":
                    options.Ticks = ParseInt(Next(args, ref i, arg), arg, min: 1);
                    break;
                case "--warmup":
                    options.Warmup = ParseInt(Next(args, ref i, arg), arg, min: 0);
                    break;
                case "--report-every":
                    options.ReportEvery = ParseInt(Next(args, ref i, arg), arg, min: 1);
                    break;
                case "--seed":
                    options.Seed = ParseInt(Next(args, ref i, arg), arg, min: int.MinValue);
                    break;
                case "--out":
                    options.Out = Next(args, ref i, arg);
                    break;
                case "--no-respawn":
                    options.Respawn = false;
                    break;
                case "--churn":
                    options.ChurnPerSecond = ParseInt(Next(args, ref i, arg), arg, min: 0);
                    break;
                case "--inspect":
                    options.Inspect = ParseInts(Next(args, ref i, arg), arg);
                    break;
                case "--cleaned-graph":
                    options.CleanedGraph = true;
                    break;
                case "--no-stage-timing":
                    options.StageTiming = false;
                    break;
                case "--mutex-junction":
                    options.WholeJunctionMutex = true;
                    break;
                case "--conflict-lanewidth":
                    options.ConflictLaneWidths = true;
                    break;
                case "--conflict-clearance":
                    options.ConflictClearance = ParseFloat(Next(args, ref i, arg), arg, 0.2f);
                    break;
                case "--avoid-junction-spawns":
                    options.AvoidJunctionSpawns = true;
                    break;
                default:
                    throw new ArgumentException($"unknown argument '{arg}' (try --realmabench --help)");
            }
        }
        if (options.Vehicles.Length == 0 || options.Workers.Length == 0) {
            throw new ArgumentException("--vehicles/--workers must not be empty");
        }
        foreach (int vehicles in options.Vehicles) {
            if (vehicles < 1) {
                throw new ArgumentException("--vehicles values must be >= 1");
            }
        }
        foreach (int workers in options.Workers) {
            if (workers < 1) {
                throw new ArgumentException("--workers values must be >= 1");
            }
        }
        return options;
    }

    private static string Next(string[] args, ref int index, string name) {
        if (index + 1 >= args.Length) {
            throw new ArgumentException($"missing value for {name}");
        }
        return args[++index];
    }

    private static int[] ParseInts(string value, string name) {
        string[] parts = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var result = new int[parts.Length];
        for (int i = 0; i < parts.Length; i++) {
            result[i] = ParseInt(parts[i], name, int.MinValue);
        }
        return result;
    }

    private static int ParseInt(string value, string name, int min) {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)) {
            throw new ArgumentException($"invalid integer '{value}' for {name}");
        }
        if (parsed < min) {
            throw new ArgumentException($"{name} must be >= {min}");
        }
        return parsed;
    }

    private static float ParseFloat(string value, string name, float min) {
        if (!float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed)) {
            throw new ArgumentException($"invalid number '{value}' for {name}");
        }
        if (parsed < min) {
            throw new ArgumentException($"{name} must be >= {min}");
        }
        return parsed;
    }
}
