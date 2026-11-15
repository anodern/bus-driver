namespace BusDriver.ConsoleHosts;

/// <summary>
/// Process-wide "a full-screen modal UI owns the input" flag. It complements
/// <see cref="ConsoleInputLock"/> (which tells the vehicle to ignore driver input) by letting the
/// debug console and the pause menu yield instead of fighting the modal for <c>Esc</c>/backtick.
/// The owner object makes release idempotent and prevents one window from clearing another's lock.
/// </summary>
public static class ConsoleModalLock {
    static object? _owner;

    /// <summary>True while a modal window holds the guard.</summary>
    public static bool Held => _owner != null;

    /// <summary>Current owner (diagnostics only), or null.</summary>
    public static object? Owner => _owner;

    /// <summary>Acquires the guard for <paramref name="owner"/> (replaces a stale owner).</summary>
    public static void Acquire(object owner) {
        if (owner != null) {
            _owner = owner;
        }
    }

    /// <summary>Releases the guard when <paramref name="owner"/> still holds it.</summary>
    public static void Release(object owner) {
        if (owner != null && ReferenceEquals(_owner, owner)) {
            _owner = null;
        }
    }
}
