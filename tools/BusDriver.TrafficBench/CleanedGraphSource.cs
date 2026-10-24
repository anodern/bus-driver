using BusDriver.Core;
using BusDriver.Core.traffic.graph;
using BusDriver.Core.traffic.simulation;

namespace BusDriver.TrafficBench;

/// <summary>
/// Bench-only filtered view of a baked lane graph. It exists to separate "graph data defect" from
/// "simulation defect" in the real-map gate. Earlier bakes of <c>/map/bus1.mbd</c> contained
/// <list type="bullet">
///   <item>lanes whose sample <c>Forward</c> opposed their own position progression (947 of 4037 enabled
///   lanes, mostly reverse/left-side lanes), and</item>
///   <item>lane→successor links whose successor start was far from the predecessor end (1166 of 4085 links,
///   worst ~593 m), which the simulation cannot map a body span across.</item>
/// </list>
/// Both were graph-side defects (lane-graph task-11) and are fixed in the current bake; this adapter is kept
/// so the benchmark can reproduce the "as-if clean" A/B baseline on demand. Neither defect is legal input for
/// <see cref="TrafficWorld"/> (the tick code assumes contiguous chains and forwards matching travel
/// direction), so this adapter drops the offending lanes (marked AI-forbidden) and prunes every link that
/// leaves a kept lane or is not geometrically contiguous. The adapter is never used outside the benchmark and
/// never modifies the graph itself.
/// </summary>
internal sealed class CleanedGraphSource : ITrafficGraphSource {
    /// <summary>End-of-predecessor → start-of-successor distance allowed for a kept link (metres).</summary>
    public const float MaxLinkGap = 1.0f;

    /// <summary>Minimum |dot| below which a sample forward is considered misaligned (unit vectors).</summary>
    private const float ForwardAlignmentEpsilon = 1e-3f;

    private readonly TrafficLaneGraphSource _inner;
    private readonly bool[] _keep;
    private readonly int[] _succStart;
    private readonly int[] _succData;

    public CleanedGraphSource(TrafficLaneGraph graph) {
        ArgumentNullException.ThrowIfNull(graph);
        _inner = new TrafficLaneGraphSource(graph);
        ReadOnlySpan<Lane> lanes = graph.Lanes;
        int laneCount = lanes.Length;
        _keep = new bool[laneCount];
        for (int i = 0; i < laneCount; i++) {
            bool keep = !lanes[i].AiForbidden && !IsReversedForward(graph, i);
            _keep[i] = keep;
            if (!keep) {
                DroppedLanes++;
            }
        }

        _succStart = new int[laneCount + 1];
        var data = new List<int>(graph.Successors.Length);
        var prunedSamples = new List<(int From, int To, float Gap, char Reason)>(RunPrunedSampleLimit);
        for (int i = 0; i < laneCount; i++) {
            _succStart[i] = data.Count;
            if (!_keep[i]) {
                continue;
            }
            if (!graph.TryGetFrame(i, MathF.Max(0f, lanes[i].Length - 0.01f), out LaneFrame endFrame)) {
                _inner.GetSuccessors(i, out ReadOnlySpan<int> noFrameSuccessors);
                PrunedLinks += noFrameSuccessors.Length;
                for (int k = 0; k < noFrameSuccessors.Length && prunedSamples.Count < RunPrunedSampleLimit; k++) {
                    prunedSamples.Add((i, noFrameSuccessors[k], float.NaN, 'E'));
                }
                continue;
            }
            _inner.GetSuccessors(i, out ReadOnlySpan<int> successors);
            for (int k = 0; k < successors.Length; k++) {
                int next = successors[k];
                if ((uint)next >= (uint)laneCount || !_keep[next]) {
                    PrunedLinks++;
                    if (prunedSamples.Count < RunPrunedSampleLimit) {
                        prunedSamples.Add((i, next, float.NaN, 'K'));
                    }
                    continue;
                }
                if (!graph.TryGetFrame(next, 0.01f, out LaneFrame startFrame)) {
                    PrunedLinks++;
                    if (prunedSamples.Count < RunPrunedSampleLimit) {
                        prunedSamples.Add((i, next, float.NaN, 'S'));
                    }
                    continue;
                }
                float gap = TrafficVec.Length(TrafficVec.Sub(startFrame.Position, endFrame.Position));
                if (gap > MaxLinkGap) {
                    PrunedLinks++;
                    if (prunedSamples.Count < RunPrunedSampleLimit) {
                        prunedSamples.Add((i, next, gap, 'G'));
                    }
                    continue;
                }
                data.Add(next);
            }
        }
        _succStart[laneCount] = data.Count;
        _succData = data.ToArray();
        PrunedSamples = prunedSamples.ToArray();
        KeptLanes = 0;
        for (int i = 0; i < laneCount; i++) {
            if (_keep[i]) {
                KeptLanes++;
            }
        }
    }

