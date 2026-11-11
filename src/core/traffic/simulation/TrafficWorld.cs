using System;
using BusDriver.Core.traffic.graph;
using BusDriver.Core.traffic.jobs;

namespace BusDriver.Core.traffic.simulation;

/// <summary>
/// Engine-agnostic AI traffic core. One instance owns one lane graph version, one vehicle table and a
/// double-buffered pose snapshot. All state lives in flat arrays (SoA); a tick performs:
///
/// A. structure commit (incidents latch, despawns, pending spawns)
/// B. occupancy build (vehicle bodies + projected obstacle intervals, per-lane sorted CSR)
/// C. intent selection + per-junction request registration
/// D. junction arbitration (deterministic grant order, one holder per junction)
/// E. perception + IDM / barrier decision per vehicle (range-parallel capable, disjoint slot writes)
/// F. conservative safety commit (per lane, front to back, downstream lanes first)
/// G. sink recycling + pose snapshot publish (double buffered, epoch tagged)
///
/// Determinism: the same graph, tick inputs and seed produce identical state and identical event
/// order sequentially and with any number of workers. There is no shared RNG, no dictionary
/// iteration in decision order and no thread-id dependence.
///
/// Thread ownership: <see cref="Tick"/> and every mutating API run on the simulation thread only
/// (the Godot main thread in P4). <see cref="Poses"/> may be read on that same thread; the bridge
/// copies what it needs before the next tick. No locks are taken inside a tick.
/// </summary>
public sealed class TrafficWorld {
    private const float FixedDt = 1f / 30f;

    private readonly TrafficSimSettings _settings;
    private readonly LaneTable _lanes;
    private readonly VehicleStore _vehicles;
    private readonly LaneOccupancy _occupancy;
    private readonly ObstacleProjector _projector;
    private readonly JunctionArbiter _arbiter;
    private readonly ITrafficJobExecutor _executor;
    private readonly DecisionBody _decisionBody;

    private TrafficEvent[] _events;
    private int _eventCount;

    private PoseSnapshot[] _posesA;
    private PoseSnapshot[] _posesB;
    private PoseSnapshot[] _poseBuffer;
    private int _poseCount;
    private int _publishEpoch;
    private bool _hasPublished;

    // Commit scratch.
    private readonly int[] _bucketStart;
    private readonly int[] _bucketCount;
    private readonly int[] _bucketCursor;
    private readonly int[] _bucketSlots;
    private readonly float[] _limit;
    private readonly float[] _obstacleLimit;


    private TrafficTickStats _stats;
    private TrafficTickOutput _output;
    private TrafficStageTimes _times;
    private int _tickCounter;
    private int _committedCount;
    private float _lastStep = FixedDt;
    private Vec3 _playerPosition = new(0f, 0f, -1000000f);
    private float _viewDistance;
    private int _worldEpoch;
    private int _pendingSpawns;

    private TrafficId[] _pendingDespawns;
    private int _pendingDespawnCount;

    public TrafficWorld(ITrafficGraphSource source, TrafficSimSettings settings, ITrafficJobExecutor? executor = null) {
        if (source is null) {
            throw new ArgumentNullException(nameof(source));
        }
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _lanes = LaneTable.Build(source);
        _vehicles = new VehicleStore(Math.Max(1, settings.MaxVehicles));
        _occupancy = new LaneOccupancy(_lanes, settings);
        _projector = new ObstacleProjector(_lanes, settings);
        _arbiter = new JunctionArbiter(_lanes, settings);
        _executor = executor ?? TrafficJobExecutors.Create(settings.Workers, settings.MinVehiclesForParallel);
        _decisionBody = new DecisionBody(this);

        // Sizing note: events/pending despawns are per-tick bounded by the vehicle capacity, so
        // preallocating them here keeps spawn/despawn churn at 0 B/tick in steady state.
        _events = new TrafficEvent[Math.Max(256, settings.MaxVehicles + 64)];
        _posesA = new PoseSnapshot[Math.Max(1, settings.MaxVehicles)];
        _posesB = new PoseSnapshot[Math.Max(1, settings.MaxVehicles)];
        _poseBuffer = _posesA;

        int laneCount = _lanes.LaneCount;
        _bucketStart = new int[laneCount + 1];
        _bucketCount = new int[laneCount];
        _bucketCursor = new int[laneCount];
        _bucketSlots = new int[Math.Max(1, settings.MaxVehicles)];
        _limit = new float[laneCount];
        _obstacleLimit = new float[laneCount];


        _pendingDespawns = new TrafficId[Math.Max(64, Math.Min(settings.MaxVehicles + 64, 8192))];
        _viewDistance = settings.ViewDistance;
    }

    /// <summary>
    /// Convenience overload for the baked graph: snapshots the graph into flat arrays through
    /// <see cref="TrafficLaneGraphSource"/>. The source keeps <see cref="ITrafficGraphSource.Version"/> equal
    /// to <see cref="graph.Version"/> so stale tick inputs are rejected.
    /// </summary>
    public TrafficWorld(TrafficLaneGraph graph, TrafficSimSettings settings, ITrafficJobExecutor? executor = null)
        : this(new TrafficLaneGraphSource(graph), settings, executor) {
    }

    public LaneTable Lanes => _lanes;

    public VehicleStore Vehicles => _vehicles;

    public int GraphVersion => _lanes.Version;

    public int WorldEpoch => _worldEpoch;

    public int VehicleCount => _vehicles.Count;

    public int PublishEpoch => _publishEpoch;

    public int ActiveVehicleCount {
        get {
            int count = 0;
            for (int i = 0; i < _vehicles.Count; i++) {
                if (_vehicles.State[i] == TrafficEntityState.Active) {
                    count++;
                }
            }
            return count;
        }
    }

    /// <summary>Published pose snapshot for the most recently completed tick (double buffered).</summary>
    public ReadOnlySpan<PoseSnapshot> Poses => new(_poseBuffer, 0, _poseCount);

    /// <summary>Events of the most recently completed tick.</summary>
    public ReadOnlySpan<TrafficEvent> Events => new(_events, 0, _eventCount);

    public ref readonly TrafficTickStats LastStats => ref _stats;

    /// <summary>Vehicle-ticks stopped at a green signal stop line in the last tick (diagnostic).</summary>
    public int GreenStopLineWaitTicks { get; private set; }

    /// <summary>Junction arbiter (read-only diagnostics: conflict table stats, holder counts).</summary>
    public JunctionArbiter Arbiter => _arbiter;

    /// <summary>Per-stage wall clock of the most recent tick (zeros unless stage timing is enabled).</summary>
    public ref readonly TrafficStageTimes LastStageTimes => ref _times;

    /// <summary>Effective executor worker count (1 = sequential reference path).</summary>
    public int WorkerCount => _executor.WorkerCount;

    public bool ParallelExecution => _executor.IsParallel;

