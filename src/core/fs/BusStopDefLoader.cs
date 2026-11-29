using System;
using System.Globalization;
using BusDriver.Core;

namespace BusDriver.Core.fs;

public sealed class BusStopDefEntry {
    public string Name = "";
    public string ModelPmdPath = "";
    public string CollisionPmcPath = "";
    public float ModelOffset;
    public string ActivePlatePmdPath = "";
    public string InactivePlatePmdPath = "";
    public float CheckpointRadius;

    public bool IsInvisibleMarker =>
        Name.Contains("invisible", StringComparison.OrdinalIgnoreCase);

    public bool HasModel => HasPath(ModelPmdPath);
    public bool HasCollisionPmc => HasPath(CollisionPmcPath);

    /// <summary>
    /// Ground-sign plate used for a stop state. The map spawner builds the inactive variant by
    /// default and the route scene swaps in the active one (the orange stop area) only for the
    /// current target. A def that carries no inactive plate ("NOPLATE-*" and "A_invisible-route-*"
    /// only define an active plate) must stay plate-less until it is the target: probing the
    /// inactive state must never fall back to the active path, or every such stop wears the orange
    /// stop area for its whole lifetime (and keeps it after its service ends).
    /// </summary>
    public string ResolvePlatePmdPath(bool active) {
        if (active) {
            return HasPath(ActivePlatePmdPath) ? ActivePlatePmdPath : "";
        }
        return HasPath(InactivePlatePmdPath) ? InactivePlatePmdPath : "";
    }

    static bool HasPath(string path) =>
        !string.IsNullOrWhiteSpace(path) && path.IndexOf('/') >= 0;
}

/// <summary>Maps bus stop model indices to entries from bus_stop.def.</summary>
public static class BusStopDefLoader {
    static BusStopDefEntry[] _models = [];
    static bool _loaded;

    public static void EnsureLoaded() {
        if (_loaded) {
            return;
        }
        _loaded = true;

        try {
            var def = new DefReader("/def/world/bus_stop.def");
            if (!def.keys.TryGetValue("model_count", out var countText)) {
                return;
            }

            int count = int.Parse(countText, CultureInfo.InvariantCulture);
            _models = new BusStopDefEntry[count];
            for (int i = 0; i < count; i++) {
                if (!def.keys.TryGetValue("model" + i, out var line) || line == "\"\"") {
                    _models[i] = new BusStopDefEntry();
                    continue;
                }

                line = line.Trim().Trim('"').Trim();
                var parts = line.Split('|');
                _models[i] = new BusStopDefEntry {
                    Name = parts.Length > 0 ? parts[0].Trim() : "",
                    ModelPmdPath = parts.Length > 1 ? parts[1].Trim() : "",
                    CollisionPmcPath = parts.Length > 2 ? parts[2].Trim() : "",
                    ModelOffset = parts.Length > 3 ? ParseDefFloat(parts[3]) : 0f,
                    ActivePlatePmdPath = parts.Length > 4 ? parts[4].Trim() : "",
                    InactivePlatePmdPath = parts.Length > 5 ? parts[5].Trim() : "",
                    CheckpointRadius = parts.Length > 6 ? ParseDefFloat(parts[6]) : 0f,
                };
            }
        } catch (Exception e) {
            CoreLog.Warn($"bus_stop.def load failed: {e.Message}");
        }
    }

    public static BusStopDefEntry? GetModel(ushort stopNum) {
        EnsureLoaded();
        if (stopNum >= _models.Length) {
            return null;
        }
        return _models[stopNum];
    }

    static float ParseDefFloat(string text) {
        text = text.Trim();
        if (text.Length == 0) {
            return 0f;
        }
        if (float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value)) {
            return value;
        }
        return float.TryParse(text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            ? value
            : 0f;
    }
}
