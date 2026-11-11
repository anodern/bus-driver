using System;
using System.Diagnostics;
using BusDriver.Core;
using BusDriver.Core.traffic.simulation;

namespace BusDriver.Smoke;

/// <summary>
/// P2 integration coverage: cross-lane occupancy, stop line / red signal, junction mutex, blocked
/// exit, sudden obstacle, incident latching, stale events after swap-remove, and the 500-vehicle
/// 20-minute soak run. Numeric details are printed for every check.
/// </summary>
internal static partial class TrafficSimulationTests {
    private static void RunIntegrationTests() {
        TestCrossLaneSpan();
        TestRedLightGate();
        TestJunctionConflictTable();
        TestJunctionConcurrency();
        TestJunctionSameMovementFollow();
        TestCrossingJunctionConflict();
        TestJunctionNoStopAb();
        TestExitBlocked();
        TestSuddenObstacle();
        TestIncidentLatch();
        TestIncidentRejoin();
        TestStaleEventAfterSwapRemove();
        TestLongRun500();
    }

    // ------------------------------------------------------------------ helpers

    private static TrafficId HandleOf(TrafficWorld world, int serialId) {
        if (!world.TryGetId(serialId, out TrafficId id)) {
            throw new InvalidOperationException($"serial {serialId} not found");
        }
        return id;
    }

    private static bool TrySlotOf(TrafficWorld world, int serialId, out int slot) {
        slot = -1;
        return world.TryGetId(serialId, out TrafficId id) && world.Vehicles.TryFind(id, out slot);
    }

    private static int MaxLaneReached(TrafficWorld world, int serialId) {
        return TrySlotOf(world, serialId, out int slot) ? world.Vehicles.FrontLane[slot] : -1;
    }

    // ------------------------------------------------------------------ cross lane

    private static void TestCrossLaneSpan() {
        Console.WriteLine("[cross-lane-span]");
        TrafficWorld world = new(SyntheticGraphs.Chain(3, 100f), NewSettings());
        // 12 m bus spawns with its front bumper exactly on the lane 0 -> 1 boundary.
        int bus = SpawnAt(world, 0, 94f, 12f, 12f);
        int carA = SpawnAt(world, 0, 75f, 12f);
        int carB = SpawnAt(world, 0, 55f, 12f);
        TrafficTickInput input = TrafficTickInput.Create();

        bool observedSpan = false;
        bool observedLane1 = false;
        int violations = 0;
        int gapViolations = 0;
        float worstGap = float.PositiveInfinity;
        for (int tick = 0; tick < 120; tick++) {
            Step(world, tick, ref input);
            violations += world.AuditOverlaps(out _);
            if (!TrySlotOf(world, bus, out int busSlot)) {
                continue;
            }
            int busLane = world.Vehicles.FrontLane[busSlot];
            float busFront = world.Vehicles.FrontS[busSlot];
            if (busLane == 1) {
                observedLane1 = true;
                if (busFront - 12f < 0f) {
                    observedSpan = true;
                }
            }
            // While the bus tail is still in lane 0 the follower front must stay behind it.
            if (busLane == 1) {
                float tailInLane0 = 100f + busFront - 12f;
                if (TrySlotOf(world, carA, out int carSlot) && world.Vehicles.FrontLane[carSlot] == 0) {
                    float gap = tailInLane0 - 2f - world.Vehicles.FrontS[carSlot];
                    if (gap < worstGap) {
                        worstGap = gap;
                    }
                    if (gap < -0.05f) {
                        gapViolations++;
                    }
                }
            }
        }

        (_, float busSpeed, _) = LeadState(world, bus);
        (_, float carSpeed, _) = LeadState(world, carA);
        Check("bus-into-lane1", observedLane1, "front lane advanced across the 100 m seam");
        Check("tail-spans-seam", observedSpan, "bus body occupied two lanes at once");
        Check("seam-gap-kept", gapViolations == 0, $"violations={gapViolations} worstGap={worstGap:F2}");
        Check("no-overlap", violations == 0, $"violations={violations}");
        Check("cross-lane-following", carSpeed > 5f && busSpeed > 5f, $"vBus={busSpeed:F2} vCar={carSpeed:F2}");
        _ = carB;
    }

    // ------------------------------------------------------------------ junction

