using BusDriver.Core;
using BusDriver.Core.traffic.graph;
using BusDriver.Core.traffic.simulation;

namespace BusDriver.TrafficBench;

/// <summary>
/// Read-only static analysis of a baked real-map lane graph for the P4 real-map benchmark:
/// spawnable lanes (same rule as <see cref="TrafficGraphAudit"/>), enabled connected components,
/// and deterministic spawn batches spread over the largest component.
/// </summary>
internal sealed class RealMapPlan {
    /// <summary>Benchmark vehicle length (matches <see cref="TrafficSimSettings.DefaultLength"/>).</summary>
    public const float VehicleLength = 4.5f;

    /// <summary>Bumper-to-bumper target used by the planner when it places a packed lane (m).</summary>
    public const float MinGap = 2.0f;

    /// <summary>Centre-to-centre distance between two planned vehicles (4.5 m body + 3.5 m gap).</summary>
    public const float SlotSpacing = 8.0f;

    public int LaneCount;
    public int EnabledLanes;
    public int SpawnableLanes;
    public int ComponentCount;
    public int LargestComponentEnabledLanes;
    public int LargestComponentSpawnableLanes;

    /// <summary>
    /// Enabled connector lanes that carry a junction id (P1: connector JunctionId = PDD node id).
    /// Note the口径: this counts enabled lanes only; <see cref="ConnectorLanes"/> counts all of them, so
    /// <c>ConnectorLanes - ConnectorWithJunctionId</c> also includes AI-forbidden connectors.
    /// </summary>
    public int ConnectorWithJunctionId;

    /// <summary>Distinct junction ids on connector lanes.</summary>
    public int DistinctJunctions;

    /// <summary>Enabled lanes that have at least one connector successor.</summary>
    public int LanesWithConnectorSuccessor;

    /// <summary>Enabled lanes whose lowest-id (default <c>ChooseSuccessor</c>) successor is a connector.</summary>
    public int LanesWhoseDefaultSuccessorIsConnector;

    /// <summary>Connector lanes total (enabled or not).</summary>
    public int ConnectorLanes;

    /// <summary>
    /// Connector lanes that carry no junction id although they sit inside a junction area, i.e. they are
    /// reachable from a junction-id-carrying connector through connector→connector links. The simulation only
    /// treats lanes with a junction id as junction occupancy, so these bypass the whole-junction mutex.
    /// </summary>
    public int JunctionInteriorConnectorsWithoutId;

    /// <summary>Distinct junction ids that have at least one connector segment missing its junction id.</summary>
    public int JunctionsWithUnmarkedInteriorSegments;

    /// <summary>Spawnable lanes inside the largest enabled component, ascending id.</summary>
    public int[] SpawnLanes = [];

    /// <summary>Planned vehicle slots per entry of <see cref="SpawnLanes"/>.</summary>
    public int[] LaneSlots = [];

    public int TotalSlots;

    /// <summary>Spawnable lanes over the whole graph (all components).</summary>
    public int SpawnableLanesAllComponents;

    /// <summary>Components that contain at least one spawnable lane.</summary>
    public int ComponentsWithSpawnableLanes;

    /// <summary>Spawnable lanes outside the largest component (benchmark does not use these).</summary>
    public int SpawnableLanesOutsideLargest;

    /// <summary>Distinct 200 m XZ grid cells covered by the chosen spawn lanes.</summary>
    public int SpawnSpatialCells;

    /// <summary>Highest number of chosen spawn lanes that share one 200 m XZ grid cell.</summary>
    public int SpawnLanesPerCellMax;

    /// <summary>Spawn-lane centroid extent in X/Z (metres), for the distribution report.</summary>
    public float SpawnExtentX;
    public float SpawnExtentZ;

    /// <summary>Enabled lanes whose start/end frames coincide with a lower-id lane (baked duplicate geometry).</summary>
    public int DuplicateGeometryLanes;

    /// <summary>Distinct coincident-geometry groups (each keeps its lowest lane id spawnable).</summary>
    public int DuplicateGeometryGroups;

    /// <summary>Spawnable lanes dropped because another lane traces the same start/end.</summary>
    public int SpawnLanesSkippedDuplicate;