    public TrafficTickOutput LastOutput => _output;

    // ------------------------------------------------------------------ lifetime

    /// <summary>
    /// Inserts one vehicle. Returns the serial id (&gt;= 0) or a negative rejection code:
    /// -1 no capacity, -2 invalid lane/geometry, -3 blocked by another body, -4 inside player view.
    /// Must be called on the simulation thread between ticks. The placement is validated against the
    /// most recently published occupancy (one tick stale), which is conservative for spawning.
    /// </summary>
    public int Spawn(in SpawnRequest request) {
        if (_vehicles.Count >= _settings.MaxVehicles || _vehicles.Count >= _vehicles.Capacity) {
            return -1;
        }
        int lane = request.LaneId;
        if (lane < 0 || lane >= _lanes.LaneCount || !_lanes.LaneUsable[lane]) {
            return -2;
        }
        float laneLength = _lanes.LaneLength[lane];
        float length = PositiveOr(request.Length, _settings.DefaultLength);
        if (!(laneLength > length)) {
            return -2;
        }
        float half = length * 0.5f;
        float centre = TrafficMath.Clamp(PositiveOr(request.S, half), half, laneLength - half);
        int frontLane = lane;
        float frontS = centre + half;
        float tail = centre - half;

        if (!request.SkipGapCheck && _hasPublished) {
            if (_occupancy.SpanBlocked(frontLane, tail, frontS, _settings.SafetyTolerance)) {
                return -3;
            }
            if (_occupancy.FindLeader(frontLane, frontS, -1, _settings.MaxSuccessorDepth, _settings.LookaheadDistance, out float leaderDist, out _, out _, out _)
                && leaderDist < _settings.DefaultMinGap) {
                return -3;
            }
            float followerGap = _occupancy.FollowerGap(frontLane, tail);
            if (followerGap < _settings.DefaultMinGap) {
                return -3;
            }
        }

        if (!request.AllowVisible && _hasPublished) {
            if (_lanes.TryGetFrame(frontLane, centre, out Vec3 worldPos, out _)) {
                if (DistanceXZ(worldPos, _playerPosition) < _viewDistance) {
                    return -4;
                }
            }
        }

        int slot = _vehicles.Spawn(request, _settings, _settings.Seed);
        if (slot < 0) {
            return -1;
        }
        _vehicles.FrontLane[slot] = frontLane;
        _vehicles.FrontS[slot] = frontS;
        _vehicles.PrevLaneHint[slot] = -1;
        _vehicles.Speed[slot] = TrafficMath.SanitizeSpeed(request.Speed, _settings.MaxSpeed);
        _vehicles.IntentSuccessor[slot] = _lanes.ChooseSuccessor(frontLane, -1);
        _vehicles.JunctionHeld[slot] = -1;
        _vehicles.JunctionRequestTick[slot] = -1;
        _vehicles.CandidateJunction[slot] = -1;
        _pendingSpawns++;
        ComputePose(slot, out Vec3 position, out Vec3 forward, out int centreLane, out float centreS);
        _vehicles.CentreLane[slot] = centreLane;
        _vehicles.CentreS[slot] = centreS;
        _vehicles.Position[slot] = position;
        _vehicles.Forward[slot] = forward;
        return _vehicles.Id[slot];
    }

    /// <summary>Queues a despawn; it is applied at the start of the next tick (deterministic order).</summary>
    public bool RequestDespawn(in TrafficId id) {
        if (!_vehicles.TryFind(id, out _)) {
            return false;
        }
        if (_pendingDespawnCount >= _pendingDespawns.Length) {
            Array.Resize(ref _pendingDespawns, _pendingDespawns.Length * 2);
        }
        _pendingDespawns[_pendingDespawnCount++] = id;
        return true;
    }

    /// <summary>
    /// Route hint for the next lane choice (scene-bridge / bus route). Only accepted when
    /// <paramref name="successorLane"/> is actually a successor of the vehicle's current front lane.
    /// </summary>
    public bool SetIntent(in TrafficId id, int successorLane) {
        if (!_vehicles.TryFind(id, out int slot) || _vehicles.State[slot] != TrafficEntityState.Active) {
            return false;
        }
        int lane = _vehicles.FrontLane[slot];
        int count = _lanes.SuccCount[lane];
        for (int k = 0; k < count; k++) {
            if (_lanes.Succ(lane, k) == successorLane) {
                _vehicles.IntentSuccessor[slot] = successorLane;
                return true;
            }
        }
        return false;
    }

    /// <summary>Pose of one entity without waiting for the next publish (used for spawn replies).</summary>
    public bool TryGetPose(in TrafficId id, out PoseSnapshot pose) {
        if (!_vehicles.TryFind(id, out int slot)) {
            pose = default;
            return false;
        }
        FillPose(slot, out pose);
        return true;
    }

    /// <summary>Resolves a serial id returned by <see cref="Spawn"/> to the current handle.</summary>
    public bool TryGetId(int serialId, out TrafficId id) => _vehicles.TryFindSerial(serialId, out id);

    // ------------------------------------------------------------------ tick

    public TrafficTickOutput Tick(in TrafficTickInput input, float dt) {
        _stats.Reset();
        _eventCount = 0;
        _output = default;
        _times.Reset();

        bool timing = _settings.EnableStageTiming;
        long tickStart = timing ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        long mark = tickStart;

        int tick = input.TickId;
        if (tick < 0) {
            _tickCounter++;
            tick = _tickCounter;
        } else {
            _tickCounter = tick;
        }
        if (input.GraphVersion >= 0 && input.GraphVersion != _lanes.Version) {
            _stats.StaleRequests++;
            _times.Total = timing ? ToMs(System.Diagnostics.Stopwatch.GetTimestamp() - tickStart) : 0f;
            return Finish(tick, true);
        }
        if (_hasPublished && input.WorldEpoch < _worldEpoch) {
            _stats.StaleRequests++;
            _times.Total = timing ? ToMs(System.Diagnostics.Stopwatch.GetTimestamp() - tickStart) : 0f;
            return Finish(tick, true);
        }
        _worldEpoch = input.WorldEpoch;
        if (TrafficVec.IsFinite(input.PlayerPosition)) {
            _playerPosition = input.PlayerPosition;
        }
        if (input.ViewDistance > 0f && float.IsFinite(input.ViewDistance)) {
            _viewDistance = input.ViewDistance;
        }
        _lastStep = SanitizeDt(dt);

        ApplyStructure(input);
        mark = StageEnd(timing, mark, ref _times.Structure);
        BuildOccupancy(input, _lastStep);
        mark = StageEnd(timing, mark, ref _times.Occupancy);
        UpdateIntents(tick);
        mark = StageEnd(timing, mark, ref _times.Intents);
        _arbiter.BeginTick(input);
        _arbiter.ReleaseCleared(_vehicles, _occupancy);
        _arbiter.Arbitrate(_vehicles, _occupancy);
        mark = StageEnd(timing, mark, ref _times.Arbitration);
        DecideAll();
        mark = StageEnd(timing, mark, ref _times.Decisions);
        CommitCandidates();
        mark = StageEnd(timing, mark, ref _times.Commit);
        RecycleSink();
        mark = StageEnd(timing, mark, ref _times.Recycle);
        AccumulateStats();
        PublishPoses();
        mark = StageEnd(timing, mark, ref _times.Publish);
        _times.Total = timing ? ToMs(mark - tickStart) : 0f;
        return Finish(tick, false);
    }

