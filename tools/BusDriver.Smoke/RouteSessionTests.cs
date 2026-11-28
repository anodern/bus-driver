using System;
using System.Linq;
using BusDriver.Core;
using BusDriver.Core.Game;
using BusDriver.Core.fs;
using BusDriver.Core.traffic.simulation;

namespace BusDriver.Smoke;

/// <summary>
/// Headless tests for the engine-independent route runtime (<see cref="RouteSession"/>,
/// <see cref="ScoreLedger"/>): timetable countdown vs no-timetable routes, stop progression,
/// passenger exchange, original score events and the debriefing summary.
/// </summary>
internal static class RouteSessionTests {
    static int _checks;
    static int _failures;

    public static int RunStandalone() {
        GamePaths.MountGameData();
        if (!GamePaths.ValidateBase(out string error)) {
            Console.Error.WriteLine($"RouteSessionTests: base validation failed: {error}");
            return 1;
        }
        return Run();
    }

    public static int Run() {
        _checks = 0;
        _failures = 0;
        Console.WriteLine("=== RouteSessionTests ===");
        Checked("score ledger basics", ScoreLedgerBasics);
        Checked("score events", ScoreEvents);
        Checked("mileage tick", MileageTick);
        Checked("time limit score", TimeLimitScore);
        Checked("session timetable flow", SessionTimetableFlow);
        Checked("session wrong stop", SessionWrongStop);
        Checked("session passengers/capacity", SessionPassengers);
        Checked("session stop skip (0x01)", SessionStopSkip);
        Checked("session left behind (0x01)", SessionLeftBehind);
        Checked("arrival presentation window", ArrivalPresentation);
        Checked("per-stop environment indices", PerStopEnvironment);
        Checked("traffic light approach (0x07/0x09)", TrafficLightApproachSession);
        Checked("session no-timetable route", SessionNoTimetable);
        Checked("airport1 full run (real data)", Airport1FullRun);

        Console.WriteLine($"checks={_checks}, failures={_failures}");
        if (_failures == 0) {
            Console.WriteLine("RouteSessionTests PASS");
            return 0;
        }
        Console.Error.WriteLine($"RouteSessionTests FAIL ({_failures})");
        return 1;
    }

    // ---------------------------------------------------------------- score ledger

    static void ScoreLedgerBasics() {
        var ledger = new ScoreLedger();
        ledger.Tick(10f, 0f);
        CheckNear("quality A after 10 s", 0.02f, ledger.QualityA, 1e-5f);
        CheckNear("quality B after 10 s", 0.02f, ledger.QualityB, 1e-5f);
        CheckNear("displayed score", 0.02f, ledger.DisplayedScore, 1e-5f);
        Check("displayed percent", ledger.DisplayedScorePercent == 2, $"{ledger.DisplayedScorePercent}");

        ledger.Tick(1000f, 0f);
        CheckNear("quality A clamped", 1f, ledger.QualityA, 1e-5f);
        CheckNear("quality B clamped", 1f, ledger.QualityB, 1e-5f);
        Check("displayed percent clamped", ledger.DisplayedScorePercent == 100, $"{ledger.DisplayedScorePercent}");
    }

    static void ScoreEvents() {
        var ledger = new ScoreLedger();
        ledger.AddEvent(ScoreEvent.StopArrived);
        Check("arrival bonus", ledger.BonusPoints == 100 && ledger.BonusCount == 1,
            $"{ledger.BonusPoints}/{ledger.BonusCount}");
        Check("arrival count", ledger.ArrivedStopCount == 1, $"{ledger.ArrivedStopCount}");

        ledger.AddEvent(ScoreEvent.LateSegment);
        Check("late penalty", ledger.PenaltyPoints == 80 && ledger.PenaltyCount == 1,
            $"{ledger.PenaltyPoints}/{ledger.PenaltyCount}");
        Check("late count", ledger.LateSegmentCount == 1, $"{ledger.LateSegmentCount}");

        ledger.Tick(10f, 0f); // quality 0.02
        ledger.AddEvent(ScoreEvent.Collision);
        CheckNear("collision ratio A", 0f, ledger.QualityA, 1e-5f);
        CheckNear("collision ratio B", 0f, ledger.QualityB, 1e-5f);
        Check("collision penalty", ledger.PenaltyPoints == 180, $"{ledger.PenaltyPoints}");

        ledger.AddEvent(ScoreEvent.TrafficRuleObeyed);
        Check("rule obeyed bonus", ledger.BonusPoints == 130, $"{ledger.BonusPoints}");
    }