    /// <summary>Spawnable lanes dropped because they sit inside a junction (option: avoid junction spawns).</summary>
    public int SpawnLanesSkippedJunction;

    /// <summary>Enabled lane → successor links audited for geometric contiguity.</summary>
    public int ChainLinks;

    /// <summary>Links whose successor start is more than 1 m away from the predecessor end (bake overlap/gap).</summary>
    public int ChainLinkMismatches;

    /// <summary>Largest observed predecessor-end → successor-start distance over all audited links.</summary>
    public float ChainLinkMaxGap;

    /// <summary>Worst non-contiguous links (gap, predecessor lane, successor lane, predecessor length, successor kind).</summary>
    public (float Gap, int From, int To, int FromLen, int ToKind)[] WorstChainLinks = [];

    /// <summary>Enabled lanes whose sample forward vector opposes their position progression.</summary>
    public int ReversedForwardLanes;

    /// <summary>Subset of <see cref="ReversedForwardLanes"/> that also satisfy the spawn rule.</summary>
    public int ReversedForwardSpawnable;

    /// <summary>
    /// Builds the spawn plan. <paramref name="view"/> optionally replaces the raw graph's successor lists and
    /// AI-forbidden flags (the benchmark passes a <see cref="CleanedGraphSource"/> to plan on well-formed
    /// geometry); the lane ids and geometry always come from <paramref name="graph"/>.
    /// </summary>
    public static RealMapPlan Build(TrafficLaneGraph graph, ITrafficGraphSource? view = null,
        bool excludeJunctionLanes = false) {
        ArgumentNullException.ThrowIfNull(graph);
        ITrafficGraphSource source = view ?? new TrafficLaneGraphSource(graph);
        ReadOnlySpan<Lane> lanes = graph.Lanes;
        int laneCount = lanes.Length;

        var parent = new int[laneCount];
        for (int i = 0; i < laneCount; i++) {
            parent[i] = i;
        }

        // Union enabled lanes across their enabled successor edges (undirected for component purposes).
        for (int i = 0; i < laneCount; i++) {
            if (!IsEnabled(source, i)) {
                continue;
            }
            source.GetSuccessors(i, out ReadOnlySpan<int> succ);
            for (int k = 0; k < succ.Length; k++) {
                int next = succ[k];
                if ((uint)next >= (uint)laneCount || !IsEnabled(source, next)) {
                    continue;
                }
                Union(parent, i, next);
            }
        }

        var enabledPerRoot = new int[laneCount];
        for (int i = 0; i < laneCount; i++) {
            if (IsEnabled(source, i)) {
                enabledPerRoot[Find(parent, i)]++;
            }
        }

        int largestRoot = -1;
        int largestEnabled = 0;
        int componentCount = 0;
        for (int i = 0; i < laneCount; i++) {
            if (parent[i] != i || enabledPerRoot[i] == 0) {
                continue;
            }
            componentCount++;
            if (enabledPerRoot[i] > largestEnabled) {
                largestEnabled = enabledPerRoot[i];
                largestRoot = i;
            }
        }

        // Junction / routing diagnostics: how the default lowest-id successor policy sees connectors.
        var junctionIds = new HashSet<int>();
        int connectorWithJunction = 0;
        for (int i = 0; i < laneCount; i++) {
            ref readonly Lane lane = ref lanes[i];
            if (lane.Kind == LaneKind.Connector && lane.JunctionId >= 0 && IsEnabled(source, i)) {
                connectorWithJunction++;
                junctionIds.Add(lane.JunctionId);
            }
        }

        int lanesWithConnectorSuccessor = 0;
        int lanesWhoseDefaultSuccessorIsConnector = 0;

        // Duplicate-geometry lanes: two enabled lanes whose start/end frames coincide (baked twice, e.g.
        // overlapping prefab placements or a duplicated PDD curve) cannot both host a vehicle without an
        // immediate body overlap. Keep the lowest lane id of each coincident group as the spawnable keeper.
        const float DuplicateQuantum = 0.25f;
        var duplicateKeepers = new Dictionary<(long, long, long, long), int>();
        var duplicateOf = new int[laneCount];
        Array.Fill(duplicateOf, -1);
        int duplicateLanes = 0;
        for (int i = 0; i < laneCount; i++) {
            if (!IsEnabled(source, i) || lanes[i].Length <= 0f) {
                continue;
            }
            if (!graph.TryGetFrame(i, 0f, out LaneFrame startFrame)
                || !graph.TryGetFrame(i, MathF.Max(0f, lanes[i].Length - 0.01f), out LaneFrame endFrame)) {
                continue;
            }
            var key = (
                (long)MathF.Round(startFrame.Position.x / DuplicateQuantum),
                (long)MathF.Round(startFrame.Position.z / DuplicateQuantum),
                (long)MathF.Round(endFrame.Position.x / DuplicateQuantum),
                (long)MathF.Round(endFrame.Position.z / DuplicateQuantum));
            if (duplicateKeepers.TryGetValue(key, out int keeper)) {
                duplicateOf[i] = keeper;
                duplicateLanes++;
            } else {
                duplicateKeepers[key] = i;
            }
        }

        // Junction-interior audit: the simulation treats a lane as "inside a junction" only when LaneJunction
        // >= 0 (derived from Lane.JunctionId), and the whole-junction mutex keys off that. Connector segments
        // downstream of an id-carrying connector that themselves carry no id are still physically inside the
        // junction, so vehicles on them are invisible to the mutex and can collide with another approach.
        int connectorLanes = 0;
        int junctionInteriorWithoutId = 0;
        var junctionInteriorRoots = new HashSet<int>();
        for (int i = 0; i < laneCount; i++) {
            ref readonly Lane lane = ref lanes[i];
            if (lane.Kind != LaneKind.Connector) {
                continue;
            }
            connectorLanes++;
            if (lane.JunctionId >= 0) {
                continue;
            }
            // Walk connector→connector successors from a marked connector to see whether this segment is
            // inside that junction's footprint (bounded depth so a bad chain cannot loop forever).
            bool interior = false;
            var frontier = new Queue<(int Lane, int Depth)>();
            frontier.Enqueue((i, 0));
            var seen = new HashSet<int>();
            while (frontier.Count > 0 && !interior) {
                (int current, int depth) = frontier.Dequeue();
                if (!graph.TryGetPredecessors(current, out ReadOnlySpan<int> predecessors) || predecessors.Length == 0) {
                    continue;
                }
                for (int p = 0; p < predecessors.Length; p++) {
                    int pred = predecessors[p];
                    if (pred == i || (uint)pred >= (uint)laneCount || !seen.Add(pred)) {
                        continue;
                    }
                    if (lanes[pred].Kind != LaneKind.Connector) {
                        continue;
                    }
                    if (lanes[pred].JunctionId >= 0) {
                        interior = true;
                        junctionInteriorRoots.Add(lanes[pred].JunctionId);
                        break;
                    }
                    if (depth < 8) {
                        frontier.Enqueue((pred, depth + 1));
                    }
                }
            }
            if (interior) {
                junctionInteriorWithoutId++;
            }
        }

        var spawnLanes = new List<int>();
        var laneSlots = new List<int>();
        var perRootSpawnable = new int[laneCount];
        int totalSlots = 0;
        int enabled = 0;
        int spawnableAll = 0;
        int skippedDuplicates = 0;
        int skippedJunctionLanes = 0;

        // Chain-contiguity audit: the simulation maps a body's along-lane span from one lane into the next,
        // which assumes laneLink end == next lane start. Baked overlapping chain geometry breaks that mapping
        // (a vehicle's tail lands at the wrong s in the predecessor), so it is measured and reported.
        int chainLinks = 0;
        int chainLinkMismatches = 0;
        float chainLinkMaxGap = 0f;
        var worstLinks = new List<(float Gap, int From, int To, int FromLen, int ToKind)>(8);

        // Sample-orientation audit: a lane whose forward vector disagrees with its own position progression
        // (dot(sample[1].pos - sample[0].pos, sample[0].forward) < 0) drives the simulation the wrong way;
        // bodies then overlap because their occupancy is projected along a reversed axis.
        int reversedForwardLanes = 0;
        int reversedForwardSpawnable = 0;
        ReadOnlySpan<LaneSample> samples = graph.Samples;
        for (int i = 0; i < laneCount; i++) {
            if (!IsEnabled(source, i) || lanes[i].SampleCount < 2) {
                continue;
            }
            int first = lanes[i].FirstSample;
            int second = first + 1;
            if ((uint)second >= (uint)samples.Length) {
                continue;
            }
            Vec3 delta = TrafficVec.Sub(samples[second].Position, samples[first].Position);
            if (TrafficVec.Dot(delta, samples[first].Forward) < 0f) {
                reversedForwardLanes++;
                if (IsSpawnable(source, i)) {
                    reversedForwardSpawnable++;
                }
            }
        }
        for (int i = 0; i < laneCount; i++) {
            if (!IsEnabled(source, i) || lanes[i].Length <= 0f) {
                continue;
            }
            if (!graph.TryGetFrame(i, MathF.Max(0f, lanes[i].Length - 0.01f), out LaneFrame endFrame)) {
                continue;
            }
            source.GetSuccessors(i, out ReadOnlySpan<int> succ);
            for (int k = 0; k < succ.Length; k++) {
                int next = succ[k];
                if ((uint)next >= (uint)laneCount || !IsEnabled(source, next)) {
                    continue;
                }
                if (!graph.TryGetFrame(next, 0.01f, out LaneFrame startFrame)) {
                    continue;
                }
                chainLinks++;
                float linkGap = TrafficVec.Length(TrafficVec.Sub(startFrame.Position, endFrame.Position));
                if (linkGap > chainLinkMaxGap) {
                    chainLinkMaxGap = linkGap;
                }
                if (linkGap > 1.0f) {
                    chainLinkMismatches++;
                    worstLinks.Add((linkGap, i, next, (int)lanes[i].Length, (int)lanes[next].Kind));
                    worstLinks.Sort((a, b) => b.Gap.CompareTo(a.Gap));
                    if (worstLinks.Count > 8) {
                        worstLinks.RemoveAt(worstLinks.Count - 1);
                    }
                }
            }
        }
        for (int i = 0; i < laneCount; i++) {
            if (!IsEnabled(source, i)) {
                continue;
            }
            enabled++;

            int lowestEnabledSuccessor = -1;
            bool hasConnectorSuccessor = false;
            source.GetSuccessors(i, out ReadOnlySpan<int> succ);
            for (int k = 0; k < succ.Length; k++) {
                int next = succ[k];
                if ((uint)next >= (uint)laneCount || !IsEnabled(source, next)) {
                    continue;
                }
                if (lowestEnabledSuccessor < 0 || next < lowestEnabledSuccessor) {
                    lowestEnabledSuccessor = next;
                }
                if (lanes[next].Kind == LaneKind.Connector) {
                    hasConnectorSuccessor = true;
                }
            }
            if (hasConnectorSuccessor) {
                lanesWithConnectorSuccessor++;
            }
            if (lowestEnabledSuccessor >= 0 && lanes[lowestEnabledSuccessor].Kind == LaneKind.Connector) {
                lanesWhoseDefaultSuccessorIsConnector++;
            }
            if (!IsSpawnable(source, i)) {
                continue;
            }
            spawnableAll++;
            perRootSpawnable[Find(parent, i)]++;
            if (largestRoot >= 0 && Find(parent, i) != largestRoot) {
                continue;
            }
            if (duplicateOf[i] >= 0) {
                skippedDuplicates++;
                continue;
            }
            if (excludeJunctionLanes && lanes[i].JunctionId >= 0) {
                skippedJunctionLanes++;
                continue;
            }
            int slots = SlotCount(lanes[i].Length);
            if (slots <= 0) {
                continue;
            }
            spawnLanes.Add(i);
            laneSlots.Add(slots);
            totalSlots += slots;
        }

        int componentsWithSpawnable = 0;
        for (int i = 0; i < laneCount; i++) {
            if (parent[i] == i && perRootSpawnable[i] > 0) {
                componentsWithSpawnable++;
            }
        }

        // Spatial spread of the chosen spawn lanes: 200 m XZ grid over lane centroids.
        const float CellSize = 200f;
        var cells = new Dictionary<long, int>();
        float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
        int cellMax = 0;
        for (int i = 0; i < spawnLanes.Count; i++) {
            int lane = spawnLanes[i];
            if (!graph.TryGetFrame(lane, lanes[lane].Length * 0.5f, out LaneFrame frame)) {
                continue;
            }
            float x = frame.Position.x;
            float z = frame.Position.z;
            if (x < minX) { minX = x; }
            if (x > maxX) { maxX = x; }
            if (z < minZ) { minZ = z; }
            if (z > maxZ) { maxZ = z; }
            long cellX = (long)MathF.Floor(x / CellSize);
            long cellZ = (long)MathF.Floor(z / CellSize);
            long key = (cellX << 32) ^ (uint)cellZ;
            int count = cells.TryGetValue(key, out int existing) ? existing + 1 : 1;
            cells[key] = count;
            if (count > cellMax) {
                cellMax = count;
            }
        }

        var duplicateGroupSet = new HashSet<int>();
        for (int i = 0; i < laneCount; i++) {
            if (duplicateOf[i] >= 0) {
                duplicateGroupSet.Add(duplicateOf[i]);
            }
        }
        int duplicateGroups = duplicateGroupSet.Count;

        return new RealMapPlan {
            LaneCount = laneCount,
            EnabledLanes = enabled,
            SpawnableLanes = spawnLanes.Count,
            ComponentCount = componentCount,
            LargestComponentEnabledLanes = largestEnabled,
            LargestComponentSpawnableLanes = spawnLanes.Count,
            SpawnLanes = spawnLanes.ToArray(),
            LaneSlots = laneSlots.ToArray(),
            TotalSlots = totalSlots,
            ConnectorWithJunctionId = connectorWithJunction,
            DistinctJunctions = junctionIds.Count,
            LanesWithConnectorSuccessor = lanesWithConnectorSuccessor,
            LanesWhoseDefaultSuccessorIsConnector = lanesWhoseDefaultSuccessorIsConnector,
            ConnectorLanes = connectorLanes,
            JunctionInteriorConnectorsWithoutId = junctionInteriorWithoutId,
            JunctionsWithUnmarkedInteriorSegments = junctionInteriorRoots.Count,
            SpawnableLanesAllComponents = spawnableAll,
            ComponentsWithSpawnableLanes = componentsWithSpawnable,
            SpawnableLanesOutsideLargest = spawnableAll - spawnLanes.Count,
            SpawnSpatialCells = cells.Count,
            SpawnLanesPerCellMax = cellMax,
            SpawnExtentX = maxX >= minX ? maxX - minX : 0f,
            SpawnExtentZ = maxZ >= minZ ? maxZ - minZ : 0f,
            DuplicateGeometryLanes = duplicateLanes,
            DuplicateGeometryGroups = duplicateGroups,
            SpawnLanesSkippedDuplicate = skippedDuplicates,
            SpawnLanesSkippedJunction = skippedJunctionLanes,
            ChainLinks = chainLinks,
            ChainLinkMismatches = chainLinkMismatches,
            ChainLinkMaxGap = chainLinkMaxGap,
            WorstChainLinks = worstLinks.ToArray(),
            ReversedForwardLanes = reversedForwardLanes,
            ReversedForwardSpawnable = reversedForwardSpawnable,
        };
    }