    private static long StageEnd(bool timing, long mark, ref float destination) {
        if (!timing) {
            return mark;
        }
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        destination = ToMs(now - mark);
        return now;
    }

    private static float ToMs(long timestampDelta) =>
        (float)(timestampDelta * (1000.0 / System.Diagnostics.Stopwatch.Frequency));

    private static float SanitizeDt(float dt) {
        if (!(dt > 0f) || !float.IsFinite(dt)) {
            return FixedDt;
        }
        return TrafficMath.Clamp(dt, 1e-4f, 0.2f);
    }

    private static float PositiveOr(float value, float fallback) => value > 0f && float.IsFinite(value) ? value : fallback;

    private static float DistanceXZ(in Vec3 a, in Vec3 b) {
        float dx = a.x - b.x;
        float dz = a.z - b.z;
        return MathF.Sqrt(dx * dx + dz * dz);
    }

    private void Emit(TrafficEventKind kind, in TrafficId id, int lane, float s, int data) {
        if (_eventCount >= _events.Length) {
            Array.Resize(ref _events, _events.Length * 2);
        }
        _events[_eventCount++] = new TrafficEvent {
            Kind = kind,
            Id = id,
            LaneId = lane,
            S = s,
            Data = data,
        };
    }

    // ------------------------------------------------------------------ A structure

    private void ApplyStructure(in TrafficTickInput input) {
        // Incidents first: a latched body leaves integration for good (P4 takeover contract).
        if (input.Incidents is not null && input.IncidentCount > 0) {
            int count = Math.Min(input.IncidentCount, input.Incidents.Length);
            for (int i = 0; i < count; i++) {
                ref readonly IncidentRequest request = ref input.Incidents[i];
                if (!request.Id.IsValid) {
                    continue;
                }
                if (!_vehicles.TryFind(request.Id, out int slot)) {
                    _stats.StaleRequests++;
                    continue;
                }
                if (_vehicles.State[slot] != TrafficEntityState.Active) {
                    // Already latched (or retiring): duplicate requests are idempotent no-ops. Latching
                    // is permanent for the lifetime of this TrafficId; nothing ever returns to the sim.
                    continue;
                }
                _vehicles.State[slot] = TrafficEntityState.Incident;
                _vehicles.Flags[slot] |= TrafficPoseFlags.CollisionTakeover | TrafficPoseFlags.DynamicIncident;
                _vehicles.Speed[slot] = 0f;
                _vehicles.Accel[slot] = 0f;
                _vehicles.CandValid[slot] = false;
                int junction = _vehicles.JunctionHeld[slot];
                if (junction >= 0) {
                    _vehicles.JunctionHeld[slot] = -1;
                }
                Emit(TrafficEventKind.IncidentTakeover, request.Id, _vehicles.FrontLane[slot], _vehicles.FrontS[slot],
                    (int)MathF.Round(TrafficMath.FiniteOr(request.ImpactSpeed, 0f) * 100f));
            }
        }

        // Rejoins: a latched incident that the Director's recovery maneuver brought back onto a lane
        // returns to normal integration. Only Incident vehicles qualify (duplicates are stale requests).
        // No gap/occupancy check here: the wreck still occupies its old lane span in BuildOccupancy, so
        // the caller (Director) validated spacing/clearance against other bodies before submitting.
        if (input.Rejoins is not null && input.RejoinCount > 0) {
            int rejoinCount = Math.Min(input.RejoinCount, input.Rejoins.Length);
            for (int i = 0; i < rejoinCount; i++) {
                ref readonly RejoinRequest request = ref input.Rejoins[i];
                if (!request.Id.IsValid) {
                    continue;
                }
                if (!_vehicles.TryFind(request.Id, out int slot)) {
                    _stats.StaleRequests++;
                    continue;
                }
                if (_vehicles.State[slot] != TrafficEntityState.Incident) {
                    // Already active/retiring: idempotent no-op (or a bogus request on a normal car).
                    _stats.StaleRequests++;
                    continue;
                }
                Rejoin(slot, request.LaneId, request.S, request.Speed);
            }
        }

        // Pending despawns queued through the API.
        for (int i = 0; i < _pendingDespawnCount; i++) {
            RetireIfPresent(_pendingDespawns[i], TrafficRecycleReason.DespawnRequest);
        }
        _pendingDespawnCount = 0;

        if (input.Despawns is not null && input.DespawnCount > 0) {
            int count = Math.Min(input.DespawnCount, input.Despawns.Length);
            for (int i = 0; i < count; i++) {
                RetireIfPresent(input.Despawns[i], TrafficRecycleReason.DespawnRequest);
            }
        }
        _stats.Spawned = _pendingSpawns;
        _pendingSpawns = 0;
    }

    /// <summary>
    /// 事故车回到车道模拟：恢复 Active 状态、清掉接管标志与候选/路口暂存，重算位姿并发 Rejoined 事件。
    /// 只改结构数据（不写快照），随后同一 tick 的 BuildOccupancy 会按新位置建立占用。
    /// </summary>
    private void Rejoin(int slot, int lane, float s, float speed) {
        if (lane < 0 || lane >= _lanes.LaneCount || !_lanes.LaneUsable[lane]) {
            _stats.StaleRequests++;
            return;
        }
        float laneLength = _lanes.LaneLength[lane];
        float length = _vehicles.Length[slot];
        if (!(laneLength > length)) {
            _stats.StaleRequests++;
            return;
        }
        float half = length * 0.5f;
        float centre = TrafficMath.Clamp(s, half, laneLength - half);
        float frontS = centre + half;

        _vehicles.State[slot] = TrafficEntityState.Active;
        _vehicles.Flags[slot] = TrafficPoseFlags.Lane;
        _vehicles.Speed[slot] = TrafficMath.SanitizeSpeed(speed, _settings.MaxSpeed);
        _vehicles.Accel[slot] = 0f;
        _vehicles.FrontLane[slot] = lane;
        _vehicles.FrontS[slot] = frontS;
        _vehicles.PrevLaneHint[slot] = -1;
        _vehicles.IntentSuccessor[slot] = _lanes.ChooseSuccessor(lane, -1);
        _vehicles.JunctionHeld[slot] = -1;
        _vehicles.JunctionRequestTick[slot] = -1;
        _vehicles.CandidateJunction[slot] = -1;
        _vehicles.CandLane[slot] = lane;
        _vehicles.CandFrontS[slot] = frontS;
        _vehicles.CandPrevLane[slot] = -1;
        _vehicles.CandSpeed[slot] = _vehicles.Speed[slot];
        _vehicles.CandAccel[slot] = 0f;
        _vehicles.CandAdvance[slot] = 0f;
        _vehicles.CandLeaderDist[slot] = float.PositiveInfinity;
        _vehicles.CandLeaderSpeed[slot] = 0f;
        _vehicles.CandBarrierDist[slot] = float.PositiveInfinity;
        _vehicles.CandReason[slot] = (byte)TrafficBlockReason.None;
        _vehicles.CandValid[slot] = true;

        ComputePose(slot, out Vec3 position, out Vec3 forward, out int centreLane, out float centreS);
        _vehicles.CentreLane[slot] = centreLane;
        _vehicles.CentreS[slot] = centreS;
        _vehicles.Position[slot] = position;
        _vehicles.Forward[slot] = forward;

        Emit(TrafficEventKind.Rejoined, _vehicles.GetId(slot), lane, centre, 0);
    }

