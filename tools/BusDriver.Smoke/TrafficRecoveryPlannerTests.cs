using System;
using BusDriver.Core;
using BusDriver.Core.traffic.recovery;

namespace BusDriver.Smoke;

/// <summary>
/// Headless regression for <see cref="TrafficRecoveryPlanner"/>: the kinematic manoeuvre planner used to
/// steer a knocked-over AI wreck back onto a lane (including reversing / three-point turns).
/// Every check prints concrete numbers so a failure is diagnosable from the log alone.
/// Run with <c>--traffic-recovery-tests</c>.
/// </summary>
internal static class TrafficRecoveryPlannerTests {
    private const float Wheelbase = 5.2f;
    private const float MaxSteer = TrafficRecoveryPlanner.DefaultMaxSteerRadians;
    private static int _failed;
    private static int _checks;

    public static int Run() {
        _failed = 0;
        _checks = 0;

        TestStraightAhead();
        TestReverseOut();
        TestTurnAroundBackToLane();
        TestLateralOffset();
        TestHeadingOnlyGoal();
        TestAlreadyAtGoal();
        TestUnreachableGoal();
        TestDeterminism();
        TestSampleAtClamping();
        TestMinimumTurningRadius();
        TestSampleContinuity();

        Console.WriteLine($"TrafficRecoveryPlannerTests {(_failed == 0 ? "PASS" : "FAIL")}: {_checks - _failed}/{_checks} checks");
        return _failed;
    }

    // ------------------------------------------------------------------ tests

    private static void TestStraightAhead() {
        var start = new RecoveryPose(new Vec3(0f, 0f, 0f), 0f);
        var goal = new RecoveryPose(new Vec3(0f, 0f, 10f), 0f);
        bool ok = TrafficRecoveryPlanner.TryPlan(start, goal, Wheelbase, MaxSteer, out var trajectory);
        Check("straight-ahead planned", ok, $"ok={ok} distance={trajectory.TotalDistance:F2} primitives={trajectory.Count}");
        if (!ok) {
            return;
        }
        Check("straight-ahead distance", MathF.Abs(trajectory.TotalDistance - 10f) < 2.5f,
            $"total={trajectory.TotalDistance:F2} expected≈10");
        bool forwardOnly = true;
        foreach (var primitive in trajectory.Primitives) {
            forwardOnly &= primitive.Gear == RecoveryGear.Forward;
        }
        Check("straight-ahead uses forward gear only", forwardOnly, $"primitives={trajectory.Count}");
        Check("straight-ahead end pose", EndMatches(trajectory, goal, 0.45f, 0.20f),
            $"end={Fmt(EndPosition(trajectory))} expected=(0.00,0.00,10.00)");
    }

    private static void TestReverseOut() {
        var start = new RecoveryPose(new Vec3(0f, 0f, 0f), 0f);
        var goal = new RecoveryPose(new Vec3(0f, 0f, -8f), 0f);
        bool ok = TrafficRecoveryPlanner.TryPlan(start, goal, Wheelbase, MaxSteer, out var trajectory);
        Check("reverse-out planned", ok, $"ok={ok} distance={trajectory.TotalDistance:F2} primitives={trajectory.Count}");
        if (!ok) {
            return;
        }
        bool hasReverse = false;
        foreach (var primitive in trajectory.Primitives) {
            hasReverse |= primitive.Gear == RecoveryGear.Reverse;
        }
        Check("reverse-out uses reverse gear", hasReverse, $"primitives={trajectory.Count}");
        Check("reverse-out end pose", EndMatches(trajectory, goal, 0.45f, 0.20f),
            $"end={Fmt(EndPosition(trajectory))} expected=(0.00,0.00,-8.00)");
    }

    private static void TestTurnAroundBackToLane() {
        // Real incident case: bus is pushed onto the shoulder facing the wrong way; the lane point is
        // ~10 m back along the road. Requires a reversing turnaround, not a simple U-turn arc.
        var start = new RecoveryPose(new Vec3(6f, 0f, 2f), MathF.PI);
        var goal = new RecoveryPose(new Vec3(0f, 0f, 10f), 0f);
        var options = new RecoveryPlannerOptions {
            StepMeters = 1.0f,
            MaxSteps = 80,
            MaxExpandedNodes = 20000,
            GoalPositionTolerance = 0.6f,
            GoalHeadingToleranceRadians = 0.30f,
        };
        bool ok = TrafficRecoveryPlanner.TryPlan(start, goal, Wheelbase, MaxSteer, options, out var trajectory);
        Check("turn-around planned", ok,
            $"ok={ok} distance={trajectory.TotalDistance:F2} primitives={trajectory.Count}");
        if (!ok) {
            return;
        }
        Check("turn-around end pose", EndMatches(trajectory, goal, 0.65f, 0.32f),
            $"end={Fmt(EndPosition(trajectory))} endHeading={EndHeading(trajectory):F2} expected=(0.00,0.00,10.00) h=0.00");
        bool hasReverse = false;
        for (int i = 0; i < trajectory.Count; i++) {
            hasReverse |= trajectory.Primitives[i].Gear == RecoveryGear.Reverse;
        }
        Check("turn-around uses reverse gear", hasReverse, $"primitives={trajectory.Count}");
        Check("turn-around bounded distance", trajectory.TotalDistance < 60f, $"total={trajectory.TotalDistance:F2}");
    }