    private static void TestRedLightGate() {
        Console.WriteLine("[red-light-gate]");
        TrafficSimSettings settings = NewSettings();
        settings.MaxVehicles = 32;
        TrafficWorld world = new(SyntheticGraphs.CrossJunction(120f, 14f, 200f), settings);
        int car = SpawnAt(world, 0, 80f, 15f);
        TrafficTickInput input = TrafficTickInput.Create();
        JunctionSignal[] signals = { new() { JunctionId = 900, State = JunctionSignalState.Stop } };
        input.Signals = signals;
        input.SignalCount = 1;

        int grants = 0;
        for (int tick = 0; tick < 300; tick++) {
            grants += Step(world, tick, ref input).Stats.JunctionGrants;
        }
        (_, float stoppedSpeed, float stoppedFront) = LeadState(world, car);
        Check("red-stops-before-line", stoppedSpeed < 0.3f && stoppedFront <= 120.5f && stoppedFront >= 118f,
            $"v={stoppedSpeed:F3} frontS={stoppedFront:F2} laneEnd=120");
        Check("red-no-grant", grants == 0, $"grants={grants}");

        signals[0] = new JunctionSignal { JunctionId = 900, State = JunctionSignalState.Allow };
        int allowGrants = 0;
        int maxLane = 0;
        for (int tick = 300; tick < 900; tick++) {
            allowGrants += Step(world, tick, ref input).Stats.JunctionGrants;
            int lane = MaxLaneReached(world, car);
            if (lane > maxLane) {
                maxLane = lane;
            }
        }
        Check("green-granted", allowGrants > 0, $"grants={allowGrants}");
        Check("green-passes-junction", maxLane >= 2, $"maxLane={maxLane} (0=approach,1=connector,2=exit)");
    }

    /// <summary>
    /// The junction conflict table is the safety input of the multi-holder arbiter. Check the two
    /// synthetic extremes plus the criterion itself: the fixed ~2 m clearance keeps close-but-parallel
    /// lanes concurrent, while the old lane-width formula (half widths * 0.9 ≈ 3.2 m) marks them
    /// conflicting and degenerates back to a near-mutex.
    /// </summary>
    private static void TestJunctionConflictTable() {
        Console.WriteLine("[junction-conflict-table]");
        LaneTable wideLanes = LaneTable.Build(SyntheticGraphs.CrossJunction(120f, 14f, 200f));
        JunctionConflicts wide = JunctionConflicts.Build(wideLanes);
        Check("conflict-parallel-nonconflicting",
            wide.MovementCount == 4 && wide.ConflictingPairs == 0 && wide.NonConflictingPairs == 6,
            $"movements={wide.MovementCount} conflicting={wide.ConflictingPairs} nonConflicting={wide.NonConflictingPairs} (40 m apart)");

        LaneTable crossLanes = LaneTable.Build(SyntheticGraphs.CrossingJunction(120f, 14f, 200f));
        JunctionConflicts cross = JunctionConflicts.Build(crossLanes);
        Check("conflict-crossing-serialised",
            cross.MovementCount == 2 && cross.ConflictingPairs == 1 && cross.NonConflictingPairs == 0,
            $"movements={cross.MovementCount} conflicting={cross.ConflictingPairs} nonConflicting={cross.NonConflictingPairs} (perpendicular)");

        // Two parallel approaches 3 m apart: bodies (1.9 m) pass but the old lane-width threshold does not.
        var builder = new SyntheticGraphBuilder();
        for (int i = 0; i < 2; i++) {
            float offset = i * 3f;
            int approach = builder.AddStraightLane(new Vec3(offset, 0f, -120f), new Vec3(0f, 0f, 1f), 120f);
            int connector = builder.AddStraightLane(new Vec3(offset, 0f, 0f), new Vec3(0f, 0f, 1f), 14f,
                3.5f, 20f, TrafficLaneKind.Connector, 900);
            int exit = builder.AddStraightLane(new Vec3(offset, 0f, 14f), new Vec3(0f, 0f, 1f), 200f);
            builder.AddSuccessor(approach, connector);
            builder.AddSuccessor(connector, exit);
        }
        LaneTable closeLanes = LaneTable.Build(builder.Build());
        JunctionConflicts closeClearance = JunctionConflicts.Build(closeLanes);
        JunctionConflicts closeWidths = JunctionConflicts.Build(closeLanes, 2f, useLaneWidths: true);
        Check("conflict-clearance-vs-lanewidth",
            closeClearance.NonConflictingPairs == 1 && closeWidths.ConflictingPairs == 1,
            $"3m parallel pair: clearance mode nonConflicting={closeClearance.NonConflictingPairs} " +
            $"laneWidth mode conflicting={closeWidths.ConflictingPairs} (clearance={closeClearance.Clearance:F1}m)");
    }

