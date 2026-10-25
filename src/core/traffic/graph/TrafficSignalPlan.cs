using System;

namespace BusDriver.Core.traffic.graph;

/// <summary>One traffic-light head authored by a PDD prefab, in world space.</summary>
public struct TrafficSignalLight {
    /// <summary>Pole base position (world). The PDD stores it 0.2 m above the prefab origin plane.</summary>
    public Vec3 Position;
    /// <summary>
    /// Lamp facing direction (world, normalized): the lamp face looks this way. Derived from the PDD
    /// light record's yaw-only quaternion — <c>yaw = 2*atan2(record.dir.z, record.dir.x)</c>, then the
    /// model's -Z lamp face rotated by <c>yaw</c> and by the prefab placement. Do NOT use the raw PDD
    /// 3-float "direction" as a facing vector: its components are cos/sin of the half angle.
    /// </summary>
    public Vec3 Direction;
    /// <summary>Phase group index (0..<see cref="TrafficSignalPlan.GroupCount"/>-1).</summary>
    public int Group;
    /// <summary>Raw PDD <c>lightNum</c> (corner/style index, diagnostics only).</summary>
    public int StyleIndex;

    public override string ToString() =>
        $"pos=({Position.x:F1},{Position.y:F1},{Position.z:F1}) dir=({Direction.x:F2},{Direction.z:F2}) " +
        $"group={Group} style={StyleIndex}";
}

/// <summary>
/// Traffic-signal plan for one prefab placement (one physical intersection).
///
/// <para><b>Where the data comes from</b>: the prefab <c>.pdd</c> carries (a) per incoming lane curve a
/// <c>lightTime</c> value (0 / 2 / 4 — the phase group id of that approach) and (b) up to four
/// <c>light</c> records (position, facing direction, unused uData0, lightNum). This plan joins the two:
/// each port node of the prefab becomes one junction id (the sim's junction key), its approach group comes
/// from the <c>lightTime</c> of the curves in <c>node.inLane[3..]</c> (all lanes of one port share a group
/// on every shipped prefab), and each light head is assigned to the port whose approach it faces.
/// Group ids are normalised from the authored 0/2/4 to 0/1/2.</para>
///
/// <para>The timing itself is not authored data: the original <c>traffic_light_timer</c> class runs the
/// cycle (see <see cref="BusDriver.Core.traffic.simulation.TrafficSignalController"/> for the recovered
/// defaults and the recon notes in <c>docs/ai-traffic-p4-signals.md</c>).</para>
/// </summary>
public sealed class TrafficSignalPlan {
    /// <summary>MBD origin index of the prefab placement (stable per map).</summary>
    public int PlacementOrigin;
    /// <summary>Sim junction ids of the prefab's signalised ports (one per port with incoming lanes).</summary>
    public int[] JunctionIds = Array.Empty<int>();
    /// <summary>Normalised phase group of each entry in <see cref="JunctionIds"/>.</summary>
    public int[] JunctionGroups = Array.Empty<int>();
    /// <summary>Number of distinct phase groups (1..3).</summary>
    public int GroupCount;
    /// <summary>Light heads of this intersection, world space.</summary>
    public TrafficSignalLight[] Lights = Array.Empty<TrafficSignalLight>();

    /// <summary>Group of a junction id, or -1 when the junction does not belong to this plan.</summary>
    public int GroupOfJunction(int junctionId) {
        for (int i = 0; i < JunctionIds.Length; i++) {
            if (JunctionIds[i] == junctionId) {
                return JunctionGroups[i];
            }
        }

        return -1;
    }

    public override string ToString() =>
        $"placement={PlacementOrigin} junctions={JunctionIds.Length} groups={GroupCount} lights={Lights.Length}";
}
