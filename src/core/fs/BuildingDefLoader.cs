using System;
using System.Globalization;
using BusDriver.Core;

namespace BusDriver.Core.fs;

public sealed class BuildingDefEntry {
    public bool Enabled;
    public string PmdPath = "";
    public int LookIndex;
    public float Width;
    public float Depth;
}

/// <summary>Maps building model indices to PMD paths from building.def.</summary>
public static class BuildingDefLoader {
    static BuildingDefEntry[] _models = [];
    static bool _loaded;

    public static bool HasCatalog {
        get {
            EnsureLoaded();
            foreach (var entry in _models) {
                if (entry.Enabled) {
                    return true;
                }
            }
            return false;
        }
    }

    public static void EnsureLoaded() {
        if (_loaded) {
            return;
        }
        _loaded = true;

        try {
            var def = new DefReader("/def/world/building.def");
            if (def.keys.TryGetValue("model_count", out var temp)) {
                LoadFromDef(def, int.Parse(temp), "model");
            }
        } catch (Exception e) {
            CoreLog.Warn($"building.def load failed: {e.Message}");
        }
    }

    static void LoadFromDef(DefReader def, int count, string prefix) {
        _models = new BuildingDefEntry[count];
        for (int i = 0; i < count; i++) {
            if (!def.keys.TryGetValue(prefix + i, out var temp) || temp == "\"\"") {
                _models[i] = new BuildingDefEntry();
                continue;
            }

            temp = temp.Trim().Trim('"').Trim();
            var parts = temp.Split('|');
            string pmd = parts[0].Trim();
            int look = 0;
            float width = 0f;
            float depth = 0f;
            if (parts.Length > 1 && int.TryParse(parts[1].Trim(), out int parsedLook)) {
                look = parsedLook;
            }
            if (parts.Length > 2) {
                _ = float.TryParse(parts[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out width);
            }
            if (parts.Length > 3) {
                _ = float.TryParse(parts[3].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out depth);
            }

            _models[i] = new BuildingDefEntry {
                Enabled = IsValidPmdPath(pmd),
                PmdPath = pmd,
                LookIndex = look,
                Width = width,
                Depth = depth,
            };
        }
    }

    public static BuildingDefEntry? GetModel(byte modelNum) {
        EnsureLoaded();
        if (modelNum >= _models.Length) {
            return null;
        }

        var entry = _models[modelNum];
        if (!entry.Enabled) {
            return null;
        }
        return entry;
    }

    public static bool IsValidPmdPath(string? path) {
        if (string.IsNullOrWhiteSpace(path)) {
            return false;
        }
        return path.Contains('/') && path.EndsWith(".pmd", StringComparison.OrdinalIgnoreCase);
    }
}
