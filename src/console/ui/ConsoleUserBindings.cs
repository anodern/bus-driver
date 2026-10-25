using System;
using System.Collections.Generic;
using BusDriver.Core.Terminal;
using Godot;

namespace BusDriver.ConsoleUI;

/// <summary>
/// Godot input backend for the <c>bind_cmd</c> / <c>bind_imp</c> / <c>unbind_*</c> / <c>imp_alias</c>
/// console commands (<see cref="IConsoleInputBindings"/>).
///
/// <para>Bindings are stored by the core in <c>/home/controls.def</c> (<see cref="ConsoleBindings"/>);
/// this class only resolves trigger names to physical keys, executes command bindings through the
/// session and forwards impulse bindings to the Godot <see cref="InputMap"/>. Original trigger names
/// such as <c>grave</c>, <c>w</c>, <c>up</c> are matched case-insensitively against the Godot keycode
/// name plus a small alias table (<c>grave</c> = <c>`</c>, <c>esc</c> = Escape, ...).</para>
///
/// <para><b>Port adaptation.</b> The original impulse system is a numbered table; the port binds
/// triggers to named Godot input actions (<c>throttle</c>, <c>brake</c>, …) and <c>imp_alias</c>
/// aliases a number to one of those names, as documented in <c>docs/debug-console.md</c> §9.4.</para>
/// </summary>
public sealed class ConsoleUserBindings : IConsoleInputBindings {
    /// <summary>Impulse names the vehicle input layer understands; unknown names are rejected.</summary>
    static readonly HashSet<string> KnownImpulses = new(StringComparer.OrdinalIgnoreCase) {
        "throttle", "brake", "clutch", "steer_left", "steer_right", "steerleft", "steerright",
        "gear_up", "gear_down", "nAction", "rapid_action", "pause", "console_toggle",
        "camera_first", "camera_second", "camera_third", "camera_free",
        "horn", "wipers", "lights", "headlights", "indicator_left", "indicator_right",
        "hazard_lights", "handbrake", "parking_brake", "door_open", "door_close",
        "look_left", "look_right", "look_up", "look_down", "mouse_left", "mouse_right",
        "mouse_up", "mouse_down", "mouse_wheel_up", "mouse_wheel_down",
    };

    readonly ConsoleSession _session;
    readonly Dictionary<string, string> _aliases = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> _warnedUnknown = new(StringComparer.OrdinalIgnoreCase);

    public ConsoleUserBindings(ConsoleSession session) {
        _session = session ?? throw new ArgumentNullException(nameof(session));
    }

    // ------------------------------------------------------------------ IConsoleInputBindings

    public bool TryBindCommand(string trigger, string command, bool privileged, out string message) {
        if (string.IsNullOrWhiteSpace(trigger) || string.IsNullOrWhiteSpace(command)) {
            message = "bind_cmd: Bad args. Usage: bind_cmd trigger_name command [privileged]";
            return false;
        }
        _session.Bindings.Set(new ConsoleBinding(trigger.Trim(), isCommand: true, command.Trim(), privileged));
        _session.MarkBindingsDirty();
        message = $"bind_cmd: '{trigger.Trim()}' -> \"{command.Trim()}\"";
        return true;
    }

    public bool TryUnbindCommand(string trigger, out string message) {
        ConsoleBinding? binding = FindByTrigger(trigger);
        if (binding == null || !binding.IsCommand) {
            message = $"unbind_cmd: no command binding for '{trigger}'";
            return false;
        }
        _session.Bindings.Remove(binding.Trigger);
        _session.MarkBindingsDirty();
        message = $"unbind_cmd: '{binding.Trigger}' unbound";
        return true;
    }

    public bool TryBindImpulse(string trigger, string impulse, out string message) {
        if (string.IsNullOrWhiteSpace(trigger) || string.IsNullOrWhiteSpace(impulse)) {
            message = "bind_imp: Bad args. Usage: bind_imp trigger_name impulse_name";
            return false;
        }
        string resolved = ResolveAlias(impulse.Trim());
        if (!IsKnownImpulse(resolved)) {
            message = $"bind_imp: unknown impulse '{impulse.Trim()}'";
            return false;
        }
        _session.Bindings.Set(new ConsoleBinding(trigger.Trim(), isCommand: false, resolved, privileged: false));
        _session.MarkBindingsDirty();
        message = $"bind_imp: '{trigger.Trim()}' -> \"{resolved}\"";
        return true;
    }

    public bool TryUnbindImpulse(string trigger, out string message) {
        ConsoleBinding? binding = FindByTrigger(trigger);
        if (binding == null || binding.IsCommand) {
            message = $"unbind_imp: no impulse binding for '{trigger}'";
            return false;
        }
        _session.Bindings.Remove(binding.Trigger);
        _session.MarkBindingsDirty();
        message = $"unbind_imp: '{binding.Trigger}' unbound";
        return true;
    }

    public bool TryAliasImpulse(string number, string name, out string message) {
        if (string.IsNullOrWhiteSpace(number) || string.IsNullOrWhiteSpace(name)) {
            message = "imp_alias: Bad args. Usage: imp_alias number name";
            return false;
        }
        string resolved = name.Trim();
        if (!IsKnownImpulse(resolved)) {
            message = $"imp_alias: unknown impulse '{resolved}'";
            return false;
        }
        _aliases[number.Trim()] = resolved;
        _session.MarkBindingsDirty();
        message = $"imp_alias: {number.Trim()} -> \"{resolved}\"";
        return true;
    }