    /// <summary>
    /// Four parallel connector lanes (40 m apart, one junction id) must be granted concurrently: their
    /// paths never cross, so a vehicle on one approach should not be forced to stop because another
    /// approach is inside the junction. This is the regression for "no-signal junction with no conflict
    /// still queues" (the old whole-junction mutex).
    /// </summary>
    private static void TestJunctionConcurrency() {
        Console.WriteLine("[junction-concurrency]");
        TrafficSimSettings settings = NewSettings();
        settings.MaxVehicles = 32;
        TrafficWorld world = new(SyntheticGraphs.CrossJunction(120f, 14f, 200f), settings);
        int[] cars = {
            SpawnAt(world, 0, 80f, 12f),
            SpawnAt(world, 3, 80f, 12f),
            SpawnAt(world, 6, 80f, 12f),
            SpawnAt(world, 9, 80f, 12f),
        };
        TrafficTickInput input = TrafficTickInput.Create();
        float[] minSpeed = { float.MaxValue, float.MaxValue, float.MaxValue, float.MaxValue };
        int[] maxLane = new int[cars.Length];
        int maxConcurrent = 0;
        int concurrentGrants = 0;
        int grants = 0;
        int violations = 0;
        for (int tick = 0; tick < 600; tick++) {
            TrafficTickOutput output = Step(world, tick, ref input);
            grants += output.Stats.JunctionGrants;
            concurrentGrants += output.Stats.JunctionConcurrentGrants;
            if (output.Stats.JunctionMaxConcurrentHolders > maxConcurrent) {
                maxConcurrent = output.Stats.JunctionMaxConcurrentHolders;
            }
            violations += world.AuditOverlaps(out _);
            for (int i = 0; i < cars.Length; i++) {
                if (world.TryGetId(cars[i], out TrafficId id) && world.Vehicles.TryFind(id, out int slot)
                    && world.Vehicles.State[slot] == TrafficEntityState.Active) {
                    float speed = world.Vehicles.Speed[slot];
                    if (speed < minSpeed[i]) {
                        minSpeed[i] = speed;
                    }
                    int lane = world.Vehicles.FrontLane[slot];
                    if (lane > maxLane[i]) {
                        maxLane[i] = lane;
                    }
                }
            }
        }
        float worstMin = MathF.Min(MathF.Min(minSpeed[0], minSpeed[1]), MathF.Min(minSpeed[2], minSpeed[3]));
        int cleared = 0;
        for (int i = 0; i < cars.Length; i++) {
            if (maxLane[i] >= 2) {
                cleared++;
            }
        }
        Check("nonconflicting-concurrent", maxConcurrent >= 2,
            $"maxConcurrentHolders={maxConcurrent} concurrentGrants={concurrentGrants} grants={grants}");
        Check("nonconflicting-all-granted", grants >= cars.Length, $"grants={grants}");
        Check("nonconflicting-no-stop", worstMin > 2f,
            $"worstMinSpeed={worstMin:F2} m/s perCar=[{minSpeed[0]:F2},{minSpeed[1]:F2},{minSpeed[2]:F2},{minSpeed[3]:F2}]");
        Check("nonconflicting-all-cleared", cleared == cars.Length, $"cleared={cleared}/{cars.Length}");
        Check("nonconflicting-no-overlap", violations == 0, $"violations={violations}");
    }

    /// <summary>
    /// Regression for "AI stops at a green light": two cars following the same entry movement must not be
    /// serialised by the junction conflict table (the table marks a movement as conflicting with itself).
    /// Before the fix the follower was denied until the leader had cleared the whole junction, so it
    /// stopped at the stop line and pulled away again (measured on the real map: 42 925 / 42 925 conflict
    /// denials were same-movement). Now the follower keeps rolling and only leader spacing / exit room apply.
    /// </summary>
    private static void TestJunctionSameMovementFollow() {
        Console.WriteLine("[junction-same-movement-follow]");
        TrafficSimSettings settings = NewSettings();
        settings.MaxVehicles = 32;
        TrafficWorld world = new(SyntheticGraphs.CrossJunction(120f, 14f, 200f), settings);
        int leader = SpawnAt(world, 0, 60f, 12f);
        int follower = SpawnAt(world, 0, 40f, 12f);
        TrafficTickInput input = TrafficTickInput.Create();
        int sameMovementDenials = 0;
        int crossMovementDenials = 0;
        int grants = 0;
        float followerMinSpeed = float.MaxValue;
        int leaderLane = -1;
        int followerLane = -1;
        int violations = 0;
        for (int tick = 0; tick < 600; tick++) {
            TrafficTickOutput output = Step(world, tick, ref input);
            grants += output.Stats.JunctionGrants;
            sameMovementDenials += output.Stats.JunctionSameMovementConflictDenials;
            crossMovementDenials += output.Stats.JunctionCrossMovementConflictDenials;
            violations += world.AuditOverlaps(out _);
            if (TrySlotOf(world, follower, out int slot)
                && world.Vehicles.State[slot] == TrafficEntityState.Active) {
                followerMinSpeed = MathF.Min(followerMinSpeed, world.Vehicles.Speed[slot]);
                followerLane = Math.Max(followerLane, world.Vehicles.FrontLane[slot]);
            }
            if (TrySlotOf(world, leader, out int leaderSlot)
                && world.Vehicles.State[leaderSlot] == TrafficEntityState.Active) {
                leaderLane = Math.Max(leaderLane, world.Vehicles.FrontLane[leaderSlot]);
            }
        }
        Check("same-movement-no-self-conflict", sameMovementDenials == 0,
            $"sameMovementDenials={sameMovementDenials} crossMovementDenials={crossMovementDenials} grants={grants}");
        Check("same-movement-follower-keeps-rolling", followerMinSpeed > 2f,
            $"followerMinSpeed={followerMinSpeed:F2} m/s");
        Check("same-movement-both-cleared", leaderLane >= 2 && followerLane >= 2,
            $"leaderLane={leaderLane} followerLane={followerLane}");
        Check("same-movement-no-overlap", violations == 0, $"violations={violations}");
    }

