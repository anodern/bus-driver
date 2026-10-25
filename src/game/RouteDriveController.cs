using System;
using BusDriver.Core;
using BusDriver.Core.Game;
using BusDriver.Vehicle;
using Godot;

namespace BusDriver.Game;

/// <summary>
/// Runtime bridge between the engine-independent <see cref="RouteSession"/> and the Godot vehicle.
///
/// <para>Responsibilities of the first vertical slice:</para>
/// <list type="bullet">
///   <item>advance the session clock and the per-segment timetable countdown every physics step;</item>
///   <item>detect stopping at the current target <c>BusStop</c> (radius + heading + standstill) and
///         report it to the session, which applies the original scoring events;</item>
///   <item>open the service doors on arrival, wait the planned dwell time, close them and advance the
///         route stop index;</item>
///   <item>flag every other (not yet served) route stop entered while <c>EnRoute</c> as a wrong stop
///         without advancing the mission;</item>
///   <item>produce the debriefing summary when the last stop has been served.</item>
/// </list>
///
/// <para>The controller never reads game files directly: everything comes from the assembled
/// <see cref="RouteDefinition"/>.</para>
/// </summary>
public partial class RouteDriveController : Node {
    /// <summary>Route being driven (assembled by <see cref="RouteAssembler"/>).</summary>
    public RouteDefinition Route { get; private set; } = null!;

    /// <summary>Player vehicle.</summary>
    public VehicleController Vehicle { get; private set; } = null!;

    /// <summary>Engine-independent mission state (timetable, stops, passengers, score).</summary>
    public RouteSession Session { get; private set; } = null!;

    /// <summary>Debriefing summary, available after the last stop.</summary>
    public RouteDebriefing? Debriefing { get; private set; }

    /// <summary>Save file written with the mission result (temporary program-directory location), or null.</summary>
    public string? SavePath { get; private set; }

    /// <summary>High-score rank (0-based) the mission result was inserted at, or -1 when not inserted.</summary>
    public int SaveRank { get; private set; } = -1;

    /// <summary>
    /// True after the mission debriefing when the final score can be saved and the player still has
    /// to type a name for the high-score row (the original game asks for it on the result screen).
    /// </summary>
    public bool AwaitingPlayerName { get; private set; }

    /// <summary>Final score waiting for the player-typed name, or -1 when nothing is pending.</summary>
    public int PendingResultScore { get; private set; } = -1;

    /// <summary>Debug/self-test time multiplier applied to every tick (1 = real time).</summary>
    public float DebugTimeScale = 1f;

    [ExportGroup("Stop detection")]
    /// <summary>Horizontal distance (m) below which the bus counts as being at the stop.</summary>
    [Export] public float ArrivalRadius = 12f;

    /// <summary>Maximum heading error (degrees) between the bus and the stop node direction.</summary>
    [Export] public float HeadingToleranceDegrees = 20f;

    /// <summary>Speed (m/s) below which the bus counts as stopped.</summary>
    [Export] public float StoppedSpeedMs = 0.5f;

    /// <summary>How long (s) the bus must stand still inside the stop radius before boarding starts.</summary>
    [Export] public float StoppedSeconds = 0.5f;

    /// <summary>Dwell time used when the route has no timetable (or a stop declares 0 s).</summary>
    [Export] public float FallbackDwellSeconds = 5f;

    float _stoppedTimer;
    float _dwellRemaining = -1f;
    float _wrongStopCooldown;
    int _lastWrongStop = -1;
    bool _closingDoors;
    bool _serviceParkingBrakeOwned;

    /// <summary>Horizontal distance to the next route stop (metres), or -1 when finished.</summary>
    public float DistanceToNextStop { get; private set; } = -1f;

    /// <summary>Live absolute heading error (degrees) between the bus +Z and the stop approach direction.</summary>
    public float StopAngleDegrees { get; private set; }

    /// <summary>Signed heading error (degrees): positive = the approach direction is to the bus's right.</summary>
    public float StopAngleSignedDegrees { get; private set; }

    /// <summary>True while the heading error is within <see cref="HeadingToleranceDegrees"/>.</summary>
    public bool StopAligned { get; private set; }

    /// <summary>True while the bus speed is within <see cref="StoppedSpeedMs"/>.</summary>
    public bool StopStopped { get; private set; }

    /// <summary>Seconds the bus has held the docking conditions (inside radius, aligned, stopped).</summary>
    public float StopHoldSeconds => _stoppedTimer;

    /// <summary>True when every docking condition holds; the player then opens the doors to serve the stop.</summary>
    public bool DockingReady { get; private set; }

    /// <summary>True while a service door is open or moving.</summary>
    public bool ServiceDoorsOpen => Vehicle != null && Vehicle.Doors.IsOpenOrMoving;

