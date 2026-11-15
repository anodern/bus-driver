using BusDriver.Core.Game;
using BusDriver.Vehicle;

namespace BusDriver.UI.Hud;

/// <summary>
/// Immutable view-model snapshot of a bus route mission, consumed by <see cref="GameHudView"/>.
/// This is deliberately engine-agnostic data (no Godot types): the live controller fills it in
/// <c>GameHudView._Process</c>, while headless self-tests fabricate snapshots and call
/// <see cref="GameHudView.ApplySnapshot(in GameHudSnapshot)"/> directly.
/// </summary>
public struct GameHudSnapshot {
    /// <summary>True when a route session is available; otherwise all route fields are defaults.</summary>
    public bool HasSession;

    public string MissionId;
    public RouteSessionPhase Phase;
    public int StopCount;
    public float ElapsedSeconds;
    public int TimeLimit;
    public int NextStopIndex;
    public string NextStopLabel;
    public float DistanceToNextStop;
    public float ArrivalRadius;
    public float LegProgress;
    public float RemainingRouteDistance;
    public float StopAngleSignedDegrees;
    public bool StopAligned;
    public float HeadingToleranceDegrees;
    public bool Finished;

    public bool Dwelling;
    public float DwellRemainingSeconds;

    public bool TimetableAvailable;
    public float SegmentRemainingSeconds;
    public bool SegmentLate;
    public bool HasScheduleDelta;
    public float ScheduleDeltaSeconds;

    public DoorState DoorsState;
    public float DoorOpenFraction;
    public bool DoorsInterlockDisabled;
    public bool HandbrakeEngaged;

    public bool DockingReady;
    public float SpeedMs;
    public float StoppedSpeedMs;
    public float StopHoldSeconds;
    public float RequiredStoppedSeconds;

    public int PassengersOnBoard;
    public int PassengerCapacity;
    public int PassengersTransported;

    public int DisplayedScorePercent;
    public int BonusPoints;
    public int PenaltyPoints;
    public int FinalScore;

    public string Message;

    public bool HasDebriefing;
    public string[] DebriefingLines;

    public bool HasSave;
    public int SaveRank;
    public string[] HighScoreRows;
    public bool AwaitingPlayerName;
}
