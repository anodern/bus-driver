using System;
using BusDriver.Core;

namespace BusDriver.Core.fs;

public sealed class PrefabDefEntry {
    public bool Enabled;
    public string PmdPath = "";
}

public static class PrefabDefLoader {
    static PrefabDefEntry[] _prefabs = [];
    static bool _loaded;

    public static void EnsureLoaded() {
        if (_loaded) {
            return;
        }
        _loaded = true;

        var def = new DefReader("/def/world/prefab.def");
        if (!def.keys.TryGetValue("prefab_count", out var temp)) {
            return;
        }

        int count = int.Parse(temp);
        _prefabs = new PrefabDefEntry[count];
        for (int i = 0; i < count; i++) {
            if (!def.keys.TryGetValue("prefab" + i, out temp) || temp == "\"\"") {
                _prefabs[i] = new PrefabDefEntry();
                continue;
            }

            temp = temp.Trim().Trim('"').Trim();
            _prefabs[i] = new PrefabDefEntry {
                Enabled = !string.IsNullOrWhiteSpace(temp),
                PmdPath = temp,
            };
        }
    }

    public static PrefabDefEntry? GetPrefab(uint prefabNum) {
        EnsureLoaded();
        if (prefabNum >= _prefabs.Length) {
            return null;
        }

        var entry = _prefabs[prefabNum];
        if (!entry.Enabled || string.IsNullOrWhiteSpace(entry.PmdPath)) {
            return null;
        }
        return entry;
    }

    public static int Count {
        get {
            EnsureLoaded();
            return _prefabs.Length;
        }
    }
}