    /// <summary>Last user-facing hint/message (wrong stop, boarding, departure ...).</summary>
    public string LastMessage { get; private set; } = "";

    /// <summary>True while the bus stands at a stop and the dwell/boarding timer runs.</summary>
    public bool Dwelling => Session.Phase == RouteSessionPhase.AtStop;

    /// <summary>Remaining dwell time at the current stop (seconds), or -1 when not dwelling.</summary>
    public float DwellRemainingSeconds => _dwellRemaining;

    public bool Finished => Session.Phase == RouteSessionPhase.Finished;

    /// <summary>Creates the session and starts the mission.</summary>
    public void Configure(RouteDefinition route, VehicleController vehicle) {
        Route = route ?? throw new ArgumentNullException(nameof(route));
        Vehicle = vehicle ?? throw new ArgumentNullException(nameof(vehicle));
        Session = new RouteSession(route);
        Session.Start();
        LastMessage = $"Mission '{route.MissionId}' started: {route.StopCount} stops, " +
                      $"next stop #{Session.NextStopIndex} ({StopLabel(Session.NextStopIndex)})";
        GD.Print($"RouteDriveController: {LastMessage}");
    }

    /// <summary>
    /// Debug-only (console <c>vehicle &lt;name&gt;</c>): swaps the driven vehicle without touching the
    /// route session, score, timetable or stop progress. The caller is responsible for moving the new
    /// vehicle to the old pose, updating cameras/HUD and freeing the old body.
    ///
    /// <para>Do not use this in normal gameplay: passenger capacity and the session were built from
    /// the mission vehicle, so a different SII can make boarding counts inconsistent.</para>
    /// </summary>
    public void SetVehicleForDebug(VehicleController vehicle) {
        Vehicle = vehicle ?? throw new ArgumentNullException(nameof(vehicle));
    }

    public override void _PhysicsProcess(double delta) {
        if (Session == null) {
            return;
        }

        float dt = (float)delta * Mathf.Max(DebugTimeScale, 0.001f);
        float speed = Mathf.Abs(Vehicle.ForwardSpeed);
        Session.Tick(dt, speed);

        if (_wrongStopCooldown > 0f) {
            _wrongStopCooldown = Mathf.Max(0f, _wrongStopCooldown - dt);
        }

        switch (Session.Phase) {
            case RouteSessionPhase.EnRoute:
                UpdateApproach(dt, speed);
                break;
            case RouteSessionPhase.AtStop:
                HoldServiceParkingBrake();
                UpdateStopDwell(dt);
                break;
            case RouteSessionPhase.Finished:
                if (Debriefing == null) {
                    CompleteMission();
                }
                break;
        }
    }

    void UpdateApproach(float dt, float speed) {
        int target = Session.NextStopIndex;
        if (target < 0 || target >= Route.StopCount) {
            DistanceToNextStop = -1f;
            return;
        }

        RouteStopDefinition stop = Route.Stops[target];
        Vector3 targetPosition = ToGodot(stop.Position);
        Vector3 position = Vehicle.GlobalPosition;
        DistanceToNextStop = new Vector2(position.X - targetPosition.X, position.Z - targetPosition.Z).Length();
        UpdateDockingMetrics(stop);

        // A not-yet-served stop other than the target is a wrong stop: report it (the session refuses
        // it and raises WrongStop) but never advance the mission or award points.
        if (_wrongStopCooldown <= 0f) {
            for (int i = target + 1; i < Route.StopCount; i++) {
                Vector3 other = ToGodot(Route.Stops[i].Position);
                float otherDistance = new Vector2(position.X - other.X, position.Z - other.Z).Length();
                if (otherDistance > ArrivalRadius) {
                    continue;
                }

                _lastWrongStop = i;
                _wrongStopCooldown = 5f;
                StopArrivalResult wrong = Session.ArriveAtStop(i);
                LastMessage = wrong.RejectReason;
                break;
            }
        }

        if (DistanceToNextStop > ArrivalRadius) {
            _stoppedTimer = 0f;
            DockingReady = false;
            return;
        }

        StopStopped = speed <= StoppedSpeedMs;
        if (!StopStopped) {
            _stoppedTimer = 0f;
            DockingReady = false;
            LastMessage = "Stop inside the stop zone to open the doors";
            return;
        }

        if (!StopAligned) {
            _stoppedTimer = 0f;
            DockingReady = false;
            string side = StopAngleSignedDegrees >= 0f ? "right" : "left";
            LastMessage = $"Align the bus with the road: {StopAngleDegrees:0.0}° {side} (max {HeadingToleranceDegrees:0}°)";
            return;
        }

        _stoppedTimer += dt;
        if (_stoppedTimer < StoppedSeconds) {
            DockingReady = false;
            return;
        }

        // Docking conditions are met. The original game opens the doors as part of the stop service;
        // here the player confirms the stop by opening the doors (door_toggle), then boarding/dwell runs.
        DockingReady = true;
        if (!Vehicle.Doors.IsOpenOrMoving) {
            LastMessage = Vehicle.Doors.CanOpen
                ? $"Parked at stop #{stop.Order} ({StopLabel(target)}) - open doors to serve"
                : $"Parked at stop #{stop.Order} ({StopLabel(target)}) - engage parking brake, then open doors";
            return;
        }

        StopArrivalResult arrival = Session.ArriveAtStop(target);
        if (!arrival.Accepted) {
            _stoppedTimer = 0f;
            DockingReady = false;
            LastMessage = arrival.RejectReason;
            return;
        }

        // The doors are already open (player action). Keep the parking brake applied for the whole
        // service (stop camera / boarding / door closing) and wait the planned dwell time, then close
        // the doors with their animation and advance the route.
        _dwellRemaining = stop.PlannedDwellSeconds > 0 ? stop.PlannedDwellSeconds : FallbackDwellSeconds;
        if (!Route.TimetableAvailable) {
            _dwellRemaining = FallbackDwellSeconds;
        }

        _closingDoors = false;
        HoldServiceParkingBrake();
        _stoppedTimer = 0f;
        DockingReady = false;
        LastMessage = $"Boarding at stop #{stop.Order} ({StopLabel(target)}): " +
                      $"{arrival.PassengersLeaving} leaving, {arrival.PassengersBoarding} boarding, " +
                      $"{arrival.PassengersOnBoard}/{Session.PassengerCapacity} on board";
        GD.Print($"RouteDriveController: {LastMessage}");
    }