    public int Version => _inner.Version;

    public int LaneCount => _inner.LaneCount;

    /// <summary>Lanes kept after filtering (contiguous, forward-aligned geometry only).</summary>
    public int KeptLanes { get; }

    /// <summary>Lanes dropped because their sample forward opposes the position progression.</summary>
    public int DroppedLanes { get; }

    /// <summary>Links pruned because they leave a dropped lane or are not geometrically contiguous.</summary>
    public int PrunedLinks { get; }

    private const int RunPrunedSampleLimit = 8;

    /// <summary>First few pruned links (from, to, end-to-start gap, reason K/S/E/G) for the report.</summary>
    public (int From, int To, float Gap, char Reason)[] PrunedSamples { get; } = [];

    /// <summary>Lane keep mask; <c>false</c> entries are AI-forbidden in this view.</summary>
    public bool[] Keep => _keep;

    public void GetLane(int lane, out SourceLane info) {
        _inner.GetLane(lane, out info);
        if (!_keep[lane]) {
            info.AiForbidden = true;
        }
    }

    public void GetSamples(int lane, out ReadOnlySpan<Vec3> positions, out ReadOnlySpan<Vec3> forwards, out ReadOnlySpan<float> sValues) {
        _inner.GetSamples(lane, out positions, out forwards, out sValues);
    }

    public void GetSuccessors(int lane, out ReadOnlySpan<int> successors) {
        successors = _succData.AsSpan(_succStart[lane], _succStart[lane + 1] - _succStart[lane]);
    }

    /// <summary>
    /// True when a lane's stored sample forward disagrees with the direction its samples progress along
    /// (dot(step, forward) &lt; 0). Such a lane drives the simulation backwards if used as-is.
    /// </summary>
    public static bool IsReversedForward(TrafficLaneGraph graph, int lane) {
        if (!graph.TryGetLane(lane, out Lane info) || info.SampleCount < 2) {
            return false;
        }
        ReadOnlySpan<LaneSample> samples = graph.Samples;
        int first = info.FirstSample;
        int second = first + 1;
        if ((uint)first >= (uint)samples.Length || (uint)second >= (uint)samples.Length) {
            return false;
        }
        Vec3 step = TrafficVec.Sub(samples[second].Position, samples[first].Position);
        float dot = TrafficVec.Dot(step, samples[first].Forward);
        return dot < -ForwardAlignmentEpsilon;
    }

    /// <summary>
    /// Fills a keep mask for the whole graph (surfaces the same policy used by the adapter, so the spawn plan
    /// and the simulation see the same lanes).
    /// </summary>
    public static bool[] BuildKeepMask(TrafficLaneGraph graph) {
        int laneCount = graph.LaneCount;
        var keep = new bool[laneCount];
        ReadOnlySpan<Lane> lanes = graph.Lanes;
        for (int i = 0; i < laneCount; i++) {
            keep[i] = !lanes[i].AiForbidden && !IsReversedForward(graph, i);
        }
        return keep;
    }
}
