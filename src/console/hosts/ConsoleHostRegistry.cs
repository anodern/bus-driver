namespace BusDriver.ConsoleHosts;

/// <summary>
/// Last-registered console host providers (vehicle, world and route), shared between the
/// <c>DebugConsole</c> autoload (registration API) and the commands/adapter that consume them.
///
/// <para>This is a tiny process-wide registry so the host layer does not need a hard reference to
/// the autoload's private fields: <c>DebugConsole.RegisterVehicleHost</c> /
/// <c>RegisterWorldHost</c> / <c>RegisterRouteHost</c> write here, and
/// <see cref="ConsoleHostAdapter"/> / <see cref="VehicleConsoleCommands"/> /
/// <see cref="RouteConsoleCommands"/> read it. The autoload's own instance properties remain the
/// primary source; this is the fallback that keeps the pieces decoupled.</para>
/// </summary>
public static class ConsoleHostRegistry {
    /// <summary>Scene implementing <see cref="IVehicleConsoleHost"/>, or null when none is loaded.</summary>
    public static IVehicleConsoleHost? VehicleHost { get; set; }

    /// <summary>Scene implementing <see cref="IWorldConsoleHost"/>, or null when none is loaded.</summary>
    public static IWorldConsoleHost? WorldHost { get; set; }

    /// <summary>Scene implementing <see cref="IRouteConsoleHost"/>, or null when none is loaded.</summary>
    public static IRouteConsoleHost? RouteHost { get; set; }
}