    /// <summary>
    /// Two perpendicular connectors crossing at the origin must stay mutually exclusive: the conflict
    /// table has to deny the second movement until the first holder clears, even though both use the same
    /// junction id.
    /// </summary>
    private static void TestCrossingJunctionConflict() {
        Console.WriteLine("[junction-crossing-conflict]");
        TrafficSimSettings settings = NewSettings();
        settings.MaxVehicles = 32;
        TrafficWorld world = new(SyntheticGraphs.CrossingJunction(120f, 14f, 200f), settings);
        int carSouth = SpawnAt(world, 0, 80f, 12f);
        int carWest = SpawnAt(world, 3, 80f, 12f);
        TrafficTickInput input = TrafficTickInput.Create();
        int maxConcurrent = 0;
        int grants = 0;
        int conflictDenials = 0;
        int violations = 0;
        int laneSouth = 0;
        int laneWest = 0;
        for (int tick = 0; tick < 600; tick++) {
            TrafficTickOutput output = Step(world, tick, ref input);
            grants += output.Stats.JunctionGrants;
            conflictDenials += output.Stats.JunctionConflictDenials;
            if (output.Stats.JunctionMaxConcurrentHolders > maxConcurrent) {
                maxConcurrent = output.Stats.JunctionMaxConcurrentHolders;
            }
            violations += world.AuditOverlaps(out _);
            laneSouth = Math.Max(laneSouth, MaxLaneReached(world, carSouth));
            laneWest = Math.Max(laneWest, MaxLaneReached(world, carWest));
        }
        Check("crossing-never-concurrent", maxConcurrent <= 1,
            $"maxConcurrentHolders={maxConcurrent} grants={grants}");
        Check("crossing-both-granted", grants >= 2, $"grants={grants}");
        Check("crossing-conflict-denials", conflictDenials > 0, $"conflictDenials={conflictDenials}");
        Check("crossing-both-passed", laneSouth >= 2 && laneWest >= 5,
            $"laneSouth={laneSouth} laneWest={laneWest} (2 = north exit, 5 = east exit)");
        Check("crossing-no-overlap", violations == 0, $"violations={violations}");
    }

    /// <summary>
    /// A/B regression for "no-signal junction must not stop traffic that does not conflict":
    /// the same four parallel approaches are run with the conflict-aware arbiter (default) and with the
    /// old whole-junction mutex. The mutex forces the followers to stop at the stop line; the default
    /// keeps them rolling.
    /// </summary>
    private static void TestJunctionNoStopAb() {
        Console.WriteLine("[junction-no-stop-ab]");
        (int concurrentMulti, float worstMulti, int grantsMulti) = RunFourApproachJunction(wholeMutex: false);
        (int concurrentMutex, float worstMutex, int grantsMutex) = RunFourApproachJunction(wholeMutex: true);
        Check("ab-multi-concurrent", concurrentMulti >= 2,
            $"maxConcurrentHolders={concurrentMulti} (mutex={concurrentMutex})");
        Check("ab-mutex-serial", concurrentMutex <= 1, $"maxConcurrentHolders={concurrentMutex}");
        Check("ab-no-stop-with-conflict-table", worstMulti > 2f,
            $"worstMinSpeed multi={worstMulti:F2} m/s mutex={worstMutex:F2} m/s grants={grantsMulti}");
        Check("ab-mutex-does-stop", worstMutex < 0.5f && grantsMutex >= 4,
            $"worstMinSpeed mutex={worstMutex:F2} grants={grantsMutex}");
    }

    private static (int MaxConcurrent, float WorstMinSpeed, int Grants) RunFourApproachJunction(bool wholeMutex) {
        TrafficSimSettings settings = NewSettings();
        settings.MaxVehicles = 32;
        settings.WholeJunctionMutex = wholeMutex;
        TrafficWorld world = new(SyntheticGraphs.CrossJunction(120f, 14f, 200f), settings);
        int[] cars = {
            SpawnAt(world, 0, 80f, 12f),
            SpawnAt(world, 3, 80f, 12f),
            SpawnAt(world, 6, 80f, 12f),
            SpawnAt(world, 9, 80f, 12f),
        };
        TrafficTickInput input = TrafficTickInput.Create();
        float[] minSpeed = { float.MaxValue, float.MaxValue, float.MaxValue, float.MaxValue };
        int maxConcurrent = 0;
        int grants = 0;
        for (int tick = 0; tick < 600; tick++) {
            TrafficTickOutput output = Step(world, tick, ref input);
            grants += output.Stats.JunctionGrants;
            if (output.Stats.JunctionMaxConcurrentHolders > maxConcurrent) {
                maxConcurrent = output.Stats.JunctionMaxConcurrentHolders;
            }
            for (int i = 0; i < cars.Length; i++) {
                if (world.TryGetId(cars[i], out TrafficId id) && world.Vehicles.TryFind(id, out int slot)
                    && world.Vehicles.State[slot] == TrafficEntityState.Active) {
                    float speed = world.Vehicles.Speed[slot];
                    if (speed < minSpeed[i]) {
                        minSpeed[i] = speed;
                    }
                }
            }
        }
        float worst = MathF.Min(MathF.Min(minSpeed[0], minSpeed[1]), MathF.Min(minSpeed[2], minSpeed[3]));
        return (maxConcurrent, worst, grants);
    }

