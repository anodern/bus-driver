using System;
using System.Collections.Generic;
using System.Text;
using Godot;

namespace BusDriver.World;

/// <summary>
/// P4 chunk bridge for the AI traffic layer. Split out of <see cref="WorldChunkManager"/> so the
/// streaming core stays the single owner of load/unload timing; this partial only adds the three
/// things the traffic design (§8.1) needs and the manager did not have:
///
/// <list type="bullet">
/// <item><see cref="ChunkReady"/> / <see cref="ChunkBeforeUnload"/> notifications, so an AI traffic
/// manager can bind lanes/entities to a chunk when its collision is really there and detach before
/// the nodes are freed.</item>
/// <item><see cref="IsCollisionReady"/> — "is every existing chunk overlapping this AABB loaded" — the
/// readiness barrier a teleport (design §7.3) must wait for before restoring physics.</item>
/// <item><see cref="AcquirePhysicsRegion"/> — a ref-counted retention lease. Chunks held by a lease are
/// kept desired (so they load even when the camera is far away) and are not unloaded until the last
/// lease covering them is released. That is what stops a knocked-away AI car from falling through the
/// void when the camera drives on (design §8.1); releasing the lease restores the original
/// 512 m load / 768 m unload hysteresis exactly.</item>
/// </list>
///
/// <para>Retention is spatial (XZ 256 m grid) and reference-counted per chunk, so overlapping regions
/// share a chunk safely. Leases carry a generation number: <see cref="ResetTrafficStreaming"/> (used
/// after a teleport) drops all retention bookkeeping and makes older leases stale no-ops instead of
/// leaking counters.</para>
/// </summary>
public partial class WorldChunkManager {
    /// <summary>
    /// Fired after a chunk finished streaming in: every spawn of the chunk is complete, the collision
    /// nodes are in the tree and the chunk is marked loaded. Listeners may add traffic anchors here.
    /// </summary>
    public event Action<WorldChunk>? ChunkReady;

    /// <summary>
    /// Fired immediately before a chunk is unloaded, while its nodes and collision are still alive.
    /// Listeners must detach (or drop) anything they parented to the chunk and must not keep the node.
    /// </summary>
    public event Action<WorldChunk>? ChunkBeforeUnload;

    /// <summary>Largest number of 256 m chunks one physics region may retain (0.5 M m² guard).</summary>
    public const int MaxChunksPerPhysicsRegion = 256;

    /// <summary>Per-chunk retain count (how many live leases cover the chunk).</summary>
    readonly Dictionary<(int cx, int cz), int> _trafficRetained = new();

    /// <summary>Live leases, keyed by id, for owner diagnostics and leak detection.</summary>
    readonly Dictionary<long, PhysicsRegionLease> _trafficLeases = new();

    /// <summary>Scratch list for <see cref="AcquirePhysicsRegion"/> so acquiring does not allocate a list.</summary>
    readonly List<(int cx, int cz)> _trafficCoordScratch = new();

    long _trafficNextLeaseId;
    int _trafficStreamEpoch;

    /// <summary>Number of <see cref="ChunkReady"/> notifications sent (diagnostics / regression asserts).</summary>
    public int ChunkReadyCount { get; private set; }

    /// <summary>Number of <see cref="ChunkBeforeUnload"/> notifications sent.</summary>
    public int ChunkBeforeUnloadCount { get; private set; }

    /// <summary>Number of subscriber exceptions swallowed by the bridge (must stay 0 in a healthy run).</summary>
    public int ChunkBridgeErrorCount { get; private set; }

    /// <summary>Number of chunks currently held by at least one physics-region lease.</summary>
    public int RetainedChunkCount => _trafficRetained.Count;

    /// <summary>Number of live <see cref="AcquirePhysicsRegion"/> leases (owner handle leaks show up here).</summary>
    public int PhysicsRegionLeaseCount => _trafficLeases.Count;

    /// <summary>Retention generation; bumped by <see cref="ResetTrafficStreaming"/>.</summary>
    public int PhysicsStreamEpoch => _trafficStreamEpoch;

