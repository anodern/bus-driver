using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.Terminal;

namespace BusDriver.ConsoleHosts;

/// <summary>
/// Port-extension command that switches the active mission/route while the game is running:
///
/// <list type="bullet">
///   <item><c>route</c> / <c>route list</c> — list every mission id under <c>def/route/*.sii</c> and
///         mark the active one;</item>
///   <item><c>route &lt;mission&gt;</c> — load another line (the driven scene rebuilds its route,
///         map streaming, vehicle and session; see <see cref="IRouteConsoleHost"/>).</item>
/// </list>
///
/// <para>The actual work is delegated to the scene registered as the active
/// <see cref="IRouteConsoleHost"/>; without one (menu, MapDriveTest, headless tests) the command
/// reports a clear error instead of doing nothing silently.</para>
/// </summary>
public sealed class RouteConsoleCommands : IConsoleCommandModule {
    public void Register(ConsoleSession session) {
        if (session == null) {
            throw new ArgumentNullException(nameof(session));
        }

        session.Commands.Register(new ConsoleCommandDefinition("route", Route) {
            Help = "List missions or load another route at runtime (port)",
            Usage = "route [list|<mission>]",
            PortExtension = true,
        });
    }

    static int Route(ConsoleCommandContext context) {
        IRouteConsoleHost? host = ActiveHost();
        if (host == null) {
            context.Session.Log.Add("route: no active route host", ConsoleLineType.Error);
            return -3;
        }

        string argument = context.RestFrom(1).Trim();
        if (argument.Length == 0 || argument.Equals("list", StringComparison.OrdinalIgnoreCase)) {
            return List(context, host);
        }

        try {
            if (host.LoadRoute(argument, out string message)) {
                context.Session.Log.Add(message);
                return -2;
            }
            context.Session.Log.Add(message, ConsoleLineType.Error);
            return -3;
        } catch (Exception e) {
            context.Session.Log.Add($"route: loading '{argument}' failed: {e.Message}", ConsoleLineType.Error);
            return -3;
        }
    }

    static int List(ConsoleCommandContext context, IRouteConsoleHost host) {
        IReadOnlyList<string> missions;
        try {
            missions = host.ListRoutes() ?? Array.Empty<string>();
        } catch (Exception e) {
            context.Session.Log.Add($"route: could not enumerate missions (def/route/*.sii): {e.Message}",
                ConsoleLineType.Error);
            return -3;
        }

        if (missions.Count == 0) {
            context.Session.Log.Add("route: no mission under the mounted game data (def/route/*.sii)");
            return -2;
        }

        string current = host.CurrentRoute;
        context.Session.Log.Add($"route: {missions.Count} mission(s), active: " +
                                (string.IsNullOrWhiteSpace(current) ? "<none>" : current));
        foreach (string mission in missions) {
            bool active = !string.IsNullOrWhiteSpace(current) &&
                          string.Equals(current, mission, StringComparison.OrdinalIgnoreCase);
            context.Session.Log.Add((active ? "* " : "  ") + mission);
        }
        return -2;
    }

    static IRouteConsoleHost? ActiveHost() =>
        ConsoleHostRegistry.RouteHost ?? DebugConsole.Instance?.RouteHost;
}