    private static void TestExitBlocked() {
        Console.WriteLine("[exit-blocked]");
        TrafficSimSettings settings = NewSettings();
        settings.MaxVehicles = 32;
        TrafficWorld world = new(SyntheticGraphs.CrossJunction(120f, 14f, 200f), settings);
        int car = SpawnAt(world, 0, 80f, 15f);

        // Parked body inside the exit lane, right behind the junction mouth: no room for a 4.5 m car.
        ObstacleSnapshot parked = ObstacleSnapshot.Create(
            new Vec3(0f, 0f, 14f + 2f), new Vec3(0f, 0f, 1f), 2.25f, 1.25f, 1.5f, Vec3.Zero);
        ObstacleSnapshot[] obstacles = { parked };
        TrafficTickInput input = TrafficTickInput.Create();
        input.Obstacles = obstacles;
        input.ObstacleCount = 1;

        int grants = 0;
        int denials = 0;
        for (int tick = 0; tick < 240; tick++) {
            TrafficTickOutput output = Step(world, tick, ref input);
            grants += output.Stats.JunctionGrants;
            denials += output.Stats.JunctionDenials;
        }
        (_, float blockedSpeed, float blockedFront) = LeadState(world, car);
        int blockedLane = MaxLaneReached(world, car);
        Check("exit-blocked-no-entry", blockedLane == 0 && blockedFront <= 120.5f,
            $"lane={blockedLane} frontS={blockedFront:F2} v={blockedSpeed:F3}");
        Check("exit-blocked-denied", grants == 0 && denials > 0, $"grants={grants} denials={denials}");

        input.ObstacleCount = 0;
        int grantsAfter = 0;
        int maxLane = 0;
        for (int tick = 240; tick < 600; tick++) {
            grantsAfter += Step(world, tick, ref input).Stats.JunctionGrants;
            int lane = MaxLaneReached(world, car);
            if (lane > maxLane) {
                maxLane = lane;
            }
        }
        Check("exit-cleared-enters", grantsAfter > 0 && maxLane >= 1, $"grants={grantsAfter} maxLane={maxLane}");
    }

    // ------------------------------------------------------------------ obstacles

    private static void TestSuddenObstacle() {
        Console.WriteLine("[sudden-obstacle]");
        TrafficWorld world = new(SyntheticGraphs.Straight(1200f), NewSettings());
        int car = SpawnAt(world, 0, 100f, 20f);
        TrafficTickInput input = TrafficTickInput.Create();
        for (int tick = 0; tick < 30; tick++) {
            Step(world, tick, ref input);
        }
        (_, _, float frontBefore) = LeadState(world, car);
        // Obstacle appears 8 m ahead of the bumper: inside the physical stopping distance at 20 m/s.
        float obstacleCentre = frontBefore + 8f + 2.25f;
        ObstacleSnapshot[] obstacles = {
            ObstacleSnapshot.Create(new Vec3(0f, 0f, obstacleCentre), new Vec3(0f, 0f, 1f), 2.25f, 1.25f, 1.5f,
                Vec3.Zero),
        };
        input.Obstacles = obstacles;
        input.ObstacleCount = 1;

        float previousFront = frontBefore;
        int backwards = 0;
        int corrections = 0;
        int violations = 0;
        float closest = float.PositiveInfinity;
        for (int tick = 30; tick < 200; tick++) {
            TrafficTickOutput output = Step(world, tick, ref input);
            corrections += output.Stats.SafetyCorrections;
            if (!TrySlotOf(world, car, out int slot)) {
                continue;
            }
            float front = world.Vehicles.FrontS[slot];
            if (front < previousFront - 1e-4f) {
                backwards++;
            }
            previousFront = front;
            float gap = obstacleCentre - 2.25f - front;
            if (gap < closest) {
                closest = gap;
            }
            violations += world.AuditOverlaps(out _);
        }
        (_, float speed, float front2) = LeadState(world, car);
        Check("no-backwards-clip", backwards == 0, $"backwardsTicks={backwards}");
        Check("hard-barrier", closest >= 1.9f, $"closestGap={closest:F3} minGap=2.0");
        Check("correction-counted", corrections > 0, $"corrections={corrections}");
        Check("stopped", speed < 0.2f, $"v={speed:F3} frontS={front2:F2}");
        Check("no-overlap", violations == 0, $"violations={violations}");

        input.ObstacleCount = 0;
        for (int tick = 200; tick < 400; tick++) {
            Step(world, tick, ref input);
        }
        (_, float resumedSpeed, _) = LeadState(world, car);
        Check("resumes-after-clear", resumedSpeed > 3f, $"v={resumedSpeed:F3}");
    }

