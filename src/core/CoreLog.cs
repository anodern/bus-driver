using System;

namespace BusDriver.Core;

public static class CoreLog {
    public static Action<string>? InfoHandler;
    public static Action<string>? WarnHandler;
    public static Action<string>? ErrorHandler;

    public static void Info(string message) => (InfoHandler ?? DefaultInfo)(message);
    public static void Warn(string message) => (WarnHandler ?? DefaultWarn)(message);
    public static void Error(string message) => (ErrorHandler ?? DefaultError)(message);

    static void DefaultInfo(string message) {
#if GODOT
        if (TryGodotLog(message, warn: false, error: false)) {
            return;
        }
#endif
        Console.WriteLine(message);
    }

    static void DefaultWarn(string message) {
#if GODOT
        if (TryGodotLog("[WARN] " + message, warn: true, error: false)) {
            return;
        }
#endif
        Console.WriteLine("[WARN] " + message);
    }

    static void DefaultError(string message) {
#if GODOT
        if (TryGodotLog(message, warn: false, error: true)) {
            return;
        }
#endif
        Console.Error.WriteLine("[ERROR] " + message);
    }

#if GODOT
    static bool TryGodotLog(string message, bool warn, bool error) {
        try {
            if (Godot.Engine.GetMainLoop() == null) {
                return false;
            }
            if (error) {
                Godot.GD.PushError(message);
            } else if (warn) {
                Godot.GD.PushWarning(message);
            } else {
                Godot.GD.Print(message);
            }
            return true;
        } catch {
            return false;
        }
    }
#endif
}