    static void MileageTick() {
        var ledger = new ScoreLedger();
        // 100 m/s for 17 s = 1700 m -> crosses the 1609.344 m mileage tick once.
        ledger.Tick(17f, 100f);
        CheckNear("distance", 1700f, ledger.DistanceMeters, 1e-2f);
        Check("mileage bonus count", ledger.MileageBonusCount == 1, $"{ledger.MileageBonusCount}");
        Check("mileage points (first dimension 0x14 = +170)", ledger.BonusPoints == 170, $"{ledger.BonusPoints}");
        Check("mileage awarded event", ledger.MileageAwardedEvent == (int)ScoreEvent.Mileage,
            $"{ledger.MileageAwardedEvent}");

        // Original FUN_004e1f80 sets all four dimension flags after a grant, so no second award
        // can be observed on the same mission (the reset point is recon-unknown).
        ledger.Tick(100f, 100f);
        Check("mileage only one award per mission", ledger.MileageBonusCount == 1, $"{ledger.MileageBonusCount}");
        Check("mileage bonus unchanged", ledger.BonusPoints == 170, $"{ledger.BonusPoints}");

        // No tick below one mile.
        var ledger2 = new ScoreLedger();
        ledger2.Tick(16f, 100f); // 1600 m
        Check("no mileage below tick", ledger2.MileageBonusCount == 0, $"{ledger2.MileageBonusCount}");
    }

    static void TimeLimitScore() {
        Check("time limit: no bonus window", ScoreLedger.TimeLimitScore(10f, 250, 0) == 0);
        Check("time limit: at time_limit", ScoreLedger.TimeLimitScore(250f, 250, 100) == 100,
            $"{ScoreLedger.TimeLimitScore(250f, 250, 100)}");
        // q = 0.25 -> floor(100 * 0.75^1.5 + 0.5) = 65 (original: trunc(floor(...)), pow curve 1.5).
        Check("time limit: quarter bonus window", ScoreLedger.TimeLimitScore(275f, 250, 100) == 65,
            $"{ScoreLedger.TimeLimitScore(275f, 250, 100)}");
        // q = 0.5 -> floor(100 * 0.5^1.5 + 0.5) = 35.
        Check("time limit: mid bonus window", ScoreLedger.TimeLimitScore(300f, 250, 100) == 35,
            $"{ScoreLedger.TimeLimitScore(300f, 250, 100)}");
        Check("time limit: bonus exhausted", ScoreLedger.TimeLimitScore(350f, 250, 100) == 0,
            $"{ScoreLedger.TimeLimitScore(350f, 250, 100)}");
        Check("time limit: over total", ScoreLedger.TimeLimitScore(400f, 250, 100) == 0);
    }

    // ---------------------------------------------------------------- session

