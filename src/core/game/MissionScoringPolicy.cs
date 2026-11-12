using System.Collections.Generic;

namespace BusDriver.Core.Game;

/// <summary>Which original mission controller receives the score events.</summary>
public enum MissionScoringPolicy {
    /// <summary>bus_lane_mission_ctrl: every add_score event is forwarded to the base dispatcher.</summary>
    BusLine = 0,
    /// <summary>
    /// prison_mission_ctrl: FUN_004e2fc0 forwards only a small whitelist (plus ids above the 22-byte
    /// index table) and drops the rest before they reach the base add_score dispatcher.
    /// </summary>
    Prison = 1,
}

/// <summary>
/// Per-controller access rules for <see cref="ScoreEvent"/> ids. The prison filter is observed
/// (docs/scoring-events-exe-recon.md): the 22-byte index table covers 0x00–0x15, only
/// {0x06, 0x0A, 0x0D, 0x10} score, and events with id &gt; 0x15 are forwarded to the base controller.
/// </summary>
public static class MissionScoringPolicies {
    /// <summary>Last event id covered by the observed prison index table.</summary>
    public const int PrisonIndexTableLastEventId = 0x15;

    static readonly HashSet<ScoreEvent> s_prisonForwarded = [
        ScoreEvent.StopArrivedAlt,       // 0x06
        ScoreEvent.TrafficManeuverPenalty, // 0x0A
        ScoreEvent.VariableRulePenalty,  // 0x0D
        ScoreEvent.VariableRuleReward,   // 0x10
    ];

    /// <summary>
    /// Maps the route's controller type to a scoring policy. <see cref="MissionControllerKind.Unknown"/>
    /// keeps the bus-lane behaviour, matching the current data pipeline default.
    /// </summary>
    public static MissionScoringPolicy FromControllerKind(MissionControllerKind kind) => kind switch {
        MissionControllerKind.Prison => MissionScoringPolicy.Prison,
        _ => MissionScoringPolicy.BusLine,
    };

    /// <summary>True when <paramref name="policy"/> forwards <paramref name="scoreEvent"/>.</summary>
    public static bool Allows(MissionScoringPolicy policy, ScoreEvent scoreEvent) {
        if (policy != MissionScoringPolicy.Prison) {
            return true;
        }
        return (int)scoreEvent > PrisonIndexTableLastEventId || s_prisonForwarded.Contains(scoreEvent);
    }

    /// <summary>Convenience wrapper: is this event filtered by the prison wrapper?</summary>
    public static bool IsPrisonForwarded(ScoreEvent scoreEvent) =>
        Allows(MissionScoringPolicy.Prison, scoreEvent);
}