    private void RetireIfPresent(in TrafficId id, TrafficRecycleReason reason) {
        if (!id.IsValid || !_vehicles.TryFind(id, out int slot)) {
            _stats.StaleRequests++;
            return;
        }
        _vehicles.State[slot] = TrafficEntityState.Retiring;
        Emit(TrafficEventKind.Retired, id, _vehicles.FrontLane[slot], _vehicles.FrontS[slot], (int)reason);
        _vehicles.RemoveAt(slot);
        _stats.Retired++;
    }

    // ------------------------------------------------------------------ B occupancy

    private void BuildOccupancy(in TrafficTickInput input, float dt) {
        _occupancy.BeginBuild();
        for (int slot = 0; slot < _vehicles.Count; slot++) {
            TrafficEntityState state = _vehicles.State[slot];
            if (state == TrafficEntityState.Active || state == TrafficEntityState.Incident) {
                _occupancy.CountVehicleSpan(_vehicles.FrontLane[slot], _vehicles.FrontS[slot], _vehicles.Length[slot]);
            }
        }
        _projector.Collect(input, dt);
        _projector.CountInto(_occupancy);
        _occupancy.AllocateLanes(_projector.IntervalCount);
        for (int slot = 0; slot < _vehicles.Count; slot++) {
            TrafficEntityState state = _vehicles.State[slot];
            if (state == TrafficEntityState.Active || state == TrafficEntityState.Incident) {
                _occupancy.EmitVehicleSpan(_vehicles.FrontLane[slot], _vehicles.FrontS[slot], _vehicles.Length[slot],
                    state == TrafficEntityState.Active ? _vehicles.Speed[slot] : 0f, _vehicles.Id[slot]);
            }
        }
        _projector.EmitInto(_occupancy);
        _occupancy.EndBuild();
    }

    // ------------------------------------------------------------------ C intents

    private void UpdateIntents(int tick) {
        for (int slot = 0; slot < _vehicles.Count; slot++) {
            if (_vehicles.State[slot] != TrafficEntityState.Active) {
                continue;
            }
            int lane = _vehicles.FrontLane[slot];
            int intent = _vehicles.IntentSuccessor[slot];
            if (_lanes.SuccCount[lane] == 0) {
                _vehicles.IntentSuccessor[slot] = -1;
            } else if (intent < 0 || !IsSuccessor(lane, intent)) {
                _vehicles.IntentSuccessor[slot] = _lanes.ChooseSuccessor(lane, -1);
            }
            intent = _vehicles.IntentSuccessor[slot];

            int candidateJunction = -1;
            if (_lanes.LaneJunction[lane] < 0 && intent >= 0) {
                int junction = _lanes.LaneJunction[intent];
                if (junction >= 0) {
                    float distanceToEntry = _lanes.LaneLength[lane] - _vehicles.FrontS[slot];
                    if (distanceToEntry <= _settings.JunctionRequestDistance && _vehicles.JunctionHeld[slot] < 0) {
                        candidateJunction = junction;
                    }
                }
            }
            _vehicles.CandidateJunction[slot] = candidateJunction;
            if (candidateJunction >= 0) {
                if (_vehicles.JunctionRequestTick[slot] < 0) {
                    _vehicles.JunctionRequestTick[slot] = tick;
                }
            } else if (_vehicles.JunctionHeld[slot] < 0) {
                _vehicles.JunctionRequestTick[slot] = -1;
            }
        }
    }

    private bool IsSuccessor(int lane, int candidate) {
        int count = _lanes.SuccCount[lane];
        for (int k = 0; k < count; k++) {
            if (_lanes.Succ(lane, k) == candidate) {
                return true;
            }
        }
        return false;
    }

    // ------------------------------------------------------------------ E decisions

    /// <summary>Preallocated body so dispatching stage E never allocates; the world is the only state.</summary>
    private sealed class DecisionBody : ITrafficRangeBody {
        public readonly TrafficWorld World;

        public DecisionBody(TrafficWorld world) => World = world;

        public void Execute(int start, int end) => World.DecideRange(start, end);
    }

    private void DecideAll() {
        _executor.Range(_vehicles.Count, _decisionBody);
    }