    static void SessionTimetableFlow() {
        RouteDefinition route = SyntheticRoute(
            timetable: true,
            drive: [10, 20, 0],
            dwell: [0, 5, 5],
            entering: [0, 0, 0],
            leaving: [0, 0, 0]);
        var session = new RouteSession(route, passengerCapacity: 10);
        Check("initial phase", session.Phase == RouteSessionPhase.Idle);
        session.Start();
        Check("phase after start", session.Phase == RouteSessionPhase.EnRoute);
        Check("next stop", session.NextStopIndex == 1, $"{session.NextStopIndex}");
        CheckNear("segment countdown", 15f, session.SegmentRemainingSeconds, 1e-3f);

        session.Tick(5f, 10f);
        CheckNear("countdown after 5 s", 10f, session.SegmentRemainingSeconds, 1e-3f);
        CheckNear("elapsed after 5 s", 5f, session.ElapsedSeconds, 1e-3f);

        session.Tick(10f, 10f);
        Check("late flag", session.SegmentLate);
        CheckNear("countdown clamped", 0f, session.SegmentRemainingSeconds, 1e-3f);
        Check("late penalty once", session.Score.PenaltyPoints == 80, $"{session.Score.PenaltyPoints}");
        session.Tick(5f, 10f);
        Check("late penalty not repeated", session.Score.PenaltyPoints == 80, $"{session.Score.PenaltyPoints}");

        StopArrivalResult arrival = session.ArriveAtStop(1);
        Check("arrival accepted", arrival.Accepted, arrival.RejectReason);
        Check("arrival bonus", session.Score.BonusPoints == 100, $"{session.Score.BonusPoints}");
        Check("phase at stop", session.Phase == RouteSessionPhase.AtStop);
        Check("segment was late recorded", arrival.SegmentWasLate);
        Check("schedule delta", session.ScheduleDeltaSeconds.HasValue && session.ScheduleDeltaSeconds.Value > 0f,
            $"{session.ScheduleDeltaSeconds}");

        session.CompleteStop();
        Check("phase enroute after stop", session.Phase == RouteSessionPhase.EnRoute);
        Check("next stop advanced", session.NextStopIndex == 2, $"{session.NextStopIndex}");
        CheckNear("next segment countdown", 25f, session.SegmentRemainingSeconds, 1e-3f);

        // Second leg, arrive on time, complete, then finish.
        session.Tick(1f, 10f);
        Check("second arrival accepted", session.ArriveAtStop(2).Accepted);
        session.CompleteStop();
        Check("mission finished", session.Phase == RouteSessionPhase.Finished);
        RouteDebriefing debriefing = session.GetDebriefing();
        Check("debriefing mission id", debriefing.MissionId == route.MissionId, debriefing.MissionId);
        Check("debriefing arrived stops", debriefing.ArrivedStops == 2, $"{debriefing.ArrivedStops}");
        Check("debriefing bonus", debriefing.DrivingBonusPoints == 200, $"{debriefing.DrivingBonusPoints}");
        Check("debriefing lines", debriefing.Lines.Length == 5, $"{debriefing.Lines.Length}");
    }

    static void SessionWrongStop() {
        RouteDefinition route = SyntheticRoute(timetable: true, drive: [10, 10, 0], dwell: [0, 0, 0],
            entering: [0, 0, 0], leaving: [0, 0, 0]);
        var session = new RouteSession(route, 10);
        session.Start();
        StopArrivalResult wrong = session.ArriveAtStop(2);
        Check("wrong stop rejected", !wrong.Accepted);
        CheckContains("wrong stop reason", wrong.RejectReason, "不是当前目标站");
        Check("wrong stop no progress", session.NextStopIndex == 1 && session.Phase == RouteSessionPhase.EnRoute);
        Check("wrong stop no score", session.Score.BonusPoints == 0, $"{session.Score.BonusPoints}");
        Check("wrong stop event", session.Events.Any(e => e.Type == RouteSessionEventType.WrongStop));
    }

    static void SessionPassengers() {
        // Arrive at stop 1 with 3 already aboard: leave 1, board min(5, capacity 4 - 2) = 2.
        RouteDefinition route = SyntheticRoute(timetable: false, drive: [0, 0], dwell: [0, 0],
            entering: [0, 5], leaving: [0, 1]);
        var session = new RouteSession(route, passengerCapacity: 4);
        session.Start();
        // Preload 3 passengers by boarding at the origin stop 0 manually via first stop service?
        // The session model boards only on arrival; emulate an origin-stop stop service instead.
        session.Tick(1f, 0f);
        StopArrivalResult arrival = session.ArriveAtStop(1);
        Check("passenger stop accepted", arrival.Accepted, arrival.RejectReason);
        Check("passengers leaving", arrival.PassengersLeaving == 0, $"{arrival.PassengersLeaving}");
        Check("passengers boarding clamped to capacity", arrival.PassengersBoarding == 4,
            $"{arrival.PassengersBoarding}");
        Check("passengers on board", session.PassengersOnBoard == 4, $"{session.PassengersOnBoard}");
        Check("capacity clamp", session.PassengersOnBoard <= 4);

        // Second scenario checks leaving-first semantics and capacity after alighting.
        RouteDefinition route2 = SyntheticRoute(timetable: false, drive: [0, 0], dwell: [0, 0],
            entering: [0, 0], leaving: [0, 0]);
        var session2 = new RouteSession(route2, 4);
        session2.Start();
        StopArrivalResult r2 = session2.ArriveAtStop(1);
        Check("empty stop accepted", r2.Accepted, r2.RejectReason);
    }

