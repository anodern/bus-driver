using System.Collections.Generic;

namespace BusDriver.ConsoleHosts;

/// <summary>
/// Implemented by scenes that run a mission/route and can switch to another line while the game is
/// running (port extension <c>route</c> console command).
///
/// <para>Switching missions means rebuilding route data, map streaming, the mission vehicle and the
/// session, so the scene owns the switch policy: <c>RouteDriveTest</c> reloads its own scene with the
/// requested mission id (fresh spawn and score, like loading the line from the route menu). The
/// command layer only validates the request through the host and prints the returned message; the
/// active route must stay unchanged when <see cref="LoadRoute"/> returns false.</para>
/// </summary>
public interface IRouteConsoleHost {
    /// <summary>Short mission id of the active route (e.g. <c>schoolbus2</c>), empty before assembly.</summary>
    string CurrentRoute { get; }

    /// <summary>Short mission ids of every mission under <c>def/route/*.sii</c>, sorted.</summary>
    IReadOnlyList<string> ListRoutes();

    /// <summary>
    /// Switches to another mission (loads another line at runtime). Returns false with a message when
    /// the argument is unknown or the switch failed; the active route is unchanged on failure.
    /// </summary>
    bool LoadRoute(string argument, out string message);
}