    // ------------------------------------------------------------------ dispatch

    /// <summary>
    /// Handles one input event while the console is closed: executes command bindings
    /// (<see cref="ConsoleSource.Binding"/>) and forwards impulse bindings to the Godot input map.
    /// Returns true when the event was consumed.
    /// </summary>
    public bool HandleEvent(InputEvent @event) {
        switch (@event) {
            case InputEventKey key:
                if (key.Echo) {
                    return false;
                }
                return HandleTrigger(KeyTriggers(key), key.Pressed);
            case InputEventMouseButton button:
                return HandleTrigger(MouseTriggers(button), button.Pressed);
            default:
                return false;
        }
    }

    bool HandleTrigger(IReadOnlyList<string> triggers, bool pressed) {
        ConsoleBinding? binding = null;
        foreach (string trigger in triggers) {
            binding = FindByTrigger(trigger);
            if (binding != null) {
                break;
            }
        }
        if (binding == null) {
            return false;
        }

        if (binding.IsCommand) {
            if (!pressed) {
                return false;
            }
            _session.Execute(binding.Value, ConsoleSource.Binding, binding.Privileged);
            return true;
        }

        string action = ResolveAlias(binding.Value);
        if (!IsKnownImpulse(action)) {
            if (_warnedUnknown.Add(action)) {
                _session.Log.Add($"[inp] impulse '{action}' is not a known action", ConsoleLineType.Error);
            }
            return false;
        }
        if (pressed) {
            Input.ActionPress(action);
        } else {
            Input.ActionRelease(action);
        }
        return true;
    }

    string ResolveAlias(string nameOrNumber) =>
        _aliases.TryGetValue(nameOrNumber, out string? aliased) ? aliased : nameOrNumber;

    bool IsKnownImpulse(string name) =>
        KnownImpulses.Contains(name) || InputMap.HasAction(name);

    ConsoleBinding? FindByTrigger(string trigger) {
        string normalized = Normalize(trigger);
        if (normalized.Length == 0) {
            return null;
        }
        foreach (ConsoleBinding binding in _session.Bindings.All) {
            if (string.Equals(Normalize(binding.Trigger), normalized, StringComparison.OrdinalIgnoreCase)) {
                return binding;
            }
        }
        return null;
    }

    static string Normalize(string name) =>
        string.IsNullOrEmpty(name)
            ? ""
            : name.Replace(" ", "").Replace("_", "").Replace("-", "").Trim().ToLowerInvariant();

    static IReadOnlyList<string> KeyTriggers(InputEventKey key) {
        var triggers = new List<string>(6);
        AddKeyTriggers(triggers, key.PhysicalKeycode);
        if (key.Keycode != key.PhysicalKeycode) {
            AddKeyTriggers(triggers, key.Keycode);
        }
        return triggers;
    }

    static void AddKeyTriggers(List<string> triggers, Key key) {
        if (key == Key.None) {
            return;
        }
        AddUnique(triggers, OS.GetKeycodeString(key));
        switch (key) {
            case Key.Quoteleft:
            case Key.Apostrophe:
                AddUnique(triggers, "grave");
                AddUnique(triggers, "`");
                AddUnique(triggers, "quoteleft");
                break;
            case Key.Escape:
                AddUnique(triggers, "esc");
                break;
            case Key.Enter:
            case Key.KpEnter:
                AddUnique(triggers, "return");
                AddUnique(triggers, "enter");
                break;
            case Key.Backspace:
                AddUnique(triggers, "back");
                AddUnique(triggers, "backspace");
                break;
            case Key.Pageup:
                AddUnique(triggers, "pgup");
                break;
            case Key.Pagedown:
                AddUnique(triggers, "pgdn");
                break;
            case Key.Ctrl:
                AddUnique(triggers, "ctrl");
                AddUnique(triggers, "control");
                break;
            case Key.Shift:
                AddUnique(triggers, "shift");
                break;
            case Key.Alt:
                AddUnique(triggers, "alt");
                break;
            case Key.Space:
                AddUnique(triggers, "space");
                break;
        }
    }

    static IReadOnlyList<string> MouseTriggers(InputEventMouseButton button) {
        var triggers = new List<string>(3);
        int index = (int)button.ButtonIndex;
        AddUnique(triggers, "mouse" + index);
        switch (button.ButtonIndex) {
            case MouseButton.Left:
                AddUnique(triggers, "mouse1");
                AddUnique(triggers, "left");
                break;
            case MouseButton.Right:
                AddUnique(triggers, "mouse2");
                AddUnique(triggers, "right");
                break;
            case MouseButton.Middle:
                AddUnique(triggers, "mouse3");
                AddUnique(triggers, "middle");
                break;
            case MouseButton.WheelUp:
                AddUnique(triggers, "wheelup");
                AddUnique(triggers, "mouse_wheel_up");
                break;
            case MouseButton.WheelDown:
                AddUnique(triggers, "wheeldown");
                AddUnique(triggers, "mouse_wheel_down");
                break;
        }
        return triggers;
    }

    static void AddUnique(List<string> triggers, string value) {
        if (string.IsNullOrWhiteSpace(value)) {
            return;
        }
        string normalized = Normalize(value);
        foreach (string existing in triggers) {
            if (string.Equals(Normalize(existing), normalized, StringComparison.OrdinalIgnoreCase)) {
                return;
            }
        }
        triggers.Add(value);
    }
}