    private static void TestLateralOffset() {
        // Wreck pushed 5 m sideways, still pointing straight down the lane.
        var start = new RecoveryPose(new Vec3(0f, 0f, 0f), 0f);
        var goal = new RecoveryPose(new Vec3(5f, 0f, 6f), 0f);
        bool ok = TrafficRecoveryPlanner.TryPlan(start, goal, Wheelbase, MaxSteer, out var trajectory);
        Check("lateral-offset planned", ok, $"ok={ok} distance={trajectory.TotalDistance:F2} primitives={trajectory.Count}");
        if (!ok) {
            return;
        }
        Check("lateral-offset end pose", EndMatches(trajectory, goal, 0.5f, 0.2f),
            $"end={Fmt(EndPosition(trajectory))} heading={EndHeading(trajectory):F2}");
        bool passesGoalArea = false;
        for (int i = 0; i < trajectory.SampleCount; i++) {
            var p = trajectory.SamplePositions[i];
            float dx = p.x - goal.Position.x;
            float dz = p.z - goal.Position.z;
            passesGoalArea |= MathF.Sqrt(dx * dx + dz * dz) <= 0.8f;
        }
        Check("lateral-offset samples reach goal", passesGoalArea, $"samples={trajectory.SampleCount}");
    }

    private static void TestHeadingOnlyGoal() {
        var start = new RecoveryPose(new Vec3(-4f, 0f, 9f), -0.3f);
        var goal = new RecoveryPose(new Vec3(-4f, 0f, 9f), -0.3f + MathF.PI * 0.25f);
        bool ok = TrafficRecoveryPlanner.TryPlan(start, goal, Wheelbase, MaxSteer, out var trajectory);
        Check("heading-only planned", ok, $"ok={ok} distance={trajectory.TotalDistance:F2}");
        if (ok) {
            Check("heading-only end pose", EndMatches(trajectory, goal, 0.6f, 0.25f),
                $"end={Fmt(EndPosition(trajectory))} endHeading={EndHeading(trajectory):F2} expected={goal.Heading:F2}");
        }
    }

    private static void TestAlreadyAtGoal() {
        var pose = new RecoveryPose(new Vec3(12f, 0f, -7f), 1.1f);
        bool ok = TrafficRecoveryPlanner.TryPlan(pose, pose, Wheelbase, MaxSteer, out var trajectory);
        Check("already-at-goal accepted", ok && trajectory.Count == 0 && trajectory.SampleCount == 1,
            $"ok={ok} primitives={trajectory.Count} samples={trajectory.SampleCount}");
    }

    private static void TestUnreachableGoal() {
        // 200 m away with ≤48 × 1.25 m steps: must fail gracefully instead of returning junk.
        var start = new RecoveryPose(new Vec3(0f, 0f, 0f), 0f);
        var goal = new RecoveryPose(new Vec3(200f, 0f, 0f), 0f);
        bool ok = TrafficRecoveryPlanner.TryPlan(start, goal, Wheelbase, MaxSteer, out var trajectory);
        Check("unreachable rejected", !ok, $"ok={ok} primitives={trajectory.Count} distance={trajectory.TotalDistance:F2}");
        Check("unreachable leaves empty trajectory", trajectory.IsEmpty, $"samples={trajectory.SampleCount} count={trajectory.Count}");
    }

    private static void TestDeterminism() {
        var start = new RecoveryPose(new Vec3(6f, 0f, 2f), MathF.PI);
        var goal = new RecoveryPose(new Vec3(0f, 0f, 10f), 0f);
        var options = new RecoveryPlannerOptions {
            StepMeters = 1.0f,
            MaxSteps = 80,
            MaxExpandedNodes = 20000,
            GoalPositionTolerance = 0.6f,
            GoalHeadingToleranceRadians = 0.30f,
        };
        bool firstOk = TrafficRecoveryPlanner.TryPlan(start, goal, Wheelbase, MaxSteer, options, out var first);
        bool secondOk = TrafficRecoveryPlanner.TryPlan(start, goal, Wheelbase, MaxSteer, options, out var second);
        Check("determinism setup planned", firstOk && secondOk,
            $"first={firstOk} second={secondOk} distance={first.TotalDistance:F2}");
        bool same = first.Count == second.Count
            && MathF.Abs(first.TotalDistance - second.TotalDistance) < 1e-3f
            && first.SampleCount == second.SampleCount;
        if (same) {
            for (int i = 0; i < first.Count; i++) {
                same &= first.Primitives[i].Gear == second.Primitives[i].Gear
                    && MathF.Abs(first.Primitives[i].DistanceMeters - second.Primitives[i].DistanceMeters) < 1e-4f;
            }
        }
        Check("deterministic output", same,
            $"first={first.Count}seg/{first.TotalDistance:F2}m second={second.Count}seg/{second.TotalDistance:F2}m");
    }