    // ------------------------------------------------------------------ incidents / stale events

    private static void TestIncidentLatch() {
        Console.WriteLine("[incident-latch]");
        TrafficWorld world = new(SyntheticGraphs.Straight(2000f), NewSettings());
        int a = SpawnAt(world, 0, 100f, 10f);
        int b = SpawnAt(world, 0, 300f, 10f);
        int c = SpawnAt(world, 0, 500f, 10f);
        TrafficId incidentId = HandleOf(world, a);
        IncidentRequest[] incidents = { new() { Id = incidentId, ImpactSpeed = 12.5f } };
        TrafficTickInput input = TrafficTickInput.Create();
        input.Incidents = incidents;
        input.IncidentCount = 1;

        TrafficTickOutput firstOutput = Step(world, 0, ref input);
        int takeoverEvents = 0;
        for (int e = 0; e < firstOutput.EventCount; e++) {
            if (world.Events[e].Kind == TrafficEventKind.IncidentTakeover) {
                takeoverEvents++;
            }
        }
        if (!TrySlotOf(world, a, out int slotA)) {
            Check("incident-entity-present", false, "entity vanished");
            return;
        }
        float frozenFront = world.Vehicles.FrontS[slotA];
        int generations = 1;
        TrafficPoseFlags flags = world.Vehicles.Flags[slotA];

        int staleRequests = 0;
        for (int tick = 1; tick < 121; tick++) {
            TrafficTickOutput output = Step(world, tick, ref input);
            staleRequests += output.Stats.StaleRequests;
            for (int e = 0; e < output.EventCount; e++) {
                if (world.Events[e].Kind == TrafficEventKind.IncidentTakeover) {
                    takeoverEvents++;
                }
            }
            if (TrySlotOf(world, a, out slotA)) {
                generations = world.Vehicles.Generation[slotA];
            }
        }

        bool stillIncident = TrySlotOf(world, a, out slotA)
                             && world.Vehicles.State[slotA] == TrafficEntityState.Incident;
        float frozenAfter = stillIncident ? world.Vehicles.FrontS[slotA] : float.NaN;
        float frozenSpeed = stillIncident ? world.Vehicles.Speed[slotA] : float.NaN;
        Check("latched-incident", stillIncident, $"state={(stillIncident ? "Incident" : "changed")} gen={generations}");
        Check("takeover-flag", (flags & TrafficPoseFlags.CollisionTakeover) != 0, $"flags={flags}");
        Check("pose-frozen", MathF.Abs(frozenAfter - frozenFront) < 1e-4f && frozenSpeed == 0f,
            $"frontS {frozenFront:F3} -> {frozenAfter:F3} speed={frozenSpeed:F3}");
        Check("single-event", takeoverEvents == 1 && staleRequests == 0,
            $"takeoverEvents={takeoverEvents} duplicateStale={staleRequests}");
        Check("frozen-pose-has-flag", world.TryGetPose(incidentId, out PoseSnapshot pose)
                                     && (pose.Flags & TrafficPoseFlags.CollisionTakeover) != 0, $"poseSpeed={pose.Speed:F3}");

        (_, float bSpeed, _) = LeadState(world, b);
        (_, float cSpeed, _) = LeadState(world, c);
        Check("others-continue", bSpeed > 5f && cSpeed > 5f, $"vB={bSpeed:F2} vC={cSpeed:F2}");

        Check("despawn-incident", world.RequestDespawn(incidentId), "RequestDespawn accepted");
        Step(world, 121, ref input);
        Check("retired-removed", world.VehicleCount == 2, $"count={world.VehicleCount}");
        Check("stale-resolve", !world.TryGetId(a, out _), "old serial no longer resolves");
    }

