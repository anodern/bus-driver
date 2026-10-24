using System;

namespace BusDriver.Core.traffic.simulation;

/// <summary>
/// Projects read-only obstacle snapshots (player bus, incident bodies) into blocked intervals on the
/// lane centre lines. The projection is deliberately conservative: the obstacle footprint is expanded
/// to its axis-aligned extent, the interval is widened by the predicted sweep and by a lateral
/// padding, so the car-following layer brakes early instead of discovering the obstacle too late.
///
/// Obstacles never clip geometry backwards; they only become virtual stationary leaders (see
/// <see cref="LaneOccupancy"/>), and an overlap that already happened is counted, not undone.
/// </summary>
public sealed class ObstacleProjector {
    private readonly LaneTable _lanes;
    private readonly TrafficSimSettings _settings;

    private int[] _candidateLanes = Array.Empty<int>();

    private int[] _intervalLane = Array.Empty<int>();
    private float[] _intervalFront = Array.Empty<float>();
    private float[] _intervalTail = Array.Empty<float>();
    private int _intervalCount;

    public int IntervalCount => _intervalCount;

    /// <summary>Lane of one projected interval.</summary>
    public int IntervalLane(int index) => _intervalLane[index];

    /// <summary>Far edge of the interval along the lane (direction of travel).</summary>
    public float IntervalFront(int index) => _intervalFront[index];

    /// <summary>Near edge of the interval along the lane (the side traffic approaches).</summary>
    public float IntervalTail(int index) => _intervalTail[index];

    public int ObstacleCount { get; private set; }

    public int ProjectedObstacleCount { get; private set; }

    public ObstacleProjector(LaneTable lanes, TrafficSimSettings settings) {
        _lanes = lanes;
        _settings = settings;
        _candidateLanes = new int[lanes.LaneCount];
        _intervalLane = new int[256];
        _intervalFront = new float[256];
        _intervalTail = new float[256];
    }

    public void Collect(in TrafficTickInput input, float dt) {
        _intervalCount = 0;
        ObstacleCount = 0;
        ProjectedObstacleCount = 0;
        if (!_settings.EnableObstacles || input.Obstacles is null || input.ObstacleCount <= 0) {
            return;
        }
        int count = Math.Min(input.ObstacleCount, input.Obstacles.Length);
        float prediction = Math.Max(0, _settings.ObstaclePredictionTicks) * Math.Max(dt, 0f);
        for (int o = 0; o < count; o++) {
            ref readonly ObstacleSnapshot obstacle = ref input.Obstacles[o];
            Project(in obstacle, prediction);
            ObstacleCount++;
        }
    }

