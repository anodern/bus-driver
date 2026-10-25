using System;

namespace BusDriver.Core.traffic.simulation;

/// <summary>
/// Per-junction arbiter. By default it grants several <b>conflict-free</b> movements at the same time
/// (up to <see cref="TrafficSimSettings.JunctionMaxHolders"/>) and only serialises movements whose paths
/// physically cross or merge — see <see cref="JunctionConflicts"/> for the conflict table.
///
/// <para><b>Why not a whole-junction mutex</b>: the first milestone used one holder per junction. The
/// baked map carries no signal-phase data (<c>lightTime</c> semantics were never established, so
/// <see cref="TrafficTickInput.Signals"/> is empty), which made every junction behave like an all-way
/// stop: traffic queued and stopped even when paths never crossed. When a signal <i>is</i> supplied
/// (<see cref="JunctionSignalState.Stop"/>) the junction is still fully red for that tick.</para>
///
/// <para><b>Determinism</b>: requests are ordered by request tick then vehicle id; grants walk that order
/// and test against the holders already in the junction (including grants made earlier in the same tick).
/// The sequential and the parallel executor therefore produce the same permit order.</para>
///
/// <para><b>Deadlock guard</b>: a grant still requires the exit lane to offer room for the whole vehicle
/// plus <see cref="TrafficSimSettings.JunctionExitMargin"/>. A junction whose lanes hold a vehicle that
/// is not an arbiter holder (e.g. one committed by a spawn inside the junction) is treated as blocked for
/// the tick, which keeps the safety argument simple.</para>
///
/// <para><b>A/B switch</b>: <see cref="TrafficSimSettings.WholeJunctionMutex"/> = <c>true</c> restores the
/// old single-holder behaviour for regression comparisons.</para>
/// </summary>
public sealed class JunctionArbiter {
    private readonly LaneTable _lanes;
    private readonly TrafficSimSettings _settings;
    private readonly JunctionConflicts _conflicts;
    private readonly int _maxHolders;

    // Per junction holder slots: holder ids + the local movement (junction lane index) they entered by.
    private readonly int[] _holderCount;
    private readonly TrafficId[] _holderIds;
    private readonly int[] _holderMovements;
    private readonly bool[] _unknownOccupant;
    private readonly bool[] _signalStop;
    /// <summary>Junctions that received a signal entry this tick (i.e. are signalised).</summary>
    private readonly bool[] _signalKnown;
    private readonly int[] _requestCount;
    private readonly int[] _requestStart;
    private int[] _requestSlots;

    public int JunctionCount => _lanes.JunctionCount;

    /// <summary>Conflict table used for the multi-holder grants (read-only diagnostics use).</summary>
    public JunctionConflicts Conflicts => _conflicts;

    public int GrantCount { get; private set; }

    public int DenialCount { get; private set; }

    /// <summary>Junctions that currently hold at least one vehicle.</summary>
    public int HeldCount { get; private set; }

    /// <summary>Total holders across all junctions (>= <see cref="HeldCount"/>).</summary>
    public int HolderTotal { get; private set; }

    /// <summary>Largest number of concurrent holders observed in a single junction during the last tick.</summary>
    public int MaxConcurrentHolders { get; private set; }

    /// <summary>Grants that joined a junction already holding another vehicle in the same tick.</summary>
    public int ConcurrentGrants { get; private set; }

    /// <summary>Denials caused by a movement conflict with an existing holder or a same-tick grant.</summary>
    public int ConflictDenials { get; private set; }

    /// <summary>Denials because the junction already had the maximum number of holders.</summary>
    public int BusyDenials { get; private set; }

    /// <summary>Denials because the exit lane did not offer room for the whole vehicle + margin.</summary>
    public int ExitDenials { get; private set; }

    /// <summary>Denials because a junction lane held a body that is not an arbiter holder (conservative).</summary>
    public int UnknownOccupantDenials { get; private set; }

