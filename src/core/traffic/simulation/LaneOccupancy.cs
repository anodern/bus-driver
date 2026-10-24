using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace BusDriver.Core.traffic.simulation;

public enum OccupancyKind : byte {
    Vehicle = 0,
    Obstacle = 1,
}

/// <summary>
/// Snapshot occupancy of every lane for one tick: one entry per (vehicle body, lane) intersection and
/// one per static obstacle interval. Entries are sorted by front distance within each lane, which is
/// what makes the leader query a binary search plus a short successor walk.
///
/// The commit stage deliberately uses this <em>pre-tick</em> snapshot: clamping a candidate front to
/// the old leader tail minus the minimum gap is conservative, because every accepted new front is
/// &gt;= the old front, hence every accepted leader tail is &gt;= its old tail.
/// </summary>
public sealed class LaneOccupancy {
    private readonly LaneTable _lanes;
    private readonly TrafficSimSettings _settings;

    public int EntryCount;

    private float[] _entryFront = Array.Empty<float>();
    private float[] _entryTail = Array.Empty<float>();
    private float[] _entrySpeed = Array.Empty<float>();
    private OccupancyKind[] _entryKind = Array.Empty<OccupancyKind>();
    private int[] _entryId = Array.Empty<int>();
    private int[] _entryLane = Array.Empty<int>();

    // CSR over lanes.
    private int[] _laneStart = Array.Empty<int>();
    private int[] _laneCount = Array.Empty<int>();
    private int[] _laneCursor = Array.Empty<int>();

    // Scratch for per-lane sorting.
    private int[] _sortKeys = Array.Empty<int>();
    private float[] _tmpFront = Array.Empty<float>();
    private float[] _tmpTail = Array.Empty<float>();
    private float[] _tmpSpeed = Array.Empty<float>();
    private OccupancyKind[] _tmpKind = Array.Empty<OccupancyKind>();
    private int[] _tmpId = Array.Empty<int>();



    public const int MaxSpanLanes = 4;
    private const float LeaderScanWindow = 40f;
    private const int LeaderScanMax = 16;
    private const int MaxSuccessorWalk = 16;

    public LaneOccupancy(LaneTable lanes, TrafficSimSettings settings) {
        _lanes = lanes;
        _settings = settings;

        _laneStart = new int[lanes.LaneCount + 1];
        _laneCount = new int[lanes.LaneCount];
        _laneCursor = new int[lanes.LaneCount];
        int capacity = Math.Max(64, settings.MaxVehicles * MaxSpanLanes + 1024);
        EnsureCapacity(capacity);
    }

    private void EnsureCapacity(int capacity) {
        if (_entryFront.Length >= capacity) {
            return;
        }
        int size = _entryFront.Length > 0 ? _entryFront.Length : 64;
        while (size < capacity) {
            size <<= 1;
        }
        Array.Resize(ref _entryFront, size);
        Array.Resize(ref _entryTail, size);
        Array.Resize(ref _entrySpeed, size);
        Array.Resize(ref _entryKind, size);
        Array.Resize(ref _entryId, size);
        Array.Resize(ref _entryLane, size);
        Array.Resize(ref _sortKeys, size);
        Array.Resize(ref _tmpFront, size);
        Array.Resize(ref _tmpTail, size);
        Array.Resize(ref _tmpSpeed, size);
        Array.Resize(ref _tmpKind, size);
        Array.Resize(ref _tmpId, size);
    }


    // ------------------------------------------------------------------ build

    public void BeginBuild() {
        EntryCount = 0;
        Array.Clear(_laneCount);
        Array.Clear(_laneStart);
        Array.Clear(_laneCursor);
    }

    /// <summary>Counts the per-lane entries a vehicle body spans, without storing them.</summary>
    public void CountVehicleSpan(int frontLane, float frontS, float length) {
        WalkVehicleSpan(frontLane, frontS, length, false, 0f, 0);
    }

    public void CountInterval(int lane, float front, float tail) {
        if (front <= tail) {
            return;
        }
        _laneCount[lane]++;
    }

    /// <summary>Second pass: converts the per-lane counts into CSR offsets. Call once after counting.</summary>
    public void AllocateLanes(int intervalCount) {
        int total = 0;
        for (int lane = 0; lane < _lanes.LaneCount; lane++) {
            _laneStart[lane] = total;
            total += _laneCount[lane];
            _laneCursor[lane] = _laneStart[lane];
        }
        _laneStart[_lanes.LaneCount] = total;
        EntryCount = total;
        EnsureCapacity(Math.Max(total, intervalCount + 64));
        Array.Clear(_laneCount);
    }

    public void EmitVehicleSpan(int frontLane, float frontS, float length, float speed, int id) {
        WalkVehicleSpan(frontLane, frontS, length, true, speed, id);
    }