    /// <summary>
    /// Perception + IDM + barrier decision for slots [start, end). Writes only per-slot staging
    /// columns, so it is safe to run in parallel; every read is of immutable pre-tick state or of
    /// read-only occupancy / arbiter tables.
    /// </summary>
    private void DecideRange(int start, int end) {
        for (int slot = start; slot < end; slot++) {
            if (_vehicles.State[slot] != TrafficEntityState.Active) {
                _vehicles.CandValid[slot] = false;
                continue;
            }
            int lane = _vehicles.FrontLane[slot];
            if (lane < 0 || lane >= _lanes.LaneCount) {
                _vehicles.CandValid[slot] = false;
                continue;
            }
            float s = _vehicles.FrontS[slot];
            float v = TrafficMath.SanitizeSpeed(_vehicles.Speed[slot], _settings.MaxSpeed);
            int intent = _vehicles.IntentSuccessor[slot];
            float step = _lastStep;

            float vDesired = ComputeDesiredSpeed(slot, lane, intent);
            bool found = _occupancy.FindLeader(lane, s, intent, _settings.MaxSuccessorDepth,
                _settings.LookaheadDistance, out float leaderDistance, out float leaderSpeed, out OccupancyKind leaderKind,
                out bool overlapping);

            float aMax = PositiveOr(_vehicles.MaxAccel[slot], _settings.DefaultMaxAccel);
            float comfort = PositiveOr(_vehicles.ComfortDecel[slot], _settings.DefaultComfortDecel);
            float emergency = PositiveOr(_vehicles.EmergencyDecel[slot], _settings.DefaultEmergencyDecel);
            float headway = PositiveOr(_vehicles.TimeHeadway[slot], _settings.DefaultTimeHeadway);
            float minGap = PositiveOr(_vehicles.MinGap[slot], _settings.DefaultMinGap);

            float aLeader;
            if (!found) {
                aLeader = TrafficMath.IdmAcceleration(v, vDesired, _settings.LookaheadDistance, v, aMax, comfort, headway, minGap);
            } else if (overlapping) {
                aLeader = -emergency;
            } else {
                aLeader = TrafficMath.IdmAcceleration(v, vDesired, leaderDistance, leaderSpeed, aMax, comfort, headway, minGap);
            }

            float barrier = ComputeBarrier(slot, lane, s, intent, out TrafficBlockReason barrierReason);
            float accel = aLeader;
            TrafficBlockReason reason = TrafficBlockReason.None;
            if (found) {
                reason = leaderKind == OccupancyKind.Obstacle ? TrafficBlockReason.Obstacle : TrafficBlockReason.Leader;
            }
            if (barrier < 1e29f) {
                float allowed = TrafficMath.SafeStopSpeed(MathF.Max(0f, barrier - _settings.SafetyTolerance), emergency);
                if (v > allowed) {
                    float barrierAccel = (allowed - v) / step;
                    if (barrierAccel < accel) {
                        accel = barrierAccel;
                        reason = barrierReason;
                    }
                }
            }
            accel = TrafficMath.Clamp(accel, -emergency, aMax);
            float maxAdvance = float.PositiveInfinity;
            if (found) {
                maxAdvance = MathF.Max(0f, leaderDistance - minGap);
            }
            if (barrier < 1e29f) {
                maxAdvance = MathF.Min(maxAdvance, MathF.Max(0f, barrier));
            }

            IntegrateMotion(v, accel, step, maxAdvance, _settings.MaxSpeed, out float newSpeed, out float advance);

            int candLane = lane;
            float candS = s;
            int candPrev = -1;
            if (advance > 0f) {
                if (!_lanes.Advance(lane, s, advance, intent, out candLane, out candS, out candPrev)) {
                    // Ran into the end of the network: clip the step to the sink end.
                    float sinkDistance = _lanes.FreeDistanceAhead(lane, s, _settings.LookaheadDistance, intent,
                        _settings.MaxSuccessorDepth);
                    advance = MathF.Min(advance, sinkDistance);
                    if (advance > 0f) {
                        _lanes.Advance(lane, s, advance, intent, out candLane, out candS, out candPrev);
                    } else {
                        candLane = lane;
                        candS = s;
                        candPrev = -1;
                    }
                    newSpeed = advance > 0f ? MathF.Min(newSpeed, 2f * advance / step) : 0f;
                }
            }

            _vehicles.CandLane[slot] = candLane;
            _vehicles.CandFrontS[slot] = candS;
            _vehicles.CandPrevLane[slot] = candPrev;
            _vehicles.CandSpeed[slot] = TrafficMath.SanitizeSpeed(newSpeed, _settings.MaxSpeed);
            _vehicles.CandAccel[slot] = accel;
            _vehicles.CandAdvance[slot] = advance;
            _vehicles.CandLeaderDist[slot] = found ? leaderDistance : float.PositiveInfinity;
            _vehicles.CandLeaderSpeed[slot] = leaderSpeed;
            _vehicles.CandBarrierDist[slot] = barrier;
            _vehicles.CandReason[slot] = (byte)reason;
            _vehicles.CandValid[slot] = true;
        }
    }

    private float ComputeDesiredSpeed(int slot, int lane, int intent) {
        float desired = _settings.MaxSpeed;
        float limit = _lanes.LaneSpeedLimit[lane];
        if (limit > 0f) {
            desired = MathF.Min(desired, limit);
        }
        float curvature = _lanes.LaneMaxAbsCurvature[lane];
        if (intent >= 0) {
            if (_lanes.LaneSpeedLimit[intent] > 0f) {
                desired = MathF.Min(desired, _lanes.LaneSpeedLimit[intent]);
            }
            curvature = MathF.Max(curvature, _lanes.LaneMaxAbsCurvature[intent]);
        }
        if (curvature > 1e-4f) {
            desired = MathF.Min(desired, TrafficMath.SafeSqrt(_settings.LateralAccelMax / curvature));
        }
        float factor = _vehicles.DesiredSpeedFactor[slot];
        if (factor > 0f && float.IsFinite(factor)) {
            desired *= TrafficMath.Clamp(factor, 0.05f, 2f);
        }
        return TrafficMath.Clamp(desired, 0.1f, _settings.MaxSpeed);
    }

    /// <summary>Hard stop distance ahead (stop line, junction entry, sink end); +inf when unobstructed.</summary>
    private float ComputeBarrier(int slot, int lane, float s, int intent, out TrafficBlockReason reason) {
        reason = TrafficBlockReason.None;
        float barrier = float.PositiveInfinity;
        if (_lanes.IsSink(lane)) {
            barrier = MathF.Max(0f, _lanes.LaneLength[lane] - s);
            reason = TrafficBlockReason.PathEnd;
        }
        if (_lanes.LaneJunction[lane] >= 0) {
            // Already inside the junction: keep going, junction capacity was granted on entry.
            return barrier;
        }
        if (intent < 0) {
            return barrier;
        }
        int junction = _lanes.LaneJunction[intent];
        if (junction < 0) {
            return barrier;
        }
        bool signalStop = _arbiter.IsStoppedBySignal(junction);
        bool holds = _arbiter.IsHolder(junction, _vehicles.GetId(slot));
        if (!signalStop && holds) {
            return barrier;
        }
        float stopLine = _lanes.LaneStopLineS[lane];
        float line = stopLine >= 0f && stopLine > s ? stopLine - s : _lanes.LaneLength[lane] - s;
        line = MathF.Max(0f, line);
        if (line < barrier) {
            barrier = line;
            reason = signalStop ? TrafficBlockReason.StopLine : TrafficBlockReason.Junction;
        }
        return barrier;
    }