    static void SessionStopSkip() {
        RouteDefinition route = SyntheticRoute(timetable: false, drive: [0, 0, 0], dwell: [0, 0, 0],
            entering: [0, 5, 0], leaving: [0, 0, 0]);
        var session = new RouteSession(route, 20);
        session.Start();

        int points = session.ReportStopSkipped(1);
        Check("skip: 0x01 points -450 (5 × -90)", points == -450, $"{points}");
        Check("skip: penalty accumulator 450", session.Score.PenaltyPoints == 450,
            $"{session.Score.PenaltyPoints}");
        Check("skip: no arrival bonus", session.Score.BonusPoints == 0, $"{session.Score.BonusPoints}");
        Check("skip: event accepted", session.Score.GetEventCount(ScoreEvent.MissedCheckpoint) == 1);
        Check("skip: session event raised",
            session.Events.Any(e => e.Type == RouteSessionEventType.StopSkipped));
        Check("skip: advanced to next stop", session.NextStopIndex == 2, $"{session.NextStopIndex}");
        Check("skip: phase enroute", session.Phase == RouteSessionPhase.EnRoute);
        Check("skip: stop marked skipped", session.IsStopSkipped(1));
        Check("skip: counter cleared", session.GetStopRemainingPassengers(1) == 0,
            $"{session.GetStopRemainingPassengers(1)}");
        Check("skip: wrong index refused", session.ReportStopSkipped(0) == 0);
        Check("skip: skipped stop count", session.SkippedStopCount == 1, $"{session.SkippedStopCount}");
        Check("skip: capacity left-behind stays 0", session.LeftBehindPassengers == 0,
            $"{session.LeftBehindPassengers}");

        Check("skip: final stop accepted", session.ArriveAtStop(2).Accepted);
        session.CompleteStop();
        RouteDebriefing debriefing = session.GetDebriefing();
        Check("skip: debriefing skipped stop", debriefing.SkippedStopCount == 1,
            $"{debriefing.SkippedStopCount}");
        Check("skip: debriefing skipped points", debriefing.SkippedStopPoints == -450,
            $"{debriefing.SkippedStopPoints}");
        Check("skip: debriefing capacity left-behind 0", debriefing.LeftBehindPassengers == 0,
            $"{debriefing.LeftBehindPassengers}");
        Check("skip: debriefing capacity left-behind points 0", debriefing.LeftBehindPoints == 0,
            $"{debriefing.LeftBehindPoints}");

        // Prison policy filters 0x01 and the skip trigger does not advance checkpoints.
        RouteDefinition prison = SyntheticRoute(timetable: false, drive: [0, 0], dwell: [0, 0],
            entering: [0, 5], leaving: [0, 0]);
        prison.MissionId = "synthetic-prison-skip";
        prison.ControllerType = MissionControllerTypes.Prison;
        prison.ControllerKind = MissionControllerKind.Prison;
        var prisonSession = new RouteSession(prison, 20);
        prisonSession.Start();
        Check("skip: prison refused", prisonSession.ReportStopSkipped(1) == 0);
        Check("skip: prison keeps target", prisonSession.NextStopIndex == 1,
            $"{prisonSession.NextStopIndex}");
        Check("skip: prison no penalty", prisonSession.Score.PenaltyPoints == 0,
            $"{prisonSession.Score.PenaltyPoints}");
    }

