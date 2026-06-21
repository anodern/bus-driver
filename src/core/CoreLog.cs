using System;
using Godot;

namespace BusDriver.Core;

public static class CoreLog {
    public static Action<string>? InfoHandler;
    public static Action<string>? WarnHandler;
    public static Action<string>? ErrorHandler;

    public static void Info(string message) => (InfoHandler ?? DefaultInfo)(message);
    public static void Warn(string message) => (WarnHandler ?? DefaultWarn)(message);
    public static void Error(string message) => (ErrorHandler ?? DefaultError)(message);

    static void DefaultInfo(string message) {
        if (IsGodotReady()) {
            GD.Print(message);
        } else {
            Console.WriteLine(message);
        }
    }

    static void DefaultWarn(string message) {
        if (IsGodotReady()) {
            GD.PushWarning(message);
        } else {
            Console.WriteLine("[WARN] " + message);
        }
    }

    static void DefaultError(string message) {
        if (IsGodotReady()) {
            GD.PushError(message);
        } else {
            Console.Error.WriteLine("[ERROR] " + message);
        }
    }

    static bool IsGodotReady() {
        try {
            return Engine.GetMainLoop() != null;
        } catch {
            return false;
        }
    }
}