    /// <summary>
    /// One-dimensional integration with a hard displacement cap. Stops analytically inside the step
    /// (never clamps a negative velocity and keeps moving) and keeps speed consistent with the
    /// distance actually travelled when the cap bites.
    /// </summary>
    private static void IntegrateMotion(float v, float a, float dt, float maxAdvance, float maxSpeed,
        out float newSpeed, out float advance) {
        if (!(v > 0f) || !float.IsFinite(v)) {
            v = 0f;
        }
        if (!float.IsFinite(a)) {
            a = 0f;
        }
        if (float.IsPositiveInfinity(maxAdvance)) {
            maxAdvance = float.MaxValue;
        }
        maxAdvance = MathF.Max(0f, maxAdvance);
        advance = 0f;
        newSpeed = 0f;

        if (a < 0f && v <= -a * dt) {
            // Stops inside this step: stop analytically instead of clamping a negative velocity.
            float stopTime = v / -a;
            float freeAdvance = 0.5f * v * stopTime;
            if (freeAdvance <= maxAdvance) {
                advance = freeAdvance;
                newSpeed = 0f;
            } else {
                advance = maxAdvance;
                float vSquared = v * v + 2f * a * maxAdvance;
                newSpeed = vSquared > 0f ? MathF.Sqrt(vSquared) : 0f;
            }
            return;
        }

        float vNext = v + a * dt;
        float ds = 0.5f * (v + vNext) * dt;
        if (ds > maxAdvance) {
            ds = maxAdvance;
            float vSquared = v * v + 2f * a * ds;
            newSpeed = vSquared > 0f ? MathF.Sqrt(vSquared) : 0f;
        } else {
            newSpeed = vNext;
        }
        newSpeed = TrafficMath.Clamp(newSpeed, 0f, maxSpeed);
        advance = MathF.Max(0f, ds);
    }

    // ------------------------------------------------------------------ F safety commit

    /// <summary>
    /// Conservative safety commit. Candidates are bucketed by their candidate front lane and each
    /// lane is processed successors-first, front-to-back; the accepted front bumper is clamped to
    /// (accepted leader tail - minGap) painted by the entities already committed downstream. A
    /// candidate can never move backwards: an existing overlap is reported, never undone.
    /// </summary>
    private void CommitCandidates() {
        int laneCount = _lanes.LaneCount;
        _committedCount = 0;
        Array.Fill(_limit, float.PositiveInfinity, 0, laneCount);
        Array.Fill(_obstacleLimit, float.PositiveInfinity, 0, laneCount);
        // Static obstacles (player / incident bodies) are hard barriers for the commit: the near edge
        // of every projected interval caps the accepted front bumper. Intervals that already sit behind
        // a candidate's front bumper are ignored there (no backwards clipping of real contact).
        int intervals = _projector.IntervalCount;
        for (int i = 0; i < intervals; i++) {
            int lane = _projector.IntervalLane(i);
            float near = _projector.IntervalTail(i);
            if (near < _obstacleLimit[lane]) {
                _obstacleLimit[lane] = near;
            }
        }
        Array.Clear(_bucketCount, 0, laneCount);

        for (int slot = 0; slot < _vehicles.Count; slot++) {
            if (_vehicles.State[slot] != TrafficEntityState.Active || !_vehicles.CandValid[slot]) {
                continue;
            }
            int lane = _vehicles.CandLane[slot];
            if (lane < 0 || lane >= laneCount) {
                continue;
            }
            _bucketCount[lane]++;
        }

        int cursor = 0;
        for (int lane = 0; lane < laneCount; lane++) {
            _bucketStart[lane] = cursor;
            _bucketCursor[lane] = cursor;
            cursor += _bucketCount[lane];
        }
        _bucketStart[laneCount] = cursor;

        for (int slot = 0; slot < _vehicles.Count; slot++) {
            if (_vehicles.State[slot] != TrafficEntityState.Active || !_vehicles.CandValid[slot]) {
                continue;
            }
            int lane = _vehicles.CandLane[slot];
            if (lane < 0 || lane >= laneCount) {
                continue;
            }
            _bucketSlots[_bucketCursor[lane]++] = slot;
        }

        for (int index = 0; index < laneCount; index++) {
            int lane = _lanes.ProcessOrder[index];
            int start = _bucketStart[lane];
            int count = _bucketCount[lane];
            if (count <= 0) {
                continue;
            }
            if (count > 1) {
                TrafficSort.SortByFrontDescThenId(_bucketSlots, start, count, _vehicles.CandFrontS, _vehicles.Id);
            }
            for (int k = start; k < start + count; k++) {
                CommitSlot(_bucketSlots[k]);
            }
        }
    }

    private void CommitSlot(int slot) {
        float budget = _vehicles.CandAdvance[slot];
        if (budget < 0f || !float.IsFinite(budget)) {
            budget = 0f;
        }
        if (TryLimitDistance(slot, out float limitAdvance) && budget > limitAdvance) {
            float correction = budget - MathF.Max(0f, limitAdvance);
            if (correction > _settings.SafetyTolerance) {
                _stats.SafetyCorrections++;
                if (correction > _stats.MaxCorrection) {
                    _stats.MaxCorrection = correction;
                }
            }
            budget = MathF.Max(0f, limitAdvance);
        }

        int oldLane = _vehicles.FrontLane[slot];
        float oldS = _vehicles.FrontS[slot];
        float oldSpeed = _vehicles.Speed[slot];
        float candSpeed = _vehicles.CandSpeed[slot];

        int newLane;
        float newS;
        int newPrev;
        if (budget <= 0f) {
            newLane = oldLane;
            newS = oldS;
            newPrev = _vehicles.PrevLaneHint[slot];
        } else if (!_lanes.Advance(oldLane, oldS, budget, _vehicles.IntentSuccessor[slot], out newLane, out newS, out newPrev)) {
            // End of network reached inside the step: keep the clamped lane end, never move backwards.
            if (newS < oldS && newLane == oldLane) {
                newS = oldS;
            }
            _stats.SafetyCorrections++;
            _committedCount++;
        } else {
            _committedCount++;
        }

        float committedSpeed;
        if (budget <= 0f) {
            committedSpeed = 0f;
        } else if (MathF.Abs(budget - _vehicles.CandAdvance[slot]) <= 1e-5f) {
            committedSpeed = candSpeed;
        } else {
            committedSpeed = 2f * budget / _lastStep - oldSpeed;
            committedSpeed = TrafficMath.Clamp(committedSpeed, 0f, candSpeed);
        }

        _vehicles.Speed[slot] = TrafficMath.SanitizeSpeed(committedSpeed, _settings.MaxSpeed);
        _vehicles.Accel[slot] = _vehicles.CandAccel[slot];
        _vehicles.FrontLane[slot] = newLane;
        _vehicles.FrontS[slot] = newS;
        _vehicles.PrevLaneHint[slot] = newPrev;
        _vehicles.Odometer[slot] += MathF.Max(0f, budget);
        PaintAccepted(newLane, newS, _vehicles.Length[slot], newPrev);
    }

