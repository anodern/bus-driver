using System;

namespace BusDriver.Core.traffic.simulation;

/// <summary>
/// Per-junction arbiter. One holder per junction at a time (conservative whole-junction mutex for the
/// first milestone); the holder releases only once its body has fully cleared every lane that belongs
/// to the junction. Grants are deterministic: earliest request tick first, then lowest vehicle id, so
/// the sequential and the parallel executor produce the same permit order.
///
/// A grant additionally requires the junction to be empty and the exit lane to offer room for the
/// whole vehicle plus <see cref="TrafficSimSettings.JunctionExitMargin"/>; this is what prevents the
/// classic "block the box" deadlock. Different junctions are independent and may run in parallel.
/// </summary>
public sealed class JunctionArbiter {
    private readonly LaneTable _lanes;
    private readonly TrafficSimSettings _settings;
    private readonly TrafficId[] _holder;
    private readonly int[] _occupant;
    private readonly bool[] _signalStop;
    private readonly int[] _requestCount;
    private readonly int[] _requestStart;
    private int[] _requestSlots;

    public int JunctionCount => _lanes.JunctionCount;

    public int GrantCount { get; private set; }

    public int DenialCount { get; private set; }

    public int HeldCount { get; private set; }

    public JunctionArbiter(LaneTable lanes, TrafficSimSettings settings) {
        _lanes = lanes;
        _settings = settings;
        int count = Math.Max(1, lanes.JunctionCount);
        _holder = new TrafficId[count];
        _occupant = new int[count];
        _signalStop = new bool[count];
        _requestCount = new int[count];
        _requestStart = new int[count + 1];
        _requestSlots = new int[Math.Max(256, Math.Min(lanes.LaneCount, 4096))];
        for (int i = 0; i < count; i++) {
            _holder[i] = TrafficId.None;
        }
    }

    public void Reset() {
        Array.Fill(_holder, TrafficId.None);
        Array.Clear(_occupant);
        Array.Clear(_signalStop);
        GrantCount = 0;
        DenialCount = 0;
        HeldCount = 0;
    }

    public bool IsOccupied(int junction) => junction >= 0 && junction < JunctionCount && _holder[junction].IsValid;

    public TrafficId Holder(int junction) {
        if (junction < 0 || junction >= JunctionCount) {
            return TrafficId.None;
        }
        return _holder[junction];
    }

    public bool IsHolder(int junction, in TrafficId id) {
        if (junction < 0 || junction >= JunctionCount) {
            return false;
        }
        return _holder[junction].Equals(id);
    }

    /// <summary>Reads the red/green state for every junction touched by <paramref name="input"/>.</summary>
    public void BeginTick(in TrafficTickInput input) {
        Array.Clear(_signalStop);
        GrantCount = 0;
        DenialCount = 0;
        if (input.Signals is null || input.SignalCount <= 0) {
            return;
        }
        int count = Math.Min(input.SignalCount, input.Signals.Length);
        for (int i = 0; i < count; i++) {
            ref readonly JunctionSignal signal = ref input.Signals[i];
            int index = FindJunction(signal.JunctionId);
            if (index < 0) {
                continue;
            }
            _signalStop[index] = signal.State == JunctionSignalState.Stop;
        }
    }

    private int FindJunction(int sourceJunctionId) {
        if (_lanes.JunctionCount == 0) {
            return -1;
        }
        int index = Array.BinarySearch(_lanes.JunctionSourceId, 0, _lanes.JunctionCount, sourceJunctionId);
        return index >= 0 ? index : -1;
    }

    public bool IsStoppedBySignal(int junction) => junction >= 0 && junction < JunctionCount && _signalStop[junction];

    /// <summary>
    /// Drops permits whose holder has been removed, latched as an incident, or cleared the junction.
    /// Must run before <see cref="Arbitrate"/> so a vacated junction can be granted in the same tick.
    /// </summary>
    public void ReleaseCleared(VehicleStore store, LaneOccupancy occupancy) {
        occupancy.ComputeJunctionOccupancy(_occupant);
        for (int j = 0; j < JunctionCount; j++) {
            if (!_holder[j].IsValid) {
                continue;
            }
            if (!store.TryFind(_holder[j], out int slot)) {
                _holder[j] = TrafficId.None;
                continue;
            }
            if (store.State[slot] != TrafficEntityState.Active) {
                _holder[j] = TrafficId.None;
                if (store.JunctionHeld[slot] == j) {
                    store.JunctionHeld[slot] = -1;
                }
                continue;
            }
            if (!TouchesJunction(store, slot, j)) {
                _holder[j] = TrafficId.None;
                store.JunctionHeld[slot] = -1;
                store.JunctionRequestTick[slot] = -1;
            }
        }
        HeldCount = 0;
        for (int j = 0; j < JunctionCount; j++) {
            if (_holder[j].IsValid) {
                HeldCount++;
            }
        }
    }

