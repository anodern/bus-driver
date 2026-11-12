using System;
using System.Collections.Generic;

namespace BusDriver.Core.Game;

/// <summary>One dispatch record of <see cref="ScoreLedger"/> (accepted or filtered).</summary>
public sealed class ScoreLogEntry {
    public ScoreEvent Event { get; init; }
    public int EventId => (int)Event;
    /// <summary>Signed points the event awarded (positive = bonus, negative = penalty).</summary>
    public int Points { get; init; }
    /// <summary>Ledger clock at dispatch time (seconds since the ledger started ticking).</summary>
    public float ElapsedSeconds { get; init; }
    /// <summary>True when the event passed policy/condition/cooldown/one-shot guards.</summary>
    public bool Accepted { get; init; }
    /// <summary>Why a rejected event did not score ("policy", "condition", "cooldown", "once", …).</summary>
    public string Reason { get; init; } = "";
}

/// <summary>
/// Engine-independent subset of the original bus-lane score object (mission_score_t):
/// <list type="bullet">
/// <item>Two 0..1 quality meters (+0x70 / +0x74), each growing +0.002/s and clamped to [0,1];
/// the displayed mission score (mission_data+0x68) is their average.</item>
/// <item>Bonus/penalty accumulators (+0x5c/+0x60 rewards, +0x44/+0x48 penalties) feeding the
/// debriefing lines "driving bonus" / "driving penalty".</item>
/// <item>The complete original add_score point table (0x00–0x16, see
/// <see cref="ScoreEventCatalog"/>) with per-event cooldowns, one-shot guards, variable point
/// values and the quality-meter ratios of FUN_004e1200/FUN_004e1390.</item>
/// <item>Mileage tick: accumulated distance (metres) &gt; 1609.344 m grants one of the four mileage
/// score dimensions (events 0x11 +15 / 0x12 +40 / 0x13 +90 / 0x14 +170) and then sets all dimension
/// flags, so at most one mileage award is granted per mission (recon/runtime-recon.md Q4; the flag
/// reset point is recon-unknown).</item>
/// </list>
/// The ledger also enforces the per-controller filter (<see cref="MissionScoringPolicy"/>): prison
/// missions only score the events the original prison wrapper forwards. Unknown original details are
/// marked with <c>recon unknown</c> and keep the neutral behaviour instead of inventing a rule.
/// </summary>
public sealed class ScoreLedger {
    /// <summary>Mission_score_t quality meter growth per second (+0x70/+0x74, docs §3.11).</summary>
    public const float QualityGrowthPerSecond = 0.002f;
    /// <summary>Mileage tick distance: 1609.344 m (1 mile equivalent, docs §3.11).</summary>
    public const float MileageTickMeters = 1609.344f;

    readonly List<ScoreLogEntry> _log = [];
    readonly Dictionary<ScoreEvent, int> _eventCounts = [];
    readonly Dictionary<ScoreEvent, int> _eventPoints = [];
    readonly bool[] _onceGranted = new bool[ScoreEventCatalog.MaxEventId + 1];
    readonly float[] _cooldowns = new float[ScoreEventCatalog.MaxEventId + 1];

    /// <summary>Creates a bus-lane ledger (the historical default).</summary>
    public ScoreLedger() : this(MissionScoringPolicy.BusLine) { }

    /// <summary>Creates a ledger with the controller-specific add_score filter.</summary>
    public ScoreLedger(MissionScoringPolicy policy) {
        Policy = policy;
    }

    /// <summary>Controller policy applied to every <see cref="AddEvent(ScoreEvent, float, bool)"/> dispatch.</summary>
    public MissionScoringPolicy Policy { get; }

    /// <summary>Ledger clock advanced by <see cref="Tick"/> (seconds).</summary>
    public float ElapsedSeconds { get; private set; }

    /// <summary>All dispatches in order, including filtered ones (for HUD/debug/结算明细).</summary>
    public IReadOnlyList<ScoreLogEntry> Log => _log;

    /// <summary>Quality meter A (original this+0x70, 0..1).</summary>
    public float QualityA { get; private set; }
    /// <summary>Quality meter B (original this+0x74, 0..1).</summary>
    public float QualityB { get; private set; }
    /// <summary>mission_data+0x68: (QualityA + QualityB) * 0.5, 0..1.</summary>
    public float DisplayedScore => (QualityA + QualityB) * 0.5f;
    /// <summary>Displayed score as a 0..100 percentage. The original stores a 0..1 float; how the
    /// debriefing rounds it to a percentage is part of the pending recon.</summary>
    public int DisplayedScorePercent => ClampToBytePercent(MathF.Round(DisplayedScore * 100f));

