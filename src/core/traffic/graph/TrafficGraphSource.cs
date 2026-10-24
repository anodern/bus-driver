using System;
using BusDriver.Core.traffic.simulation;

namespace BusDriver.Core.traffic.graph;

/// <summary>
/// Read-only adapter that exposes a baked <see cref="TrafficLaneGraph"/> through the P2
/// <see cref="ITrafficGraphSource"/> input contract (impl-plan §2.1/§2.2). The simulation builds its
/// flat lane columns from this once at load time; the tick hot path never touches it.
///
/// <para>The graph stores samples as an array-of-structs, while the interface wants parallel columns,
/// so the constructor materialises three flat arrays (positions / forwards / s). That is ~9 MB for the
/// current map (317 k samples) and is allocated exactly once during load — accepted and documented in
/// <c>docs/ai-traffic-p1-graph.md</c>.</para>
/// </summary>
public sealed class TrafficGraphSource : ITrafficGraphSource {
    readonly TrafficLaneGraph _graph;
    readonly Vec3[] _positions;
    readonly Vec3[] _forwards;
    readonly float[] _sValues;

    public TrafficGraphSource(TrafficLaneGraph graph) {
        ArgumentNullException.ThrowIfNull(graph);
        _graph = graph;
        int count = graph.Samples.Length;
        _positions = new Vec3[count];
        _forwards = new Vec3[count];
        _sValues = new float[count];
        ReadOnlySpan<LaneSample> samples = graph.Samples;
        for (int i = 0; i < count; i++) {
            _positions[i] = samples[i].Position;
            _forwards[i] = samples[i].Forward;
            _sValues[i] = samples[i].S;
        }
    }

    public int Version => _graph.Version;

    public int LaneCount => _graph.LaneCount;

    public void GetLane(int lane, out SourceLane info) {
        if (!_graph.TryGetLane(lane, out Lane baked)) {
            throw new ArgumentOutOfRangeException(nameof(lane), lane, "unknown lane id");
        }

        info = new SourceLane {
            Id = baked.Id,
            Kind = (TrafficLaneKind)baked.Kind,
            Length = baked.Length,
            Width = baked.Width,
            SpeedLimit = baked.SpeedLimit,
            LeftLane = baked.LeftLane,
            RightLane = baked.RightLane,
            StopLineS = baked.StopLineS,
            MaxAbsCurvature = baked.MaxAbsCurvature,
            AiForbidden = baked.AiForbidden,
            SourceOrigin = baked.SourceOrigin,
            SourcePddNode = baked.SourcePddNode,
            JunctionId = baked.JunctionId,
        };
    }

    public void GetSamples(
        int lane,
        out ReadOnlySpan<Vec3> positions,
        out ReadOnlySpan<Vec3> forwards,
        out ReadOnlySpan<float> sValues) {
        if (!_graph.TryGetLane(lane, out Lane baked)) {
            throw new ArgumentOutOfRangeException(nameof(lane), lane, "unknown lane id");
        }

        positions = _positions.AsSpan(baked.FirstSample, baked.SampleCount);
        forwards = _forwards.AsSpan(baked.FirstSample, baked.SampleCount);
        sValues = _sValues.AsSpan(baked.FirstSample, baked.SampleCount);
    }

    public void GetSuccessors(int lane, out ReadOnlySpan<int> successors) {
        if (!_graph.TryGetSuccessors(lane, out successors)) {
            throw new ArgumentOutOfRangeException(nameof(lane), lane, "unknown lane id");
        }
    }
}
