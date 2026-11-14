using System;
using System.Collections.Generic;
using System.Globalization;

namespace BusDriver.Core.fs;

/// <summary>One wiper speed preset of an ETS2 vehicle (<c>wiper_duration_and_delay[]</c>).</summary>
public readonly struct Ets2WiperMode {
    public Ets2WiperMode(float duration, float delay) {
        Duration = duration;
        Delay = delay;
    }

    /// <summary>Sweep duration in seconds (the clip is stretched across this time).</summary>
    public float Duration { get; }

    /// <summary>Pause between sweeps in seconds.</summary>
    public float Delay { get; }

    public override string ToString() =>
        $"{Duration.ToString("0.###", CultureInfo.InvariantCulture)}s+{Delay.ToString("0.###", CultureInfo.InvariantCulture)}s";
}

/// <summary>
/// A <c>vehicle_animation_data</c> unit of an ETS2 accessory def: maps an animation *type*
/// (<c>entrance_doors</c>, <c>windscreen_left_shade</c>, ...) to the PMD that carries the moving
/// geometry and the PMA that animates it.
/// </summary>
public sealed class Ets2AnimationBinding {
    public string Type = "";
    public string ModelPath = "";
    public string AnimPath = "";
    /// <summary><c>extend_retract_duration</c> tuple when present (door open/close timing).</summary>
    public IReadOnlyList<double> ExtendRetractDuration = Array.Empty<double>();

    public override string ToString() => $"{Type} model={ModelPath} anim={AnimPath}";
}

/// <summary>
/// Semantic animation map of an ETS2 vehicle accessory def: the <c>animations.sui</c> fragment keys
/// (e.g. <c>wiper_anim</c>, <c>entrance_doors_anim</c>, <c>left_window_anim</c>) resolved to PMA paths,
/// plus the timing fields that go with them (<c>wiper_duration_and_delay[]</c>,
/// <c>blinker_delay</c>, <c>*_default</c>).
/// </summary>
public sealed class Ets2AnimationSet {
    public string SourcePath = "";

