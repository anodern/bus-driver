namespace BusDriver.Core.Game;

/// <summary>
/// One mission as discovered in the game's route directory. This is the lightweight catalog row
/// used by <c>--dump-missions</c>; the fully assembled route (stops/timetable/spawn) is
/// <see cref="RouteDefinition"/>.
/// </summary>
public sealed class MissionCatalogEntry {
    /// <summary>Short mission id derived from the mission unit name (mission.airport1 → airport1).</summary>
    public string MissionId = "";
    /// <summary>Full unit name as written in the SII (mission.airport1).</summary>
    public string UnitName = "";
    /// <summary>Game-relative route SII path (def/route/airport1.sii).</summary>
    public string RoutePath = "";
    public string ControllerType = "";
    public MissionControllerKind ControllerKind;
    public string MapName = "";
    public string MapPath = "";
    /// <summary>Whether <see cref="MapPath"/> exists in the VFS at catalog load time.</summary>
    public bool MapExists;
    public string VehicleUnitName = "";
    public string TimeTablePath = "";
    public int TimeLimit;
    public int BonusTimeLimit;
    public int Tier;
    public int Rank;
    public int OverlayOffsetX;
    public int OverlayOffsetY;
    public string BusNumber = "";
    public string ShortDesc = "";
    public string LongDesc = "";

    /// <summary>Mission-level icon slots (normally 4: min_05/w_clear/e_airport/t_lane).</summary>
    public string[] Icons = [];
    public bool HasIcons => Icons.Length > 0;
    /// <summary>
    /// The original route list page only lists routes that carry their icon set; a route without
    /// icons (shipped data: city3r) stays in the catalog but is omitted from the menu listing.
    /// </summary>
    public bool IsListedInRouteMenu => HasIcons;

    /// <summary>
    /// Both controllers have an assembly pipeline (S4): bus-lane routes were already supported, and the
    /// three shipped prison routes now assemble through <see cref="RouteAssembler"/> (their sparse
    /// per-stop boarding arrays are padded with 0). Unknown controller types stay unsupported.
    /// </summary>
    public bool IsSupported =>
        ControllerKind is MissionControllerKind.BusLane or MissionControllerKind.Prison;
}
