using System;
using BusDriver.Core;

namespace BusDriver.Core.fs;

public sealed class ModelDefEntry {
    public bool Enabled;
    public string PmdPath = "";
    public int DistanceType;
}

public static class ModelDefLoader {
    static ModelDefEntry[] _models = [];
    static bool _loaded;

    public static void EnsureLoaded() {
        if (_loaded) {
            return;
        }
        _loaded = true;

        var def = new DefReader("/def/world/model.def");
        if (!def.keys.TryGetValue("model_count", out var temp)) {
            return;
        }

        int count = int.Parse(temp);
        _models = new ModelDefEntry[count];
        for (int i = 0; i < count; i++) {
            if (!def.keys.TryGetValue("model" + i, out temp) || temp == "\"\"") {
                _models[i] = new ModelDefEntry();
                continue;
            }

            temp = temp.Trim().Trim('"').Trim();
            var parts = temp.Split('|');
            if (parts.Length < 2) {
                _models[i] = new ModelDefEntry();
                continue;
            }

            _models[i] = new ModelDefEntry {
                Enabled = parts[0].Trim().Equals("true", StringComparison.OrdinalIgnoreCase),
                PmdPath = parts[1].Trim(),
                DistanceType = parts.Length > 2 && int.TryParse(parts[2].Trim(), out int dist) ? dist : 0,
            };
        }
    }

    public static ModelDefEntry? GetModel(uint modelNum) {
        EnsureLoaded();
        if (modelNum >= _models.Length) {
            return null;
        }

        var entry = _models[modelNum];
        if (!entry.Enabled || string.IsNullOrWhiteSpace(entry.PmdPath)) {
            return null;
        }
        return entry;
    }
}