    /// <summary>Denials of requests whose junction is signalised and currently GREEN (allow).</summary>
    public int GreenConflictDenials { get; private set; }
    /// <summary>Green-junction denials because the junction already had the maximum holders.</summary>
    public int GreenBusyDenials { get; private set; }
    /// <summary>Green-junction denials because the exit lane lacked room.</summary>
    public int GreenExitDenials { get; private set; }
    /// <summary>Green-junction denials because a non-holder body occupied the junction.</summary>
    public int GreenUnknownOccupantDenials { get; private set; }
    /// <summary>Conflict denials where every conflicting holder used the same movement (pure following).</summary>
    public int SameMovementConflictDenials { get; private set; }
    /// <summary>Conflict denials caused by at least one holder with a different (crossing/merging) movement.</summary>
    public int CrossMovementConflictDenials { get; private set; }

    public int MaxHoldersPerJunction => _maxHolders;

    public JunctionArbiter(LaneTable lanes, TrafficSimSettings settings) {
        _lanes = lanes;
        _settings = settings;
        int count = Math.Max(1, lanes.JunctionCount);
        _maxHolders = settings.WholeJunctionMutex
            ? 1
            : Math.Max(1, Math.Min(conflictHolderCap, settings.JunctionMaxHolders));
        _conflicts = JunctionConflicts.Build(lanes, settings.JunctionConflictClearance,
            settings.JunctionConflictUsesLaneWidths);
        _holderCount = new int[count];
        _holderIds = new TrafficId[count * _maxHolders];
        _holderMovements = new int[count * _maxHolders];
        _unknownOccupant = new bool[count];
        _signalStop = new bool[count];
        _signalKnown = new bool[count];
        _requestCount = new int[count];
        _requestStart = new int[count + 1];
        _requestSlots = new int[Math.Max(256, Math.Min(lanes.LaneCount, 4096))];
        for (int i = 0; i < _holderIds.Length; i++) {
            _holderIds[i] = TrafficId.None;
        }
    }

    private const int conflictHolderCap = 32;

    public void Reset() {
        Array.Fill(_holderIds, TrafficId.None);
        Array.Clear(_holderMovements);
        Array.Clear(_holderCount);
        Array.Clear(_signalStop);
        Array.Clear(_signalKnown);
        Array.Clear(_unknownOccupant);
        GrantCount = 0;
        DenialCount = 0;
        HeldCount = 0;
        HolderTotal = 0;
        MaxConcurrentHolders = 0;
        ConcurrentGrants = 0;
        ConflictDenials = 0;
        BusyDenials = 0;
        ExitDenials = 0;
        UnknownOccupantDenials = 0;
        GreenConflictDenials = 0;
        GreenBusyDenials = 0;
        GreenExitDenials = 0;
        GreenUnknownOccupantDenials = 0;
        SameMovementConflictDenials = 0;
        CrossMovementConflictDenials = 0;
    }

    public bool IsOccupied(int junction) =>
        junction >= 0 && junction < JunctionCount && _holderCount[junction] > 0;

    /// <summary>First holder of the junction (backwards-compatible accessor).</summary>
    public TrafficId Holder(int junction) {
        if (junction < 0 || junction >= JunctionCount || _holderCount[junction] == 0) {
            return TrafficId.None;
        }
        return _holderIds[junction * _maxHolders];
    }

    public int HolderCount(int junction) =>
        junction >= 0 && junction < JunctionCount ? _holderCount[junction] : 0;

    public TrafficId HolderAt(int junction, int index) {
        if (junction < 0 || junction >= JunctionCount || index < 0 || index >= _holderCount[junction]) {
            return TrafficId.None;
        }
        return _holderIds[junction * _maxHolders + index];
    }

    public bool IsHolder(int junction, in TrafficId id) {
        if (junction < 0 || junction >= JunctionCount) {
            return false;
        }
        int baseIndex = junction * _maxHolders;
        int count = _holderCount[junction];
        for (int i = 0; i < count; i++) {
            if (_holderIds[baseIndex + i].Equals(id)) {
                return true;
            }
        }
        return false;
    }