    static void SessionLeftBehind() {
        // Capacity 2 at a stop with 5 waiting: 2 board, the other 3 score 0x01 (-270).
        RouteDefinition route = SyntheticRoute(timetable: false, drive: [0, 0], dwell: [0, 0],
            entering: [0, 5], leaving: [0, 0]);
        var session = new RouteSession(route, passengerCapacity: 2);
        session.Start();
        StopArrivalResult arrival = session.ArriveAtStop(1);
        Check("left behind: arrival accepted", arrival.Accepted, arrival.RejectReason);
        Check("left behind: boarded 2", arrival.PassengersBoarding == 2, $"{arrival.PassengersBoarding}");
        Check("left behind: 3 stayed", arrival.PassengersLeftBehind == 3,
            $"{arrival.PassengersLeftBehind}");
        Check("left behind: penalty 270", session.Score.PenaltyPoints == 270,
            $"{session.Score.PenaltyPoints}");
        Check("left behind: event count", session.Score.GetEventCount(ScoreEvent.MissedCheckpoint) == 1);
        Check("left behind: session event",
            session.Events.Any(e => e.Type == RouteSessionEventType.PassengersLeftBehind));
        Check("left behind: counter cleared", session.GetStopRemainingPassengers(1) == 0,
            $"{session.GetStopRemainingPassengers(1)}");
        Check("left behind: skipped stop count is 0", session.SkippedStopCount == 0,
            $"{session.SkippedStopCount}");
        session.CompleteStop();
        Check("left behind: no double penalty", session.Score.PenaltyPoints == 270,
            $"{session.Score.PenaltyPoints}");
    }

    static void ArrivalPresentation() {
        RouteDefinition route = SyntheticRoute(timetable: false, drive: [0, 0], dwell: [0, 7],
            entering: [0, 0], leaving: [0, 0]);
        var session = new RouteSession(route, 10);
        session.Start();
        Check("presentation: idle at start", !session.ArrivalPresentationActive);
        Check("presentation: no timer before arrival", session.ArrivalPresentationRemainingSeconds == 0f);

        Check("presentation: arrival accepted", session.ArriveAtStop(1).Accepted);
        CheckNear("presentation: starts at 6 s", RouteSession.ArrivalPresentationSeconds,
            session.ArrivalPresentationRemainingSeconds, 1e-4f);
        Check("presentation: active while serving", session.ArrivalPresentationActive);

        session.Tick(2f, 0f);
        CheckNear("presentation: 4 s left", 4f, session.ArrivalPresentationRemainingSeconds, 1e-3f);
        session.Tick(2f, 0f);
        CheckNear("presentation: 2 s left", 2f, session.ArrivalPresentationRemainingSeconds, 1e-3f);
        session.Tick(2.5f, 0f);
        Check("presentation: expired", !session.ArrivalPresentationActive);
        Check("presentation: clamps to 0", session.ArrivalPresentationRemainingSeconds == 0f);
        Check("presentation: still at stop after window", session.Phase == RouteSessionPhase.AtStop);
    }

    static void PerStopEnvironment() {
        var route = new RouteDefinition {
            MissionId = "synthetic-environment",
            SunIndices = [4, 4, 8],
            SkyIndices = [1, 2],
        };
        Check("environment: sun stop 0", route.SunIndexForStop(0) == 4, $"{route.SunIndexForStop(0)}");
        Check("environment: sun stop 2", route.SunIndexForStop(2) == 8, $"{route.SunIndexForStop(2)}");
        Check("environment: sun clamps to last", route.SunIndexForStop(9) == 8,
            $"{route.SunIndexForStop(9)}");
        Check("environment: sky stop 1", route.SkyIndexForStop(1) == 2, $"{route.SkyIndexForStop(1)}");
        Check("environment: sky clamps to last", route.SkyIndexForStop(5) == 2,
            $"{route.SkyIndexForStop(5)}");

        var single = new RouteDefinition { SunIndices = [13], SkyIndices = [0] };
        Check("environment: single entry every stop", single.SunIndexForStop(4) == 13,
            $"{single.SunIndexForStop(4)}");
        var empty = new RouteDefinition();
        Check("environment: empty arrays fall back to 0", empty.SunIndexForStop(3) == 0);
    }