    /// <summary>
    /// Shared backward walk over a vehicle body. Both the counting and emitting passes must visit the
    /// exact same lanes, otherwise the CSR cursors desynchronise; the predecessor hint chain is
    /// therefore identical in both modes.
    /// </summary>
    private void WalkVehicleSpan(int frontLane, float frontS, float length, bool emit, float speed, int id) {
        if (!(length > 0f)) {
            return;
        }
        float rem = length;
        int lane = frontLane;
        float curFront = frontS;
        int prevHint = -1;
        for (int depth = 0; depth < MaxSpanLanes; depth++) {
            float tail = curFront - rem;
            if (tail >= 0f) {
                if (emit) {
                    Emit(lane, curFront, tail, speed, OccupancyKind.Vehicle, id);
                } else {
                    _laneCount[lane]++;
                }
                return;
            }
            if (emit) {
                Emit(lane, curFront, 0f, speed, OccupancyKind.Vehicle, id);
            } else {
                _laneCount[lane]++;
            }
            rem = -tail;
            int prev = _lanes.ChoosePredecessor(lane, prevHint);
            if (prev < 0) {
                return;
            }
            prevHint = lane;
            lane = prev;
            curFront = _lanes.LaneLength[lane];
            if (curFront <= 0f) {
                return;
            }
        }
    }

