namespace BusDriver.Core.Game;

/// <summary>Mission-completion summary (debriefing screen data).</summary>
public sealed class RouteDebriefing {
    public string MissionId = "";
    public bool TimetableAvailable;
    public int PassengersTransported;
    public float MissionTimeSeconds;
    public int DrivingBonusPoints;
    public int DrivingPenaltyPoints;
    public int TimeLimitBonus;
    public float DisplayedScore;
    public int DisplayedScorePercent;
    public int ArrivedStops;
    public int LateSegments;
    public int MileageBonusCount;
    public string[] Lines = [];
}
