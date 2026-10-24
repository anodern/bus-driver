using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.traffic.simulation;

namespace BusDriver.Smoke;

/// <summary>
/// Headless P2 regression: IDM math, single-lane following, hard-stop braking, determinism.
/// Every check prints the concrete numbers so a failure is diagnosable from the log alone.
/// Run with <c>--traffic-sim-tests</c>.
/// </summary>
internal static partial class TrafficSimulationTests {
    private const float Dt = 1f / 30f;
    private static int _failed;
    private static int _checks;

    public static int Run() {
        _failed = 0;
        _checks = 0;

        TestIdmMath();
        TestFreeRoadAcceleration();
        TestSingleLaneFollowing();
        TestHardStopObstacle();
        TestLeaderBraking();
        TestDeterminism();
        TestSpawnValidation();

        RunIntegrationTests();

        RunParallelTests();

        Console.WriteLine($"TrafficSimulationTests {( _failed == 0 ? "PASS" : "FAIL")}: {_checks - _failed}/{_checks} checks");
        return _failed == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------------ helpers

    private static void Check(string name, bool condition, string detail) {
        _checks++;
        if (!condition) {
            _failed++;
            Console.WriteLine($"  FAIL {name}: {detail}");
        } else {
            Console.WriteLine($"  ok   {name}: {detail}");
        }
    }

    private static TrafficSimSettings NewSettings() => new() {
        Seed = 0x5EED_1234,
        MaxVehicles = 512,
    };

    private static TrafficTickOutput Step(TrafficWorld world, int tick, ref TrafficTickInput input) {
        input.TickId = tick;
        input.GraphVersion = world.GraphVersion;
        input.WorldEpoch = world.WorldEpoch;
        return world.Tick(in input, Dt);
    }

    private static int SpawnAt(TrafficWorld world, int lane, float s, float speed, float length = 0f) {
        SpawnRequest request = SpawnRequest.Create(lane, s, speed);
        request.Length = length;
        request.SkipGapCheck = true;
        int id = world.Spawn(in request);
        if (id < 0) {
            throw new InvalidOperationException($"spawn failed lane={lane} s={s} speed={speed} code={id}");
        }
        return id;
    }

    private static (float gap, float speed, float frontS) LeadState(TrafficWorld world, int serialId) {
        if (!world.TryGetId(serialId, out TrafficId id) || !world.Vehicles.TryFind(id, out int slot)) {
            return (float.NaN, float.NaN, float.NaN);
        }
        return (world.Vehicles.CentreS[slot], world.Vehicles.Speed[slot], world.Vehicles.FrontS[slot]);
    }

    // ------------------------------------------------------------------ tests

    private static void TestIdmMath() {
        Console.WriteLine("[idm-math]");
        float free = TrafficMath.IdmAcceleration(10f, 25f, 1000f, 10f, 1.6f, 1.8f, 1.2f, 2f);
        float jam = TrafficMath.IdmAcceleration(10f, 25f, 0.5f, 0f, 1.6f, 1.8f, 1.2f, 2f);
        float fromStop = TrafficMath.IdmAcceleration(0f, 25f, 1000f, 0f, 1.6f, 1.8f, 1.2f, 2f);
        float nanSafe = TrafficMath.IdmAcceleration(float.NaN, 25f, float.NaN, float.NaN, 1.6f, 1.8f, 1.2f, 2f);
        float stop = TrafficMath.SafeStopSpeed(10f, 2f);
        Check("free-road-positive", free > 0.5f, $"a={free:F3}");
        Check("jam-negative", jam < -1f, $"a={jam:F3}");
        Check("from-stop-positive", fromStop > 1f, $"a={fromStop:F3}");
        Check("nan-guarded", float.IsFinite(nanSafe), $"a={nanSafe:F3}");
        Check("stop-speed", MathF.Abs(stop - MathF.Sqrt(40f)) < 1e-3f, $"vStop={stop:F3} expected={MathF.Sqrt(40f):F3}");
    }

    private static void TestFreeRoadAcceleration() {
        Console.WriteLine("[free-road]");
        TrafficWorld world = new(SyntheticGraphs.Straight(400f), NewSettings());
        int id = SpawnAt(world, 0, 40f, 0f);
        TrafficTickInput input = TrafficTickInput.Create();
        for (int tick = 0; tick < 90; tick++) {
            Step(world, tick, ref input);
        }
        (_, float speed, float front) = LeadState(world, id);
        float expected = MathF.Min(1.6f * 3f, 1.6f * 3f);
        Check("accelerates", speed > 3f && speed <= expected + 0.5f, $"v={speed:F2} m/s over 3 s (cap {expected:F2})");
        Check("position-advances", front > 40f + 4f, $"frontS={front:F2}");
    }

    private static void TestSingleLaneFollowing() {
        Console.WriteLine("[single-lane-following]");
        TrafficWorld world = new(SyntheticGraphs.Straight(1200f), NewSettings());
        int tail = SpawnAt(world, 0, 60f, 0f);
        int mid = SpawnAt(world, 0, 120f, 0f);
        int lead = SpawnAt(world, 0, 180f, 0f);
        TrafficTickInput input = TrafficTickInput.Create();

        int violations = 0;
        float worstGap = float.PositiveInfinity;
        int safetyCorrections = 0;
        for (int tick = 0; tick < 900; tick++) {
            TrafficTickOutput output = Step(world, tick, ref input);
            violations += world.AuditOverlaps(out float minGap);
            if (!float.IsPositiveInfinity(minGap) && minGap < worstGap) {
                worstGap = minGap;
            }
            safetyCorrections += output.Stats.SafetyCorrections;
        }

        (_, float leadSpeed, float leadFront) = LeadState(world, lead);
        (_, float midSpeed, float midFront) = LeadState(world, mid);
        (_, float tailSpeed, float tailFront) = LeadState(world, tail);
        float gapLeadMid = leadFront - 4.5f - midFront;
        float gapMidTail = midFront - 4.5f - tailFront;
        Check("no-overlap", violations == 0, $"violations={violations} minGap={worstGap:F3}");
        Check("all-moving", leadSpeed > 5f && midSpeed > 5f && tailSpeed > 5f,
            $"v=({leadSpeed:F2},{midSpeed:F2},{tailSpeed:F2})");
        Check("min-gap-kept", gapLeadMid >= 2f - 0.05f && gapMidTail >= 2f - 0.05f,
            $"gaps=({gapLeadMid:F2},{gapMidTail:F2}) minGap=2.0");
        Check("safety-corrections-low", safetyCorrections < 900 * 3 / 10,
            $"corrections={safetyCorrections} over 900 ticks x 3 vehicles");
    }

    private static void TestHardStopObstacle() {
        Console.WriteLine("[hard-stop-obstacle]");
        TrafficWorld world = new(SyntheticGraphs.Straight(600f), NewSettings());
        int near = SpawnAt(world, 0, 120f, 16f);
        int far = SpawnAt(world, 0, 60f, 16f);
        // Parked bus across the lane at s = 260..269.
        ObstacleSnapshot parked = ObstacleSnapshot.Create(
            new Vec3(0f, 0f, 264.5f), new Vec3(0f, 0f, 1f), 4.5f, 1.25f, 1.6f, Vec3.Zero);
        ObstacleSnapshot[] obstacles = { parked };
        TrafficTickInput input = TrafficTickInput.Create();
        input.Obstacles = obstacles;
        input.ObstacleCount = 1;

        int violations = 0;
        float closest = float.PositiveInfinity;
        int obstacleBlocks = 0;
        for (int tick = 0; tick < 600; tick++) {
            TrafficTickOutput output = Step(world, tick, ref input);
            violations += world.AuditOverlaps(out _);
            obstacleBlocks += output.Stats.ObstacleBlocks;
            if (world.TryGetId(near, out TrafficId id) && world.Vehicles.TryFind(id, out int slot)) {
                float gap = 260f - world.Vehicles.FrontS[slot];
                if (gap < closest) {
                    closest = gap;
                }
            }
        }

        (_, float nearSpeed, float nearFront) = LeadState(world, near);
        (_, float farSpeed, float farFront) = LeadState(world, far);
        float nearGap = 260f - nearFront;
        float farGap = nearFront - 4.5f - farFront;
        Check("no-overlap", violations == 0, $"violations={violations}");
        Check("near-stopped", nearSpeed < 0.2f, $"vNear={nearSpeed:F3} frontS={nearFront:F2} gapToObstacle={nearGap:F2}");
        Check("far-stopped", farSpeed < 0.2f, $"vFar={farSpeed:F3} gapToNear={farGap:F2}");
        Check("obstacle-report", nearGap >= -0.01f && nearGap <= 2.5f, $"gapToObstacle={nearGap:F2} blocks={obstacleBlocks}");
        Check("queued", farFront < nearFront, $"farFront={farFront:F2} nearFront={nearFront:F2}");
    }

    private static void TestLeaderBraking() {
        Console.WriteLine("[leader-braking]");
        TrafficSimSettings settings = NewSettings();
        TrafficWorld world = new(SyntheticGraphs.Straight(900f), settings);
        SpawnRequest slow = SpawnRequest.Create(0, 200f, 20f);
        slow.SkipGapCheck = true;
        slow.DesiredSpeedFactor = 0.08f; // 2 m/s target: a hard brake from 20 m/s
        int leadId = world.Spawn(in slow);
        int tailId = SpawnAt(world, 0, 160f, 20f);
        TrafficTickInput input = TrafficTickInput.Create();

        float minGap = float.PositiveInfinity;
        int violations = 0;
        for (int tick = 0; tick < 600; tick++) {
            Step(world, tick, ref input);
            violations += world.AuditOverlaps(out float gap);
            if (!float.IsPositiveInfinity(gap) && gap < minGap) {
                minGap = gap;
            }
        }

        (_, float leadSpeed, float leadFront) = LeadState(world, leadId);
        (_, float tailSpeed, float tailFront) = LeadState(world, tailId);
        float endGap = leadFront - 4.5f - tailFront;
        Check("no-overlap", violations == 0, $"violations={violations} minGapSeen={minGap:F3}");
        Check("leader-slowed", leadSpeed < 3f, $"vLead={leadSpeed:F2}");
        Check("follower-follows", tailSpeed < 3.5f && MathF.Abs(tailSpeed - leadSpeed) < 2.5f,
            $"vTail={tailSpeed:F2} vLead={leadSpeed:F2}");
        Check("gap-positive", endGap >= 1.5f, $"endGap={endGap:F2}");
    }

    private static void TestDeterminism() {
        Console.WriteLine("[determinism]");
        (ulong hashA, float frontA) = RunDeterministicScenario();
        (ulong hashB, float frontB) = RunDeterministicScenario();
        Check("hash-equal", hashA == hashB, $"hashA=0x{hashA:X16} hashB=0x{hashB:X16}");
        Check("position-equal", MathF.Abs(frontA - frontB) < 1e-3f, $"frontA={frontA:F4} frontB={frontB:F4}");
    }

    private static (ulong hash, float tailFront) RunDeterministicScenario() {
        TrafficWorld world = new(SyntheticGraphs.Straight(1200f), NewSettings());
        int[] ids = {
            SpawnAt(world, 0, 40f, 0f),
            SpawnAt(world, 0, 90f, 5f),
            SpawnAt(world, 0, 150f, 8f),
            SpawnAt(world, 0, 230f, 12f),
        };
        TrafficTickInput input = TrafficTickInput.Create();
        for (int tick = 0; tick < 600; tick++) {
            Step(world, tick, ref input);
        }
        (_, _, float front) = LeadState(world, ids[0]);
        return (world.ComputeStateHash(), front);
    }

    private static void TestSpawnValidation() {
        Console.WriteLine("[spawn-validation]");
        TrafficWorld world = new(SyntheticGraphs.Straight(400f), NewSettings());
        SpawnRequest bad = SpawnRequest.Create(7, 10f, 0f);
        Check("bad-lane-rejected", world.Spawn(in bad) == -2, "lane 7 of 1-lane graph must be rejected");
        SpawnAt(world, 0, 100f, 0f);
        TrafficTickInput input = TrafficTickInput.Create();
        Step(world, 0, ref input);
        SpawnRequest overlapping = SpawnRequest.Create(0, 101f, 0f);
        int code = world.Spawn(in overlapping);
        Check("blocked-spawn-rejected", code == -3, $"code={code} (expected -3 for overlapping body)");
        SpawnRequest visible = SpawnRequest.Create(0, 300f, 0f);
        TrafficTickInput shift = TrafficTickInput.Create();
        shift.PlayerPosition = new Vec3(0f, 0f, 300f);
        Step(world, 1, ref shift);
        int visibleCode = world.Spawn(in visible);
        Check("view-spawn-rejected", visibleCode == -4, $"code={visibleCode} (expected -4 inside 600 m player view)");
        // Explicit override: the same spot is legal when the caller allows visible spawns.
        visible.AllowVisible = true;
        int allowedCode = world.Spawn(in visible);
        Check("visible-override-allowed", allowedCode >= 0, $"code={allowedCode} (AllowVisible bypasses the view check)");
    }
}