    /// <summary>
    /// Distance budget from the candidate's committed front position to the nearest already accepted
    /// tail along its future path, minus minGap. Returns false when nothing constrains it.
    /// </summary>
    private bool TryLimitDistance(int slot, out float limitAdvance) {
        limitAdvance = float.PositiveInfinity;
        float minGap = PositiveOr(_vehicles.MinGap[slot], _settings.DefaultMinGap);
        int lane = _vehicles.CandLane[slot];
        float s = _vehicles.CandFrontS[slot];
        int choice = _vehicles.IntentSuccessor[slot];
        float travelled = 0f;
        for (int depth = 0; depth < _settings.MaxSuccessorDepth; depth++) {
            if (lane < 0 || lane >= _lanes.LaneCount) {
                return false;
            }
            float best = float.PositiveInfinity;
            float limit = _limit[lane];
            if (!float.IsPositiveInfinity(limit)) {
                best = travelled + (limit - minGap) - s;
            }
            float obstacle = _obstacleLimit[lane];
            if (!float.IsPositiveInfinity(obstacle) && (depth != 0 || obstacle > s)) {
                float obstacleAdvance = travelled + (obstacle - minGap) - s;
                if (obstacleAdvance < best) {
                    best = obstacleAdvance;
                }
            }
            if (!float.IsPositiveInfinity(best)) {
                limitAdvance = best;
                return true;
            }
            float available = _lanes.LaneLength[lane] - s;
            travelled += available > 0f ? available : 0f;
            int next = _lanes.ChooseSuccessor(lane, choice);
            if (next < 0) {
                return false;
            }
            lane = next;
            s = 0f;
            choice = -1;
        }
        return false;
    }

    /// <summary>Paints an accepted body's tail positions into every lane it spans (min wins).</summary>
    private void PaintAccepted(int lane, float front, float length, int prevHint) {
        float remaining = length;
        int current = lane;
        float currentFront = front;
        int hint = prevHint;
        for (int depth = 0; depth < 4; depth++) {
            float tail = currentFront - remaining;
            if (tail < _limit[current]) {
                _limit[current] = tail;
            }
            if (tail >= 0f) {
                return;
            }
            remaining = -tail;
            int previous = _lanes.ChoosePredecessor(current, hint);
            if (previous < 0) {
                return;
            }
            hint = current;
            current = previous;
            currentFront = _lanes.LaneLength[current];
            if (currentFront <= 0f) {
                return;
            }
        }
    }

    // ------------------------------------------------------------------ G recycle / poses

    private void RecycleSink() {
        if (!_settings.AutoRecycleSink) {
            return;
        }
        for (int slot = _vehicles.Count - 1; slot >= 0; slot--) {
            if (_vehicles.State[slot] != TrafficEntityState.Active) {
                continue;
            }
            int lane = _vehicles.FrontLane[slot];
            if (!_lanes.IsSink(lane)) {
                continue;
            }
            float laneLength = _lanes.LaneLength[lane];
            if (_vehicles.FrontS[slot] < laneLength - 0.1f) {
                continue;
            }
            _vehicles.State[slot] = TrafficEntityState.Retiring;
            Emit(TrafficEventKind.Retired, _vehicles.GetId(slot), lane, _vehicles.FrontS[slot], (int)TrafficRecycleReason.Sink);
            _vehicles.RemoveAt(slot);
            _stats.Retired++;
        }
    }

    private void AccumulateStats() {
        int greenWaits = 0;
        for (int slot = 0; slot < _vehicles.Count; slot++) {
            if (_vehicles.State[slot] != TrafficEntityState.Active) {
                continue;
            }
            int lane = _vehicles.FrontLane[slot];
            if (lane < 0 || lane >= _lanes.LaneCount || _lanes.LaneJunction[lane] >= 0) {
                continue;
            }
            int intent = _vehicles.IntentSuccessor[slot];
            if ((uint)intent >= (uint)_lanes.LaneCount) {
                continue;
            }
            int junction = _lanes.LaneJunction[intent];
            if (junction < 0 || !_arbiter.HasSignal(junction) || _arbiter.IsStoppedBySignal(junction)) {
                continue;
            }
            // LaneStopLineS is -1 on this graph (stop lines are the lane end); use the same fallback as
            // ComputeBarrier so the counter measures the actual stop line.
            float stopLine = _lanes.LaneStopLineS[lane];
            float lineS = stopLine >= 0f ? stopLine : _lanes.LaneLength[lane];
            float gap = lineS - _vehicles.FrontS[slot];
            if (gap > -0.5f && gap < 2.5f && _vehicles.Speed[slot] < 0.4f) {
                greenWaits++;
            }
        }
        GreenStopLineWaitTicks = greenWaits;
        _stats.GreenStopLineWaitTicks = greenWaits;
        int active = 0;
        int stopped = 0;
        int emergency = 0;
        float maxSpeed = 0f;
        double sumSpeed = 0d;
        int obstacleBlocks = 0;
        int obstacleOverlaps = 0;
        for (int slot = 0; slot < _vehicles.Count; slot++) {
            if (_vehicles.State[slot] != TrafficEntityState.Active) {
                continue;
            }
            active++;
            float speed = _vehicles.Speed[slot];
            if (speed > maxSpeed) {
                maxSpeed = speed;
            }
            sumSpeed += speed;
            if (speed < 0.05f) {
                stopped++;
            }
            if (_vehicles.CandValid[slot]) {
                float accel = _vehicles.CandAccel[slot];
                if (accel <= -_settings.DefaultEmergencyDecel * 0.8f) {
                    emergency++;
                }
                if (_vehicles.CandReason[slot] == (byte)TrafficBlockReason.Obstacle) {
                    obstacleBlocks++;
                    if (_vehicles.CandLeaderDist[slot] <= 0f) {
                        obstacleOverlaps++;
                    }
                }
            }
        }
        _stats.ActiveVehicles = active;
        _stats.IntegratedVehicles = _committedCount;
        _stats.StaticVehicles = active - _committedCount;
        _stats.StoppedVehicles = stopped;
        _stats.EmergencyBrakes = emergency;
        _stats.ObstacleBlocks = obstacleBlocks;
        _stats.ObstacleOverlaps = obstacleOverlaps;
        _stats.MaxSpeed = maxSpeed;
        _stats.MeanSpeed = active > 0 ? (float)(sumSpeed / active) : 0f;
        _stats.JunctionGrants = _arbiter.GrantCount;
        _stats.JunctionDenials = _arbiter.DenialCount;
        _stats.JunctionsHeld = _arbiter.HeldCount;
        _stats.JunctionHolders = _arbiter.HolderTotal;
        _stats.JunctionMaxConcurrentHolders = _arbiter.MaxConcurrentHolders;
        _stats.JunctionConcurrentGrants = _arbiter.ConcurrentGrants;
        _stats.JunctionConflictDenials = _arbiter.ConflictDenials;
        _stats.JunctionBusyDenials = _arbiter.BusyDenials;
        _stats.JunctionExitDenials = _arbiter.ExitDenials;
        _stats.JunctionUnknownOccupantDenials = _arbiter.UnknownOccupantDenials;
        _stats.JunctionGreenConflictDenials = _arbiter.GreenConflictDenials;
        _stats.JunctionGreenBusyDenials = _arbiter.GreenBusyDenials;
        _stats.JunctionGreenExitDenials = _arbiter.GreenExitDenials;
        _stats.JunctionGreenUnknownOccupantDenials = _arbiter.GreenUnknownOccupantDenials;
        _stats.JunctionSameMovementConflictDenials = _arbiter.SameMovementConflictDenials;
        _stats.JunctionCrossMovementConflictDenials = _arbiter.CrossMovementConflictDenials;
    }

