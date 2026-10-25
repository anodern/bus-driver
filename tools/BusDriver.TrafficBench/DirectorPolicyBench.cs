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
/// P4 bench: validate the <b>moving-window population policy</b> the P4 <c>TrafficDirector</c> intends to use.
///
/// The real-map bench (<see cref="RealMapBench"/>) measures a static, uniformly dense population over the
/// whole map. What a player actually perceives is different: a virtual driver moves along a long route at
/// 50–60 km/h while the director keeps a bounded population alive inside a spawn/recycle band around it.
/// This bench reproduces exactly that loop on the real baked lane graph:
/// <list type="bullet">
///   <item>player route = greedy longest-unvisited walk over the largest enabled connected component;</item>
///   <item>policy = active cap 120/200/500, spawn band ~120–280 m, recycle radius 300 m, incident cars kept
///   until 600 m, at most one car per lane, at most N cars per 200 m cell, OBB spacing 6.5 m / 2.4 m;</item>
///   <item>metrics = cars inside the 220 m view (mean/peak), their mean speed and stopped share, spawn /
///   recycle / reject rates, per-tick cost including the director (policy ms + core tick ms), 20-minute body
///   overlap audit, and workers=1/2/4 state-hash equivalence.</item>
/// </list>
/// The output is a per-configuration table plus a recommended default set (cap, spawn band, recycle radius,
/// incident retention) that the P4 integration code should adopt.
/// </summary>
internal static class DirectorPolicyBench {
    private const float Dt = 1f / 30f;
    private static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;

