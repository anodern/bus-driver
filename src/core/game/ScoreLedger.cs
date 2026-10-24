using System;

namespace BusDriver.Core.Game;

/// <summary>
/// Original-game score events that the route runtime can raise today. Values are the event ids used
/// by the original <c>add_score</c> dispatcher (vtable +0x60, FUN_004e0b70); the point table and
/// penalty ratios follow docs/scoring-events-exe-recon.md and recon/runtime-recon.md (Q3).
/// </summary>
public enum ScoreEvent {
    StopArrived = 0x05,      // +100, great_next_stop_name (arrival reward with the stop name)
    StopArrivedAlt = 0x06,   // +100, great_next_checkpoint (stop change / checkpoint reached)
    LateSegment = 0x02,      // -80, follow_time_table (segment countdown hit 0)
    Collision = 0x0C,        // -100, intensive_braking (quality ratios 0.2 / 0.4)
    TrafficViolation = 0x0E, // -200, red_light (quality ratios 0.1 / 0.05)
    TrafficRuleObeyed = 0x0F,// +30, green_light
    MileageNoCrash = 0x11,   // +15, mile_no_crash (first mileage dimension)
    MileageNoOffence = 0x12, // +40, mile_no_offence
    MileageNoUnhappy = 0x13, // +90, mile_no_unhappy
    Mileage = 0x14,          // +170, mile_no_any
}

/// <summary>
/// Engine-independent subset of the original bus-lane score object (mission_score_t):
/// <list type="bullet">
/// <item>Two 0..1 quality meters (+0x70 / +0x74), each growing +0.002/s and clamped to [0,1];
/// the displayed mission score (mission_data+0x68) is their average.</item>
/// <item>Bonus/penalty accumulators (+0x5c/+0x60 rewards, +0x44/+0x48 penalties) feeding the
/// debriefing lines "driving bonus" / "driving penalty".</item>
/// <item>Mileage tick: accumulated distance (metres) &gt; 1609.344 m grants one of the four mileage
/// score dimensions (events 0x11 +15 / 0x12 +40 / 0x13 +90 / 0x14 +170) and then sets all dimension
/// flags, so at most one mileage award is granted per mission (recon/runtime-recon.md Q4; the flag
/// reset point is recon-unknown).</item>
/// </list>
/// Unknown original details are marked with <c>recon unknown</c> and keep the neutral behaviour
/// instead of inventing a rule.
/// </summary>
public sealed class ScoreLedger {
    /// <summary>Mission_score_t quality meter growth per second (+0x70/+0x74, docs §3.11).</summary>
    public const float QualityGrowthPerSecond = 0.002f;
    /// <summary>Mileage tick distance: 1609.344 m (1 mile equivalent, docs §3.11).</summary>
    public const float MileageTickMeters = 1609.344f;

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

    /// <summary>Advances the quality meters and the mileage score tick.</summary>
    public void Tick(float deltaSeconds, float speedMetersPerSecond) {
        if (deltaSeconds <= 0f) {
            return;
        }

        QualityA = Math.Clamp(QualityA + QualityGrowthPerSecond * deltaSeconds, 0f, 1f);
        QualityB = Math.Clamp(QualityB + QualityGrowthPerSecond * deltaSeconds, 0f, 1f);

        float distance = MathF.Max(0f, speedMetersPerSecond) * deltaSeconds;
        DistanceMeters += distance;
        _mileageAccumulator += distance;
        if (_mileageAccumulator > MileageTickMeters && !_mileageAwardGranted) {
            // Original FUN_004e1f80: take the first dimension flag that is still 0 from
            // this+0xb0 / this+0xc0, then set all four flags to 1. The dimension order recorded in
            // docs/busdriver-exe-recon.md §3.11 is {0x14, 0x13, 0x12, 0x11}, so the first grant is
            // 0x14 (+170, mile_no_any). The flag reset point is recon-unknown; until then the
            // conservative neutral choice is one mileage award per mission.
            _mileageAccumulator = 0f;
            _mileageAwardGranted = true;
            AddEvent(ScoreEvent.Mileage);
            MileageAwardedEvent = (int)ScoreEvent.Mileage;
            MileageBonusCount++;
        }
    }

    /// <summary>Applies one original score event (add_score dispatch).</summary>
    public void AddEvent(ScoreEvent scoreEvent, int repeat = 1) {
        if (repeat <= 0) {
            return;
        }

        for (int i = 0; i < repeat; i++) {
            switch (scoreEvent) {
                case ScoreEvent.StopArrived:
                    ArrivedStopCount++;
                    AddBonus(100);
                    break;
                case ScoreEvent.StopArrivedAlt:
                    AddBonus(100);
                    break;
                case ScoreEvent.LateSegment:
                    LateSegmentCount++;
                    AddPenalty(80);
                    break;
                case ScoreEvent.Collision:
                    AddPenalty(100);
                    ApplyQualityPenalty(0.2f, 0.4f);
                    break;
                case ScoreEvent.TrafficViolation:
                    AddPenalty(200);
                    ApplyQualityPenalty(0.1f, 0.05f);
                    break;
                case ScoreEvent.TrafficRuleObeyed:
                    AddBonus(30);
                    break;
                case ScoreEvent.MileageNoCrash:
                    AddBonus(15);
                    break;
                case ScoreEvent.MileageNoOffence:
                    AddBonus(40);
                    break;
                case ScoreEvent.MileageNoUnhappy:
                    AddBonus(90);
                    break;
                case ScoreEvent.Mileage:
                    AddBonus(170);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(scoreEvent), scoreEvent, "unhandled original score event");
            }
        }
    }

    void AddBonus(int points) {
        BonusPoints += points;
        BonusCount++;
    }

    void AddPenalty(int points) {
        PenaltyPoints += points;
        PenaltyCount++;
    }

    /// <summary>Event ratios from docs/scoring-events-exe-recon.md (FUN_004e1200/FUN_004e1390):
    /// the first ratio is subtracted from quality meter A, the second from meter B.</summary>
    void ApplyQualityPenalty(float ratioA, float ratioB) {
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
