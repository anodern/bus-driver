using System;
using System.Collections.Generic;
using BusDriver.Core.Terminal;

namespace BusDriver.ConsoleHosts;

/// <summary>
/// Port-extension commands that operate on the player vehicle:
///
/// <list type="bullet">
///   <item><c>vehicle</c> / <c>vehicle list</c> — list the drivable SII units under
///         <c>vehicle/driveable/*.sii</c> and mark the active one;</item>
///   <item><c>vehicle &lt;name&gt;</c> — respawn the driven vehicle at its current pose;</item>
///   <item><c>unstuck</c> — lift the vehicle 2.5 m, zero velocities and level roll/pitch.</item>
/// </list>
///
/// <para>The actual work is delegated to the scene registered as the active
/// <see cref="IVehicleConsoleHost"/>; without a host (menu, headless tests) the commands report a
/// clear error instead of doing nothing silently.</para>
/// </summary>
public sealed class VehicleConsoleCommands : IConsoleCommandModule {
    public void Register(ConsoleSession session) {
        if (session == null) {
            throw new ArgumentNullException(nameof(session));
        }

        session.Commands.Register(new ConsoleCommandDefinition("vehicle", Vehicle) {
            Help = "List drivable vehicles or switch the driven one (port)",
            Usage = "vehicle [list|<name>]",
            PortExtension = true,
        });
        session.Commands.Register(new ConsoleCommandDefinition("unstuck", Unstuck) {
            Help = "Lift the vehicle and zero its velocity (port)",
            Usage = "unstuck",
            PortExtension = true,
        });
    }

    static int Vehicle(ConsoleCommandContext context) {
        IVehicleConsoleHost? host = ActiveHost();
        if (host == null) {
            context.Session.Log.Add("vehicle: no active vehicle host", ConsoleLineType.Error);
            return -3;
        }

        string argument = context.RestFrom(1).Trim();
        if (argument.Length == 0 || argument.Equals("list", StringComparison.OrdinalIgnoreCase)) {
            return List(context, host);
        }

        try {
            if (host.SwitchVehicle(argument, out string message)) {
                context.Session.Log.Add(message);
                return -2;
            }
            context.Session.Log.Add(message, ConsoleLineType.Error);
            return -3;
        } catch (Exception e) {
            context.Session.Log.Add($"vehicle: switch to '{argument}' failed: {e.Message}", ConsoleLineType.Error);
            return -3;
        }
    }

    static int List(ConsoleCommandContext context, IVehicleConsoleHost host) {
        IReadOnlyList<string> vehicles;
        try {
            vehicles = host.ListVehicles() ?? Array.Empty<string>();
        } catch (Exception e) {
            context.Session.Log.Add($"vehicle: could not enumerate vehicle/driveable/*.sii: {e.Message}",
                ConsoleLineType.Error);
            return -3;
        }

        if (vehicles.Count == 0) {
            context.Session.Log.Add("vehicle: no vehicle/driveable/*.sii under the mounted game data");
            return -2;
        }

        string currentPath = host.CurrentVehiclePath;
        string currentName = host.CurrentVehicle;
        context.Session.Log.Add($"vehicle: {vehicles.Count} drivable unit(s), active: " +
                                (string.IsNullOrWhiteSpace(currentName) ? "<none>" : currentName));
        foreach (string path in vehicles) {
            string stem = VehicleSiiLibrary.Stem(path);
            bool active = IsCurrent(path, stem, currentPath, currentName);
            context.Session.Log.Add((active ? "* " : "  ") + stem + "  (" + path + ")");
        }
        return -2;
    }

    static bool IsCurrent(string path, string stem, string currentPath, string currentName) {
        if (!string.IsNullOrWhiteSpace(currentPath)) {
            return string.Equals(VehicleSiiLibrary.NormalizePath(currentPath), path, StringComparison.OrdinalIgnoreCase)
                   || string.Equals(VehicleSiiLibrary.Stem(currentPath), stem, StringComparison.OrdinalIgnoreCase);
        }
        return !string.IsNullOrWhiteSpace(currentName) &&
               (string.Equals(currentName, stem, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(currentName, path, StringComparison.OrdinalIgnoreCase));
    }

    static int Unstuck(ConsoleCommandContext context) {
        IVehicleConsoleHost? host = ActiveHost();
        if (host == null) {
            context.Session.Log.Add("unstuck: no active vehicle host", ConsoleLineType.Error);
            return -3;
        }

        try {
            if (host.Unstuck(out string message)) {
                context.Session.Log.Add(message);
                return -2;
            }
            context.Session.Log.Add(message, ConsoleLineType.Error);
            return -3;
        } catch (Exception e) {
            context.Session.Log.Add($"unstuck: {e.Message}", ConsoleLineType.Error);
            return -3;
        }
    }

    static IVehicleConsoleHost? ActiveHost() =>
        ConsoleHostRegistry.VehicleHost ?? DebugConsole.Instance?.VehicleHost;
}
