using System;
using System.Collections.Generic;
using System.Globalization;

namespace BusDriver.Core.Terminal;

public enum ConsoleCvarType {
    Int = 0,
    Float = 1,
    String = 2,
}

[Flags]
public enum ConsoleCvarFlags {
    None = 0,
    Saved = 0x1,
    ReadOnly = 0x100,
}

/// <summary>
/// One console variable. Mirrors the original 0xD0-byte Prism3D cvar object: name, type, default
/// string, current string, save/read-only flags. Shadow variables are represented by
/// <see cref="IsShadow"/> for compatibility but the port only creates them through <c>uset</c>.
/// </summary>
public sealed class ConsoleCvar {
    public ConsoleCvar(string name, ConsoleCvarType type, string defaultValue, ConsoleCvarFlags flags) {
        Name = name;
        Type = type;
        DefaultValue = defaultValue ?? "";
        Flags = flags;
        Value = DefaultValue;
    }

    public string Name { get; }
    public ConsoleCvarType Type { get; }
    public string DefaultValue { get; }
    public ConsoleCvarFlags Flags { get; }
    public string Value { get; internal set; }
    public bool IsShadow { get; internal set; }
    public bool IsDynamic { get; internal set; }
    public bool Modified { get; internal set; }

    public bool Saved => (Flags & ConsoleCvarFlags.Saved) != 0 || IsDynamic;
    public bool ReadOnly => (Flags & ConsoleCvarFlags.ReadOnly) != 0;

    public int AsInt() {
        if (int.TryParse(Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)) {
            return value;
        }
        if (double.TryParse(Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) {
            return (int)d;
        }
        return 0;
    }

    public float AsFloat() {
        if (float.TryParse(Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float value)) {
            return value;
        }
        return 0f;
    }

    public override string ToString() => $"{Name}={Value}";
}

/// <summary>cvar registry + current values, equivalent to the original cvar list (head 0x704BF8).</summary>
public sealed class ConsoleCvarStore {
    readonly Dictionary<string, ConsoleCvar> _byName = new(StringComparer.Ordinal);
    readonly List<ConsoleCvar> _ordered = new();

    /// <summary>Raised after a variable value changes (used by the Godot layer for g_console/g_minicon).</summary>
    public event Action<ConsoleCvar>? Changed;

    public IReadOnlyList<ConsoleCvar> All => _ordered;

    public void RegisterDefaults() {
        _byName.Clear();
        _ordered.Clear();
        foreach (ConsoleCvarDefinition definition in ConsoleCvarDefaults.All) {
            var cvar = new ConsoleCvar(definition.Name, definition.Type, definition.DefaultValue, definition.Flags);
            _ordered.Add(cvar);
            _byName[cvar.Name] = cvar;
        }
    }

    public ConsoleCvar? Find(string name) =>
        !string.IsNullOrEmpty(name) && _byName.TryGetValue(name, out ConsoleCvar? cvar) ? cvar : null;

    /// <summary>Registers an extra (port) cvar, e.g. tunables added by command modules. Existing
    /// names are left untouched unless <paramref name="replace"/> is true.</summary>
    public ConsoleCvar Register(string name, ConsoleCvarType type, string defaultValue, ConsoleCvarFlags flags,
        bool replace = false) {
        if (_byName.TryGetValue(name, out ConsoleCvar? existing)) {
            if (!replace) {
                return existing;
            }
            _ordered.Remove(existing);
        }
        var cvar = new ConsoleCvar(name, type, defaultValue, flags) { IsDynamic = true };
        _ordered.Add(cvar);
        _byName[name] = cvar;
        return cvar;
    }

    /// <summary>Returns an existing cvar or creates a dynamic one (original <c>uset newname value</c>).</summary>
    public ConsoleCvar GetOrCreate(string name, string value) {
        if (_byName.TryGetValue(name, out ConsoleCvar? existing)) {
            return existing;
        }
        var cvar = new ConsoleCvar(name, ConsoleCvarType.String, value ?? "", ConsoleCvarFlags.None) {
            IsDynamic = true,
            Value = value ?? "",
        };
        _ordered.Add(cvar);
        _byName[name] = cvar;
        return cvar;
    }

    public string GetString(string name) => Find(name)?.Value ?? "";

    public int GetInt(string name) => Find(name)?.AsInt() ?? 0;

    public float GetFloat(string name) => Find(name)?.AsFloat() ?? 0f;

    public bool SetString(string name, string value, out string error) {
        error = "";
        ConsoleCvar? cvar = Find(name);
        if (cvar == null) {
            error = $"\"{name}\" is not a cvar";
            return false;
        }
        if (cvar.ReadOnly) {
            error = $"\"{name}\" is read-only";
            return false;
        }
        string text = value ?? "";
        if (!cvar.IsDynamic) {
            switch (cvar.Type) {
                case ConsoleCvarType.Int:
                    if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)) {
                        error = $"\"{name}\" expects an integer";
                        return false;
                    }
                    break;
                case ConsoleCvarType.Float:
                    if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) {
                        error = $"\"{name}\" expects a real number";
                        return false;
                    }
                    break;
            }
        }
        cvar.Value = text;
        cvar.Modified = true;
        Changed?.Invoke(cvar);
        return true;
    }

    public bool ResetToDefault(string name, out string error) {
        error = "";
        ConsoleCvar? cvar = Find(name);
        if (cvar == null) {
            error = $"\"{name}\" is not a cvar";
            return false;
        }
        cvar.Value = cvar.DefaultValue;
        cvar.Modified = false;
        Changed?.Invoke(cvar);
        return true;
    }
}