    private static void TestIncidentRejoin() {
        Console.WriteLine("[incident-rejoin]");
        TrafficWorld world = new(SyntheticGraphs.Straight(2000f), NewSettings());
        int wreck = SpawnAt(world, 0, 100f, 10f);
        int other = SpawnAt(world, 0, 400f, 10f);
        TrafficId wreckId = HandleOf(world, wreck);
        TrafficTickInput input = TrafficTickInput.Create();
        input.Incidents = new[] { new IncidentRequest { Id = wreckId, ImpactSpeed = 12f } };
        input.IncidentCount = 1;
        Step(world, 0, ref input);
        input.IncidentCount = 0;

        bool latched = TrySlotOf(world, wreck, out int slot)
                       && world.Vehicles.State[slot] == TrafficEntityState.Incident;
        Check("rejoin-setup-latched", latched, $"state={(latched ? "Incident" : "unexpected")}");
        if (!latched) {
            return;
        }

        // Rejoining an entity that is not incident must be rejected as stale, not silently applied.
        TrafficTickInput staleInput = TrafficTickInput.Create();
        staleInput.Rejoins = new[] { new RejoinRequest { Id = HandleOf(world, other), LaneId = 0, S = 120f } };
        staleInput.RejoinCount = 1;
        TrafficTickOutput staleOutput = Step(world, 1, ref staleInput);
        Check("rejoin-rejects-active-entity", staleOutput.Stats.StaleRequests == 1,
            $"staleRequests={staleOutput.Stats.StaleRequests}");

        // The real rejoin: put the wreck back on lane 0, 50 m ahead of where it was frozen.
        TrafficTickInput rejoinInput = TrafficTickInput.Create();
        rejoinInput.Rejoins = new[] { new RejoinRequest { Id = wreckId, LaneId = 0, S = 150f, Speed = 0f } };
        rejoinInput.RejoinCount = 1;
        TrafficTickOutput rejoinOutput = Step(world, 2, ref rejoinInput);
        int rejoinEvents = 0;
        for (int e = 0; e < rejoinOutput.EventCount; e++) {
            if (world.Events[e].Kind == TrafficEventKind.Rejoined && world.Events[e].Id.Equals(wreckId)) {
                rejoinEvents++;
            }
        }
        bool active = TrySlotOf(world, wreck, out slot)
                      && world.Vehicles.State[slot] == TrafficEntityState.Active;
        TrafficPoseFlags flags = active ? world.Vehicles.Flags[slot] : TrafficPoseFlags.None;
        float speed = active ? world.Vehicles.Speed[slot] : float.NaN;
        bool poseAtLane = world.TryGetPose(wreckId, out PoseSnapshot pose) && MathF.Abs(pose.Position.z - 150f) < 0.01f;
        Check("rejoin-single-event", rejoinEvents == 1, $"rejoinEvents={rejoinEvents}");
        Check("rejoin-active", active, $"state={(active ? "Active" : "incident/missing")}");
        Check("rejoin-clears-takeover-flag", active && (flags & TrafficPoseFlags.CollisionTakeover) == 0,
            $"flags={flags}");
        Check("rejoin-pose-on-lane", poseAtLane, $"pose={(poseAtLane ? "z=150" : "off")} speed={speed:F2}");
        Check("rejoin-starts-from-rest", active && MathF.Abs(speed) < 0.2f, $"speed={speed:F3}");

        // Once rejoined the car accelerates like any other vehicle instead of staying frozen.
        TrafficTickInput steady = TrafficTickInput.Create();
        for (int tick = 3; tick < 63; tick++) {
            Step(world, tick, ref steady);
        }
        bool accelerating = TrySlotOf(world, wreck, out slot) && world.Vehicles.Speed[slot] > 1f;
        float resumedSpeed = TrySlotOf(world, wreck, out slot) ? world.Vehicles.Speed[slot] : float.NaN;
        Check("rejoin-resumes-driving", accelerating, $"v={resumedSpeed:F3} (>1)");

        // Re-rejoining an active entity is a no-op stale request (idempotence guard).
        TrafficTickInput secondRejoin = TrafficTickInput.Create();
        secondRejoin.Rejoins = new[] { new RejoinRequest { Id = wreckId, LaneId = 0, S = 160f } };
        secondRejoin.RejoinCount = 1;
        TrafficTickOutput secondOutput = Step(world, 63, ref secondRejoin);
        Check("rejoin-rejects-second-time", secondOutput.Stats.StaleRequests == 1,
            $"staleRequests={secondOutput.Stats.StaleRequests}");

        Check("rejoin-then-despawn", world.RequestDespawn(wreckId), "RequestDespawn accepted after rejoin");
        TrafficTickInput final = TrafficTickInput.Create();
        Step(world, 64, ref final);
        Check("rejoin-despawn-removes", world.TryGetId(wreck, out _) == false && world.VehicleCount == 1,
            $"count={world.VehicleCount}");
    }