    /// <summary>
    /// Live docking metrics. The reference heading is the leg direction into the stop
    /// (<see cref="RouteStopDefinition.ApproachForward"/>), never the MBD node direction (that one
    /// points at the platform/roadside, so aligning to it parks the bus across the road).
    /// </summary>
    void UpdateDockingMetrics(RouteStopDefinition stop) {
        Vector3 forward = Vehicle.GlobalTransform.Basis.Z;
        forward.Y = 0f;
        Vector3 approach = ToGodot(stop.ApproachForward);
        approach.Y = 0f;
        if (forward.LengthSquared() < 0.0001f || approach.LengthSquared() < 0.0001f) {
            StopAngleDegrees = 0f;
            StopAngleSignedDegrees = 0f;
            StopAligned = true;
            return;
        }

        forward = forward.Normalized();
        approach = approach.Normalized();
        float dot = Mathf.Clamp(forward.Dot(approach), -1f, 1f);
        float angle = Mathf.RadToDeg(Mathf.Acos(dot));
        float crossY = forward.Z * approach.X - forward.X * approach.Z;
        StopAngleDegrees = angle;
        StopAngleSignedDegrees = crossY >= 0f ? angle : -angle;
        StopAligned = angle <= HeadingToleranceDegrees;
    }

    /// <summary>
    /// Keeps the spring parking brake applied for the whole stop service (stop camera, boarding and
    /// door closing). Forcing the request also covers players who only hold the handbrake key to open
    /// the doors: during the stop camera the bus must stay parked.
    /// </summary>
    void HoldServiceParkingBrake() {
        if (!_serviceParkingBrakeOwned && !Vehicle.Aids.ParkingBrakeEngaged) {
            _serviceParkingBrakeOwned = true;
        }
        Vehicle.SetParkingBrakeRequested(true);
    }

    /// <summary>Releases the parking brake after the service only when the service itself engaged it.</summary>
    void ReleaseServiceParkingBrake() {
        if (!_serviceParkingBrakeOwned) {
            return;
        }
        _serviceParkingBrakeOwned = false;
        Vehicle.SetParkingBrakeRequested(false);
    }

    void UpdateStopDwell(float dt) {
        if (_dwellRemaining > 0f) {
            _dwellRemaining -= dt;
            if (_dwellRemaining > 0f) {
                return;
            }

            _dwellRemaining = 0f;

            // Service ends: play the real door-closing animation instead of snapping the doors shut.
            if (Vehicle.Doors.IsOpenOrMoving) {
                _closingDoors = Vehicle.Doors.TryClose();
                if (_closingDoors) {
                    LastMessage = $"Closing doors at stop #{Session.NextStopIndex}";
                    GD.Print($"RouteDriveController: {LastMessage} " +
                             $"(frame {Engine.GetPhysicsFrames()}, duration {Vehicle.Doors.DurationSeconds:0.00} s)");
                }
                return;
            }
        }

        // Hold the stop camera and the parking brake until the doors have finished closing.
        if (Vehicle.Doors.IsOpenOrMoving) {
            if (!_closingDoors) {
                _closingDoors = Vehicle.Doors.TryClose();
            }
            return;
        }

        // Departure: the doors are closed, release the service brake (unless the mission ended here,
        // where the bus stays parked) and advance the timetable / stop index.
        _closingDoors = false;
        _dwellRemaining = -1f;
        Session.CompleteStop();
        if (Session.Phase != RouteSessionPhase.Finished) {
            ReleaseServiceParkingBrake();
        }
        LastMessage = Session.Phase == RouteSessionPhase.Finished
            ? "All stops served - mission finished"
            : $"Departing stop #{Session.NextStopIndex - 1}; next stop #{Session.NextStopIndex} " +
              $"({StopLabel(Session.NextStopIndex)})";
        GD.Print($"RouteDriveController: {LastMessage}");
    }