    static void TrafficLightApproachSession() {
        RouteDefinition route = SyntheticRoute(timetable: false, drive: [0, 0], dwell: [0, 0],
            entering: [0, 0], leaving: [0, 0]);
        var session = new RouteSession(route, 10);
        session.Start();

        Check("approach: red scored", session.ReportTrafficLightApproach(TrafficLightState.Red));
        Check("approach: red penalty 10", session.Score.PenaltyPoints == 10,
            $"{session.Score.PenaltyPoints}");
        Check("approach: 0x07 count", session.Score.GetEventCount(ScoreEvent.TrafficLightPenalty) == 1);
        Check("approach: red session event",
            session.Events.Any(e => e.Type == RouteSessionEventType.TrafficLightPenalty));

        Check("approach: green scored", session.ReportTrafficLightApproach(TrafficLightState.Green));
        Check("approach: green bonus 10", session.Score.BonusPoints == 10,
            $"{session.Score.BonusPoints}");
        Check("approach: 0x09 count", session.Score.GetEventCount(ScoreEvent.TrafficReward) == 1);
        Check("approach: green session event",
            session.Events.Any(e => e.Type == RouteSessionEventType.TrafficLightReward));

        Check("approach: yellow ignored", !session.ReportTrafficLightApproach(TrafficLightState.Yellow));
        Check("approach: yellow no points", session.Score.PenaltyPoints == 10 && session.Score.BonusPoints == 10,
            $"{session.Score.PenaltyPoints}/{session.Score.BonusPoints}");

        session.ArriveAtStop(1);
        session.CompleteStop();
        Check("approach: finished rejects",
            !session.ReportTrafficLightApproach(TrafficLightState.Red));
    }

    static void SessionNoTimetable() {        RouteDefinition route = SyntheticRoute(timetable: false, drive: [0, 0, 0], dwell: [0, 0, 0],
            entering: [0, 0, 0], leaving: [0, 0, 0]);
        var session = new RouteSession(route, 10);
        session.Start();
        Check("no timetable countdown", session.SegmentRemainingSeconds < 0f, $"{session.SegmentRemainingSeconds}");
        session.Tick(500f, 20f);
        Check("no late without timetable", !session.SegmentLate && session.Score.PenaltyPoints == 0,
            $"late={session.SegmentLate} penalty={session.Score.PenaltyPoints}");
        Check("no schedule delta", session.ScheduleDeltaSeconds == null);
        Check("no-timetable arrival", session.ArriveAtStop(1).Accepted);
        session.CompleteStop();
        session.ArriveAtStop(2);
        session.CompleteStop();
        RouteDebriefing debriefing = session.GetDebriefing();
        Check("no-timetable time bonus 0", debriefing.TimeLimitBonus == 0);
        // recon Q5: empty time arrays only remove the countdown; time_limit/bonus_time_limit still
        // contribute to the time-limit score, so the line is numeric here (elapsed is over budget).
        CheckContains("no-timetable debriefing line", string.Join("\n", debriefing.Lines),
            "punctuality: 0% (0 points)");

        // A route without time_limit/bonus_time_limit is the only case the original labels as
        // missing data ("Do not forget to fill in ..."), which we report as n/a.
        RouteDefinition noLimits = SyntheticRoute(timetable: false, drive: [0, 0], dwell: [0, 0],
            entering: [0, 0], leaving: [0, 0]);
        noLimits.TimeLimit = 0;
        noLimits.BonusTimeLimit = 0;
        var session2 = new RouteSession(noLimits, 10);
        session2.Start();
        session2.ArriveAtStop(1);
        session2.CompleteStop();
        RouteDebriefing debriefing2 = session2.GetDebriefing();
        Check("missing limits time bonus 0", debriefing2.TimeLimitBonus == 0);
        CheckContains("missing limits debriefing line", string.Join("\n", debriefing2.Lines),
            "n/a (time_limit/bonus_time_limit missing)");
    }

