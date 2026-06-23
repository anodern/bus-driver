using System.Collections.Generic;
using Godot;

namespace BusDriver.World;

public partial class WorldChunk : Node3D {
    public (int cx, int cz) Coord { get; init; }
    public int OriginCount => _originIndices.Count;
    public bool IsLoaded { get; private set; }
    public bool IsLoading { get; private set; }

    readonly List<uint> _originIndices = [];
    readonly HashSet<uint> _spawned = [];

    public void SetOriginIndices(IEnumerable<uint> indices) {
        _originIndices.Clear();
        _originIndices.AddRange(indices);
    }

    public IReadOnlyList<uint> OriginIndices => _originIndices;

    public void MarkLoaded() {
        IsLoaded = true;
        IsLoading = false;
    }

    public void MarkLoading() => IsLoading = true;

    public void MarkUnloaded() {
        IsLoaded = false;
        IsLoading = false;
        _spawned.Clear();
    }

    public void TrackSpawned(uint originIndex) => _spawned.Add(originIndex);

    public bool HasSpawned(uint originIndex) => _spawned.Contains(originIndex);
}