    private void Project(in ObstacleSnapshot obstacle, float predictionTime) {
        if (!TrafficVec.IsFinite(obstacle.Center) || !TrafficVec.IsFinite(obstacle.Velocity)) {
            return;
        }
        Vec3 forward = TrafficVec.IsFinite(obstacle.Forward) && TrafficVec.LengthSq(obstacle.Forward) > 1e-8f
            ? TrafficVec.Normalize(obstacle.Forward)
            : new Vec3(0f, 0f, 1f);
        Vec3 right = TrafficVec.IsFinite(obstacle.Right) && TrafficVec.LengthSq(obstacle.Right) > 1e-8f
            ? TrafficVec.Normalize(obstacle.Right)
            : TrafficVec.RightFromForward(forward, TrafficVec.WorldUp);

        float halfLength = Math.Max(obstacle.HalfLength, 0.1f);
        float halfWidth = Math.Max(obstacle.HalfWidth, 0.1f);
        float padding = Math.Max(0f, _settings.ObstacleLateralPadding);

        float speed = TrafficVec.Length(obstacle.Velocity);
        float sweep = speed * predictionTime;
        if (!float.IsFinite(sweep)) {
            sweep = 0f;
        }

        float extentX = MathF.Abs(forward.x) * halfLength + MathF.Abs(right.x) * halfWidth + sweep + padding;
        float extentZ = MathF.Abs(forward.z) * halfLength + MathF.Abs(right.z) * halfWidth + sweep + padding;

        int laneCount = _lanes.CollectLanes(
            obstacle.Center.x - extentX,
            obstacle.Center.z - extentZ,
            obstacle.Center.x + extentX,
            obstacle.Center.z + extentZ,
            _candidateLanes);

        float diagExtent = MathF.Sqrt(halfLength * halfLength + halfWidth * halfWidth);
        bool projectedAny = false;
        for (int i = 0; i < laneCount; i++) {
            int lane = _candidateLanes[i];
            if (!_lanes.LaneUsable[lane]) {
                continue;
            }
            if (!_lanes.TryProject(lane, obstacle.Center, out float s, out float lateral, out float distance)) {
                continue;
            }
            float laneHalfWidth = _lanes.LaneWidth[lane] * 0.5f;
            float lateralExtent = MathF.Abs(TrafficVec.Dot(right, TrafficVec.RightFromForward(GetLaneForward(lane, s), TrafficVec.WorldUp))) * halfWidth
                                  + MathF.Abs(TrafficVec.Dot(forward, TrafficVec.RightFromForward(GetLaneForward(lane, s), TrafficVec.WorldUp))) * halfLength;
            if (MathF.Abs(lateral) > laneHalfWidth + lateralExtent + padding) {
                continue;
            }
            // Along-lane extent of the OBB footprint plus the predicted sweep in the driving direction.
            Vec3 laneForward = GetLaneForward(lane, s);
            float alongExtent = MathF.Abs(TrafficVec.Dot(forward, laneForward)) * halfLength
                                + MathF.Abs(TrafficVec.Dot(right, laneForward)) * halfWidth;
            // Reject lanes that only look close laterally: the projection clamps to the lane ends, so a
            // body parked past the end of this lane (e.g. in the next segment) would otherwise be
            // attributed to this lane. Only bodies whose footprint actually reaches the lane count.
            if (_lanes.TryGetFrame(lane, s, out Vec3 projectedPoint, out _)) {
                float overshoot = TrafficVec.Dot(TrafficVec.Sub(obstacle.Center, projectedPoint), laneForward);
                if (MathF.Abs(overshoot) > alongExtent + padding) {
                    continue;
                }
            }
            float velocityAlong = TrafficVec.Dot(obstacle.Velocity, laneForward);
            float forwardSweep = Math.Max(0f, velocityAlong) * predictionTime;
            float intervalFront = s + alongExtent + forwardSweep;
            float intervalTail = s - alongExtent - diagExtent * 0f;
            float laneLength = _lanes.LaneLength[lane];
            if (intervalFront <= 0f || intervalTail >= laneLength) {
                continue;
            }
            if (intervalFront > laneLength) {
                intervalFront = laneLength;
            }
            if (intervalTail < 0f) {
                intervalTail = 0f;
            }
            AddInterval(lane, intervalFront, intervalTail);
            projectedAny = true;
            _ = distance;
        }
        if (projectedAny) {
            ProjectedObstacleCount++;
        }
    }

    private Vec3 GetLaneForward(int lane, float s) {
        return _lanes.TryGetFrame(lane, s, out _, out Vec3 forward) ? forward : new Vec3(0f, 0f, 1f);
    }

    private void AddInterval(int lane, float front, float tail) {
        if (_intervalCount >= _intervalLane.Length) {
            int size = _intervalLane.Length * 2;
            Array.Resize(ref _intervalLane, size);
            Array.Resize(ref _intervalFront, size);
            Array.Resize(ref _intervalTail, size);
        }
        _intervalLane[_intervalCount] = lane;
        _intervalFront[_intervalCount] = front;
        _intervalTail[_intervalCount] = tail;
        _intervalCount++;
    }

    public void CountInto(LaneOccupancy occupancy) {
        for (int i = 0; i < _intervalCount; i++) {
            occupancy.CountInterval(_intervalLane[i], _intervalFront[i], _intervalTail[i]);
        }
    }

    public void EmitInto(LaneOccupancy occupancy) {
        for (int i = 0; i < _intervalCount; i++) {
            occupancy.EmitInterval(_intervalLane[i], _intervalFront[i], _intervalTail[i], 0f, OccupancyKind.Obstacle, -1 - i);
        }
    }
}