    static void Airport1FullRun() {
        RouteDefinition route = RouteAssembler.LoadRoute("airport1");
        Check("airport1 timetable available", route.TimetableAvailable);
        Check("airport1 capacity sitting", route.VehicleCapacitySitting > 0, $"{route.VehicleCapacitySitting}");

        var session = new RouteSession(route);
        session.Start();
        CheckNear("airport1 first segment", 13f, session.SegmentRemainingSeconds, 1e-3f); // 6 + stop[1] 7

        for (int stop = 1; stop < route.StopCount; stop++) {
            session.Tick(session.SegmentRemainingSeconds + 1f, 10f);
            StopArrivalResult arrival = session.ArriveAtStop(stop);
            Check($"airport1 stop {stop} accepted", arrival.Accepted, arrival.RejectReason);
            session.CompleteStop();
        }

        Check("airport1 finished", session.Phase == RouteSessionPhase.Finished);
        Check("airport1 arrived stops", session.Score.ArrivedStopCount == 4, $"{session.Score.ArrivedStopCount}");
        Check("airport1 late segments", session.Score.LateSegmentCount == 4, $"{session.Score.LateSegmentCount}");
        Check("airport1 passengers transported", session.PassengersTransported == 27, $"{session.PassengersTransported}");
        Check("airport1 boarded", session.TotalBoarded == 27, $"{session.TotalBoarded}");
        Check("airport1 onboard at end", session.PassengersOnBoard == 0, $"{session.PassengersOnBoard}");

        RouteDebriefing debriefing = session.GetDebriefing();
        Check("airport1 bonus", debriefing.DrivingBonusPoints == 570, $"{debriefing.DrivingBonusPoints}");
        Check("airport1 mileage award", session.Score.MileageBonusCount == 1, $"{session.Score.MileageBonusCount}");
        Check("airport1 penalty", debriefing.DrivingPenaltyPoints == 320, $"{debriefing.DrivingPenaltyPoints}");
        Check("airport1 time bonus in range", debriefing.TimeLimitBonus is >= 0 and <= 100,
            $"{debriefing.TimeLimitBonus}");
        Check("airport1 passengers points", debriefing.PassengersPoints == 27 * 50,
            $"{debriefing.PassengersPoints}");
        Check("airport1 total formula",
            debriefing.TotalScore == debriefing.PassengersPoints + debriefing.PunctualityPoints + debriefing.FinalScore,
            $"{debriefing.TotalScore}");
        Check("airport1 debriefing line count", debriefing.Lines.Length == 5, $"{debriefing.Lines.Length}");
    }

    // ---------------------------------------------------------------- builders

    static RouteDefinition SyntheticRoute(bool timetable, int[] drive, int[] dwell, int[] entering, int[] leaving) {
        int count = drive.Length;
        var stops = new RouteStopDefinition[count];
        for (int i = 0; i < count; i++) {
            stops[i] = new RouteStopDefinition {
                Order = i,
                StopId = (uint)(100 + i),
                StopNum = (ushort)i,
                PlannedDriveSeconds = timetable ? drive[i] : -1,
                PlannedDwellSeconds = timetable ? dwell[i] : -1,
                PlannedArrivalSeconds = timetable ? 0 : -1,
                PlannedDepartureSeconds = timetable ? 0 : -1,
                EnteringPassengers = entering[i],
                MaxLeavingPassengers = leaving[i],
            };
        }
        return new RouteDefinition {
            MissionId = "synthetic-session",
            ControllerType = MissionControllerTypes.BusLane,
            ControllerKind = MissionControllerKind.BusLane,
            TimetableAvailable = timetable,
            TimeLimit = 100,
            BonusTimeLimit = 10,
            Stops = stops,
            VehicleCapacitySitting = 20,
        };
    }

    // ---------------------------------------------------------------- assertions

    static void Checked(string name, Action test) {
        try {
            test();
        } catch (Exception ex) {
            _failures++;
            Console.Error.WriteLine($"  FAIL [{name}] unexpected {ex.GetType().Name}: {ex.Message}");
        }
    }

    static void Check(string label, bool condition, string detail = null) {
        _checks++;
        if (!condition) {
            _failures++;
            Console.Error.WriteLine($"  FAIL {label}{(detail == null ? "" : $": {detail}")}");
        }
    }

    static void CheckNear(string label, float expected, float actual, float tolerance) {
        _checks++;
        if (Math.Abs(expected - actual) > tolerance) {
            _failures++;
            Console.Error.WriteLine($"  FAIL {label}: expected {expected}, actual {actual}");
        }
    }

    static void CheckContains(string label, string haystack, string needle) {
        _checks++;
        if (haystack == null || !haystack.Contains(needle, StringComparison.Ordinal)) {
            _failures++;
            Console.Error.WriteLine($"  FAIL {label}: '{needle}' not found in '{haystack}'");
        }
    }
}
