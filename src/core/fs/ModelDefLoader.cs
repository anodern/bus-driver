using System;
using BusDriver.Core;

namespace BusDriver.Core.fs;

public sealed class ModelDefEntry {
    /// <summary>Index of this entry in <c>model.def</c> (the number MBD records reference).</summary>
    public uint ModelNum;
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
                _models[i] = new ModelDefEntry { ModelNum = (uint)i };
                continue;
            }

            temp = temp.Trim().Trim('"').Trim();
            var parts = temp.Split('|');
            if (parts.Length < 2) {
                _models[i] = new ModelDefEntry { ModelNum = (uint)i };
                continue;
            }

            _models[i] = new ModelDefEntry {
                ModelNum = (uint)i,
                Enabled = parts[0].Trim().Equals("true", StringComparison.OrdinalIgnoreCase),
                PmdPath = parts[1].Trim(),
                DistanceType = parts.Length > 2 && int.TryParse(parts[2].Trim(), out int dist) ? dist : 0,
            };
        }
    }

    /// <summary>Number of entries in <c>model.def</c>.</summary>
    public static int Count {
        get {
            EnsureLoaded();
            return _models.Length;
        }
    }

    /// <summary>Entry by index, without the enable check of <see cref="GetModel"/>.</summary>
    public static ModelDefEntry? GetEntry(int modelNum) {
        EnsureLoaded();
        return modelNum >= 0 && modelNum < _models.Length ? _models[modelNum] : null;
    }

    /// <summary>
    /// Reverse lookup by PMD path. Used by the mover route, whose <c>mover.def</c> names a PMD that may
    /// or may not also appear in <c>model.def</c>.
    /// </summary>
    public static ModelDefEntry? FindByPmd(string pmdPath) {
        if (string.IsNullOrWhiteSpace(pmdPath)) {
            return null;
        }

        string normalized = GamePaths.NormalizeRelativePath(pmdPath);
        EnsureLoaded();
        foreach (ModelDefEntry entry in _models) {
            if (entry.Enabled && string.Equals(
                    GamePaths.NormalizeRelativePath(entry.PmdPath), normalized, StringComparison.OrdinalIgnoreCase)) {
                return entry;
            }
        }
        return null;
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