    private void PublishPoses() {
        int count = _vehicles.Count;
        if (count > _posesA.Length) {
            _posesA = new PoseSnapshot[count];
            _posesB = new PoseSnapshot[count];
            _poseBuffer = _posesA;
        }
        PoseSnapshot[] target = ReferenceEquals(_poseBuffer, _posesA) ? _posesB : _posesA;
        for (int slot = 0; slot < count; slot++) {
            FillPose(slot, out PoseSnapshot pose);
            target[slot] = pose;
            _vehicles.CentreLane[slot] = pose.LaneId;
            _vehicles.CentreS[slot] = pose.S;
            _vehicles.Position[slot] = pose.Position;
            _vehicles.Forward[slot] = pose.Forward;
        }
        _poseBuffer = target;
        _poseCount = count;
        _publishEpoch++;
        _hasPublished = true;
    }

    private void FillPose(int slot, out PoseSnapshot pose) {
        ComputePose(slot, out Vec3 position, out Vec3 forward, out int centreLane, out float centreS);
        TrafficPoseFlags flags = _vehicles.Flags[slot];
        if (_vehicles.State[slot] == TrafficEntityState.Incident) {
            flags |= TrafficPoseFlags.CollisionTakeover;
        }
        pose = new PoseSnapshot {
            Id = _vehicles.Id[slot],
            Generation = _vehicles.Generation[slot],
            Slot = slot,
            Position = position,
            Forward = forward,
            Up = TrafficVec.UpFromForwardRight(forward, TrafficVec.RightFromForward(forward, TrafficVec.WorldUp)),
            Speed = _vehicles.Speed[slot],
            S = centreS,
            LaneId = centreLane,
            Flags = flags,
            WheelAngleRad = _vehicles.WheelAngle[slot],
            Odometer = _vehicles.Odometer[slot],
        };
    }

    private void ComputePose(int slot, out Vec3 position, out Vec3 forward, out int centreLane, out float centreS) {
        int lane = _vehicles.FrontLane[slot];
        float half = _vehicles.Length[slot] * 0.5f;
        _lanes.Retreat(lane, _vehicles.FrontS[slot], half, _vehicles.PrevLaneHint[slot], out centreLane, out centreS);
        if (!_lanes.TryGetFrame(centreLane, centreS, out position, out forward)) {
            position = new Vec3(0f, 0f, 0f);
            forward = new Vec3(0f, 0f, 1f);
            centreLane = lane;
            centreS = TrafficMath.Clamp(_vehicles.FrontS[slot] - half, 0f, _lanes.LaneLength[lane]);
        }
    }

    private TrafficTickOutput Finish(int tick, bool stale) {
        _output = new TrafficTickOutput {
            TickId = tick,
            PublishEpoch = _publishEpoch,
            ActiveVehicles = _stats.ActiveVehicles,
            EventCount = _eventCount,
            StaleEpoch = stale,
            Stats = _stats,
            Times = _times,
        };
        return _output;
    }

    // ------------------------------------------------------------------ diagnostics

    /// <summary>
    /// Post-commit audit: rebuilds the occupancy from committed state and reports bodies whose
    /// footprints overlap along a lane. Must stay at 0 for the P2 gate; also returns the minimum
    /// bumper-to-tail gap observed (metres).
    /// </summary>
    public int AuditOverlaps(out float minGap) => AuditOverlaps(out minGap, null);

    /// <summary>
    /// Same audit, additionally collecting every bumper-to-tail gap observed along a lane (metres).
    /// Read-only diagnostic API used by the P4 real-map benchmark for its spacing distribution.
    /// </summary>
    public int AuditOverlaps(out float minGap, List<float>? gapSamples) {
        _occupancy.BeginBuild();
        for (int slot = 0; slot < _vehicles.Count; slot++) {
            TrafficEntityState state = _vehicles.State[slot];
            if (state == TrafficEntityState.Active || state == TrafficEntityState.Incident) {
                _occupancy.CountVehicleSpan(_vehicles.FrontLane[slot], _vehicles.FrontS[slot], _vehicles.Length[slot]);
            }
        }
        _occupancy.AllocateLanes(0);
        for (int slot = 0; slot < _vehicles.Count; slot++) {
            TrafficEntityState state = _vehicles.State[slot];
            if (state == TrafficEntityState.Active || state == TrafficEntityState.Incident) {
                _occupancy.EmitVehicleSpan(_vehicles.FrontLane[slot], _vehicles.FrontS[slot], _vehicles.Length[slot],
                    _vehicles.Speed[slot], _vehicles.Id[slot]);
            }
        }
        _occupancy.EndBuild();

        int violations = 0;
        minGap = float.PositiveInfinity;
        for (int lane = 0; lane < _lanes.LaneCount; lane++) {
            int count = _occupancy.LaneEntryCount(lane);
            for (int k = 0; k + 1 < count; k++) {
                float frontBehind = _occupancy.EntryFront(lane, k);
                float tailAhead = _occupancy.EntryTail(lane, k + 1);
                float gap = tailAhead - frontBehind;
                gapSamples?.Add(gap);
                if (gap < minGap) {
                    minGap = gap;
                }
                if (gap < -1e-3f) {
                    violations++;
                }
            }
        }
        return violations;
    }

    /// <summary>Order-independent state hash (lane, position, speed, identity) for determinism tests.</summary>
    public ulong ComputeStateHash() {
        ulong hash = 14695981039346656037UL;
        for (int slot = 0; slot < _vehicles.Count; slot++) {
            hash = HashMix(hash, (ulong)_vehicles.Id[slot]);
            hash = HashMix(hash, (ulong)_vehicles.Generation[slot]);
            hash = HashMix(hash, (ulong)(uint)_vehicles.State[slot]);
            hash = HashMix(hash, (ulong)(uint)_vehicles.FrontLane[slot]);
            hash = HashMix(hash, (ulong)(long)MathF.Round(_vehicles.FrontS[slot] * 1000f));
            hash = HashMix(hash, (ulong)(long)MathF.Round(_vehicles.Speed[slot] * 1000f));
            hash = HashMix(hash, (ulong)(long)MathF.Round(_vehicles.CentreS[slot] * 1000f));
        }
        return hash;
    }

    private static ulong HashMix(ulong hash, ulong value) {
        hash ^= value;
        hash *= 1099511628211UL;
        return hash;
    }

    public void FillActiveIds(System.Collections.Generic.List<TrafficId> destination) {
        if (destination is null) {
            throw new ArgumentNullException(nameof(destination));
        }
        for (int slot = 0; slot < _vehicles.Count; slot++) {
            if (_vehicles.State[slot] == TrafficEntityState.Active) {
                destination.Add(_vehicles.GetId(slot));
            }
        }
    }
}