    /// <summary>Number of planned vehicles that fit on a lane of <paramref name="length"/> metres.</summary>
    public static int SlotCount(float length) {
        float usable = length - VehicleLength;
        if (!(usable >= 0f)) {
            return 0;
        }
        return (int)MathF.Floor(usable / SlotSpacing) + 1;
    }

    /// <summary>Lane is enabled in the current view (raw graph or cleaned subgraph).</summary>
    private static bool IsEnabled(ITrafficGraphSource source, int lane) {
        source.GetLane(lane, out SourceLane info);
        return !info.AiForbidden;
    }

    /// <summary>P1 spawn rule: enabled, &gt;= 30 m, and at least one enabled successor (in the current view).</summary>
    private static bool IsSpawnable(ITrafficGraphSource source, int laneIndex) {
        source.GetLane(laneIndex, out SourceLane lane);
        if (lane.AiForbidden || lane.Length < TrafficGraphAudit.SpawnMinLength) {
            return false;
        }
        source.GetSuccessors(laneIndex, out ReadOnlySpan<int> successors);
        for (int k = 0; k < successors.Length; k++) {
            int next = successors[k];
            if ((uint)next == (uint)laneIndex) {
                continue;
            }
            source.GetLane(next, out SourceLane nextLane);
            if (!nextLane.AiForbidden) {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Deterministic, roughly uniform initial population: lanes of the largest component are shuffled
    /// with a seeded SplitMix64 stream, then vehicles are handed out round-robin (one per lane per pass)
    /// so N vehicles spread over min(N, lane count) distinct lanes instead of clumping.
    /// </summary>
    public static RealMapBatch CreateBatch(RealMapPlan plan, TrafficLaneGraph graph, int vehicles, int seed) {
        ReadOnlySpan<Lane> lanes = graph.Lanes;
        int laneCount = plan.SpawnLanes.Length;
        if (laneCount == 0 || vehicles <= 0) {
            return new RealMapBatch { Requests = [] };
        }

        var order = new int[laneCount];
        Array.Copy(plan.SpawnLanes, order, laneCount);
        ulong state = TrafficRng.Seed(seed, 0x2EA1, 0);
        for (int i = laneCount - 1; i > 0; i--) {
            int j = TrafficRng.RangeInt(ref state, 0, i + 1);
            (order[i], order[j]) = (order[j], order[i]);
        }

        var used = new int[laneCount];
        var requests = new List<SpawnRequest>(vehicles);
        var lanesUsed = new HashSet<int>();
        // The baked graph contains overlapping lane geometry (a lane starting inside another lane's span, e.g.
        // near prefab seams). Lane-topology gap checks cannot see those pairs, so the initial layout is also
        // filtered in world space (longitudinal gap or lateral clearance must be satisfied).
        var spacing = new Dictionary<(int, int), List<SeedPlacement>>();
        int skippedSpacing = 0;
        while (requests.Count < vehicles) {
            bool placedAny = false;
            for (int k = 0; k < laneCount && requests.Count < vehicles; k++) {
                if (used[k] >= plan.LaneSlots[k]) {
                    continue;
                }
                int laneId = order[k];
                float length = lanes[laneId].Length;
                float half = VehicleLength * 0.5f;
                float centre = half + used[k] * SlotSpacing;
                if (centre > length - half) {
                    used[k] = plan.LaneSlots[k];
                    continue;
                }
                if (!graph.TryGetFrame(laneId, centre, out LaneFrame frame)
                    || !IsSpaced(spacing, frame.Position, frame.Forward)) {
                    skippedSpacing++;
                    used[k]++;
                    continue;
                }
                requests.Add(CreateRequest(laneId, centre, InitialSpeed(lanes[laneId].SpeedLimit)));
                AddSpaced(spacing, frame.Position, frame.Forward);
                lanesUsed.Add(laneId);
                used[k]++;
                placedAny = true;
            }
            if (!placedAny) {
                break;
            }
        }

        return new RealMapBatch {
            Requests = requests.ToArray(),
            LaneCount = lanesUsed.Count,
            SkippedBySpacing = skippedSpacing,
        };
    }

    /// <summary>Longitudinal separation required between any two seed vehicles (length + min gap).</summary>
    public const float MinLongitudinalSeparation = VehicleLength + MinGap;

    /// <summary>Lateral clearance required between two vehicles in adjacent lanes (width + margin).</summary>
    public const float MinLateralSeparation = 1.9f + 0.5f;

    /// <summary>A seed placement kept in the world-space spacing grid.</summary>
    public readonly struct SeedPlacement {
        public readonly Vec3 Position;
        public readonly Vec3 Forward;
        public SeedPlacement(Vec3 position, Vec3 forward) {
            Position = position;
            Forward = forward;
        }
    }

    /// <summary>
    /// World-space spacing test against already accepted seed positions (16 m hash cells). Two vehicles
    /// conflict only when both the longitudinal gap and the lateral clearance are below the limits, so
    /// parallel lanes next to each other stay legal.
    /// </summary>
    public static bool IsSpaced(Dictionary<(int, int), List<SeedPlacement>> grid, Vec3 position, Vec3 forward) {
        Vec3 fwd = TrafficVec.Normalize(forward);
        Vec3 right = TrafficVec.RightFromForward(fwd, TrafficVec.WorldUp);
        int cx = (int)MathF.Floor(position.x / 16f);
        int cz = (int)MathF.Floor(position.z / 16f);
        for (int dx = -1; dx <= 1; dx++) {
            for (int dz = -1; dz <= 1; dz++) {
                if (!grid.TryGetValue((cx + dx, cz + dz), out List<SeedPlacement>? cell)) {
                    continue;
                }
                for (int i = 0; i < cell.Count; i++) {
                    SeedPlacement other = cell[i];
                    Vec3 delta = TrafficVec.Sub(other.Position, position);
                    float longitudinal = MathF.Abs(TrafficVec.Dot(delta, fwd));
                    float lateral = MathF.Abs(TrafficVec.Dot(delta, right));
                    if (longitudinal < MinLongitudinalSeparation && lateral < MinLateralSeparation) {
                        return false;
                    }
                }
            }
        }
        return true;
    }

    /// <summary>Records an accepted seed placement in the spacing grid.</summary>
    public static void AddSpaced(Dictionary<(int, int), List<SeedPlacement>> grid, Vec3 position, Vec3 forward) {
        var key = ((int)MathF.Floor(position.x / 16f), (int)MathF.Floor(position.z / 16f));
        if (!grid.TryGetValue(key, out List<SeedPlacement>? cell)) {
            cell = [];
            grid[key] = cell;
        }
        cell.Add(new SeedPlacement(position, forward));
    }

    /// <summary>
    /// One replacement spawn request for population maintenance: a deterministic random spawnable lane
    /// from the largest component with a random legal centre position.
    /// </summary>
    public static SpawnRequest CreateRespawn(RealMapPlan plan, TrafficLaneGraph graph, ref ulong state, bool allowVisible) {
        ReadOnlySpan<Lane> lanes = graph.Lanes;
        int index = TrafficRng.RangeInt(ref state, 0, plan.SpawnLanes.Length);
        int laneId = plan.SpawnLanes[index];
        float length = lanes[laneId].Length;
        float half = VehicleLength * 0.5f;
        float centre = TrafficRng.Range(ref state, half, MathF.Max(half, length - half));
        SpawnRequest request = CreateRequest(laneId, centre, TrafficRng.Range(ref state, 0f, InitialSpeed(lanes[laneId].SpeedLimit)));
        request.SkipGapCheck = false;
        request.AllowVisible = allowVisible;
        return request;
    }

    private static SpawnRequest CreateRequest(int laneId, float centre, float speed) {
        SpawnRequest request = SpawnRequest.Create(laneId, centre, speed);
        request.Length = VehicleLength;
        request.MinGap = MinGap;
        request.SkipGapCheck = true;
        request.AllowVisible = true;
        return request;
    }

    private static float InitialSpeed(float speedLimit) {
        float limit = float.IsFinite(speedLimit) && speedLimit > 0f ? speedLimit : 12f;
        return MathF.Min(limit, 12f) * 0.5f;
    }

    private static int Find(int[] parent, int x) {
        while (parent[x] != x) {
            parent[x] = parent[parent[x]];
            x = parent[x];
        }
        return x;
    }

    private static void Union(int[] parent, int a, int b) {
        int rootA = Find(parent, a);
        int rootB = Find(parent, b);
        if (rootA == rootB) {
            return;
        }
        if (rootA < rootB) {
            parent[rootB] = rootA;
        } else {
            parent[rootA] = rootB;
        }
    }
}

/// <summary>A deterministic initial spawn batch for one population size.</summary>
internal sealed class RealMapBatch {
    public required SpawnRequest[] Requests;
    public int LaneCount;

    /// <summary>Seed candidates dropped because the baked graph overlaps another lane's geometry there.</summary>
    public int SkippedBySpacing;
    public int Count => Requests.Length;
}