    public static int Run(string[] args) {
        DirectorPolicyOptions options;
        try {
            options = DirectorPolicyOptions.Parse(args);
        } catch (ArgumentException ex) {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 2;
        }
        if (options.Help) {
            Console.WriteLine(DirectorPolicyOptions.Usage);
            return 0;
        }

        Console.WriteLine("BusDriver.TrafficBench — P4 director population-policy bench (moving window)");
        Console.WriteLine($"machine: {Environment.ProcessorCount} logical cores, {Environment.OSVersion}, sim={IntPtr.Size * 8}-bit, release build");
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"policies=[{string.Join(",", options.Policies)}] workers=[{string.Join(",", options.Workers)}] " +
            $"ticks={options.Ticks} warmup={options.Warmup} seed=0x{options.Seed:X8} playerKmh={options.PlayerSpeedKmh:F0}"));
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"policy: spawnBand=[{options.SpawnMinRadius:F0},{options.SpawnRadius:F0}]m recycle={options.RecycleRadius:F0}m " +
            $"incidentRetention={options.IncidentRetention:F0}m cellLimit={options.CellLimit}/{options.CellSize:F0}m " +
            $"spawnsPerTick={options.SpawnsPerTick} visibleRadius={options.PlayerVisibilityDistance:F0}m " +
            $"incidentsPerMinute={options.IncidentsPerMinute} stuckSeconds={options.StuckDespawnSeconds:F0} dt={Dt:F5}s"));
        Console.WriteLine();

        // ---------------------------------------------------------------- load + bake (frozen P1 entry points only)
        GamePaths.MountGameData();
        if (!GamePaths.ValidateBase(out string reason)) {
            Console.Error.WriteLine("base missing: " + reason);
            return 1;
        }
        var mbd = new MbdFile("/map/bus1.mbd");
        RoadDefLoader.EnsureLoaded();
        Cache.PreLoadPrefabDef();
        var buildWatch = Stopwatch.StartNew();
        TrafficGraphBuildResult built = TrafficGraphBuilder.Build(mbd);
        buildWatch.Stop();
        TrafficLaneGraph graph = built.Graph;
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"map=/map/bus1.mbd graphBuildMs={buildWatch.Elapsed.TotalMilliseconds:F1} version={graph.Version} " +
            $"lanes={graph.LaneCount} samples={graph.Samples.Length}"));

        // The route and the spawn lane table use the same filtered view as the real-map bench: lanes whose
        // samples run against their own forward, and links that are not geometrically contiguous, would make
        // the virtual driver teleport and are not legal simulation input.
        var cleaned = new CleanedGraphSource(graph);
        RealMapPlan plan = RealMapPlan.Build(graph, cleaned);
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"plan: spawnableLanes={plan.SpawnableLanes} largestComponentEnabled={plan.LargestComponentEnabledLanes} " +
            $"cells(200m)={plan.SpawnSpatialCells} lanesPerCellMax={plan.SpawnLanesPerCellMax}"));
        if (plan.SpawnLanes.Length == 0) {
            Console.Error.WriteLine("error: no spawnable lane in the largest connected component");
            return 1;
        }
        var spawnable = new bool[graph.LaneCount];
        for (int i = 0; i < plan.SpawnLanes.Length; i++) {
            spawnable[plan.SpawnLanes[i]] = true;
        }

        float playerSpeed = options.PlayerSpeedKmh / 3.6f;
        float requiredRouteLength = playerSpeed * options.Ticks * Dt * 1.25f + 500f;
        PlayerRoute route = PlayerRoute.Build(graph, cleaned, plan, requiredRouteLength);
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"route: lanes={route.LaneCount} length={route.TotalLength:F0}m required={requiredRouteLength:F0}m " +
            $"playerSpeed={playerSpeed:F2}m/s simSeconds={options.Ticks * Dt:F0}s " +
            $"probedStarts={route.ProbedStarts} startReach={route.StartReach:F0}m"));
        if (route.TotalLength <= 1f) {
            Console.Error.WriteLine("error: could not build a player route");
            return 1;
        }
        Console.WriteLine();

        // ---------------------------------------------------------------- configurations
        var rows = new List<DirectorRow>();
        bool failed = false;
        foreach (int policyMax in options.Policies) {
            foreach (int workers in options.Workers) {
                DirectorRow row = RunOnce(graph, plan, spawnable, route, options, policyMax, workers);
                rows.Add(row);
                PrintRow(row);
                if (row.AuditViolations > 0) {
                    failed = true;
                }
            }
            Console.WriteLine();
        }

        // ---------------------------------------------------------------- gates
        bool hashGate = true;
        bool overlapGate = true;
        foreach (int policyMax in options.Policies) {
            DirectorRow? reference = null;
            ulong referenceHash = 0;
            foreach (DirectorRow row in rows) {
                if (row.PolicyMax != policyMax) {
                    continue;
                }
                if (reference is null) {
                    reference = row;
                    referenceHash = row.Hash;
                } else if (row.Workers != reference.Workers && row.Hash != referenceHash) {
                    hashGate = false;
                }
                if (row.AuditViolations > 0) {
                    overlapGate = false;
                }
                row.HashMatchesBaseline = referenceHash == row.Hash;
            }
        }

        double worstCombinedP95 = 0;
        foreach (DirectorRow row in rows) {
            if (row.Combined.P95 > worstCombinedP95) {
                worstCombinedP95 = row.Combined.P95;
            }
        }
        bool costGate = worstCombinedP95 <= options.MaxTickP95Ms;

        DirectorRecommendation recommendation = Recommend(rows, options);

        Console.WriteLine("gates:");
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"  body overlap violations = 0 (all runs): {overlapGate switch { true => "PASS", false => "MISS" }}" +
            $"{(overlapGate ? string.Empty : $" (worst minGap={WorstMinGap(rows):F3}m)")}"));
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"  workers state hash identical (per policy): {(hashGate ? "PASS" : "MISS")}"));
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"  per-tick cost incl. director p95 <= {options.MaxTickP95Ms:F1} ms: " +
            $"worst={worstCombinedP95:F3}ms -> {(costGate ? "PASS" : "MISS")}"));
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"  recommended cap={recommendation.PolicyMax} spawn=[{recommendation.SpawnMin:F0},{recommendation.SpawnMax:F0}]m " +
            $"recycle={recommendation.RecycleDistance:F0}m incidentRetention={recommendation.IncidentRetention:F0}m " +
            $"({recommendation.Reason})"));
        Console.WriteLine();

        // ---------------------------------------------------------------- recommendation table
        Console.WriteLine("recommendation (baseline workers = first configured worker count):");
        Console.WriteLine("  policy  active(mean/p95)  view(mean/p95/max)  viewSpeed  stopped%  spawn/s  recycle/s  " +
                          "rejectNoSpace/s  rejectVisible/s  combined p50/p95/p99  incMax  eq");
        foreach (DirectorRow row in rows) {
            if (row.Workers != options.Workers[0]) {
                continue;
            }
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  {row.PolicyMax,6}  {row.Active.Mean,6:F1}/{row.Active.P95,6:F1}   " +
                $"{row.View.Mean,6:F1}/{row.View.P95,6:F1}/{row.View.Max,6:F0}   {row.ViewSpeedMean,8:F2}  " +
                $"{row.ViewStoppedPct,7:F1}  {row.SpawnPerSecond,7:F2}  {row.RecyclePerSecond,8:F2}  " +
                $"{row.RejectNoSpacePerSecond,15:F2}  {row.RejectVisiblePerSecond,15:F2}  " +
                $"{row.Combined.P50,6:F3}/{row.Combined.P95,6:F3}/{row.Combined.P99,6:F3}  {row.IncidentsRetainedMax,6}  " +
                $"{(row.HashMatchesBaseline ? "yes" : "NO")}"));
        }
        Console.WriteLine();

        WriteCsv(options, rows, recommendation);
        WriteJson(options, rows, recommendation, hashGate, overlapGate, costGate);
        Console.WriteLine($"out: {options.Out}.csv / .json");

        bool pass = overlapGate && hashGate && costGate && !failed;
        Console.WriteLine(pass ? "DirectorPolicyBench PASS" : "DirectorPolicyBench FAIL");
        return pass ? 0 : 1;
    }

    // -------------------------------------------------------------------- one configuration

    private static DirectorRow RunOnce(
        TrafficLaneGraph graph,
        RealMapPlan plan,
        bool[] spawnable,
        PlayerRoute route,
        DirectorPolicyOptions options,
        int policyMax,
        int workers) {
        var settings = new TrafficSimSettings {
            Seed = options.Seed,
            MaxVehicles = Math.Max(64, policyMax + 128),
            Workers = workers,
            MinVehiclesForParallel = 256,
            ViewDistance = options.PlayerVisibilityDistance,
            EnableStageTiming = options.StageTiming,
            AutoRecycleSink = true,
        };
        var source = new TrafficLaneGraphSource(graph);
        var world = new TrafficWorld(source, settings);
        var policy = new DirectorPolicy(world, options, policyMax, spawnable);

        var input = TrafficTickInput.Create();
        input.GraphVersion = graph.Version;

        int sampleTicks = options.Ticks;
        int totalTicks = options.Warmup + sampleTicks;
        var tickMs = new double[sampleTicks];
        var policyMs = new double[sampleTicks];
        var combinedMs = new double[sampleTicks];
        var viewCount = new int[sampleTicks];
        var viewSpeedSum = new double[sampleTicks];
        var viewStopped = new int[sampleTicks];
        var viewIncidents = new int[sampleTicks];
        var activeCount = new int[sampleTicks];
        var nearCount = new int[sampleTicks];
        var midCount = new int[sampleTicks];
        var farCount = new int[sampleTicks];

        float playerSpeed = options.PlayerSpeedKmh / 3.6f;
        double playerTravelled = 0;
        int laps = 0;
        int lastLap = 0;
        int junctionHoldersMax = 0;
        int junctionGrants = 0;
        int junctionDenials = 0;
        int junctionConcurrentGrants = 0;
        int junctionConflictDenials = 0;
        int junctionExitDenials = 0;
        int junctionBusyDenials = 0;
        int junctionUnknownDenials = 0;
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();

        for (int tick = 0; tick < totalTicks; tick++) {
            playerTravelled += playerSpeed * Dt;
            int lap = (int)(playerTravelled / route.TotalLength);
            if (lap != lastLap) {
                laps += lap - lastLap;
                lastLap = lap;
            }
            Vec3 playerPos = route.PositionAt((float)playerTravelled, out Vec3 playerForward, out _, out _);

            long policyStart = Stopwatch.GetTimestamp();
            policy.PrepareTick(playerPos, playerForward, Dt);
            long policyEnd = Stopwatch.GetTimestamp();

            input.TickId = tick;
            input.PlayerPosition = playerPos;
            input.ViewDistance = options.PlayerVisibilityDistance;
            input.Incidents = policy.IncidentBuffer;
            input.IncidentCount = policy.IncidentCount;
            input.DespawnCount = 0;

            long tickStart = Stopwatch.GetTimestamp();
            world.Tick(input, Dt);
            long tickEnd = Stopwatch.GetTimestamp();

            TrafficTickStats junctionStats = world.LastStats;
            if (junctionStats.JunctionHolders > junctionHoldersMax) {
                junctionHoldersMax = junctionStats.JunctionHolders;
            }
            junctionGrants += junctionStats.JunctionGrants;
            junctionDenials += junctionStats.JunctionDenials;
            junctionConcurrentGrants += junctionStats.JunctionConcurrentGrants;
            junctionConflictDenials += junctionStats.JunctionConflictDenials;
            junctionExitDenials += junctionStats.JunctionExitDenials;
            junctionBusyDenials += junctionStats.JunctionBusyDenials;
            junctionUnknownDenials += junctionStats.JunctionUnknownOccupantDenials;

            if (tick >= options.Warmup) {
                int sample = tick - options.Warmup;
                double policyCost = (policyEnd - policyStart) * MsPerTick;
                double tickCost = (tickEnd - tickStart) * MsPerTick;
                policyMs[sample] = policyCost;
                tickMs[sample] = tickCost;
                combinedMs[sample] = policyCost + tickCost;

                ReadOnlySpan<PoseSnapshot> poses = world.Poses;
                int inView = 0;
                int near = 0;
                int mid = 0;
                int far = 0;
                int stopped = 0;
                int incidents = 0;
                double speedSum = 0;
                float viewRadius = options.ViewRadius;
                float nearRadius = options.RenderNearRadius;
                for (int p = 0; p < poses.Length; p++) {
                    ref readonly PoseSnapshot pose = ref poses[p];
                    if ((pose.Flags & TrafficPoseFlags.CollisionTakeover) != 0) {
                        incidents++;
                    }
                    float d = DistanceXZ(pose.Position, playerPos);
                    if (d <= nearRadius) {
                        near++;
                    } else if (d <= viewRadius) {
                        mid++;
                    } else if (d <= options.RecycleRadius) {
                        far++;
                    }
                    if (d <= viewRadius) {
                        inView++;
                        speedSum += pose.Speed;
                        if (pose.Speed < 0.5f) {
                            stopped++;
                        }
                    }
                }
                viewCount[sample] = inView;
                viewSpeedSum[sample] = inView > 0 ? speedSum / inView : 0;
                viewStopped[sample] = stopped;
                viewIncidents[sample] = incidents;
                activeCount[sample] = world.VehicleCount;
                nearCount[sample] = near;
                midCount[sample] = mid;
                farCount[sample] = far;
            }
        }

        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        double allocatedBytesPerTick = (allocAfter - allocBefore) / (double)totalTicks;

        int violations = world.AuditOverlaps(out float minGap);
        ulong hash = world.ComputeStateHash();

        return new DirectorRow {
            PolicyMax = policyMax,
            Workers = workers,
            Ticks = sampleTicks,
            TotalTicks = totalTicks,
            RouteLength = route.TotalLength,
            PlayerDistanceKm = playerTravelled / 1000.0,
            Teleports = laps,
            Tick = Summary.From(tickMs),
            Policy = Summary.From(policyMs),
            Combined = Summary.From(combinedMs),
            View = Summary.From(IntsToDoubles(viewCount)),
            ViewNear = Summary.From(IntsToDoubles(nearCount)),
            ViewMid = Summary.From(IntsToDoubles(midCount)),
            ViewFar = Summary.From(IntsToDoubles(farCount)),
            Active = Summary.From(IntsToDoubles(activeCount)),
            ViewSpeedMean = Mean(viewSpeedSum),
            ViewStoppedPct = Mean(viewStopped) / Math.Max(1, Mean(viewCount)) * 100.0,
            ViewIncidentsMean = Mean(viewIncidents),
            SpawnPerSecond = policy.SpawnCount / (sampleTicks * Dt),
            RecyclePerSecond = policy.RecycleCount / (sampleTicks * Dt),
            RejectNoSpacePerSecond = policy.RejectNoSpace / (sampleTicks * Dt),
            RejectVisiblePerSecond = policy.RejectVisible / (sampleTicks * Dt),
            PickFailPerSecond = policy.PickFails / (sampleTicks * Dt),
            SpawnRejectedOther = policy.RejectOther,
            IncidentsIssued = policy.IncidentsIssued,
            IncidentsRetainedMax = policy.IncidentsRetainedMax,
            RecycleDistanceCount = policy.RecycleDistanceCount,
            RecycleStuckCount = policy.RecycleStuck,
            RecycleIncidentCount = policy.RecycleIncident,
            RecycleDistanceMean = policy.RecycleDistanceCount > 0 ? policy.RecycleDistanceSum / policy.RecycleDistanceCount : 0,
            RecycleDistanceMax = policy.RecycleDistanceMax,
            IncidentRecycleDistanceMax = policy.IncidentRecycleDistanceMax,
            CellLimitHits = policy.CellLimitHits,
            SpawnAttempts = policy.SpawnAttempts,
            SpawnDistanceBins = policy.SpawnDistanceBins,
            FullPopulationTicks = policy.FullPopulationTicks,
            AllocatedBytesPerTick = allocatedBytesPerTick,
            AuditViolations = violations,
            MinGap = minGap,
            Hash = hash,
            HashMatchesBaseline = true, // recomputed per policy in the gate pass
            JunctionHoldersMax = junctionHoldersMax,
            JunctionGrants = junctionGrants,
            JunctionDenials = junctionDenials,
            JunctionConcurrentGrants = junctionConcurrentGrants,
            JunctionConflictDenials = junctionConflictDenials,
            JunctionExitDenials = junctionExitDenials,
            JunctionBusyDenials = junctionBusyDenials,
            JunctionUnknownDenials = junctionUnknownDenials,
        };
    }

    private static void PrintRow(DirectorRow row) {
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"  cap={row.PolicyMax,5} workers={row.Workers}  active={row.Active.Mean,6:F1}/{row.Active.P95,6:F1}  " +
            $"view={row.View.Mean,5:F1}/{row.View.P95,5:F1}/{row.View.Max,4:F0}  (near={row.ViewNear.Mean,4:F1} " +
            $"mid={row.ViewMid.Mean,5:F1} far={row.ViewFar.Mean,5:F1})  speed={row.ViewSpeedMean,5:F2}m/s " +
            $"stopped={row.ViewStoppedPct,5:F1}%  spawn/s={row.SpawnPerSecond,5:F2} recycle/s={row.RecyclePerSecond,5:F2}  " +
            $"pickFails/s={row.PickFailPerSecond,5:F2} rejNoSpace/s={row.RejectNoSpacePerSecond,5:F2} " +
            $"rejVisible/s={row.RejectVisiblePerSecond,5:F2}"));
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"      tick p50/p95/p99/max={row.Tick.P50,6:F3}/{row.Tick.P95,6:F3}/{row.Tick.P99,6:F3}/{row.Tick.Max,6:F3}ms  " +
            $"policy p95={row.Policy.P95,6:F3}ms  combined p50/p95/p99={row.Combined.P50,6:F3}/{row.Combined.P95,6:F3}/{row.Combined.P99,6:F3}ms  " +
            $"alloc={row.AllocatedBytesPerTick,8:F1}B/tick  audit={row.AuditViolations} minGap={row.MinGap:F3}m  " +
            $"hash=0x{row.Hash:X16} {(row.HashMatchesBaseline ? "eq" : "DIFF")}"));
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"      route={row.PlayerDistanceKm:F2}km teleports={row.Teleports} spawnDistBins=[{string.Join(",", row.SpawnDistanceBins)}] " +
            $"recycles: distance={row.RecycleDistanceCount}(mean~{row.RecycleDistanceMean:F0}m max={row.RecycleDistanceMax:F0}m) " +
            $"stuck={row.RecycleStuckCount} incident={row.RecycleIncidentCount}(maxDist={row.IncidentRecycleDistanceMax:F0}m) " +
            $"incidentsIssued={row.IncidentsIssued} retainedMax={row.IncidentsRetainedMax} " +
            $"spawnAttempts={row.SpawnAttempts} cellLimitHits={row.CellLimitHits} " +
            $"(share={(row.SpawnAttempts > 0 ? 100.0 * row.CellLimitHits / row.SpawnAttempts : 0):F1}%)"));
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"      junctions: grants={row.JunctionGrants} denials={row.JunctionDenials} holdersMax={row.JunctionHoldersMax} " +
            $"concurrentGrants={row.JunctionConcurrentGrants} conflictDenials={row.JunctionConflictDenials} " +
            $"exitDenials={row.JunctionExitDenials} busyDenials={row.JunctionBusyDenials} unknownDenials={row.JunctionUnknownDenials}"));
    }

    // -------------------------------------------------------------------- recommendation

    private static DirectorRecommendation Recommend(List<DirectorRow> rows, DirectorPolicyOptions options) {
        // Baseline rows: one row per policy with the first configured worker count.
        var baseline = new List<DirectorRow>();
        foreach (int policyMax in options.Policies) {
            foreach (DirectorRow row in rows) {
                if (row.PolicyMax == policyMax && row.Workers == options.Workers[0]) {
                    baseline.Add(row);
                    break;
                }
            }
        }

        DirectorRow? best = null;
        string reason = "no policy met the flow/cost targets";
        foreach (DirectorRow row in baseline) {
            bool flowOk = row.View.Mean >= options.TargetViewCars && row.ViewStoppedPct <= options.MaxStoppedPct;
            bool costOk = row.Combined.P95 <= options.MaxTickP95Ms;
            if (flowOk && costOk) {
                best = row;
                reason = string.Create(CultureInfo.InvariantCulture,
                    $"smallest cap with view mean {row.View.Mean:F1} >= {options.TargetViewCars:F1}, " +
                    $"stopped {row.ViewStoppedPct:F1}% <= {options.MaxStoppedPct:F1}%, " +
                    $"combined p95 {row.Combined.P95:F3}ms <= {options.MaxTickP95Ms:F1}ms");
                break;
            }
        }
        if (best is null) {
            DirectorRow fallback = baseline[0];
            foreach (DirectorRow row in baseline) {
                if (row.View.Mean > fallback.View.Mean) {
                    fallback = row;
                }
            }
            best = fallback;
            reason = string.Create(CultureInfo.InvariantCulture,
                $"fallback: cap={fallback.PolicyMax} has the best view mean {fallback.View.Mean:F1} " +
                $"(stopped {fallback.ViewStoppedPct:F1}%, combined p95 {fallback.Combined.P95:F3}ms)");
        }

        // Spawn band: the kernel rejects spawns inside the player visibility radius, so the effective lower
        // bound is max(spawnMin, visibility). If that reject rate is material, recommend lifting the authored
        // bound above the visibility radius instead of burning rejections every tick.
        float effectiveMin = MathF.Max(options.SpawnMinRadius, options.PlayerVisibilityDistance);
        float recommendedMin = options.SpawnMinRadius;
        if (best.RejectVisiblePerSecond > 0.2 * Math.Max(best.SpawnPerSecond, 1e-3)) {
            recommendedMin = MathF.Min(options.SpawnRadius - 20f, options.PlayerVisibilityDistance + 20f);
        }
        // Recycle radius: keep the authored band unless cars are recycled well inside their view; the despawn
        // radius should sit comfortably beyond the largest render/edit radius (220 m) plus a hysteresis margin.
        float recommendedRecycle = options.RecycleRadius;
        if (best.RecycleDistanceCount > 0 && best.RecycleDistanceMean > 0 && best.RecycleDistanceMean < options.ViewRadius + 40f) {
            recommendedRecycle = options.ViewRadius + 80f;
        }
        // Incident retention: enough for the bridge to finish the takeover animation and for the player to see
        // the wreck, and at least the authored value.
        float recommendedIncident = MathF.Max(options.IncidentRetention, best.IncidentRecycleDistanceMax + 50f);

        // Density cap: if the per-cell limit rejects a material share of spawn attempts, the cap is fighting the
        // authored active cap and the effective population stays far below it.
        if (best.SpawnAttempts > 0) {
            double cellShare = 100.0 * best.CellLimitHits / best.SpawnAttempts;
            if (cellShare > 10.0) {
                reason += string.Create(CultureInfo.InvariantCulture,
                    $"; cell cap hit {cellShare:F1}% of spawn attempts (effective population {best.Active.Mean:F1} of {best.PolicyMax})") +
                    " — raise --cell-limit/--cell-size for high caps";
            }
        }

        return new DirectorRecommendation {
            PolicyMax = best.PolicyMax,
            SpawnMin = TrafficMath.Clamp(recommendedMin, options.PlayerVisibilityDistance, options.SpawnRadius - 10f),
            SpawnMax = options.SpawnRadius,
            RecycleDistance = recommendedRecycle,
            IncidentRetention = recommendedIncident,
            EffectiveSpawnMin = effectiveMin,
            Reason = reason,
            ViewMean = best.View.Mean,
            ViewP95 = best.View.P95,
            ViewStoppedPct = best.ViewStoppedPct,
            CombinedP95 = best.Combined.P95,
        };
    }

    // -------------------------------------------------------------------- output

    private static void WriteCsv(DirectorPolicyOptions options, List<DirectorRow> rows, DirectorRecommendation recommendation) {
        var sb = new StringBuilder(4096);
        sb.AppendLine("policy_max,workers,ticks,warmup,seed,player_kmh,spawn_min_m,spawn_max_m,recycle_m," +
                      "incident_retention_m,cell_limit,cell_size_m,view_radius_m,active_mean,active_p95,active_max," +
                      "view_mean,view_p95,view_max,view_near_mean,view_mid_mean,view_far_mean,view_speed_mean," +
                      "view_stopped_pct,view_incidents_mean,spawn_per_s,recycle_per_s,reject_no_space_per_s," +
                      "reject_visible_per_s,pick_fail_per_s,incidents_issued,incidents_retained_max," +
                      "recycle_distance,recycle_stuck,recycle_incident,recycle_distance_mean_m,recycle_distance_max_m," +
                      "incident_recycle_distance_max_m,cell_limit_hits,full_population_ticks,tick_p50_ms,tick_p95_ms," +
                      "tick_p99_ms,tick_max_ms,policy_p95_ms,combined_p50_ms,combined_p95_ms,combined_p99_ms," +
                      "alloc_bytes_per_tick,audit_violations,min_gap_m,hash,route_km,teleports");
        foreach (DirectorRow row in rows) {
            sb.Append(row.PolicyMax).Append(',').Append(row.Workers).Append(',').Append(row.Ticks).Append(',')
              .Append(options.Warmup).Append(',').Append(options.Seed).Append(',')
              .Append(options.PlayerSpeedKmh.ToString("F1", CultureInfo.InvariantCulture)).Append(',')
              .Append(options.SpawnMinRadius.ToString("F1", CultureInfo.InvariantCulture)).Append(',')
              .Append(options.SpawnRadius.ToString("F1", CultureInfo.InvariantCulture)).Append(',')
              .Append(options.RecycleRadius.ToString("F1", CultureInfo.InvariantCulture)).Append(',')
              .Append(options.IncidentRetention.ToString("F1", CultureInfo.InvariantCulture)).Append(',')
              .Append(options.CellLimit).Append(',').Append(options.CellSize.ToString("F1", CultureInfo.InvariantCulture)).Append(',')
              .Append(options.ViewRadius.ToString("F1", CultureInfo.InvariantCulture)).Append(',')
              .Append(F(row.Active.Mean)).Append(',').Append(F(row.Active.P95)).Append(',').Append(F(row.Active.Max)).Append(',')
              .Append(F(row.View.Mean)).Append(',').Append(F(row.View.P95)).Append(',').Append(F(row.View.Max)).Append(',')
              .Append(F(row.ViewNear.Mean)).Append(',').Append(F(row.ViewMid.Mean)).Append(',').Append(F(row.ViewFar.Mean)).Append(',')
              .Append(F(row.ViewSpeedMean)).Append(',').Append(F(row.ViewStoppedPct)).Append(',').Append(F(row.ViewIncidentsMean)).Append(',')
              .Append(F(row.SpawnPerSecond)).Append(',').Append(F(row.RecyclePerSecond)).Append(',')
              .Append(F(row.RejectNoSpacePerSecond)).Append(',').Append(F(row.RejectVisiblePerSecond)).Append(',')
              .Append(F(row.PickFailPerSecond)).Append(',')
              .Append(row.IncidentsIssued).Append(',').Append(row.IncidentsRetainedMax).Append(',')
              .Append(row.RecycleDistanceCount).Append(',').Append(row.RecycleStuckCount).Append(',')
              .Append(row.RecycleIncidentCount).Append(',').Append(F(row.RecycleDistanceMean)).Append(',')
              .Append(F(row.RecycleDistanceMax)).Append(',').Append(F(row.IncidentRecycleDistanceMax)).Append(',')
              .Append(row.CellLimitHits).Append(',').Append(row.FullPopulationTicks).Append(',')
              .Append(F(row.Tick.P50)).Append(',').Append(F(row.Tick.P95)).Append(',').Append(F(row.Tick.P99)).Append(',')
              .Append(F(row.Tick.Max)).Append(',').Append(F(row.Policy.P95)).Append(',')
              .Append(F(row.Combined.P50)).Append(',').Append(F(row.Combined.P95)).Append(',').Append(F(row.Combined.P99)).Append(',')
              .Append(F(row.AllocatedBytesPerTick)).Append(',').Append(row.AuditViolations).Append(',')
              .Append(F(row.MinGap)).Append(',').Append("0x").Append(row.Hash.ToString("X16", CultureInfo.InvariantCulture)).Append(',')
              .Append(F(row.PlayerDistanceKm)).Append(',').Append(row.Teleports)
              .AppendLine();
        }

        sb.AppendLine();
        sb.AppendLine("# recommendation");
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"# policy_max={recommendation.PolicyMax} spawn=[{recommendation.SpawnMin:F0},{recommendation.SpawnMax:F0}]m " +
            $"recycle={recommendation.RecycleDistance:F0}m incident_retention={recommendation.IncidentRetention:F0}m " +
            $"view_mean={recommendation.ViewMean:F1} view_stopped={recommendation.ViewStoppedPct:F1}% " +
            $"combined_p95={recommendation.CombinedP95:F3}ms"));
        EnsureDirectory(options.Out + ".csv");
        File.WriteAllText(options.Out + ".csv", sb.ToString());
        LastRecommendation = recommendation;
    }

    private static void WriteJson(
        DirectorPolicyOptions options,
        List<DirectorRow> rows,
        DirectorRecommendation recommendation,
        bool hashGate,
        bool overlapGate,
        bool costGate) {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true })) {
            writer.WriteStartObject();
            writer.WriteString("tool", "BusDriver.TrafficBench");
            writer.WriteString("mode", "directorpolicy");
            writer.WriteString("machine", $"{Environment.ProcessorCount} logical cores, {Environment.OSVersion}");
            writer.WriteString("graphVersion", rows.Count > 0 ? rows[0].GraphVersion.ToString(CultureInfo.InvariantCulture) : "0");
            writer.WriteNumber("seed", options.Seed);
            writer.WriteStartObject("policy");
            writer.WriteNumber("spawnMinDistance", options.SpawnMinRadius);
            writer.WriteNumber("spawnMaxDistance", options.SpawnRadius);
            writer.WriteNumber("recycleDistance", options.RecycleRadius);
            writer.WriteNumber("incidentRetention", options.IncidentRetention);
            writer.WriteNumber("cellLimit", options.CellLimit);
            writer.WriteNumber("cellSize", options.CellSize);
            writer.WriteNumber("viewRadius", options.ViewRadius);
            writer.WriteNumber("playerSpeedKmh", options.PlayerSpeedKmh);
            writer.WriteNumber("spawnsPerTick", options.SpawnsPerTick);
            writer.WriteNumber("playerVisibilityDistance", options.PlayerVisibilityDistance);
            writer.WriteEndObject();
            writer.WriteStartArray("rows");
            foreach (DirectorRow row in rows) {
                writer.WriteStartObject();
                writer.WriteNumber("policyMax", row.PolicyMax);
                writer.WriteNumber("workers", row.Workers);
                writer.WriteNumber("activeMean", row.Active.Mean);
                writer.WriteNumber("activeP95", row.Active.P95);
                writer.WriteNumber("viewMean", row.View.Mean);
                writer.WriteNumber("viewP95", row.View.P95);
                writer.WriteNumber("viewMax", row.View.Max);
                writer.WriteNumber("viewNearMean", row.ViewNear.Mean);
                writer.WriteNumber("viewMidMean", row.ViewMid.Mean);
                writer.WriteNumber("viewFarMean", row.ViewFar.Mean);
                writer.WriteNumber("viewSpeedMean", row.ViewSpeedMean);
                writer.WriteNumber("viewStoppedPct", row.ViewStoppedPct);
                writer.WriteNumber("viewIncidentsMean", row.ViewIncidentsMean);
                writer.WriteNumber("spawnPerSecond", row.SpawnPerSecond);
                writer.WriteNumber("recyclePerSecond", row.RecyclePerSecond);
                writer.WriteNumber("rejectNoSpacePerSecond", row.RejectNoSpacePerSecond);
                writer.WriteNumber("rejectVisiblePerSecond", row.RejectVisiblePerSecond);
                writer.WriteNumber("pickFailPerSecond", row.PickFailPerSecond);
                writer.WriteNumber("incidentsIssued", row.IncidentsIssued);
                writer.WriteNumber("incidentsRetainedMax", row.IncidentsRetainedMax);
                writer.WriteNumber("recycleDistanceCount", row.RecycleDistanceCount);
                writer.WriteNumber("recycleStuckCount", row.RecycleStuckCount);
                writer.WriteNumber("recycleIncidentCount", row.RecycleIncidentCount);
                writer.WriteNumber("recycleDistanceMean", row.RecycleDistanceMean);
                writer.WriteNumber("recycleDistanceMax", row.RecycleDistanceMax);
                writer.WriteNumber("incidentRecycleDistanceMax", row.IncidentRecycleDistanceMax);
                writer.WriteNumber("cellLimitHits", row.CellLimitHits);
                writer.WriteNumber("tickP50", row.Tick.P50);
                writer.WriteNumber("tickP95", row.Tick.P95);
                writer.WriteNumber("tickP99", row.Tick.P99);
                writer.WriteNumber("tickMax", row.Tick.Max);
                writer.WriteNumber("policyP95", row.Policy.P95);
                writer.WriteNumber("combinedP50", row.Combined.P50);
                writer.WriteNumber("combinedP95", row.Combined.P95);
                writer.WriteNumber("combinedP99", row.Combined.P99);
                writer.WriteNumber("allocatedBytesPerTick", row.AllocatedBytesPerTick);
                writer.WriteNumber("auditViolations", row.AuditViolations);
                writer.WriteNumber("minGapM", row.MinGap);
                writer.WriteString("hash", "0x" + row.Hash.ToString("X16", CultureInfo.InvariantCulture));
                writer.WriteBoolean("hashMatchesBaseline", row.HashMatchesBaseline);
                writer.WriteNumber("routeKm", row.PlayerDistanceKm);
                writer.WriteNumber("teleports", row.Teleports);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteStartObject("gates");
            writer.WriteBoolean("overlap", overlapGate);
            writer.WriteBoolean("hash", hashGate);
            writer.WriteBoolean("cost", costGate);
            writer.WriteEndObject();
            writer.WriteStartObject("recommendation");
            writer.WriteNumber("policyMax", recommendation.PolicyMax);
            writer.WriteNumber("spawnMinDistance", recommendation.SpawnMin);
            writer.WriteNumber("spawnMaxDistance", recommendation.SpawnMax);
            writer.WriteNumber("recycleDistance", recommendation.RecycleDistance);
            writer.WriteNumber("incidentRetention", recommendation.IncidentRetention);
            writer.WriteNumber("effectiveSpawnMinDistance", recommendation.EffectiveSpawnMin);
            writer.WriteString("reason", recommendation.Reason);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        EnsureDirectory(options.Out + ".json");
        File.WriteAllBytes(options.Out + ".json", stream.ToArray());
    }

    private static DirectorRecommendation LastRecommendation = new();

    private static void EnsureDirectory(string filePath) {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (!string.IsNullOrEmpty(dir)) {
            Directory.CreateDirectory(dir);
        }
    }

    private static float WorstMinGap(List<DirectorRow> rows) {
        float worst = float.MaxValue;
        foreach (DirectorRow row in rows) {
            if (row.MinGap < worst) {
                worst = row.MinGap;
            }
        }
        return worst == float.MaxValue ? 0f : worst;
    }

    private static string F(double value) => value.ToString("F4", CultureInfo.InvariantCulture);

    private static double Mean(double[] values) {
        if (values.Length == 0) {
            return 0;
        }
        double sum = 0;
        for (int i = 0; i < values.Length; i++) {
            sum += values[i];
        }
        return sum / values.Length;
    }

    private static double Mean(int[] values) {
        if (values.Length == 0) {
            return 0;
        }
        double sum = 0;
        for (int i = 0; i < values.Length; i++) {
            sum += values[i];
        }
        return sum / values.Length;
    }

    private static double[] IntsToDoubles(int[] values) {
        var result = new double[values.Length];
        for (int i = 0; i < values.Length; i++) {
            result[i] = values[i];
        }
        return result;
    }

    private static float DistanceXZ(in Vec3 a, in Vec3 b) {
        float dx = a.x - b.x;
        float dz = a.z - b.z;
        return MathF.Sqrt(dx * dx + dz * dz);
    }

    // -------------------------------------------------------------------- player route

    private sealed class PlayerRoute {
        private readonly TrafficLaneGraph _graph;
        private readonly int[] _lanes;
        private readonly float[] _start;
        private readonly float[] _lengths;

        private PlayerRoute(TrafficLaneGraph graph, int[] lanes, float[] starts, float[] lengths, float totalLength) {
            _graph = graph;
            _lanes = lanes;
            _start = starts;
            _lengths = lengths;
            TotalLength = totalLength;
        }

        public float TotalLength { get; }

        /// <summary>Forward-reachable length measured from the chosen start lane (diagnostics).</summary>
        public float StartReach { get; private set; }

        /// <summary>Number of spawn-lane candidates probed for the route start (diagnostics).</summary>
        public int ProbedStarts { get; private set; }

        public int LaneCount => _lanes.Length;

        public static PlayerRoute Build(TrafficLaneGraph graph, CleanedGraphSource cleaned, RealMapPlan plan, float requiredLength) {
            // Longest-route construction: repeat "BFS to the farthest reachable lane, then walk that path".
            // A naive greedy successor walk stalls after a handful of lanes because PDD continuations are short
            // and often branch into one-way stubs; the player would then lap a 1 km loop and the moving window
            // would see only a fraction of the map.
            const int MaxSegmentLanes = 40000;
            const float MaxSegmentLength = 25000f;
            var lanes = new List<int>(8192);
            var lengths = new List<float>(8192);
            float total = 0;
            int current = plan.SpawnLanes[0];
            int previous = -1;
            var queue = new Queue<int>(MaxSegmentLanes);
            var parent = new Dictionary<int, int>(MaxSegmentLanes);
            var accumulated = new Dictionary<int, float>(MaxSegmentLanes);
            var path = new List<int>(MaxSegmentLanes);

            // Pick the start lane with the largest forward-reachable length: PDD lanes are directed, so a lane
            // sitting near the end of a one-way chain only reaches a tiny sub-graph even when it belongs to the
            // largest undirected component.
            int bestStart = current;
            float bestReach = -1f;
            int probed = 0;
            int probeStride = Math.Max(1, plan.SpawnLanes.Length / 96);
            for (int p = 0; p < plan.SpawnLanes.Length; p += probeStride) {
                int candidate = plan.SpawnLanes[p];
                if ((uint)candidate >= (uint)graph.LaneCount || !cleaned.Keep[candidate]) {
                    continue;
                }
                probed++;
                float reach = ProbeForwardReach(graph, cleaned, candidate, 20000, 20000f, queue, parent, accumulated);
                if (reach > bestReach) {
                    bestReach = reach;
                    bestStart = candidate;
                }
            }
            current = bestStart;
            previous = -1;
            for (int segment = 0; segment < 128 && total < requiredLength; segment++) {
                if ((uint)current >= (uint)graph.LaneCount || !cleaned.Keep[current]) {
                    break;
                }
                int farthest = current;
                float farthestDistance = 0f;
                queue.Clear();
                parent.Clear();
                accumulated.Clear();
                queue.Enqueue(current);
                parent[current] = -1;
                accumulated[current] = 0f;
                int expanded = 0;
                while (queue.Count > 0 && expanded < MaxSegmentLanes) {
                    int lane = queue.Dequeue();
                    expanded++;
                    float distance = accumulated[lane];
                    if (distance > farthestDistance) {
                        farthestDistance = distance;
                        farthest = lane;
                    }
                    if (distance >= MaxSegmentLength) {
                        continue;
                    }
                    cleaned.GetSuccessors(lane, out ReadOnlySpan<int> successors);
                    for (int k = 0; k < successors.Length; k++) {
                        int next = successors[k];
                        if ((uint)next >= (uint)graph.LaneCount || !cleaned.Keep[next] || next == lane || next == previous) {
                            continue;
                        }
                        if (parent.ContainsKey(next)) {
                            continue;
                        }
                        if (!graph.TryGetLane(next, out Lane nextInfo)) {
                            continue;
                        }
                        parent[next] = lane;
                        accumulated[next] = distance + nextInfo.Length;
                        queue.Enqueue(next);
                    }
                }
                // Reconstruct the path from the farthest lane back to the segment origin.
                path.Clear();
                int walk = farthest;
                while (walk >= 0) {
                    path.Add(walk);
                    walk = parent[walk];
                }
                path.Reverse();
                if (path.Count == 0) {
                    break;
                }
                for (int i = 0; i < path.Count; i++) {
                    int lane = path[i];
                    if (!graph.TryGetLane(lane, out Lane info)) {
                        continue;
                    }
                    lanes.Add(lane);
                    lengths.Add(info.Length);
                    total += info.Length;
                    if (total >= requiredLength) {
                        break;
                    }
                }
                previous = path.Count >= 2 ? path[^2] : -1;
                current = path[^1];
            }

            if (lanes.Count == 0) {
                PlayerRoute empty = new(graph, [], [], [], 0f);
                empty.StartReach = bestReach;
                empty.ProbedStarts = probed;
                return empty;
            }
            var starts = new float[lanes.Count];
            float cursor = 0;
            for (int i = 0; i < lanes.Count; i++) {
                starts[i] = cursor;
                cursor += lengths[i];
            }
            PlayerRoute route = new(graph, lanes.ToArray(), starts, lengths.ToArray(), cursor);
            route.StartReach = bestReach;
            route.ProbedStarts = probed;
            return route;
        }

        /// <summary>Forward-reachable length from <paramref name="start"/>, capped by nodes / total length.</summary>
        private static float ProbeForwardReach(
            TrafficLaneGraph graph,
            CleanedGraphSource cleaned,
            int start,
            int maxNodes,
            float maxLength,
            Queue<int> queue,
            Dictionary<int, int> parent,
            Dictionary<int, float> accumulated) {
            queue.Clear();
            parent.Clear();
            accumulated.Clear();
            queue.Enqueue(start);
            parent[start] = -1;
            accumulated[start] = 0f;
            float farthest = 0f;
            int expanded = 0;
            while (queue.Count > 0 && expanded < maxNodes) {
                int lane = queue.Dequeue();
                expanded++;
                float distance = accumulated[lane];
                if (distance > farthest) {
                    farthest = distance;
                }
                if (distance >= maxLength) {
                    continue;
                }
                cleaned.GetSuccessors(lane, out ReadOnlySpan<int> successors);
                for (int k = 0; k < successors.Length; k++) {
                    int next = successors[k];
                    if ((uint)next >= (uint)graph.LaneCount || !cleaned.Keep[next] || next == lane) {
                        continue;
                    }
                    if (parent.ContainsKey(next) || !graph.TryGetLane(next, out Lane info)) {
                        continue;
                    }
                    parent[next] = lane;
                    accumulated[next] = distance + info.Length;
                    queue.Enqueue(next);
                }
            }
            return farthest;
        }

        public Vec3 PositionAt(float travelled, out Vec3 forward, out int lane, out float s) {
            float distance = travelled % TotalLength;
            if (distance < 0) {
                distance += TotalLength;
            }
            int index = Array.BinarySearch(_start, distance);
            if (index < 0) {
                index = ~index - 1;
            }
            if (index < 0) {
                index = 0;
            }
            if (index >= _lanes.Length) {
                index = _lanes.Length - 1;
            }
            lane = _lanes[index];
            float local = distance - _start[index];
            s = TrafficMath.Clamp(local, 0f, _lengths[index]);
            if (_graph.TryGetFrame(lane, s, out LaneFrame frame)) {
                forward = frame.Forward;
                return frame.Position;
            }
            forward = new Vec3(0f, 0f, 1f);
            return new Vec3(0f, 0f, 0f);
        }
    }

    // -------------------------------------------------------------------- director policy

    private sealed class DirectorPolicy {
        private const float VehicleLength = 4.5f;
        private const float VehicleWidth = 1.9f;
        private const float VehicleHeight = 1.5f;
        private const float MinLongitudinalGap = 6.5f;
        private const float MinLateralGap = 2.4f;

        private readonly TrafficWorld _world;
        private readonly LaneTable _lanes;
        private readonly DirectorPolicyOptions _options;
        private readonly int _policyMax;
        private readonly bool[] _spawnable;
        private readonly bool[] _laneBusy;
        private readonly int[] _laneScratch = new int[8192];
        private readonly Dictionary<long, int> _cellCounts = new();
        private readonly Dictionary<int, float> _stuck = new();
        private readonly List<SeedCandidate> _candidates = new(2048);
        private readonly List<PendingPlacement> _pending = new(16);
        private readonly IncidentRequest[] _incidents = new IncidentRequest[32];
        private ulong _rng;
        private double _incidentAccumulator;

        public DirectorPolicy(TrafficWorld world, DirectorPolicyOptions options, int policyMax, bool[] spawnable) {
            _world = world;
            _lanes = world.Lanes;
            _options = options;
            _policyMax = policyMax;
            _spawnable = spawnable;
            _laneBusy = new bool[_lanes.LaneCount];
            _rng = TrafficRng.Seed(options.Seed, policyMax, 1);
            SpawnDistanceBins = new int[6];
        }

        public int DespawnCount => 0;

        public IncidentRequest[] IncidentBuffer => _incidents;

        public int IncidentCount { get; private set; }

        public int SpawnCount { get; private set; }

        public int RecycleCount => RecycleDistance + RecycleStuck + RecycleIncident;

        public int RecycleDistance { get; private set; }

        public int RecycleDistanceCount => RecycleDistance;

        public int RecycleStuck { get; private set; }

        public int RecycleIncident { get; private set; }

        public double RecycleDistanceSum { get; private set; }

        public float RecycleDistanceMax { get; private set; }

        public float IncidentRecycleDistanceMax { get; private set; }

        public int RejectNoSpace { get; private set; }

        public int RejectVisible { get; private set; }

        public int RejectOther { get; private set; }

        public int PickFails { get; private set; }

        public int IncidentsIssued { get; private set; }

        public int IncidentsRetainedMax { get; private set; }

        public int CellLimitHits { get; private set; }

        public int SpawnAttempts { get; private set; }

        public int FullPopulationTicks { get; private set; }

        public int[] SpawnDistanceBins { get; }

        public void PrepareTick(in Vec3 playerPos, in Vec3 playerForward, float dt) {
            IncidentCount = 0;
            _pending.Clear();
            Array.Fill(_laneBusy, false);
            _cellCounts.Clear();

            ReadOnlySpan<PoseSnapshot> poses = _world.Poses;
            int nearestSerial = -1;
            int nearestGeneration = 0;
            float nearestDistance = float.MaxValue;
            int incidentNow = 0;
            float recycleRadius = _options.RecycleRadius;
            float viewRadius = _options.ViewRadius;
            for (int p = 0; p < poses.Length; p++) {
                ref readonly PoseSnapshot pose = ref poses[p];
                float distance = DistanceXZ(pose.Position, playerPos);
                if ((uint)pose.LaneId < (uint)_laneBusy.Length) {
                    _laneBusy[pose.LaneId] = true;
                }
                AddCell(pose.Position);
                var id = new TrafficId(pose.Id, pose.Generation);
                bool incident = (pose.Flags & TrafficPoseFlags.CollisionTakeover) != 0;
                if (incident) {
                    incidentNow++;
                    if (distance > _options.IncidentRetention) {
                        if (_world.RequestDespawn(id)) {
                            RecycleIncident++;
                            if (distance > IncidentRecycleDistanceMax) {
                                IncidentRecycleDistanceMax = distance;
                            }
                            _stuck.Remove(pose.Id);
                        }
                    }
                    continue;
                }
                if (distance > recycleRadius) {
                    if (_world.RequestDespawn(id)) {
                        RecycleDistance++;
                        RecycleDistanceSum += distance;
                        if (distance > RecycleDistanceMax) {
                            RecycleDistanceMax = distance;
                        }
                        _stuck.Remove(pose.Id);
                    }
                    continue;
                }
                if (distance <= viewRadius && pose.Speed < 0.2f) {
                    _stuck.TryGetValue(pose.Id, out float stuck);
                    stuck += dt;
                    _stuck[pose.Id] = stuck;
                    if (stuck > _options.StuckDespawnSeconds && distance > 90f) {
                        if (_world.RequestDespawn(id)) {
                            RecycleStuck++;
                            _stuck.Remove(pose.Id);
                        }
                    }
                } else {
                    _stuck.Remove(pose.Id);
                }
                if (distance < nearestDistance) {
                    nearestDistance = distance;
                    nearestSerial = pose.Id;
                    nearestGeneration = pose.Generation;
                }
            }
            if (incidentNow > IncidentsRetainedMax) {
                IncidentsRetainedMax = incidentNow;
            }

            if (_options.IncidentsPerMinute > 0 && nearestSerial >= 0 && IncidentCount < _incidents.Length) {
                _incidentAccumulator += _options.IncidentsPerMinute / 60.0 * dt;
                if (_incidentAccumulator >= 1.0) {
                    _incidentAccumulator -= 1.0;
                    _incidents[IncidentCount++] = new IncidentRequest {
                        Id = new TrafficId(nearestSerial, nearestGeneration),
                        ImpactSpeed = 9f,
                    };
                    IncidentsIssued++;
                }
            }

            TrySpawn(playerPos, playerForward);
        }

        private void TrySpawn(in Vec3 playerPos, in Vec3 playerForward) {
            if (_world.VehicleCount >= _policyMax) {
                FullPopulationTicks++;
                return;
            }
            float pad = _options.SpawnRadius + 80f;
            int collected = _lanes.CollectLanes(
                playerPos.x - pad, playerPos.z - pad, playerPos.x + pad, playerPos.z + pad, _laneScratch);
            if (collected == 0) {
                PickFails++;
                return;
            }
            int spawned = 0;
            int attempts = 0;
            int maxAttempts = Math.Max(4, _options.SpawnsPerTick * 8);
            while (spawned < _options.SpawnsPerTick && attempts < maxAttempts) {
                attempts++;
                SpawnAttempts++;
                if (_world.VehicleCount >= _policyMax) {
                    return;
                }
                int pick = TrafficRng.RangeInt(ref _rng, 0, collected);
                int lane = _laneScratch[pick];
                if ((uint)lane >= (uint)_spawnable.Length || !_spawnable[lane] || _laneBusy[lane]) {
                    PickFails++;
                    continue;
                }
                int laneLength = _lanes.LaneCount;
                if ((uint)lane >= (uint)laneLength || _lanes.LaneLength[lane] < VehicleLength + 4f) {
                    PickFails++;
                    continue;
                }
                if (!_lanes.TryProject(lane, playerPos, out float playerS, out _, out _)) {
                    PickFails++;
                    continue;
                }
                float bandDistance = (_options.SpawnMinRadius + _options.SpawnRadius) * 0.5f;
                float sMin = VehicleLength * 0.5f + 0.5f;
                float sMax = _lanes.LaneLength[lane] - VehicleLength * 0.5f - 0.5f;
                if (sMax <= sMin) {
                    PickFails++;
                    continue;
                }
                bool found = false;
                float bestS = 0f;
                float bestError = float.MaxValue;
                for (int direction = 0; direction < 2; direction++) {
                    float candidateS = direction == 0 ? playerS + bandDistance : playerS - bandDistance;
                    candidateS = TrafficMath.Clamp(candidateS, sMin, sMax);
                    if (!_lanes.TryGetFrame(lane, candidateS, out Vec3 point, out _)) {
                        continue;
                    }
                    float worldDistance = DistanceXZ(point, playerPos);
                    if (worldDistance < _options.SpawnMinRadius * 0.9f ||
                        worldDistance > _options.SpawnRadius * 1.05f) {
                        continue;
                    }
                    float error = MathF.Abs(worldDistance - bandDistance);
                    if (error < bestError) {
                        bestError = error;
                        bestS = candidateS;
                        found = true;
                    }
                }
                if (!found) {
                    PickFails++;
                    continue;
                }
                if (!_lanes.TryGetFrame(lane, bestS, out Vec3 center, out Vec3 forward)) {
                    PickFails++;
                    continue;
                }
                if (CellCount(center) >= _options.CellLimit) {
                    CellLimitHits++;
                    continue;
                }
                if (!Spaced(center, forward)) {
                    PickFails++;
                    continue;
                }
                float speed = MathF.Min(_lanes.LaneSpeedLimit[lane], 12f) * 0.9f;
                if (speed < 2f) {
                    speed = 2f;
                }
                SpawnRequest request = SpawnRequest.Create(lane, bestS, speed);
                request.Length = VehicleLength;
                request.Width = VehicleWidth;
                request.Height = VehicleHeight;
                request.MinGap = 2f;
                request.AllowVisible = false;
                request.SkipGapCheck = false;
                int serial = _world.Spawn(request);
                if (serial >= 0) {
                    spawned++;
                    SpawnCount++;
                    _laneBusy[lane] = true;
                    AddCell(center);
                    _pending.Add(new PendingPlacement(center, forward));
                    RecordSpawnDistance(DistanceXZ(center, playerPos));
                } else if (serial == -3) {
                    RejectNoSpace++;
                } else if (serial == -4) {
                    RejectVisible++;
                } else {
                    RejectOther++;
                }
            }
        }

        private void RecordSpawnDistance(float distance) {
            int bin = (int)((distance - _options.SpawnMinRadius) / 30f);
            if (bin < 0) {
                bin = 0;
            }
            if (bin >= SpawnDistanceBins.Length) {
                bin = SpawnDistanceBins.Length - 1;
            }
            SpawnDistanceBins[bin]++;
        }

        private void AddCell(in Vec3 position) {
            long key = CellKey(position);
            _cellCounts.TryGetValue(key, out int count);
            _cellCounts[key] = count + 1;
        }

        private int CellCount(in Vec3 position) {
            return _cellCounts.TryGetValue(CellKey(position), out int count) ? count : 0;
        }

        private long CellKey(in Vec3 position) {
            long x = (long)MathF.Floor(position.x / _options.CellSize);
            long z = (long)MathF.Floor(position.z / _options.CellSize);
            return (x << 32) ^ (uint)z;
        }

        private bool Spaced(in Vec3 center, in Vec3 forward) {
            // Same OBB approximation the director uses: reject when a candidate sits within the longitudinal
            // and the lateral separation thresholds of an already placed body.
            ReadOnlySpan<PoseSnapshot> poses = _world.Poses;
            for (int p = 0; p < poses.Length; p++) {
                ref readonly PoseSnapshot pose = ref poses[p];
                if (Conflicts(center, forward, pose.Position)) {
                    return false;
                }
            }
            for (int p = 0; p < _pending.Count; p++) {
                if (Conflicts(center, forward, _pending[p].Position)) {
                    return false;
                }
            }
            return true;
        }

        private static bool Conflicts(in Vec3 center, in Vec3 forward, in Vec3 other) {
            Vec3 delta = TrafficVec.Sub(other, center);
            float longitudinal = MathF.Abs(TrafficVec.Dot(delta, forward));
            if (longitudinal >= MinLongitudinalGap) {
                return false;
            }
            Vec3 right = TrafficVec.RightFromForward(forward, TrafficVec.WorldUp);
            float lateral = MathF.Abs(TrafficVec.Dot(delta, right));
            return lateral < MinLateralGap;
        }

        private readonly struct SeedCandidate {
            public readonly int Lane;
            public readonly float S;

            public SeedCandidate(int lane, float s) {
                Lane = lane;
                S = s;
            }
        }

        private readonly struct PendingPlacement {
            public readonly Vec3 Position;
            public readonly Vec3 Forward;

            public PendingPlacement(Vec3 position, Vec3 forward) {
                Position = position;
                Forward = forward;
            }
        }
    }

    // -------------------------------------------------------------------- row / summary data

    private readonly struct Summary {
        public readonly double Mean;
        public readonly double P50;
        public readonly double P95;
        public readonly double P99;
        public readonly double Max;

        private Summary(double mean, double p50, double p95, double p99, double max) {
            Mean = mean;
            P50 = p50;
            P95 = p95;
            P99 = p99;
            Max = max;
        }

        public static Summary From(double[] values) {
            if (values.Length == 0) {
                return default;
            }
            var sorted = new double[values.Length];
            Array.Copy(values, sorted, values.Length);
            Array.Sort(sorted);
            double sum = 0;
            for (int i = 0; i < values.Length; i++) {
                sum += values[i];
            }
            return new Summary(sum / values.Length, Percentile(sorted, 0.50), Percentile(sorted, 0.95),
                Percentile(sorted, 0.99), sorted[^1]);
        }

        private static double Percentile(double[] sorted, double p) {
            if (sorted.Length == 0) {
                return 0;
            }
            double index = p * (sorted.Length - 1);
            int low = (int)Math.Floor(index);
            int high = (int)Math.Ceiling(index);
            if (low == high) {
                return sorted[low];
            }
            double weight = index - low;
            return sorted[low] * (1 - weight) + sorted[high] * weight;
        }
    }

    private sealed class DirectorRow {
        public int PolicyMax;
        public int Workers;
        public int Ticks;
        public int TotalTicks;
        public float RouteLength;
        public double PlayerDistanceKm;
        public int Teleports;
        public string GraphVersion = string.Empty;
        public Summary Tick;
        public Summary Policy;
        public Summary Combined;
        public Summary View;
        public Summary ViewNear;
        public Summary ViewMid;
        public Summary ViewFar;
        public Summary Active;
        public double ViewSpeedMean;
        public double ViewStoppedPct;
        public double ViewIncidentsMean;
        public double SpawnPerSecond;
        public double RecyclePerSecond;
        public double RejectNoSpacePerSecond;
        public double RejectVisiblePerSecond;
        public double PickFailPerSecond;
        public int SpawnRejectedOther;
        public int IncidentsIssued;
        public int IncidentsRetainedMax;
        public int RecycleDistanceCount;
        public int RecycleStuckCount;
        public int RecycleIncidentCount;
        public double RecycleDistanceMean;
        public float RecycleDistanceMax;
        public float IncidentRecycleDistanceMax;
        public int CellLimitHits;
        public int SpawnAttempts;
        public int FullPopulationTicks;
        public double AllocatedBytesPerTick;
        public int AuditViolations;
        public int JunctionHoldersMax;
        public int JunctionGrants;
        public int JunctionDenials;
        public int JunctionConcurrentGrants;
        public int JunctionConflictDenials;
        public int JunctionExitDenials;
        public int JunctionBusyDenials;
        public int JunctionUnknownDenials;
        public float MinGap;
        public ulong Hash;
        public bool HashMatchesBaseline;
        public int[] SpawnDistanceBins = [];
    }

    private sealed class DirectorRecommendation {
        public int PolicyMax;
        public float SpawnMin;
        public float SpawnMax;
        public float RecycleDistance;
        public float IncidentRetention;
        public float EffectiveSpawnMin;
        public string Reason = string.Empty;
        public double ViewMean;
        public double ViewP95;
        public double ViewStoppedPct;
        public double CombinedP95;
    }

    // -------------------------------------------------------------------- options

    private sealed class DirectorPolicyOptions {
        public const string Usage = """
            usage: BusDriver.TrafficBench --directorpolicy [options]

            Runs the P4 director population policy on the real baked lane graph with a virtual player moving
            along the map at 50-60 km/h. Reports how many cars the player actually sees, how they flow, what
            the spawn/recycle churn costs, and recommends the director defaults.

              --policies 120,200,500   active vehicle caps to compare (default 120,200,500)
              --workers 1,4            job executor worker counts to compare (default 1,4)
              --ticks 36000            sampled ticks (default 36000 = 20 simulated minutes at 30 Hz)
              --warmup 1200            warmup ticks before sampling (default 1200)
              --seed 0x5EED1234        deterministic seed (default 0x5EED1234)
              --player-kmh 55          virtual player speed (default 55 km/h = 50-60 km/h target)
              --spawn-min 120          spawn band inner radius (m, default 120)
              --spawn-max 220          spawn band outer radius (m, default 220)
              --recycle-distance 300   recycle radius for normal cars (m, default 300)
              --incident-retention 600 keep incident cars until this distance (m, default 600)
              --visibility 150         core visibility radius that forbids spawning (m, default 150)
              --view-radius 220        radius used for the "player perceives" statistics (m, default 220)
              --render-near 70         near render tier radius for the breakdown (m, default 70)
              --cell-size 200          population cell size for the density cap (m, default 200)
              --cell-limit 8           max cars per cell (default 8)
              --spawns-per-tick 4      spawn budget per tick (default 4)
              --incidents-per-minute 2 injected accident (collision takeover) rate (default 2, 0 disables)
              --stuck-seconds 20       recycle a stuck car after this long (default 20)
              --max-tick-p95-ms 2.0    per-tick (director + core) p95 budget (default 2.0)
              --target-view-cars 6     desired mean cars inside --view-radius (default 6)
              --max-stopped-pct 40     max share of stopped cars inside the view (default 40)
              --no-stage-timing        disable core per-stage timing
              --out bench-output/director-policy   CSV/JSON output path (default bench-output/director-policy)
              --help                   print this help

            exit codes: 0 gates pass, 1 gate failure, 2 bad arguments
            """;

        public int[] Policies = [120, 200, 500];
        public int[] Workers = [1, 4];
        public int Ticks = 36000;
        public int Warmup = 1200;
        public int Seed = 0x5EED_1234;
        public float PlayerSpeedKmh = 55f;
        public float SpawnMinRadius = 120f;
        public float SpawnRadius = 220f;
        public float RecycleRadius = 300f;
        public float IncidentRetention = 600f;
        public float PlayerVisibilityDistance = 150f;
        public float ViewRadius = 220f;
        public float RenderNearRadius = 70f;
        public float CellSize = 200f;
        public int CellLimit = 8;
        public int SpawnsPerTick = 4;
        public float IncidentsPerMinute = 2f;
        public float StuckDespawnSeconds = 20f;
        public double MaxTickP95Ms = 2.0;
        public double TargetViewCars = 6;
        public double MaxStoppedPct = 40;
        public bool StageTiming = true;
        public string Out = "bench-output/director-policy";
        public bool Help;

        public static DirectorPolicyOptions Parse(string[] args) {
            var options = new DirectorPolicyOptions();
            for (int i = 0; i < args.Length; i++) {
                string arg = args[i];
                switch (arg) {
                    case "--directorpolicy":
                    case "--director-policy":
                        break;
                    case "--help":
                    case "-h":
                        options.Help = true;
                        break;
                    case "--policies":
                        options.Policies = ParseInts(Next(args, ref i, arg), arg);
                        break;
                    case "--workers":
                        options.Workers = ParseInts(Next(args, ref i, arg), arg);
                        break;
                    case "--ticks":
                        options.Ticks = ParseInt(Next(args, ref i, arg), arg, 1);
                        break;
                    case "--warmup":
                        options.Warmup = ParseInt(Next(args, ref i, arg), arg, 0);
                        break;
                    case "--seed":
                        options.Seed = ParseSeed(Next(args, ref i, arg), arg);
                        break;
                    case "--player-kmh":
                        options.PlayerSpeedKmh = ParseFloat(Next(args, ref i, arg), arg, 1f);
                        break;
                    case "--spawn-min":
                        options.SpawnMinRadius = ParseFloat(Next(args, ref i, arg), arg, 0f);
                        break;
                    case "--spawn-max":
                        options.SpawnRadius = ParseFloat(Next(args, ref i, arg), arg, 1f);
                        break;
                    case "--recycle-distance":
                        options.RecycleRadius = ParseFloat(Next(args, ref i, arg), arg, 1f);
                        break;
                    case "--incident-retention":
                        options.IncidentRetention = ParseFloat(Next(args, ref i, arg), arg, 1f);
                        break;
                    case "--visibility":
                        options.PlayerVisibilityDistance = ParseFloat(Next(args, ref i, arg), arg, 0f);
                        break;
                    case "--view-radius":
                        options.ViewRadius = ParseFloat(Next(args, ref i, arg), arg, 1f);
                        break;
                    case "--render-near":
                        options.RenderNearRadius = ParseFloat(Next(args, ref i, arg), arg, 0f);
                        break;
                    case "--cell-size":
                        options.CellSize = ParseFloat(Next(args, ref i, arg), arg, 1f);
                        break;
                    case "--cell-limit":
                        options.CellLimit = ParseInt(Next(args, ref i, arg), arg, 0);
                        break;
                    case "--spawns-per-tick":
                        options.SpawnsPerTick = ParseInt(Next(args, ref i, arg), arg, 0);
                        break;
                    case "--incidents-per-minute":
                        options.IncidentsPerMinute = ParseFloat(Next(args, ref i, arg), arg, 0f);
                        break;
                    case "--stuck-seconds":
                        options.StuckDespawnSeconds = ParseFloat(Next(args, ref i, arg), arg, 0f);
                        break;
                    case "--max-tick-p95-ms":
                        options.MaxTickP95Ms = Math.Max(0, ParseFloat(Next(args, ref i, arg), arg, 0f));
                        break;
                    case "--target-view-cars":
                        options.TargetViewCars = Math.Max(0, ParseFloat(Next(args, ref i, arg), arg, 0f));
                        break;
                    case "--max-stopped-pct":
                        options.MaxStoppedPct = Math.Max(0, ParseFloat(Next(args, ref i, arg), arg, 0f));
                        break;
                    case "--no-stage-timing":
                        options.StageTiming = false;
                        break;
                    case "--out":
                        options.Out = Next(args, ref i, arg);
                        break;
                    default:
                        throw new ArgumentException($"unknown argument: {arg}");
                }
            }
            if (options.Policies.Length == 0) {
                throw new ArgumentException("--policies must not be empty");
            }
            if (options.Workers.Length == 0) {
                throw new ArgumentException("--workers must not be empty");
            }
            if (options.SpawnRadius <= options.SpawnMinRadius) {
                throw new ArgumentException("--spawn-max must be greater than --spawn-min");
            }
            if (options.RecycleRadius <= options.SpawnRadius) {
                throw new ArgumentException("--recycle-distance must be greater than --spawn-max");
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
            if (parts.Length == 0) {
                throw new ArgumentException($"no values for {name}");
            }
            var values = new int[parts.Length];
            for (int i = 0; i < parts.Length; i++) {
                if (!int.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out values[i]) || values[i] <= 0) {
                    throw new ArgumentException($"invalid integer '{parts[i]}' for {name}");
                }
            }
            return values;
        }

        private static int ParseInt(string value, string name, int min) {
            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) || parsed < min) {
                throw new ArgumentException($"invalid integer '{value}' for {name} (min {min})");
            }
            return parsed;
        }

        private static float ParseFloat(string value, string name, float min) {
            if (!float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed) || parsed < min) {
                throw new ArgumentException($"invalid float '{value}' for {name} (min {min})");
            }
            return parsed;
        }

        private static int ParseSeed(string value, string name) {
            string text = value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? value[2..] : value;
            NumberStyles style = value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? NumberStyles.HexNumber
                : NumberStyles.Integer;
            if (!int.TryParse(text, style, CultureInfo.InvariantCulture, out int parsed)) {
                throw new ArgumentException($"invalid seed '{value}' for {name}");
            }
            return parsed;
        }
    }
}