    /// <summary>Animation key (e.g. <c>wiper_anim</c>) to normalized game-relative PMA path.</summary>
    public Dictionary<string, string> Clips { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Scalar defaults such as <c>wheel_updown_anim_default</c> (key as written in SII).</summary>
    public Dictionary<string, float> Defaults { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary><c>wiper_duration_and_delay[]</c> presets (slow, normal, fast).</summary>
    public List<Ets2WiperMode> WiperModes { get; } = new();

    /// <summary><c>blinker_delay</c> in seconds (0 when absent).</summary>
    public float BlinkerDelay;

    /// <summary><c>vehicle_animation_data</c> units found in the same def document.</summary>
    public List<Ets2AnimationBinding> Bindings { get; } = new();

    public List<string> Warnings { get; } = new();

    public bool HasClips => Clips.Count > 0;

    public bool Contains(string key) => Clips.ContainsKey(key);

    public string? GetClip(string key) => Clips.TryGetValue(key, out string? path) ? path : null;

    /// <summary>PMD path of the first binding whose animation type contains <paramref name="typeFragment"/>.</summary>
    public Ets2AnimationBinding? FindBinding(string typeFragment) {
        foreach (Ets2AnimationBinding binding in Bindings) {
            if (binding.Type.Contains(typeFragment, StringComparison.OrdinalIgnoreCase)) {
                return binding;
            }
        }
        return null;
    }

    public override string ToString() =>
        $"{SourcePath}: clips={Clips.Count} bindings={Bindings.Count} wiperModes={WiperModes.Count}";
}

/// <summary>
/// Reads the animation semantics of ETS2 vehicles. The <c>animations.sui</c> fragment is a
/// header-less SII file that accessory defs pull in with <c>@include</c>; after
/// <see cref="SiiIncludeResolver"/> expansion its fields live directly on the accessory unit
/// (<c>wiper_anim</c>, <c>wiper_duration_and_delay[]</c>, ...), which is what
/// <see cref="ParseUnit"/> consumes. <see cref="ParseDocument"/> additionally accepts a fragment
/// parsed on its own (each line becomes a synthetic unit whose class is the key).
/// </summary>
public static class Ets2Animations {
    public const string WiperKey = "wiper_anim";
    public const string EntranceDoorsKey = "entrance_doors_anim";
    public const string LeftWindowKey = "left_window_anim";
    public const string WindscreenShadeKey = "windscreen_left_shade_anim";

    /// <summary>Extracts the animation map from one accessory unit (fields directly on it).</summary>
    public static Ets2AnimationSet ParseUnit(SiiUnit unit, string sourcePath = "") {
        var set = new Ets2AnimationSet { SourcePath = sourcePath };
        if (unit == null) {
            return set;
        }
        foreach (SiiField field in unit.Fields) {
            string name = field.Name;
            string value = field.Value;

            if (field.IsTuple && name.Equals("wiper_duration_and_delay", StringComparison.OrdinalIgnoreCase)) {
                // Read the tuple from this field (each array entry has its own values; SiiUnit.Tuple
                // would collapse all entries to the last one).
                IReadOnlyList<double> tuple = ParseTuple(value);
                if (tuple.Count >= 2) {
                    set.WiperModes.Add(new Ets2WiperMode((float)tuple[0], (float)tuple[1]));
                } else {
                    set.Warnings.Add($"{sourcePath}: malformed {name} tuple '{value}'");
                }
                continue;
            }

            if (name.Equals("blinker_delay", StringComparison.OrdinalIgnoreCase)) {
                if (SiiUnit.TryParseDouble(value, out double delay)) {
                    set.BlinkerDelay = (float)delay;
                }
                continue;
            }

            if (name.EndsWith("_default", StringComparison.OrdinalIgnoreCase)) {
                if (SiiUnit.TryParseDouble(value, out double fallback)) {
                    set.Defaults[name] = (float)fallback;
                }
                continue;
            }

            string path = NormalizeClipPath(value);
            if (path.EndsWith(".pma", StringComparison.OrdinalIgnoreCase)) {
                set.Clips[name] = path;
            }
        }
        return set;
    }

    /// <summary>Parses a whole def document: accessory-unit fields plus animation bindings.</summary>
    public static Ets2AnimationSet ParseDocument(SiiDocument document) {
        var set = new Ets2AnimationSet { SourcePath = document?.Path ?? "" };
        if (document == null) {
            return set;
        }
        foreach (SiiUnit unit in document.Units) {
            Ets2AnimationSet parsed = ParseUnit(unit, set.SourcePath);
            foreach (KeyValuePair<string, string> clip in parsed.Clips) {
                set.Clips.TryAdd(clip.Key, clip.Value);
            }
            foreach (KeyValuePair<string, float> fallback in parsed.Defaults) {
                set.Defaults.TryAdd(fallback.Key, fallback.Value);
            }
            if (set.WiperModes.Count == 0 && parsed.WiperModes.Count > 0) {
                set.WiperModes.AddRange(parsed.WiperModes);
            }
            if (set.BlinkerDelay == 0.0f) {
                set.BlinkerDelay = parsed.BlinkerDelay;
            }
            set.Warnings.AddRange(parsed.Warnings);

            // Header-less fragment parsed on its own: 'key: "path.pma"' becomes a unit whose class is
            // the animation key and whose name is the path.
            if (unit.ClassName.Length > 0 && NormalizeClipPath(unit.Name).EndsWith(".pma", StringComparison.OrdinalIgnoreCase)) {
                set.Clips.TryAdd(unit.ClassName, NormalizeClipPath(unit.Name));
            }
        }

        foreach (SiiUnit unit in document.UnitsOfClass("vehicle_animation_data")) {
            var binding = new Ets2AnimationBinding {
                Type = unit.Str("type") ?? "",
                ModelPath = NormalizeClipPath(unit.Str("model") ?? ""),
                AnimPath = NormalizeClipPath(unit.Str("anim") ?? ""),
            };
            if (binding.AnimPath.Length > 0) {
                // Bindings are keyed by type ('entrance_doors', 'windscreen_left_shade', ...) so a
                // caller can find the clip without knowing the SII key names.
                set.Clips.TryAdd(binding.Type, binding.AnimPath);
            }
            if (unit.Has("extend_retract_duration")) {
                binding.ExtendRetractDuration = unit.Tuple("extend_retract_duration");
            }
            set.Bindings.Add(binding);
        }
        return set;
    }

    /// <summary>Loads the def file that owns <paramref name="accessoryDefPath"/> and parses its animation map.</summary>
    public static Ets2AnimationSet Load(Ets2DefLibrary library, string accessoryDefPath) {
        if (library == null) {
            throw new ArgumentNullException(nameof(library));
        }
        string path = SiiIncludeResolver.NormalizePath(accessoryDefPath);
        if (!library.Exists(path)) {
            var missing = new Ets2AnimationSet { SourcePath = path };
            missing.Warnings.Add($"animation def not found: {path}");
            return missing;
        }
        return ParseDocument(library.Load(path));
    }

    /// <summary>
    /// Loads the animation maps of a resolved vehicle chain: the cabin def (wiper/window/shade clips
    /// and <c>vehicle_animation_data</c> bindings) and the interior def (<c>animations.sui</c> keys).
    /// </summary>
    public static Ets2VehicleAnimations Load(Ets2DefLibrary library, Ets2VehicleChain chain) {
        var result = new Ets2VehicleAnimations();
        Ets2AccessorySlot? cabin = chain?.Get("cabin");
        if (cabin != null && cabin.DataPath.Length > 0) {
            result.Cabin = Load(library, cabin.DataPath);
            result.Warnings.AddRange(result.Cabin.Warnings);
        }
        Ets2AccessorySlot? interior = chain?.Get("interior");
        if (interior != null && interior.DataPath.Length > 0) {
            result.Interior = Load(library, interior.DataPath);
            result.Warnings.AddRange(result.Interior.Warnings);
        }
        if (result.Cabin == null && result.Interior == null) {
            result.Warnings.Add("no cabin/interior accessory resolved; no animation map");
        }
        return result;
    }

    /// <summary>Normalizes an SII path value (leading slash, backslashes) to a VFS game path.</summary>
    public static string NormalizeClipPath(string value) =>
        string.IsNullOrEmpty(value) ? "" : SiiIncludeResolver.NormalizePath(value);

    /// <summary>Parses one tuple value such as <c>(1.8, 2.0)</c> without touching other fields.</summary>
    static IReadOnlyList<double> ParseTuple(string raw) {
        var values = new List<double>();
        if (string.IsNullOrWhiteSpace(raw)) {
            return values;
        }
        string text = raw.Trim();
        if (text.Length >= 2 && text[0] == '(' && text[^1] == ')') {
            text = text.Substring(1, text.Length - 2);
        }
        foreach (string part in text.Split(',')) {
            if (SiiUnit.TryParseDouble(part.Trim(), out double parsed)) {
                values.Add(parsed);
            }
        }
        return values;
    }
}

/// <summary>Animation maps of a resolved vehicle chain, split by the def that owns each clip.</summary>
public sealed class Ets2VehicleAnimations {
    public Ets2AnimationSet? Cabin;
    public Ets2AnimationSet? Interior;
    public List<string> Warnings { get; } = new();

    /// <summary>Looks a clip up in the interior map first, then the cabin map.</summary>
    public string? GetClip(string key) => Interior?.GetClip(key) ?? Cabin?.GetClip(key);

    /// <summary>Animation binding by type fragment, interior first.</summary>
    public Ets2AnimationBinding? FindBinding(string typeFragment) =>
        Interior?.FindBinding(typeFragment) ?? Cabin?.FindBinding(typeFragment);

    public IReadOnlyList<Ets2WiperMode> WiperModes =>
        Interior is { WiperModes.Count: > 0 } ? Interior.WiperModes
        : Cabin is { WiperModes.Count: > 0 } ? Cabin.WiperModes
        : Array.Empty<Ets2WiperMode>();

    public float BlinkerDelay => Interior?.BlinkerDelay is > 0 ? Interior.BlinkerDelay : Cabin?.BlinkerDelay ?? 0.0f;

    public bool HasClips => (Interior?.HasClips ?? false) || (Cabin?.HasClips ?? false);
}
