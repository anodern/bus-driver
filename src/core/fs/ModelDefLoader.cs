using System;
using BusDriver.Core;

namespace BusDriver.Core.fs;

public sealed class ModelDefEntry {
    /// <summary>Index of this entry in <c>model.def</c> (the number MBD records reference).</summary>
    public uint ModelNum;

    /// <summary>
    /// The leading <c>use</c> column of <c>model.def</c>. Purely informational: it does not gate
    /// spawning, because the shipped map places origins that reference entries marked <c>false</c>
    /// (e.g. model 26, <c>/model/plaza/corner2_parking.pmd</c>, at origin 2438) and the original
    /// engine still builds them.
    /// </summary>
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

        // 未挂载 base（纯内存 fixture / 无头只读测试）时视为 0 条，避免 DefReader 抛 FileNotFoundException；
        // 真正需要 model.def 的调用方仍会在解析到 Model 时因缺少条目失败。
        if (!GamePaths.Vfs.Exists("def/world/model.def")) {
            return;
        }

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
    /// or may not also appear in <c>model.def</c>. The <c>use</c> column is ignored: an explicit PMD
    /// reference always wins.
    /// </summary>
    public static ModelDefEntry? FindByPmd(string pmdPath) {
        if (string.IsNullOrWhiteSpace(pmdPath)) {
            return null;
        }

        string normalized = GamePaths.NormalizeRelativePath(pmdPath);
        EnsureLoaded();
        foreach (ModelDefEntry entry in _models) {
            if (!string.IsNullOrWhiteSpace(entry.PmdPath) && string.Equals(
                    GamePaths.NormalizeRelativePath(entry.PmdPath), normalized, StringComparison.OrdinalIgnoreCase)) {
                return entry;
            }
        }
        return null;
    }

    /// <summary>
    /// Entry used to build an explicitly placed model (MBD <c>Model</c> / <c>MissionModel</c> /
    /// <c>AnimatedModel</c> origins). Only a missing path makes an entry unusable; see
    /// <see cref="ModelDefEntry.Enabled"/> for why the <c>use</c> column is not consulted.
    /// </summary>
    public static ModelDefEntry? GetModel(uint modelNum) {
        EnsureLoaded();
        if (modelNum >= _models.Length) {
            return null;
        }

        var entry = _models[modelNum];
        if (string.IsNullOrWhiteSpace(entry.PmdPath)) {
            return null;
        }
        return entry;
    }
}
