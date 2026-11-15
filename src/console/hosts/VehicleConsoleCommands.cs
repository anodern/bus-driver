using System;
using System.Collections.Generic;
using BusDriver.Core.Terminal;
using BusDriver.UI.VehicleSelect;
using BusDriver.Vehicle;
using Godot;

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
/// <see cref="IVehicleConsoleHost"/>; without a host the commands report a clear error instead of
/// doing nothing silently. <c>unstuck</c> additionally falls back to the first
/// <see cref="VehicleController"/> in the running scene tree, so the recovery command also works in
/// the drivable dev scenes that never register a host (<c>Ets2CoachDriveTest</c>,
/// <c>VehicleLoadTest</c>, <c>WheelPhysicsTest</c>, …).</para>
/// </summary>
public sealed class VehicleConsoleCommands : IConsoleCommandModule {
    public void Register(ConsoleSession session) {
        if (session == null) {
            throw new ArgumentNullException(nameof(session));
        }

        session.Commands.Register(new ConsoleCommandDefinition("vehicle", Vehicle) {
            Help = "Open the vehicle selection window, list drivable vehicles, or switch the driven one (port)",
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
        if (argument.Length == 0) {
            return OpenSelection(context, host);
        }
        if (argument.Equals("list", StringComparison.OrdinalIgnoreCase)) {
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

    /// <summary>
    /// No-argument <c>vehicle</c>: opens the selection window through the injectable launcher. Without
    /// an available launcher the command reports the reason and points at <c>vehicle list</c>; it never
    /// silently falls back to the old text listing.
    /// </summary>
    static int OpenSelection(ConsoleCommandContext context, IVehicleConsoleHost host) {
        IVehicleSelectionLauncher? launcher = VehicleSelectionLauncher.Instance ??
                                               VehicleSelectionService.Instance;
        if (launcher == null) {
            context.Session.Log.Add(
                "vehicle: the vehicle selection window is unavailable; use 'vehicle list'", ConsoleLineType.Error);
            return -3;
        }
        try {
            if (!launcher.TryOpen(host, out string message)) {
                context.Session.Log.Add(message.Length > 0
                    ? message
                    : "vehicle: could not open the vehicle selection window", ConsoleLineType.Error);
                return -3;
            }
            context.Session.Log.Add(message);
            // The modal owns the keyboard now; collapse the console so only one input surface is visible.
            DebugConsole.Instance?.Close();
            return -2;
        } catch (Exception e) {
            context.Session.Log.Add($"vehicle: opening the selection window failed: {e.Message}",
                ConsoleLineType.Error);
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
        if (host != null) {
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

        // No host registered (the drivable dev scenes other than MapDrive/RouteDrive): the recovery
        // command is still useful, so operate on the first VehicleController found in the scene tree.
        VehicleController? vehicle = FindVehicle(DebugConsole.Instance?.GetTree()?.Root);
        if (vehicle == null) {
            context.Session.Log.Add("unstuck: no active vehicle host", ConsoleLineType.Error);
            return -3;
        }

        try {
            vehicle.Unstuck();
            context.Session.Log.Add($"unstuck: {vehicle.Name} lifted to {vehicle.GlobalPosition}");
            return -2;
        } catch (Exception e) {
            context.Session.Log.Add($"unstuck: {e.Message}", ConsoleLineType.Error);
            return -3;
        }
    }

    /// <summary>Depth-first search for the driven <see cref="VehicleController"/> (host-less scenes).</summary>
    static VehicleController? FindVehicle(Node? node) {
        if (node == null) {
            return null;
        }
        if (node is VehicleController vehicle) {
            return vehicle;
        }
        foreach (Node child in node.GetChildren()) {
            VehicleController? found = FindVehicle(child);
            if (found != null) {
                return found;
            }
        }
        return null;
    }

    static IVehicleConsoleHost? ActiveHost() =>
        ConsoleHostRegistry.VehicleHost ?? DebugConsole.Instance?.VehicleHost;
}