    public void EmitInterval(int lane, float front, float tail, float speed, OccupancyKind kind, int id) {
        if (front <= tail) {
            return;
        }
        Emit(lane, front, tail, speed, kind, id);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Emit(int lane, float front, float tail, float speed, OccupancyKind kind, int id) {
        int pos = _laneCursor[lane]++;
        if (pos >= _entryFront.Length) {
            return;
        }
        _entryFront[pos] = front;
        _entryTail[pos] = tail;
        _entrySpeed[pos] = speed;
        _entryKind[pos] = kind;
        _entryId[pos] = id;
        _entryLane[pos] = lane;
    }

    /// <summary>Sorts each lane by front and recomputes the CSR counts.</summary>
    public void EndBuild() {
        for (int lane = 0; lane < _lanes.LaneCount; lane++) {
            int start = _laneStart[lane];
            int end = _laneStart[lane + 1];
            int count = end - start;
            _laneCount[lane] = count;
            if (count <= 1) {
                continue;
            }
            for (int i = 0; i < count; i++) {
                _sortKeys[start + i] = start + i;
            }
            TrafficSort.SortByFrontThenTailThenId(_sortKeys, start, count, _entryFront, _entryTail, _entryId);
            // Permute the slice in place through the preallocated scratch buffers.
            for (int i = 0; i < count; i++) {
                int src = _sortKeys[start + i];
                _tmpFront[i] = _entryFront[src];
                _tmpTail[i] = _entryTail[src];
                _tmpSpeed[i] = _entrySpeed[src];
                _tmpKind[i] = _entryKind[src];
                _tmpId[i] = _entryId[src];
            }
            for (int i = 0; i < count; i++) {
                int dst = start + i;
                _entryFront[dst] = _tmpFront[i];
                _entryTail[dst] = _tmpTail[i];
                _entrySpeed[dst] = _tmpSpeed[i];
                _entryKind[dst] = _tmpKind[i];
                _entryId[dst] = _tmpId[i];
            }
        }
    }

    // ------------------------------------------------------------------ queries

    public int LaneEntryCount(int lane) => _laneCount[lane];

    public float EntryFront(int lane, int index) => _entryFront[_laneStart[lane] + index];

    public float EntryTail(int lane, int index) => _entryTail[_laneStart[lane] + index];

    public float EntrySpeed(int lane, int index) => _entrySpeed[_laneStart[lane] + index];

    public OccupancyKind EntryKind(int lane, int index) => _entryKind[_laneStart[lane] + index];

    public int EntryId(int lane, int index) => _entryId[_laneStart[lane] + index];

    /// <summary>
    /// Nearest occupant ahead of the front bumper at (lane, s), walking successors (preferred first).
    /// <paramref name="leaderTailDistance"/> is the signed distance from the bumper to the leader tail
    /// (negative when the vehicle already overlaps it). Returns false when nothing blocks before
    /// <paramref name="maxDistance"/> or the chain ends at a sink.
    /// </summary>
    public bool FindLeader(
        int lane,
        float s,
        int preferred,
        int maxDepth,
        float maxDistance,
        out float leaderTailDistance,
        out float leaderSpeed,
        out OccupancyKind leaderKind,
        out bool overlapping) {
        leaderTailDistance = float.PositiveInfinity;
        leaderSpeed = 0f;
        leaderKind = OccupancyKind.Vehicle;
        overlapping = false;
        float baseDist = 0f;
        int cur = lane;
        float curS = s;
        int choice = preferred;
        int depthLimit = maxDepth > 0 ? maxDepth : MaxSuccessorWalk;
        for (int depth = 0; depth < depthLimit; depth++) {
            int start = _laneStart[cur];
            int count = _laneCount[cur];
            if (count > 0) {
                int lo = start;
                int hi = start + count;
                while (lo < hi) {
                    int mid = (lo + hi) >> 1;
                    if (_entryFront[mid] <= curS) {
                        lo = mid + 1;
                    } else {
                        hi = mid;
                    }
                }
                float bestTail = float.PositiveInfinity;
                float bestSpeed = 0f;
                OccupancyKind bestKind = OccupancyKind.Vehicle;
                int scanned = 0;
                int limit = start + count;
                for (int k = lo; k < limit && scanned < LeaderScanMax; k++, scanned++) {
                    if (_entryFront[k] > curS + LeaderScanWindow) {
                        break;
                    }
                    if (_entryTail[k] < bestTail) {
                        bestTail = _entryTail[k];
                        bestSpeed = _entrySpeed[k];
                        bestKind = _entryKind[k];
                    }
                }
                if (!float.IsPositiveInfinity(bestTail)) {
                    leaderTailDistance = baseDist + (bestTail - curS);
                    leaderSpeed = bestSpeed;
                    leaderKind = bestKind;
                    overlapping = leaderTailDistance <= 0f;
                    return true;
                }
            }
            baseDist += _lanes.LaneLength[cur] - curS;
            if (baseDist >= maxDistance) {
                return false;
            }
            int next = _lanes.ChooseSuccessor(cur, choice);
            if (next < 0) {
                return false;
            }
            cur = next;
            curS = 0f;
            choice = -1;
        }
        return false;
    }

    /// <summary>
    /// Distance from the front bumper to the nearest occupant tail along the path, capped at
    /// <paramref name="maxDistance"/>. A sink with no occupant returns <paramref name="maxDistance"/>.
    /// </summary>
    public float FreeDistanceAhead(int lane, float s, int preferred, int maxDepth, float maxDistance) {
        if (FindLeader(lane, s, preferred, maxDepth, maxDistance, out float dist, out _, out _, out _)) {
            return dist < 0f ? 0f : dist;
        }
        return maxDistance;
    }

    /// <summary>True when any occupant interval touches [tail, front] expanded by <paramref name="padding"/>.</summary>
    public bool SpanBlocked(int lane, float tail, float front, float padding) {
        int start = _laneStart[lane];
        int count = _laneCount[lane];
        if (count == 0) {
            return false;
        }
        int lo = start;
        int hi = start + count;
        float probe = tail - padding;
        while (lo < hi) {
            int mid = (lo + hi) >> 1;
            if (_entryFront[mid] < probe) {
                lo = mid + 1;
            } else {
                hi = mid;
            }
        }
        for (int k = lo; k < start + count; k++) {
            if (_entryFront[k] > front + padding) {
                break;
            }
            if (_entryTail[k] < front + padding && _entryFront[k] > probe) {
                return true;
            }
        }
        return false;
    }

    /// <summary>Gap from <paramref name="tailS"/> back to the nearest occupant front (inf = none).</summary>
    public float FollowerGap(int lane, float tailS) {
        int start = _laneStart[lane];
        int count = _laneCount[lane];
        if (count == 0) {
            return float.PositiveInfinity;
        }
        int lo = start;
        int hi = start + count;
        while (lo < hi) {
            int mid = (lo + hi) >> 1;
            if (_entryFront[mid] <= tailS) {
                lo = mid + 1;
            } else {
                hi = mid;
            }
        }
        float bestFront = float.NegativeInfinity;
        int scanned = 0;
        for (int k = lo - 1; k >= start && scanned < LeaderScanMax; k--, scanned++) {
            if (_entryFront[k] < tailS - LeaderScanWindow) {
                break;
            }
            if (_entryFront[k] < tailS && _entryFront[k] > bestFront) {
                bestFront = _entryFront[k];
            }
        }
        return float.IsNegativeInfinity(bestFront) ? float.PositiveInfinity : tailS - bestFront;
    }

    /// <summary>Per-junction occupancy counts (vehicles + obstacles). <paramref name="counts"/> is zeroed here.</summary>
    public void ComputeJunctionOccupancy(int[] counts) {
        Array.Clear(counts, 0, _lanes.JunctionCount);
        if (_lanes.JunctionCount == 0) {
            return;
        }
        for (int i = 0; i < EntryCount; i++) {
            int lane = _entryLane[i];
            int j = _lanes.LaneJunction[lane];
            if (j >= 0) {
                counts[j]++;
            }
        }
    }

    public void Clear() {
        EntryCount = 0;
        Array.Clear(_laneCount);
        Array.Clear(_laneStart);
        Array.Clear(_laneCursor);
    }
}