    private static void TestSampleAtClamping() {
        var start = new RecoveryPose(new Vec3(0f, 0f, 0f), 0f);
        var goal = new RecoveryPose(new Vec3(0f, 0f, 9f), 0f);
        if (!TrafficRecoveryPlanner.TryPlan(start, goal, Wheelbase, MaxSteer, out var trajectory)) {
            Check("sample-at-clamping setup", false, "plan failed");
            return;
        }
        trajectory.SampleAt(-5f, out var beginPosition, out _, out var beginGear);
        trajectory.SampleAt(1e6f, out var endPosition, out _, out var endGear);
        Check("sample-at clamps low", MathF.Abs(beginPosition.z) < 0.01f, $"begin={Fmt(beginPosition)}");
        Check("sample-at clamps high", MathF.Abs(endPosition.z - goal.Position.z) < 0.6f,
            $"end={Fmt(endPosition)} expected z≈{goal.Position.z:F2}");
        Check("sample-at gear forward", beginGear == RecoveryGear.Forward && endGear == RecoveryGear.Forward,
            $"begin={beginGear} end={endGear}");
    }

    private static void TestMinimumTurningRadius() {
        // Steer commands are clamped to the wheelbase's kinematic radius; no teleporting sideways.
        var start = new RecoveryPose(new Vec3(0f, 0f, 0f), 0f);
        var goal = new RecoveryPose(new Vec3(0f, 0f, 6f), 0f);
        if (!TrafficRecoveryPlanner.TryPlan(start, goal, 1.4f, 1.6f, out var trajectory)) {
            Check("min-radius setup", false, "plan failed");
            return;
        }
        float maxAbsSteer = 0f;
        for (int i = 0; i < trajectory.Count; i++) {
            maxAbsSteer = MathF.Max(maxAbsSteer, MathF.Abs(trajectory.Primitives[i].SteerRadians));
        }
        Check("clamped wheelbase keeps steer finite", float.IsFinite(maxAbsSteer) && maxAbsSteer <= 1.2f + 1e-3f,
            $"maxSteer={maxAbsSteer:F3} clamped≥? input=1.6 max=1.2");

        // A wheelbase below the minimum must not produce a zero-radius spin.
        if (TrafficRecoveryPlanner.TryPlan(start, new RecoveryPose(new Vec3(6f, 0f, 0f), MathF.PI * 0.5f),
                0.2f, 1.6f, out var tight)) {
            float tightMax = 0f;
            for (int i = 0; i < tight.Count; i++) {
                tightMax = MathF.Max(tightMax, MathF.Abs(tight.Primitives[i].SteerRadians));
            }
            Check("tiny wheelbase stays clamped", tightMax <= 1.2f + 1e-3f, $"maxSteer={tightMax:F3}");
        } else {
            Check("tiny wheelbase stays clamped", true, "plan rejected (acceptable)");
        }
    }

    private static void TestSampleContinuity() {
        var start = new RecoveryPose(new Vec3(1f, 0f, -1f), 2.2f);
        var goal = new RecoveryPose(new Vec3(-3f, 0f, 4f), 2.0f);
        if (!TrafficRecoveryPlanner.TryPlan(start, goal, Wheelbase, MaxSteer, out var trajectory)) {
            Check("sample-continuity setup", false, "plan failed");
            return;
        }
        float worstStep = 0f;
        for (int i = 1; i < trajectory.SampleCount; i++) {
            var a = trajectory.SamplePositions[i - 1];
            var b = trajectory.SamplePositions[i];
            float dx = b.x - a.x;
            float dz = b.z - a.z;
            worstStep = MathF.Max(worstStep, MathF.Sqrt(dx * dx + dz * dz));
        }
        Check("samples are continuous", worstStep <= trajectory.SampleStep * 1.5f + 1e-3f,
            $"worstStep={worstStep:F3} sampleStep={trajectory.SampleStep:F2} samples={trajectory.SampleCount}");
        Check("samples stay on ground plane", trajectory.SamplePositions[0].y == 0f,
            $"y={trajectory.SamplePositions[0].y:F3}");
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

    private static string Fmt(Vec3 value) => $"({value.x:F2},{value.y:F2},{value.z:F2})";

    private static Vec3 EndPosition(RecoveryTrajectory trajectory) =>
        trajectory.SamplePositions[trajectory.SampleCount - 1];

    private static float EndHeading(RecoveryTrajectory trajectory) {
        var forward = trajectory.SampleForwards[trajectory.SampleCount - 1];
        return MathF.Atan2(forward.x, forward.z);
    }

    private static bool EndMatches(RecoveryTrajectory trajectory, in RecoveryPose goal,
                                   float positionTolerance, float headingTolerance) {
        var end = EndPosition(trajectory);
        float dx = end.x - goal.Position.x;
        float dz = end.z - goal.Position.z;
        float headingError = MathF.Abs(TrafficRecoveryPlanner.AngleDelta(EndHeading(trajectory), goal.Heading));
        return MathF.Sqrt(dx * dx + dz * dz) <= positionTolerance + 0.05f && headingError <= headingTolerance;
    }
}
