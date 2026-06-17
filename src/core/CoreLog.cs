using System;

namespace BusDriver.Core;

public static class CoreLog {
    public static Action<string>? InfoHandler;
    public static Action<string>? WarnHandler;
    public static Action<string>? ErrorHandler;

    public static void Info(string message) => (InfoHandler ?? global::System.Console.WriteLine)(message);
    public static void Warn(string message) => (WarnHandler ?? global::System.Console.WriteLine)("[WARN] " + message);
    public static void Error(string message) => (ErrorHandler ?? global::System.Console.WriteLine)("[ERROR] " + message);
}