    /// <summary>
    /// True when every chunk of the map metadata that overlaps <paramref name="bounds"/> has finished
    /// loading (all 256 m chunks the AABB touches, including a chunk only touched by the max edge).
    /// <para>Returns false while the map metadata itself is not loaded (unknown ≠ ready). When the AABB
    /// lies entirely outside the map there is no chunk to wait for and this returns true; callers that
    /// need "there is ground here" must combine it with <see cref="IsPositionLoaded"/>.</para>
    /// </summary>
    public bool IsCollisionReady(Aabb bounds) {
        if (_mbd == null || _mapRoot == null) {
            return false;
        }

        GetChunkRange(bounds, out int minCx, out int minCz, out int maxCx, out int maxCz);
        for (int cz = minCz; cz <= maxCz; cz++) {
            for (int cx = minCx; cx <= maxCx; cx++) {
                if (!_chunks.TryGetValue((cx, cz), out var chunk)) {
                    continue;
                }

                if (!chunk.IsLoaded) {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Acquires a ref-counted physics-retention lease for every map chunk overlapping
    /// <paramref name="bounds"/>. Held chunks are treated as desired by <see cref="UpdateStreaming"/>
    /// (so they stream in even when far from the camera) and the unload path refuses to release them. Dispose the lease when the body/incident no longer needs that ground; the normal
    /// load/unload hysteresis is untouched and resumes on the next streaming pass.
    /// <para><paramref name="owner"/> is a diagnostic label ("traffic:incident-17", "bridge-test:far");
    /// it shows up in <see cref="DescribePhysicsRegions"/> so leaks identify their holder.</para>
    /// </summary>
    public PhysicsRegionLease AcquirePhysicsRegion(string owner, Aabb bounds) {
        if (string.IsNullOrWhiteSpace(owner)) {
            throw new ArgumentException("owner must be a non-empty diagnostic label", nameof(owner));
        }

        _trafficCoordScratch.Clear();
        GetChunkRange(bounds, out int minCx, out int minCz, out int maxCx, out int maxCz);
        for (int cz = minCz; cz <= maxCz; cz++) {
            for (int cx = minCx; cx <= maxCx; cx++) {
                _trafficCoordScratch.Add((cx, cz));
            }
        }

        if (_trafficCoordScratch.Count > MaxChunksPerPhysicsRegion) {
            throw new ArgumentException(
                $"{owner}: region {bounds} covers {_trafficCoordScratch.Count} chunks " +
                $"(limit {MaxChunksPerPhysicsRegion}); acquire a tighter AABB", nameof(bounds));
        }

        var coords = _trafficCoordScratch.ToArray();
        foreach (var coord in coords) {
            _trafficRetained[coord] = _trafficRetained.GetValueOrDefault(coord) + 1;
        }

        var lease = new PhysicsRegionLease(this, ++_trafficNextLeaseId, owner, bounds, coords, _trafficStreamEpoch);
        _trafficLeases[lease.Id] = lease;
        return lease;
    }

    /// <summary>Snapshot of live leases for leak diagnostics (owner, bounds, retained chunk count).</summary>
    public IReadOnlyList<(string Owner, Aabb Bounds, int Chunks)> GetPhysicsRegionLeases() {
        var result = new List<(string Owner, Aabb Bounds, int Chunks)>(_trafficLeases.Count);
        foreach (var lease in _trafficLeases.Values) {
            result.Add((lease.Owner, lease.Bounds, lease.ChunkCount));
        }
        return result;
    }

    /// <summary>One-line owner/refcount summary for logs; empty leases print <c>leases=0</c>.</summary>
    public string DescribePhysicsRegions() {
        var sb = new StringBuilder();
        sb.Append("leases=").Append(_trafficLeases.Count)
          .Append(" retainedChunks=").Append(_trafficRetained.Count)
          .Append(" epoch=").Append(_trafficStreamEpoch);
        if (_trafficLeases.Count == 0) {
            return sb.ToString();
        }

        sb.Append(" [");
        bool first = true;
        foreach (var lease in _trafficLeases.Values) {
            if (!first) {
                sb.Append(", ");
            }
            first = false;
            sb.Append(lease.Owner).Append(':').Append(lease.ChunkCount).Append("ch");
        }
        return sb.Append(']').ToString();
    }

    /// <summary>
    /// Drops all retention bookkeeping (teleport / map reload). Existing leases become stale: a later
    /// <see cref="PhysicsRegionLease.Dispose"/> is a no-op, and no chunk stays retained because of them.
    /// Streaming itself is not interrupted — in-flight loads finish and their <see cref="ChunkReady"/>
    /// still fires; the next <see cref="UpdateStreaming"/> uses the plain camera rules again.
    /// </summary>
    public void ResetTrafficStreaming() {
        _trafficStreamEpoch++;
        foreach (var lease in _trafficLeases.Values) {
            lease.MarkStale();
        }
        _trafficLeases.Clear();
        _trafficRetained.Clear();
    }

    /// <summary>True when the chunk under <paramref name="worldPosition"/> is held by any lease.</summary>
    public bool IsChunkRetainedAt(Vector3 worldPosition) {
        var coord = _index.WorldToChunk(worldPosition);
        return _trafficRetained.ContainsKey(coord);
    }

    // ---- hooks called from WorldChunkManager.cs (same partial class) ----

    /// <summary>Retained chunks join the desired set so they load and stay loaded away from the camera.</summary>
    private void AddRetainedChunksTo(HashSet<(int cx, int cz)> desired) {
        if (_trafficRetained.Count == 0) {
            return;
        }

        foreach (var coord in _trafficRetained.Keys) {
            if (_chunks.ContainsKey(coord)) {
                desired.Add(coord);
            }
        }
    }

    /// <summary>True when unloading this chunk must be skipped because a physics region still holds it.</summary>
    private bool IsChunkRetained((int cx, int cz) coord) => _trafficRetained.ContainsKey(coord);

    private void NotifyChunkReady(WorldChunk chunk) {
        ChunkReadyCount++;
        if (ChunkReady == null) {
            return;
        }

        foreach (Delegate handler in ChunkReady.GetInvocationList()) {
            try {
                ((Action<WorldChunk>)handler)(chunk);
            } catch (Exception e) {
                // A listener bug must never break streaming; count it so regressions are visible.
                ChunkBridgeErrorCount++;
                GD.PushError($"WorldChunkManager: ChunkReady handler failed for {chunk.Name}: {e.Message}");
            }
        }
    }

    private void NotifyChunkBeforeUnload(WorldChunk chunk) {
        ChunkBeforeUnloadCount++;
        if (ChunkBeforeUnload == null) {
            return;
        }

        foreach (Delegate handler in ChunkBeforeUnload.GetInvocationList()) {
            try {
                ((Action<WorldChunk>)handler)(chunk);
            } catch (Exception e) {
                ChunkBridgeErrorCount++;
                GD.PushError($"WorldChunkManager: ChunkBeforeUnload handler failed for {chunk.Name}: {e.Message}");
            }
        }
    }

    private void ReleasePhysicsRegion(PhysicsRegionLease lease) {
        if (lease.Epoch != _trafficStreamEpoch || !_trafficLeases.Remove(lease.Id)) {
            return; // stale after ResetTrafficStreaming, or already released
        }

        foreach (var coord in lease.Coords) {
            if (!_trafficRetained.TryGetValue(coord, out int refs)) {
                continue;
            }

            if (refs <= 1) {
                _trafficRetained.Remove(coord);
            } else {
                _trafficRetained[coord] = refs - 1;
            }
        }
    }

    /// <summary>
    /// Inclusive chunk range covered by <paramref name="bounds"/>; a box whose max edge lands exactly on
    /// a chunk boundary also covers the chunk on the far side (conservative for both readiness and
    /// retention: a body touching that corner may reach into it).
    /// </summary>
    void GetChunkRange(Aabb bounds, out int minCx, out int minCz, out int maxCx, out int maxCz) {
        Vector3 start = bounds.Position;
        Vector3 size = bounds.Size;
        float maxX = start.X + Mathf.Abs(size.X);
        float maxZ = start.Z + Mathf.Abs(size.Z);
        minCx = Mathf.FloorToInt(start.X / ChunkSize);
        minCz = Mathf.FloorToInt(start.Z / ChunkSize);
        maxCx = Mathf.FloorToInt(maxX / ChunkSize);
        maxCz = Mathf.FloorToInt(maxZ / ChunkSize);
    }

    /// <summary>
    /// Ref-counted retention handle. Disposing twice, or after <see cref="ResetTrafficStreaming"/>, is a
    /// safe no-op; the lease is deliberately not enumerable/collectable state — drop it to release.
    /// </summary>
    public sealed class PhysicsRegionLease : IDisposable {
        readonly WorldChunkManager _manager;

        internal PhysicsRegionLease(WorldChunkManager manager, long id, string owner, Aabb bounds,
            (int cx, int cz)[] coords, int epoch) {
            _manager = manager;
            Id = id;
            Owner = owner;
            Bounds = bounds;
            Coords = coords;
            Epoch = epoch;
            IsActive = true;
        }

        internal long Id { get; }
        internal (int cx, int cz)[] Coords { get; }
        internal int Epoch { get; }

        /// <summary>Diagnostic owner label supplied at acquisition.</summary>
        public string Owner { get; }

        /// <summary>Region bounds supplied at acquisition (map/world space, Y ignored for retention).</summary>
        public Aabb Bounds { get; }

        /// <summary>Number of 256 m chunks this lease holds.</summary>
        public int ChunkCount => Coords.Length;

        /// <summary>False once disposed or invalidated by <see cref="ResetTrafficStreaming"/>.</summary>
        public bool IsActive { get; private set; }

        internal void MarkStale() => IsActive = false;

        public void Dispose() {
            if (!IsActive) {
                return;
            }

            IsActive = false;
            _manager.ReleasePhysicsRegion(this);
        }
    }
}
