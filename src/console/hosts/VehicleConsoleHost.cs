using System.Collections.Generic;
using BusDriver.Vehicle;

namespace BusDriver.ConsoleHosts;

/// <summary>
/// The scene-side provider for the port-extension console commands that operate on the player
/// vehicle (<c>vehicle [list|&lt;name&gt;]</c> and <c>unstuck</c>).
///
/// <para>Implemented by the drivable dev scenes (<c>MapDriveTestScene</c>,
/// <c>RouteDriveTestScene</c>) and registered through
/// <c>DebugConsole.RegisterVehicleHost</c>. Only one host is active at a time; the last registration
/// wins and matches the unregistration by reference.</para>
/// </summary>
/// <summary>
/// Optional host-side context for the vehicle-selection window: the exact scene/environment
/// powertrain override the loader would receive, and the footer wording for the host's switch
/// semantics. A host that does not implement it gets <see cref="Empty"/> (catalog binding only).
/// </summary>
public sealed class VehicleSelectionContext {
    public static readonly VehicleSelectionContext Empty = new();

    /// <summary>Explicit profile the host passes to <c>VehicleLoader</c> (null = catalog/diesel).</summary>
    public ElectrifiedPowertrainPreset? ExplicitProfile { get; init; }

    /// <summary>True when <see cref="ExplicitProfile"/> comes from a debug/environment override.</summary>
    public bool DebugOverrideApplied { get; init; }

    public string DebugOverrideNote { get; init; } = "";

    /// <summary>True for the route-driving scene (mission session is kept across a switch).</summary>
    public bool IsRouteScene { get; init; }

    /// <summary>Localization key for the footer hint.</summary>
    public string FooterHintKey { get; init; } = "ui_vehicle_hint_generic";
}

public interface IVehicleConsoleHost {
    /// <summary>Display name of the vehicle currently being driven (may be empty before spawn).</summary>
    string CurrentVehicle { get; }

    /// <summary>
    /// Game path of the SII currently spawned (<c>vehicle/driveable/remark1.sii</c>), used to mark
    /// the active entry in <c>vehicle list</c>. Optional: implementers that only track a display
    /// name keep the empty default and the command falls back to name matching.
    /// </summary>
    string CurrentVehiclePath => "";

    /// <summary>
    /// Context for the vehicle-selection window (explicit powertrain override, route/map semantics).
    /// Optional: the default has no override and uses the generic footer hint.
    /// </summary>
    VehicleSelectionContext SelectionContext => VehicleSelectionContext.Empty;

    /// <summary>
    /// Free-form world pose of the active vehicle (<c>pos=x,y,z yaw=…</c>) used by <c>phys_info</c>.
    /// Optional: the empty default just omits the pose field.
    /// </summary>
    string CurrentVehiclePose => "";

    /// <summary>
    /// Game-relative paths of every vehicle the host can spawn, sorted: Bus Driver's
    /// <c>vehicle/driveable/*.sii</c> plus, when ETS2 data is mounted, ETS2 coach bodies written as
    /// <c>ets2:def/vehicle/bus_desktop/*.sii</c> (see <c>Ets2CoachCatalog</c>).
    /// The command layer uses this for <c>vehicle list</c> and name resolution.
    /// </summary>
    IReadOnlyList<string> ListVehicles();

    /// <summary>
    /// Spawns the vehicle named by <paramref name="argument"/> (SII stem, game path, full
    /// <c>/vehicle/driveable/xxx.sii</c>, or an <c>ets2:</c> coach entry) at the current pose and
    /// releases the old one. On failure the old vehicle is kept untouched.
    /// </summary>
    bool SwitchVehicle(string argument, out string message);

    /// <summary>Lifts the current vehicle 2.5 m, zeroes velocities and levels roll/pitch (console <c>unstuck</c>).</summary>
    bool Unstuck(out string message);
}

/// <summary>
/// The scene-side provider for the original world/game debug commands:
/// <c>g_info</c>, <c>g_set_sun</c>, <c>g_set_sky</c>, <c>g_bus_stop_dump</c> and <c>g_find_stop</c>.
///
/// <para>Implemented by scenes that have a streamed world / assembled route (currently
/// <c>RouteDriveTestScene</c>); registered through <c>DebugConsole.RegisterWorldHost</c>.</para>
/// </summary>
public interface IWorldConsoleHost {
    /// <summary>One-line world/streaming statistics (<c>g_info</c>).</summary>
    string GetWorldStats();

    /// <summary>Applies sun preset <paramref name="index"/> (<c>g_set_sun</c>).</summary>
    bool ApplySun(int index, out string message);

    /// <summary>Applies sky preset <paramref name="index"/> (<c>g_set_sky</c>).</summary>
    bool ApplySky(int index, out string message);

    /// <summary>Dumps every stop of the active route (<c>g_bus_stop_dump</c>).</summary>
    string DumpBusStops();

    /// <summary>Finds a route stop by numeric id or name substring (<c>g_find_stop</c>).</summary>
    string FindStop(string argument);
}
