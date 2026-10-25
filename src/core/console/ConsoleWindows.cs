using System;
using System.Collections.Generic;

namespace BusDriver.Core.Terminal;

/// <summary>A UI window exposed to the <c>ui</c> command (original <c>name:class</c> lookup).</summary>
public interface IConsoleWindow {
    string Name { get; }
    string ClassName { get; }
    bool Exists { get; }
    bool Visible { get; }

    /// <summary>Creates the window from a UI script (original <c>ui s ... ui_script</c> parameter).
    /// The port only supports pre-registered windows, so this normally fails with a message.</summary>
    bool Create(string uiScript, out string message);

    bool Show(out string message);
    bool Hide(out string message);

    /// <summary>Original <c>ui c component parameters</c>: send a command to a UI component.</summary>
    bool Command(string component, IReadOnlyList<string> arguments, out string message);
}

/// <summary>Registered UI windows for the <c>ui</c> command (console:system_02, minicon:system_03).</summary>
public sealed class ConsoleWindows {
    readonly List<IConsoleWindow> _windows = new();

    public void Add(IConsoleWindow window) {
        if (window != null && !_windows.Contains(window)) {
            _windows.Add(window);
        }
    }

    public void Remove(IConsoleWindow window) => _windows.Remove(window);

    public IConsoleWindow? Find(string name, string className) {
        foreach (IConsoleWindow window in _windows) {
            if (!window.Exists) {
                continue;
            }
            if (!string.Equals(window.Name, name, StringComparison.Ordinal)) {
                continue;
            }
            if (className.Length > 0 && !string.Equals(window.ClassName, className, StringComparison.Ordinal)) {
                continue;
            }
            return window;
        }
        return null;
    }

    public IReadOnlyList<IConsoleWindow> All => _windows;
}