    public int BonusPoints { get; private set; }
    public int BonusCount { get; private set; }
    public int PenaltyPoints { get; private set; }
    public int PenaltyCount { get; private set; }

    /// <summary>
    /// mission_data+0x68: the value the original stores in the save's high-score row, i.e. the sum
    /// of all awarded bonus points minus all penalty points, clamped to [−9999, 100000]
    /// (docs/busdriver-exe-recon.md §3.10/§3.11: <c>mission_data+0x68 = clamp(ftol(Σ奖+Σ罚), …)</c>,
    /// where the penalty accumulator already stores penalties as negatives).
    /// </summary>
    public int FinalScore => Math.Clamp(BonusPoints - PenaltyPoints, -9999, 100000);

    public float DistanceMeters { get; private set; }
    public int MileageBonusCount { get; private set; }
    public int ArrivedStopCount { get; private set; }
    public int LateSegmentCount { get; private set; }

    float _mileageAccumulator;
    bool _mileageAwardGranted;

    /// <summary>Event id (0x11..0x14) of the mileage award granted this mission, or 0 when none yet.</summary>
    public int MileageAwardedEvent { get; private set; }

    /// <summary>Number of accepted dispatches of one event.</summary>
    public int GetEventCount(ScoreEvent scoreEvent) =>
        _eventCounts.TryGetValue(scoreEvent, out int count) ? count : 0;

    /// <summary>Signed points accumulated by one event (bonus positive, penalty negative).</summary>
    public int GetEventPoints(ScoreEvent scoreEvent) =>
        _eventPoints.TryGetValue(scoreEvent, out int points) ? points : 0;

    /// <summary>Advances the quality meters, the cooldowns and the mileage score tick.</summary>
    public void Tick(float deltaSeconds, float speedMetersPerSecond) {
        if (deltaSeconds <= 0f) {
            return;
        }

        ElapsedSeconds += deltaSeconds;
        QualityA = Math.Clamp(QualityA + QualityGrowthPerSecond * deltaSeconds, 0f, 1f);
        QualityB = Math.Clamp(QualityB + QualityGrowthPerSecond * deltaSeconds, 0f, 1f);

        for (int i = ScoreEventCatalog.MinEventId; i <= ScoreEventCatalog.MaxEventId; i++) {
            if (_cooldowns[i] > 0f) {
                _cooldowns[i] = MathF.Max(0f, _cooldowns[i] - deltaSeconds);
            }
        }

        float distance = MathF.Max(0f, speedMetersPerSecond) * deltaSeconds;
        DistanceMeters += distance;
        _mileageAccumulator += distance;
        if (_mileageAccumulator > MileageTickMeters && !_mileageAwardGranted) {
            // Original FUN_004e1f80: take the first dimension flag that is still 0 from
            // this+0xb0 / this+0xc0, then set all four flags to 1. The dimension order recorded in
            // docs/busdriver-exe-recon.md §3.11 is {0x14, 0x13, 0x12, 0x11}, so the first grant is
            // 0x14 (+170, mile_no_any). The flag reset point is recon-unknown; until then the
            // conservative neutral choice is one mileage award per mission.
            //
            // The mileage accumulator is a separate original function (not the add_score wrapper),
            // so the prison-line add_score filter does not apply to it here.
            _mileageAccumulator = 0f;
            _mileageAwardGranted = true;
            ScoreEventRule rule = ScoreEventCatalog.Get(ScoreEvent.Mileage);
            Apply(rule, value: 0f, conditionMet: true, bypassPolicy: true);
            MileageAwardedEvent = (int)ScoreEvent.Mileage;
            MileageBonusCount++;
        }
    }

    /// <summary>
    /// Dispatches one original score event with a variable value and an explicit condition.
    /// Returns false when the policy, a condition, a cooldown or a one-shot guard rejected it.
    /// Unknown ids above the recovered table are ignored (they are not original add_score events).
    /// </summary>
    public bool AddEvent(ScoreEvent scoreEvent, float value, bool conditionMet = true) {
        if (!ScoreEventCatalog.TryGet(scoreEvent, out ScoreEventRule rule)) {
            _log.Add(new ScoreLogEntry {
                Event = scoreEvent,
                Points = 0,
                ElapsedSeconds = ElapsedSeconds,
                Accepted = false,
                Reason = "unknown event id",
            });
            return false;
        }
        return Apply(rule, value, conditionMet);
    }

