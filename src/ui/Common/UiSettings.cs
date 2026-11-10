using System;
using System.Collections.Generic;
using System.Globalization;
using BusDriver.Core.Terminal;
using Godot;

namespace BusDriver.UI;

/// <summary>
/// Settings bridge between the UI and the ported Prism3D console variables
/// (docs/ui-development-plan.md §2.2 <c>src/ui/Common/UiSettings</c>, §5 M1).
///
/// <para><b>Source of truth.</b> Every player option is a console cvar owned by
/// <see cref="BusDriver.DebugConsole"/>'s <see cref="ConsoleSession"/> (the original
/// <c>config.cfg</c> persistence). This class never writes <c>user://</c> files itself: <see cref="Save"/>
/// forwards to <see cref="ConsoleSession.SaveConfig"/>, which is the single persistence path
/// (<c>home/config.cfg</c>, <c>uset name "value"</c>).</para>
///
/// <para><b>Missing console.</b> The UI must be able to run in headless smoke tests and in builds where
/// the autoload is not registered. Every accessor degrades to an in-memory store seeded from
/// <see cref="ConsoleCvarDefaults.All"/>; <see cref="Save"/> then simply returns false instead of
/// touching the disk.</para>
///
/// <para><b>Audio bus.</b> <see cref="ApplyAudioFromCvars"/> forwards to
/// <see cref="BusDriver.Audio.AudioBusService.ApplyFromCvars"/>, the single authority for the
/// Master/Music/SFX bus layout. It never throws and returns <c>false</c> when the audio server is not
/// available.</para>
/// </summary>
public static class UiSettings {
    static readonly Dictionary<string, string> s_defaults = BuildDefaults();
    static readonly Dictionary<string, string> s_fallback = new(StringComparer.Ordinal);
    static bool s_saveWarned;

    /// <summary>Last error reported by a failed <see cref="SetString"/> (empty when the last write worked).</summary>
    public static string LastError { get; private set; } = string.Empty;

    /// <summary>True when the debug-console autoload (and therefore the real cvar store) is available.</summary>
    public static bool HasConsole => Cvars != null;

    /// <summary>The live cvar store, or <c>null</c> when the console autoload is absent.</summary>
    static ConsoleCvarStore? Cvars {
        get {
            try {
                DebugConsole? console = DebugConsole.Instance;
                if (console == null || !GodotObject.IsInstanceValid(console)) {
                    return null;
                }
                return console.Session?.Cvars;
            } catch (Exception) {
                // The autoload may be mid-teardown; treat it as unavailable instead of crashing the UI.
                return null;
            }
        }
    }

    static ConsoleSession? Session {
        get {
            try {
                DebugConsole? console = DebugConsole.Instance;
                return console == null || !GodotObject.IsInstanceValid(console) ? null : console.Session;
            } catch (Exception) {
                return null;
            }
        }
    }

    static Dictionary<string, string> BuildDefaults() {
        var defaults = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (ConsoleCvarDefinition definition in ConsoleCvarDefaults.All) {
            defaults[definition.Name] = definition.DefaultValue ?? string.Empty;
        }
        return defaults;
    }

    // ---------------------------------------------------------------- read

    /// <summary>Integer cvar value; <paramref name="fallback"/> when the cvar/store is missing.</summary>
    public static int GetInt(string name, int fallback = 0) {
        if (string.IsNullOrEmpty(name)) {
            return fallback;
        }
        ConsoleCvar? cvar = Cvars?.Find(name);
        if (cvar != null) {
            return cvar.AsInt();
        }
        string text = FallbackText(name);
        if (string.IsNullOrEmpty(text)) {
            return fallback;
        }
        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
            ? value
            : fallback;
    }

