using System;
using System.Globalization;
using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver.Core.world;

/// <summary>
/// Parses <c>def/world/vegetation.def</c> (47 model paths / 31 schemes in the shipped data), with the
/// same rules as the original loader:
/// <list type="bullet">
/// <item><c>model_count</c> / <c>model%u</c> — quoted PMD path per model.</item>
/// <item><c>scheme_count</c> / <c>scheme%d</c> — pipe-separated 9-field string, skipped when the
/// field count is not exactly 9; model indices outside the model table fall back to 0; booleans
/// only accept the literal lowercase <c>true</c>.</item>
/// </list>
/// </summary>
public static class VegetationDefLoader {
    static readonly VegetationDef Empty = new();
    static VegetationDef _def = Empty;
    static bool[] _schemeValid = [];
    static bool _loaded;

    /// <summary>Parsed def, never null (empty when the def could not be loaded).</summary>
    public static VegetationDef Def {
        get {
            EnsureLoaded();
            return _def;
        }
    }

    /// <summary>Loads the def once (idempotent); failures are logged and leave an empty table.</summary>
    public static void EnsureLoaded() {
        if (_loaded) {
            return;
        }

        _loaded = true;
        try {
            var reader = new DefReader("/def/world/vegetation.def");
            Parse(reader);
        } catch (Exception e) {
            CoreLog.Error($"[vegetation.def] 读取失败: {e.Message}");
            _def = Empty;
            _schemeValid = [];
        }
    }

    /// <summary>Scheme for a serialized <c>tree</c> value; null for 0xFFFF / out of range / invalid.</summary>
    public static VegetationScheme? GetScheme(ushort tree) {
        EnsureLoaded();
        if (tree == 0xFFFF || tree >= _def.Schemes.Length || tree >= _schemeValid.Length || !_schemeValid[tree]) {
            return null;
        }

        return _def.Schemes[tree];
    }

    /// <summary>PMD path for a vegetation model index; null when out of range or missing.</summary>
    public static string? GetModelPath(int modelIndex) {
        EnsureLoaded();
        if (modelIndex < 0 || modelIndex >= _def.Models.Length) {
            return null;
        }

        string path = _def.Models[modelIndex].Path;
        return string.IsNullOrEmpty(path) ? null : path;
    }

    static void Parse(DefReader reader) {
        int modelCount = ReadInt(reader, "model_count");
        var models = new VegetationModelDef[modelCount];
        for (int i = 0; i < modelCount; i++) {
            var model = new VegetationModelDef();
            if (reader.keys.TryGetValue("model" + i, out string? value) && value != null) {
                model.Path = value.Trim().Trim('"').Trim();
            }

            models[i] = model;
        }

        int schemeCount = ReadInt(reader, "scheme_count");
        var schemes = new VegetationScheme[schemeCount];
        var valid = new bool[schemeCount];
        for (int s = 0; s < schemeCount; s++) {
            if (!reader.keys.TryGetValue("scheme" + s, out string? value) || string.IsNullOrWhiteSpace(value)) {
                CoreLog.Warn($"[vegetation.def] scheme{s} 缺失，跳过");
                continue;
            }

            VegetationScheme? scheme = ParseScheme(s, value, modelCount);
            if (scheme == null) {
                continue;
            }

            schemes[s] = scheme;
            valid[s] = true;
        }

        _def = new VegetationDef { Models = models, Schemes = schemes };
        _schemeValid = valid;
    }

    static VegetationScheme? ParseScheme(int index, string value, int modelCount) {
        string trimmed = value.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"') {
            trimmed = trimmed[1..^1];
        }

        string[] fields = trimmed.Split('|');
        if (fields.Length != 9) {
            CoreLog.Warn($"[vegetation.def] scheme{index} 有 {fields.Length} 个字段（应为 9），跳过");
            return null;
        }

        var scheme = new VegetationScheme { Name = fields[0].Trim() };

        string[] modelTokens = fields[1].Trim().Split('-');
        var modelIndices = new int[modelTokens.Length];
        for (int k = 0; k < modelTokens.Length; k++) {
            // The original uses strtol(): an unparsable / empty token becomes 0.
            int modelIndex = 0;
            if (!int.TryParse(modelTokens[k].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out modelIndex)) {
                modelIndex = 0;
            }

            if (modelCount > 0 && (modelIndex < 0 || modelIndex >= modelCount)) {
                CoreLog.Warn($"[vegetation.def] scheme{index} 模型索引 {modelIndex} 越界（上限 {modelCount}），回退为 0");
                modelIndex = 0;
            }

            modelIndices[k] = modelIndex;
        }

        scheme.ModelIndices = modelIndices;
        scheme.RoadOffMin = ParseFloat(fields[2]);
        scheme.RoadOffMax = ParseFloat(fields[3]);
        scheme.WrapSize = ParseFloat(fields[4]);
        scheme.Variation = fields[5].Trim() == "true";
        scheme.Shadows = fields[6].Trim() == "true";
        scheme.Collide = fields[7].Trim() == "true";
        scheme.Sort = fields[8].Trim() == "true";
        return scheme;
    }

    static int ReadInt(DefReader reader, string key) {
        if (!reader.keys.TryGetValue(key, out string? value) || value == null) {
            return 0;
        }

        return int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int result)
            ? result
            : 0;
    }

    static float ParseFloat(string value) {
        // atof() semantics: unparsable text becomes 0.
        return float.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float result)
            ? result
            : 0f;
    }
}