    void CompleteMission() {
        Debriefing = Session.GetDebriefing();
        GD.Print($"RouteDriveController: mission '{Debriefing.MissionId}' finished");
        foreach (string line in Debriefing.Lines) {
            GD.Print($"  {line}");
        }

        // The original game asks the player to type a name for the new high-score row on the
        // mission-result screen (empty input becomes "NoName"). Do not save yet: the HUD shows the
        // name prompt and calls SubmitPlayerName() once the player confirms. The result is written
        // exactly once, with the original mission_data+0x68 score (bonus points minus penalties).
        int finalScore = Session.Score.FinalScore;
        PendingResultScore = finalScore;
        if (finalScore > 0) {
            AwaitingPlayerName = true;
            LastMessage = "Mission finished - type your name and press Enter to save the result";
            GD.Print($"RouteDriveController: awaiting player name for the high-score row (score {finalScore})");
        } else {
            PendingResultScore = -1;
            LastMessage = $"Mission finished - score {finalScore} is not recorded (original rule: only positive scores are saved)";
            GD.Print($"RouteDriveController: mission result not saved (score {finalScore} <= 0)");
        }
    }

    /// <summary>
    /// Saves the pending mission result under the player-typed name (empty becomes <c>NoName</c>).
    /// Called by the HUD result screen; returns false when there is nothing pending or the save fails.
    /// </summary>
    public bool SubmitPlayerName(string playerName) {
        if (!AwaitingPlayerName || Debriefing == null) {
            return false;
        }

        string name = MissionResultStore.NormalizePlayerName(playerName);
        int score = PendingResultScore;
        bool saved = MissionResultStore.TryRecordRouteResult(Debriefing.MissionId, name, score,
            out string savePath, out int rank);
        AwaitingPlayerName = false;
        PendingResultScore = -1;
        if (!saved) {
            LastMessage = "Result could not be saved; see the log for the reason";
            return false;
        }

        SavePath = rank >= 0 ? savePath : null;
        SaveRank = rank;
        LastMessage = rank >= 0
            ? $"Result saved as '{name}' - rank #{rank + 1}, score {score}"
            : $"Result not inserted (score {score} is below the six saved scores)";
        GD.Print(rank >= 0
            ? $"RouteDriveController: mission result saved to '{savePath}' " +
              $"(high-score rank #{rank + 1}, score {score}, player '{name}')"
            : $"RouteDriveController: mission result not inserted (score {score} below the six saved scores)");
        return rank >= 0;
    }

    /// <summary>Label for a stop index, e.g. "490 (A_invisible-route-start)" (data-driven, never guessed).</summary>
    public string StopLabel(int stopIndex) {
        if (stopIndex < 0 || stopIndex >= Route.StopCount) {
            return "-";
        }

        RouteStopDefinition stop = Route.Stops[stopIndex];
        string name = string.IsNullOrWhiteSpace(stop.BusStopDefName) ? "bus stop" : stop.BusStopDefName;
        return $"{stop.StopId} ({name})";
    }

    /// <summary>Formatted schedule delta text for the HUD (empty when the route has no timetable).</summary>
    public string ScheduleText {
        get {
            if (!Route.TimetableAvailable) {
                return "no timetable (no countdown)";
            }

            if (Session.SegmentRemainingSeconds < 0f) {
                return "-";
            }

            float remaining = Session.SegmentRemainingSeconds;
            if (Session.SegmentLate) {
                return $"LATE (segment timer expired)";
            }

            float? delta = Session.ScheduleDeltaSeconds;
            if (delta == null) {
                return $"{remaining:0.0} s to next stop";
            }

            string sign = delta.Value >= 0f ? "+" : "-";
            return $"{remaining:0.0} s to next stop ({sign}{Mathf.Abs(delta.Value):0.0} s vs plan)";
        }
    }

    public static Vector3 ToGodot(Vec3 value) => new(value.x, value.y, value.z);
}
