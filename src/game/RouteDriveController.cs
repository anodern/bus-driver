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

    /// <summary>Horizontal distance to the next route stop (metres), or -1 when finished.</summary>
    public float DistanceToNextStop { get; private set; } = -1f;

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
            return;
        }

        if (speed > StoppedSpeedMs) {
            _stoppedTimer = 0f;
            LastMessage = "Stop inside the stop zone to open the doors";
            return;
        }

        if (!AlignedWithStop(stop)) {
            _stoppedTimer = 0f;
            LastMessage = $"Align the bus with the stop (max {HeadingToleranceDegrees:0}°)";
            return;
        }

        _stoppedTimer += dt;
        if (_stoppedTimer < StoppedSeconds) {
            return;
        }

        StopArrivalResult arrival = Session.ArriveAtStop(target);
        if (!arrival.Accepted) {
            _stoppedTimer = 0f;
            LastMessage = arrival.RejectReason;
            return;
        }

        // Service the stop: open the doors immediately (the interlock would require the parking
        // brake, so the automatic stop service uses the explicit snap used by spawn/reset too),
        // then wait the planned dwell time.
        Vehicle.Doors.Snap(fullyOpen: true);
        _dwellRemaining = stop.PlannedDwellSeconds > 0 ? stop.PlannedDwellSeconds : FallbackDwellSeconds;
        if (!Route.TimetableAvailable) {
            _dwellRemaining = FallbackDwellSeconds;
        }

        LastMessage = $"Boarding at stop #{stop.Order} ({StopLabel(target)}): " +
                      $"{arrival.PassengersLeaving} leaving, {arrival.PassengersBoarding} boarding, " +
                      $"{arrival.PassengersOnBoard}/{Session.PassengerCapacity} on board";
        GD.Print($"RouteDriveController: {LastMessage}");
    }

    bool AlignedWithStop(RouteStopDefinition stop) {
        Vector3 forward = Vehicle.GlobalTransform.Basis.Z;
        forward.Y = 0f;
        Vector3 stopForward = ToGodot(stop.Forward);
        stopForward.Y = 0f;
        if (forward.LengthSquared() < 0.0001f || stopForward.LengthSquared() < 0.0001f) {
            return true;
        }

        forward = forward.Normalized();
        stopForward = stopForward.Normalized();
        float dot = Mathf.Clamp(forward.Dot(stopForward), -1f, 1f);
        float errorDegrees = Mathf.RadToDeg(Mathf.Acos(dot));
        return errorDegrees <= HeadingToleranceDegrees;
    }

    void UpdateStopDwell(float dt) {
        if (_dwellRemaining > 0f) {
            _dwellRemaining -= dt;
            if (_dwellRemaining > 0f) {
                return;
            }

            _dwellRemaining = 0f;
        }

        // Departure: close the doors and advance the timetable / stop index.
        Vehicle.Doors.Snap(fullyOpen: false);
        _dwellRemaining = -1f;
        Session.CompleteStop();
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