    /// <summary>
    /// Historical convenience API: dispatches a fixed-point event <paramref name="repeat"/> times
    /// (all variable events score 0 here because no value is supplied). Unhandled ids throw, exactly
    /// like the pre-S0 implementation.
    /// </summary>
    public void AddEvent(ScoreEvent scoreEvent, int repeat = 1) {
        if (repeat <= 0) {
            return;
        }
        if (!ScoreEventCatalog.TryGet(scoreEvent, out ScoreEventRule rule)) {
            throw new ArgumentOutOfRangeException(nameof(scoreEvent), scoreEvent,
                "unhandled original score event");
        }
        for (int i = 0; i < repeat; i++) {
            Apply(rule, value: 0f, conditionMet: true);
        }
    }

    bool Apply(ScoreEventRule rule, float value, bool conditionMet, bool bypassPolicy = false) {
        int eventId = rule.EventId;

        if (!bypassPolicy && !MissionScoringPolicies.Allows(Policy, rule.Event)) {
            LogRejected(rule.Event, "policy");
            return false;
        }
        if (rule.Conditional && !conditionMet) {
            LogRejected(rule.Event, "condition");
            return false;
        }
        if (rule.OncePerMission && _onceGranted[eventId]) {
            LogRejected(rule.Event, "once");
            return false;
        }
        if (_cooldowns[eventId] > 0f) {
            LogRejected(rule.Event, "cooldown");
            return false;
        }

        int points = rule.PointsFor(value);
        if (rule.OncePerMission) {
            _onceGranted[eventId] = true;
        }
        if (rule.CooldownSeconds > 0f) {
            _cooldowns[eventId] = rule.CooldownSeconds;
        }

        if (points > 0) {
            BonusPoints += points;
            BonusCount++;
        }
        else if (points < 0) {
            PenaltyPoints += -points;
            PenaltyCount++;
        }

        _eventCounts[rule.Event] = GetEventCount(rule.Event) + 1;
        _eventPoints[rule.Event] = GetEventPoints(rule.Event) + points;

        if (rule.Event is ScoreEvent.StopArrived or ScoreEvent.StopArrivedAlt) {
            ArrivedStopCount++;
        }
        if (rule.Event == ScoreEvent.LateSegment) {
            LateSegmentCount++;
        }
        ApplyQualityPenalty(rule.QualityRatioA, rule.QualityRatioB);
        _log.Add(new ScoreLogEntry {
            Event = rule.Event,
            Points = points,
            ElapsedSeconds = ElapsedSeconds,
            Accepted = true,
        });
        return true;
    }

    void LogRejected(ScoreEvent scoreEvent, string reason) {
        _log.Add(new ScoreLogEntry {
            Event = scoreEvent,
            Points = 0,
            ElapsedSeconds = ElapsedSeconds,
            Accepted = false,
            Reason = reason,
        });
    }

    /// <summary>Event ratios from docs/scoring-events-exe-recon.md (FUN_004e1200/FUN_004e1390):
    /// the first ratio is subtracted from quality meter A, the second from meter B.</summary>
    void ApplyQualityPenalty(float ratioA, float ratioB) {
        if (ratioA == 0f && ratioB == 0f) {
            return;
        }
        QualityA = Math.Clamp(QualityA - ratioA, 0f, 1f);
        QualityB = Math.Clamp(QualityB - ratioB, 0f, 1f);
    }

    /// <summary>
    /// Original time-limit score (vtable +0x64 → FUN_004e1cd0), fully verified by recon-runtime Q1:
    /// missing <c>time_limit</c>/<c>bonus_time_limit</c> prints the original warning and returns 0;
    /// <c>elapsed &gt;= time_limit + bonus_time_limit</c> returns 0; otherwise
    /// <c>q = max(0, (elapsed - time_limit) / bonus_time_limit)</c> and the result is
    /// <c>trunc(floor(100 * pow(1 - q, 1.5) + 0.5))</c> (0..100).
    /// </summary>
    public static int TimeLimitScore(float elapsedSeconds, int timeLimit, int bonusTimeLimit) {
        if (timeLimit <= 0 || bonusTimeLimit <= 0) {
            // The original prints "Do not forget to fill in the route's time_limit and bonus_time_limit."
            return 0;
        }
        double total = timeLimit + bonusTimeLimit;
        if (elapsedSeconds >= total) {
            return 0;
        }
        double q = Math.Max(0d, (elapsedSeconds - timeLimit) / bonusTimeLimit);
        double curve = 100d * Math.Pow(1d - Math.Min(q, 1d), 1.5d);
        return (int)Math.Floor(curve + 0.5d);
    }

    static int ClampToBytePercent(float value) => value < 0f ? 0 : value > 100f ? 100 : (int)value;
}