    /// <summary>Float cvar value; <paramref name="fallback"/> when the cvar/store is missing.</summary>
    public static float GetFloat(string name, float fallback = 0f) {
        if (string.IsNullOrEmpty(name)) {
            return fallback;
        }
        ConsoleCvar? cvar = Cvars?.Find(name);
        if (cvar != null) {
            return cvar.AsFloat();
        }
        string text = FallbackText(name);
        if (string.IsNullOrEmpty(text)) {
            return fallback;
        }
        return float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value)
            ? value
            : fallback;
    }

    /// <summary>String cvar value; <paramref name="fallback"/> when the cvar/store is missing.</summary>
    public static string GetString(string name, string fallback = "") {
        if (string.IsNullOrEmpty(name)) {
            return fallback;
        }
        ConsoleCvar? cvar = Cvars?.Find(name);
        if (cvar != null) {
            return cvar.Value;
        }
        string text = FallbackText(name);
        return string.IsNullOrEmpty(text) ? fallback : text;
    }

    /// <summary>Boolean view of a 0/1 cvar.</summary>
    public static bool GetBool(string name, bool fallback = false) => GetInt(name, fallback ? 1 : 0) != 0;

    /// <summary>Default value of <paramref name="name"/> (from the original cvar table), or <c>null</c>.</summary>
    public static string? DefaultString(string name) =>
        name != null && s_defaults.TryGetValue(name, out string? value) ? value : null;

    /// <summary>Default integer value of <paramref name="name"/>.</summary>
    public static int DefaultInt(string name) =>
        int.TryParse(DefaultString(name) ?? string.Empty, NumberStyles.Integer, CultureInfo.InvariantCulture,
            out int value) ? value : 0;

    /// <summary>Default float value of <paramref name="name"/>.</summary>
    public static float DefaultFloat(string name) =>
        float.TryParse(DefaultString(name) ?? string.Empty, NumberStyles.Float, CultureInfo.InvariantCulture,
            out float value) ? value : 0f;

    // ---------------------------------------------------------------- write

    /// <summary>Writes an integer cvar (invariant formatting, so config.cfg stays locale independent).</summary>
    public static bool SetInt(string name, int value) =>
        SetString(name, value.ToString(CultureInfo.InvariantCulture));

    /// <summary>Writes a float cvar (invariant, trimmed: <c>0.8</c>, <c>1</c>).</summary>
    public static bool SetFloat(string name, float value) =>
        SetString(name, value.ToString("0.###", CultureInfo.InvariantCulture));

    /// <summary>Writes a boolean cvar as <c>1</c>/<c>0</c>.</summary>
    public static bool SetBool(string name, bool value) => SetInt(name, value ? 1 : 0);

    /// <summary>
    /// Writes a cvar through <see cref="ConsoleCvarStore.SetString"/> (validates type and read-only flags).
    /// Without a console the value is kept in the in-memory fallback store so the UI still round-trips.
    /// </summary>
    public static bool SetString(string name, string value) {
        if (string.IsNullOrEmpty(name)) {
            LastError = "empty cvar name";
            return false;
        }
        string text = value ?? string.Empty;
        ConsoleCvarStore? store = Cvars;
        if (store == null) {
            s_fallback[name] = text;
            LastError = string.Empty;
            return true;
        }
        if (store.Find(name) == null) {
            LastError = $"\"{name}\" is not a cvar";
            return false;
        }
        if (!store.SetString(name, text, out string error)) {
            LastError = error;
            GD.PushWarning($"[ui] UiSettings.SetString('{name}') failed: {error}");
            return false;
        }
        LastError = string.Empty;
        return true;
    }

    /// <summary>Restores <paramref name="name"/> to the original cvar default and returns true on success.</summary>
    public static bool ResetToDefault(string name) {
        if (string.IsNullOrEmpty(name)) {
            return false;
        }
        ConsoleCvarStore? store = Cvars;
        string? defaultValue = DefaultString(name);
        if (store != null) {
            if (!store.ResetToDefault(name, out string error)) {
                LastError = error;
                if (!string.IsNullOrEmpty(defaultValue)) {
                    // The cvar is missing (or read-only): keep the UI usable, never write the file directly.
                    LastError = error;
                }
                return false;
            }
            LastError = string.Empty;
            return true;
        }
        if (defaultValue == null) {
            LastError = $"\"{name}\" has no known default";
            return false;
        }
        s_fallback[name] = defaultValue;
        LastError = string.Empty;
        return true;
    }

    /// <summary>
    /// Persists every cvar through the console session (<c>home/config.cfg</c>). Returns false when the
    /// console is absent or the write failed; never throws.
    /// </summary>
    public static bool Save() {
        ConsoleSession? session = Session;
        if (session == null) {
            return false;
        }
        try {
            bool ok = session.SaveConfig();
            if (!ok && !s_saveWarned) {
                s_saveWarned = true;
                GD.PushWarning("[ui] UiSettings.Save: the console config could not be written; " +
                               "options only live in memory for this session.");
            }
            return ok;
        } catch (Exception e) {
            GD.PushWarning($"[ui] UiSettings.Save threw: {e.Message}");
            return false;
        }
    }

    // ---------------------------------------------------------------- audio bus

    /// <summary>
    /// Re-applies the audio cvars to the real AudioServer buses through
    /// <see cref="BusDriver.Audio.AudioBusService.ApplyFromCvars"/> (music/SFX volume + enabled flags).
    /// Never throws: a missing bus layout or a mid-teardown AudioServer leaves the cvar values intact and
    /// returns <c>false</c> so the screen can surface the failure.
    /// </summary>
    public static bool ApplyAudioFromCvars() {
        try {
            BusDriver.Audio.AudioBusService.ApplyFromCvars();
            return true;
        } catch (Exception e) {
            GD.PushWarning($"[ui] UiSettings.ApplyAudioFromCvars failed: {e.Message}");
            return false;
        }
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>In-memory value or the original default for <paramref name="name"/> (used without a console).</summary>
    static string FallbackText(string name) {
        if (s_fallback.TryGetValue(name, out string? value)) {
            return value;
        }
        return s_defaults.TryGetValue(name, out string? defaultValue) ? defaultValue : string.Empty;
    }

    /// <summary>Clears the per-process fallback store (tests only).</summary>
    internal static void ResetFallbackStore() {
        s_fallback.Clear();
        LastError = string.Empty;
    }
}