    /// <summary>Reads the red/green state for every junction touched by <paramref name="input"/>.</summary>
    public void BeginTick(in TrafficTickInput input) {
        Array.Clear(_signalStop);
        Array.Clear(_signalKnown);
        GrantCount = 0;
        DenialCount = 0;
        MaxConcurrentHolders = 0;
        ConcurrentGrants = 0;
        ConflictDenials = 0;
        BusyDenials = 0;
        ExitDenials = 0;
        UnknownOccupantDenials = 0;
        GreenConflictDenials = 0;
        GreenBusyDenials = 0;
        GreenExitDenials = 0;
        GreenUnknownOccupantDenials = 0;
        SameMovementConflictDenials = 0;
        CrossMovementConflictDenials = 0;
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
            _signalKnown[index] = true;
        }
    }

    private int FindJunction(int sourceJunctionId) {
        if (_lanes.JunctionCount == 0) {
            return -1;
        }
        int index = Array.BinarySearch(_lanes.JunctionSourceId, 0, _lanes.JunctionCount, sourceJunctionId);
        return index >= 0 ? index : -1;
    }

    /// <summary>True when the junction is signalised (the tick input carried an entry for it).</summary>
    public bool HasSignal(int junction) =>
        junction >= 0 && junction < JunctionCount && _signalKnown[junction];

    public bool IsStoppedBySignal(int junction) =>
        junction >= 0 && junction < JunctionCount && _signalStop[junction];

    /// <summary>
    /// Drops permits whose holder has been removed, latched as an incident, or cleared the junction.
    /// Each holder is released independently, so one movement leaving never releases another.
    /// Must run before <see cref="Arbitrate"/> so vacated capacity can be granted in the same tick.
    /// </summary>
    public void ReleaseCleared(VehicleStore store, LaneOccupancy occupancy) {
        _ = occupancy;
        for (int j = 0; j < JunctionCount; j++) {
            int baseIndex = j * _maxHolders;
            int count = _holderCount[j];
            int write = 0;
            for (int i = 0; i < count; i++) {
                TrafficId id = _holderIds[baseIndex + i];
                if (!id.IsValid) {
                    continue;
                }
                bool keep = store.TryFind(id, out int slot)
                            && store.State[slot] == TrafficEntityState.Active
                            && TouchesJunction(store, slot, j);
                if (keep) {
                    _holderIds[baseIndex + write] = id;
                    _holderMovements[baseIndex + write] = _holderMovements[baseIndex + i];
                    write++;
                } else {
                    if (store.TryFind(id, out int freed) && store.JunctionHeld[freed] == j) {
                        store.JunctionHeld[freed] = -1;
                        store.JunctionRequestTick[freed] = -1;
                    }
                }
            }
            for (int i = write; i < count; i++) {
                _holderIds[baseIndex + i] = TrafficId.None;
            }
            _holderCount[j] = write;
        }
        RecountHolders();
    }

    private int[] _occupancyScratch = Array.Empty<int>();

    private int[] _occupantScratch() {
        if (_occupancyScratch.Length != Math.Max(1, _lanes.JunctionCount)) {
            _occupancyScratch = new int[Math.Max(1, _lanes.JunctionCount)];
        }
        return _occupancyScratch;
    }

    private void RecountHolders() {
        int total = 0;
        int held = 0;
        for (int j = 0; j < JunctionCount; j++) {
            int count = _holderCount[j];
            total += count;
            if (count > 0) {
                held++;
            }
        }
        HolderTotal = total;
        HeldCount = held;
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
    /// Registers entry requests for this tick and grants every request that does not conflict with the
    /// junction's existing holders (deterministic order). The world must have filled
    /// <see cref="VehicleStore.CandidateJunction"/> and <see cref="VehicleStore.JunctionRequestTick"/>
    /// before calling.
    /// </summary>
    public void Arbitrate(VehicleStore store, LaneOccupancy occupancy) {
        if (JunctionCount == 0) {
            return;
        }
        occupancy.ComputeJunctionOccupancy(_occupantScratch());

        // Occupants that are not arbiter holders (e.g. a body committed by a spawn inside the junction)
        // cannot be reasoned about with the movement table, so the junction is blocked for this tick.
        Array.Clear(_unknownOccupant);
        for (int slot = 0; slot < store.Count; slot++) {
            if (store.State[slot] != TrafficEntityState.Active || store.JunctionHeld[slot] >= 0) {
                continue;
            }
            int lane = store.FrontLane[slot];
            if (lane < 0 || lane >= _lanes.LaneCount) {
                continue;
            }
            int junction = _lanes.LaneJunction[lane];
            if (junction >= 0 && junction < JunctionCount) {
                _unknownOccupant[junction] = true;
            }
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
            int holders = _holderCount[j];
            int baseIndex = j * _maxHolders;
            bool green = _signalKnown[j] && !_signalStop[j];
            if (holders >= _maxHolders) {
                DenialCount += count;
                BusyDenials += count;
                if (green) {
                    GreenBusyDenials += count;
                }
                continue;
            }
            if (_unknownOccupant[j]) {
                DenialCount += count;
                UnknownOccupantDenials += count;
                if (green) {
                    GreenUnknownOccupantDenials += count;
                }
                continue;
            }
            SortRequests(store, start, count);
            for (int k = 0; k < count; k++) {
                if (holders >= _maxHolders) {
                    int remaining = count - k;
                    DenialCount += remaining;
                    BusyDenials += remaining;
                    if (green) {
                        GreenBusyDenials += remaining;
                    }
                    break;
                }
                int slot = _requestSlots[start + k];
                if (!HasExitRoom(store, occupancy, slot)) {
                    DenialCount++;
                    ExitDenials++;
                    if (green) {
                        GreenExitDenials++;
                    }
                    continue;
                }
                int movement = -1;
                if (!_settings.WholeJunctionMutex) {
                    int intent = store.IntentSuccessor[slot];
                    if ((uint)intent < (uint)_lanes.LaneCount && _lanes.LaneJunction[intent] == j) {
                        movement = _conflicts.LaneLocal[intent];
                    }
                    if (movement < 0) {
                        // No movement table entry: conservatively treat the request as conflicting with
                        // everything (the junction is serialised for this request).
                        ConflictDenials++;
                        DenialCount++;
                        if (green) {
                            GreenConflictDenials++;
                        }
                        continue;
                    }
                    if (ConflictsWithHolders(baseIndex, holders, movement, out bool crossMovement)) {
                        ConflictDenials++;
                        DenialCount++;
                        if (green) {
                            GreenConflictDenials++;
                        }
                        if (crossMovement) {
                            CrossMovementConflictDenials++;
                        } else {
                            SameMovementConflictDenials++;
                        }
                        continue;
                    }
                }
                TrafficId id = store.GetId(slot);
                _holderIds[baseIndex + holders] = id;
                _holderMovements[baseIndex + holders] = movement;
                holders++;
                store.JunctionHeld[slot] = j;
                store.JunctionRequestTick[slot] = -1;
                GrantCount++;
                if (holders > 1) {
                    ConcurrentGrants++;
                }
            }
            _holderCount[j] = holders;
            if (holders > MaxConcurrentHolders) {
                MaxConcurrentHolders = holders;
            }
        }
        RecountHolders();
    }

    private bool ConflictsWithHolders(int baseIndex, int holders, int movement, out bool crossMovement) {
        int junction = baseIndex / _maxHolders;
        crossMovement = false;
        bool conflict = false;
        for (int i = 0; i < holders; i++) {
            int holderMovement = _holderMovements[baseIndex + i];
            // Same entry movement = the holder is the vehicle directly ahead on this path. Following is
            // governed by the leader/occupancy constraint (and the exit-room check), not by the crossing
            // conflict table: the table marks every movement as conflicting with itself, so treating it as
            // a conflict made each car wait for the car ahead to clear the whole junction - the "AI stops
            // at a green light" bug (measured: 42 925 / 42 925 conflict denials were same-movement).
            if (holderMovement == movement) {
                continue;
            }

            if (_conflicts.Conflicts(junction, movement, holderMovement)) {
                conflict = true;
                crossMovement = true;
            }
        }
        return conflict;
    }

    /// <summary>Deterministic ordering: earlier request tick first, then lower vehicle id (insertion sort).</summary>
    private void SortRequests(VehicleStore store, int start, int count) {
        for (int i = start + 1; i < start + count; i++) {
            int slot = _requestSlots[i];
            int j = i - 1;
            while (j >= start && Precedes(store, slot, _requestSlots[j])) {
                _requestSlots[j + 1] = _requestSlots[j];
                j--;
            }
            _requestSlots[j + 1] = slot;
        }
    }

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