    /// <summary>True when the vehicle body currently covers at least one lane that belongs to the junction.</summary>
    public bool TouchesJunction(VehicleStore store, int slot, int junction) {
        int lane = store.FrontLane[slot];
        float front = store.FrontS[slot];
        float remaining = store.Length[slot];
        int hint = store.PrevLaneHint[slot];
        for (int depth = 0; depth < 4; depth++) {
            if (lane < 0 || lane >= _lanes.LaneCount) {
                return false;
            }
            if (_lanes.LaneJunction[lane] == junction) {
                return true;
            }
            float tail = front - remaining;
            if (tail >= 0f) {
                return false;
            }
            remaining = -tail;
            int previous = _lanes.ChoosePredecessor(lane, hint);
            if (previous < 0) {
                return false;
            }
            hint = lane;
            lane = previous;
            front = _lanes.LaneLength[lane];
            if (front <= 0f) {
                return false;
            }
        }
        return false;
    }

    /// <summary>
    /// Registers entry requests for this tick and grants at most one vehicle per free junction.
    /// The world must have filled <see cref="VehicleStore.CandidateJunction"/> and
    /// <see cref="VehicleStore.JunctionRequestTick"/> accordingly before calling.
    /// </summary>
    public void Arbitrate(VehicleStore store, LaneOccupancy occupancy) {
        occupancy.ComputeJunctionOccupancy(_occupant);
        if (JunctionCount == 0) {
            return;
        }

        // Counting pass over candidate requests.
        Array.Clear(_requestCount, 0, JunctionCount);
        int total = 0;
        for (int slot = 0; slot < store.Count; slot++) {
            int junction = store.CandidateJunction[slot];
            if (junction < 0 || junction >= JunctionCount) {
                continue;
            }
            if (store.State[slot] != TrafficEntityState.Active || store.JunctionHeld[slot] >= 0) {
                continue;
            }
            if (_signalStop[junction]) {
                continue;
            }
            _requestCount[junction]++;
            total++;
        }
        if (total > _requestSlots.Length) {
            Array.Resize(ref _requestSlots, Math.Max(total, _requestSlots.Length * 2));
        }
        int cursor = 0;
        for (int j = 0; j < JunctionCount; j++) {
            _requestStart[j] = cursor;
            cursor += _requestCount[j];
        }
        _requestStart[JunctionCount] = cursor;
        Array.Clear(_requestCount, 0, JunctionCount);
        for (int slot = 0; slot < store.Count; slot++) {
            int junction = store.CandidateJunction[slot];
            if (junction < 0 || junction >= JunctionCount) {
                continue;
            }
            if (store.State[slot] != TrafficEntityState.Active || store.JunctionHeld[slot] >= 0) {
                continue;
            }
            if (_signalStop[junction]) {
                continue;
            }
            _requestSlots[_requestStart[junction] + _requestCount[junction]] = slot;
            _requestCount[junction]++;
        }

        for (int j = 0; j < JunctionCount; j++) {
            int start = _requestStart[j];
            int count = _requestCount[j];
            if (count == 0) {
                continue;
            }
            if (_holder[j].IsValid || _occupant[j] > 0) {
                // Requests for a busy junction are real denials; counting them keeps the
                // starvation/deadlock diagnostics meaningful while the junction is occupied.
                DenialCount += count;
                continue;
            }
            int best = -1;
            for (int k = 0; k < count; k++) {
                int slot = _requestSlots[start + k];
                if (!HasExitRoom(store, occupancy, slot)) {
                    continue;
                }
                if (best < 0 || Precedes(store, slot, best)) {
                    best = slot;
                }
            }
            if (best < 0) {
                DenialCount += count;
                continue;
            }
            TrafficId id = store.GetId(best);
            _holder[j] = id;
            store.JunctionHeld[best] = j;
            store.JunctionRequestTick[best] = -1;
            GrantCount++;
            DenialCount += count - 1;
        }
        HeldCount = 0;
        for (int j = 0; j < JunctionCount; j++) {
            if (_holder[j].IsValid) {
                HeldCount++;
            }
        }
    }

    /// <summary>Deterministic ordering: earlier request tick first, then lower (older) vehicle id.</summary>
    private static bool Precedes(VehicleStore store, int a, int b) {
        int tickA = store.JunctionRequestTick[a];
        int tickB = store.JunctionRequestTick[b];
        if (tickA < 0) {
            tickA = int.MaxValue;
        }
        if (tickB < 0) {
            tickB = int.MaxValue;
        }
        if (tickA != tickB) {
            return tickA < tickB;
        }
        return store.Id[a] < store.Id[b];
    }

    /// <summary>Full-vehicle + margin room on the exit lane after the junction connector.</summary>
    private bool HasExitRoom(VehicleStore store, LaneOccupancy occupancy, int slot) {
        int connector = store.IntentSuccessor[slot];
        if (connector < 0) {
            return false;
        }
        int exit = _lanes.ChooseSuccessor(connector, -1);
        float required = store.Length[slot] + Math.Max(0f, _settings.JunctionExitMargin);
        if (exit < 0) {
            return _lanes.IsSink(connector);
        }
        float free = occupancy.FreeDistanceAhead(
            exit,
            0f,
            _lanes.ChooseSuccessor(exit, -1),
            Math.Max(1, _settings.MaxSuccessorDepth),
            required);
        return free >= required - 1e-3f;
    }
}