    private static void TestStaleEventAfterSwapRemove() {
        Console.WriteLine("[stale-event-swap-remove]");
        TrafficWorld world = new(SyntheticGraphs.Straight(2000f), NewSettings());
        int a = SpawnAt(world, 0, 100f, 10f);
        int b = SpawnAt(world, 0, 400f, 12f);
        int c = SpawnAt(world, 0, 700f, 14f);
        TrafficTickInput input = TrafficTickInput.Create();
        Step(world, 0, ref input);

        TrafficId oldA = HandleOf(world, a);
        int oldGeneration = oldA.Generation;
        world.RequestDespawn(oldA);
        TrafficTickOutput retireOutput = Step(world, 1, ref input);
        bool retireEvent = false;
        for (int e = 0; e < retireOutput.EventCount; e++) {
            if (world.Events[e].Kind == TrafficEventKind.Retired
                && world.Events[e].Id.Id == oldA.Id && world.Events[e].Id.Generation == oldA.Generation) {
                retireEvent = true;
            }
        }
        // New entity likely reuses the freed slot; its generation must differ.
        int d = SpawnAt(world, 0, 100f, 10f);
        TrafficId newD = HandleOf(world, d);
        Check("retired-event-matches", retireEvent, "Retired event carried the exact old id+generation");
        Check("generation-bumped", newD.Generation != oldGeneration,
            $"oldGen={oldGeneration} newGen={newD.Generation} slotReuse={(newD.Generation != oldGeneration ? "yes" : "unknown")}");

        // Stale incident request for the retired handle must not touch the replacement entity.
        IncidentRequest[] stale = { new() { Id = oldA, ImpactSpeed = 30f } };
        input.Incidents = stale;
        input.IncidentCount = 1;
        TrafficTickOutput staleOutput = Step(world, 2, ref input);
        int takeoverEvents = 0;
        for (int e = 0; e < staleOutput.EventCount; e++) {
            if (world.Events[e].Kind == TrafficEventKind.IncidentTakeover) {
                takeoverEvents++;
            }
        }
        bool dActive = TrySlotOf(world, d, out int slotD) && world.Vehicles.State[slotD] == TrafficEntityState.Active;
        Check("stale-dropped", staleOutput.Stats.StaleRequests > 0 && takeoverEvents == 0,
            $"stale={staleOutput.Stats.StaleRequests} takeoverEvents={takeoverEvents}");
        Check("new-entity-unaffected", dActive, "replacement entity stayed Active");

        // Live neighbours must have survived the swap-remove intact and keep moving.
        (_, float bSpeed, _) = LeadState(world, b);
        (_, float cSpeed, _) = LeadState(world, c);
        Check("neighbours-intact", bSpeed > 5f && cSpeed > 5f, $"vB={bSpeed:F2} vC={cSpeed:F2}");
    }

    // ------------------------------------------------------------------ soak

    private static void TestLongRun500() {
        Console.WriteLine("[long-run-500x20min]");
        TrafficSimSettings settings = NewSettings();
        settings.MaxVehicles = 600;
        const int vehicles = 500;
        TrafficWorld world = new(SyntheticGraphs.Ring(60, 150f, 25f), settings);

        int spawned = 0;
        int spawnFailures = 0;
        for (int i = 0; i < vehicles; i++) {
            float g = 5f + i * 18f;
            int lane = (int)(g / 150f);
            float s = g - lane * 150f;
            if (s > 145f) {
                s = 145f;
            }
            SpawnRequest request = SpawnRequest.Create(lane, s, 8f);
            request.SkipGapCheck = true;
            if (world.Spawn(in request) >= 0) {
                spawned++;
            } else {
                spawnFailures++;
            }
        }
        Check("spawn-500", spawned == vehicles, $"spawned={spawned} failures={spawnFailures}");

        TrafficTickInput input = TrafficTickInput.Create();
        Stopwatch watch = Stopwatch.StartNew();
        int violations = 0;
        int corrections = 0;
        int retired = 0;
        float worstGap = float.PositiveInfinity;
        float maxSpeed = 0f;
        int minCount = int.MaxValue;
        int maxCount = 0;
        bool finite = true;
        int auditTicks = 0;
        for (int tick = 0; tick < 36000; tick++) {
            TrafficTickOutput output = Step(world, tick, ref input);
            corrections += output.Stats.SafetyCorrections;
            retired += output.Stats.Retired;
            if (output.Stats.MaxSpeed > maxSpeed) {
                maxSpeed = output.Stats.MaxSpeed;
            }
            if (world.VehicleCount < minCount) {
                minCount = world.VehicleCount;
            }
            if (world.VehicleCount > maxCount) {
                maxCount = world.VehicleCount;
            }
            if ((tick % 15) == 0) {
                auditTicks++;
                violations += world.AuditOverlaps(out float minGap);
                if (!float.IsPositiveInfinity(minGap) && minGap < worstGap) {
                    worstGap = minGap;
                }
                for (int slot = 0; slot < world.Vehicles.Count; slot++) {
                    float front = world.Vehicles.FrontS[slot];
                    float speed = world.Vehicles.Speed[slot];
                    if (!float.IsFinite(front) || !float.IsFinite(speed) || speed < 0f) {
                        finite = false;
                    }
                }
            }
        }
        watch.Stop();
        ulong hash = world.ComputeStateHash();
        double seconds = watch.Elapsed.TotalSeconds;
        Check("no-overlap", violations == 0, $"violations={violations} audits={auditTicks} worstGap={worstGap:F2}");
        Check("no-entity-leak", minCount == vehicles && maxCount == vehicles && retired == 0,
            $"count=[{minCount},{maxCount}] retired={retired}");
        Check("finite-state", finite, "all sampled positions/speeds finite and non-negative");
        Check("corrections-low", corrections < 36000 * vehicles / 1000,
            $"corrections={corrections} maxSpeed={maxSpeed:F2}");
        Console.WriteLine($"  info 500 x 20 min: {seconds:F2} s wall, {36000 / seconds:F0} ticks/s, hash=0x{hash:X16}");
    }
}
