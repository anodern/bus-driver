namespace BusDriver.ConsoleHosts;

/// <summary>
/// Process-wide "the debug console owns the keyboard/mouse" flag.
///
/// <para>The original console raises the global input lock counter while its window is shown
/// (<c>0x4359C0</c> show path, counter <c>0x6B8ABC</c>) and lowers it again on hide
/// (<c>0x435620</c>). The port does not have an engine-level input-lock counter, so the vehicle
/// input layer consults this flag instead: while it is set, <see cref="BusDriver.Vehicle.VehicleController"/>
/// zeroes its cached driver input and skips polling, so the bus coasts to a stop instead of reacting
/// to the keystrokes the player is typing into the console.</para>
///
/// <para>Set/cleared by the <c>DebugConsole</c> autoload on Open/Close; <see cref="Release"/> is the
/// idempotent safety valve used when the console is destroyed or the game quits while it is open.</para>
/// </summary>
public static class ConsoleInputLock {
    /// <summary>True while the console panel is visible and owns the input focus.</summary>
    public static bool Active { get; set; }

    /// <summary>Clears the lock (safe to call even when it is already clear).</summary>
    public static void Release() => Active = false;
}
