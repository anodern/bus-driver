namespace BusDriver.ConsoleHosts;

/// <summary>
/// Open-service boundary between the console command and the vehicle-selection UI. The console calls
/// <see cref="TryOpen"/> for the no-argument <c>vehicle</c> command; the real implementation lives in
/// <c>BusDriver.UI.VehicleSelect</c> and is installed lazily, while tests can inject a fake service
/// without creating any <c>Control</c>.
/// </summary>
public interface IVehicleSelectionLauncher {
    /// <summary>True while the selection window is on screen.</summary>
    bool IsOpen { get; }

    /// <summary>
    /// Opens/focuses the window for <paramref name="host"/>. Returns false with a console-ready
    /// <paramref name="message"/> when the host is missing, the window capability is unavailable or
    /// another modal window owns the input.
    /// </summary>
    bool TryOpen(IVehicleConsoleHost host, out string message);
}

/// <summary>
/// Last-installed launcher. <c>DebugConsoleTest</c> replaces it to verify the command contract
/// without a live UI; production code leaves it null and the command falls back to the real service.
/// </summary>
public static class VehicleSelectionLauncher {
    /// <summary>Injected launcher, or null to use the real UI service.</summary>
    public static IVehicleSelectionLauncher? Instance { get; set; }
}
