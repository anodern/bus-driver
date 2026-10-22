using BusDriver.Core;

namespace BusDriver.Core.Game;

/// <summary>
/// One ordered stop of an assembled bus route. Every field is derived from the game data:
/// <see cref="StopId"/> is <c>bus_line_data.node_index</c> (which is a BusStop.stopID, not an MBD
/// node index), <see cref="MbdNodeIndex"/> is <c>BusStop.nodeIndex</c>, and the planned timetable
/// values follow <c>driving_times[i]</c> (leg i → i+1) and <c>bus_stop_times[i]</c> (dwell at stop i).
/// </summary>
public sealed class RouteStopDefinition {
    /// <summary>0-based position in <c>bus_line_data_table.data_table</c> order.</summary>
    public int Order;
    /// <summary>bus_line_data.node_index value, proven to be the BusStop.stopID.</summary>
    public uint StopId;
    /// <summary>BusStop.stopNum (index into bus_stop.def).</summary>
    public ushort StopNum;
    public uint MbdNodeIndex;
    public uint BusStopOriginIndex;
    /// <summary>bus_stop.def entry name for StopNum, if available (metadata only).</summary>
    public string BusStopDefName = "";

    public Vec3 Position;
    /// <summary>Raw MBD node direction (usually unit length; kept as authored).</summary>
    public Vec3 Direction;
    /// <summary>Normalised node direction.</summary>
    public Vec3 Forward;
    /// <summary>atan2(forward.x, forward.z) in degrees; 0° = +Z, 90° = +X.</summary>
    public float HeadingDegrees;

    /// <summary>
    /// Normalised leg direction the bus should face while stopped here: previous stop → this stop
    /// (first stop: first leg, i.e. stop 0 → stop 1). The MBD node direction points at the platform /
    /// roadside, so it must not be used as the docking heading.
    /// </summary>
    public Vec3 ApproachForward;
    /// <summary>atan2(approachForward.x, approachForward.z) in degrees; used by docking alignment.</summary>
    public float ApproachHeadingDegrees;

    /// <summary>driving_times[Order]: seconds needed to drive from this stop to the next one (last stop: 0 sentinel).</summary>
    public int PlannedDriveSeconds;
    /// <summary>bus_stop_times[Order]: dwell seconds at this stop.</summary>
    public int PlannedDwellSeconds;
    public int PlannedArrivalSeconds;
    public int PlannedDepartureSeconds;

    public int EnteringPassengers;
    public int MaxLeavingPassengers;
    /// <summary>passengers[Order] model path; empty when the data does not provide a per-stop entry.</summary>
    public string PassengerModelPath = "";

    /// <summary>bus_line_data unit name referenced from data_table[Order].</summary>
    public string TimetablePointer = "";
    public string CameraPlacementRaw = "";
    public SiiPlacement CameraPlacement;
    public bool HasCameraPlacement;
    /// <summary>Distance from the decoded stop camera to this stop's MBD node (metres).</summary>
    public float CameraDistanceToStop;
}
