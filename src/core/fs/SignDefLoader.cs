using System;
using System.Collections.Generic;

namespace BusDriver.Core.fs;

/// <summary>
/// One row of <c>/def/world/sign.def</c>. Sign rows serve double duty in Bus Driver: they
/// describe road-side boards *and* street furniture (lamps, barrels, benches, bollards, ...),
/// because the map stores both through the same per-road <c>SignData</c> list.
/// </summary>
public sealed class SignDefEntry {
    public uint SignNum;

    /// <summary>
    /// First column: <c>-1</c> = common text board, <c>0</c> = no navigation board,
    /// <c>1..3</c> = number of navigation boards. The value selects which of the three
    /// per-instance board sub-records are meaningful.
    /// </summary>
    public int BoardKind;

    /// <summary>Second column: the model can be knocked over / falls down.</summary>
    public bool Fall;

    /// <summary>Third column: short-distance object (loaded only when close).</summary>
    public bool Short;

    /// <summary>Ground decal material base name (e.g. <c>lamp1</c> → <c>/material/decal/lamp1.mat</c>), or empty.</summary>
    public string DecalMaterial = "";

    /// <summary>Ground decal size, three floats from the <c>size_x-size_y-size_z</c> column.</summary>
    public float[] DecalSize = [];

    /// <summary>Ground decal offset, two floats from the <c>off_x-off_z</c> column.</summary>
    public float[] DecalOffset = [];

    public string ModelPath = "";

    /// <summary>Last column: <c>nocollide</c> when the model has no collision.</summary>
    public bool NoCollide;

    /// <summary>
    /// Game-relative path of the collision mesh. The original derives it from the model path by
    /// swapping the <c>.pmd</c> extension for <c>.pmc</c>; it is skipped entirely for
    /// <see cref="NoCollide"/> entries.
    /// </summary>
    public string CollisionPath =>
        string.IsNullOrEmpty(ModelPath) || NoCollide
            ? ""
            : ModelPath.Replace(".pmd", ".pmc", StringComparison.OrdinalIgnoreCase);

    /// <summary>Game-relative path of the lamp ground decal material (<c>/material/decal/&lt;name&gt;.mat</c>).</summary>
    public string DecalMatPath =>
        string.IsNullOrEmpty(DecalMaterial) ? "" : "/material/decal/" + DecalMaterial + ".mat";
}

public static class SignDefLoader {
    static SignDefEntry[] _signs = [];
    static bool _loaded;

    /// <summary>Sign indices used for the map's random street-furniture placement.</summary>
    public static IReadOnlyList<uint> RandomSigns {
        get {
            EnsureLoaded();
            return _randomSigns;
        }
    }
    static uint[] _randomSigns = [];

    public static void EnsureLoaded() {
        if (_loaded) {
            return;
        }
        _loaded = true;

        var def = new DefReader("/def/world/sign.def");
        if (!def.keys.TryGetValue("sign_count", out var temp)) {
            return;
        }

        int count = int.Parse(temp);
        _signs = new SignDefEntry[count];
        for (int i = 0; i < count; i++) {
            var entry = new SignDefEntry { SignNum = (uint)i };
            _signs[i] = entry;
            if (!def.keys.TryGetValue("sign" + i, out temp) || temp == "\"\"") {
                continue;
            }

            temp = temp.Trim().Trim('"').Trim();
            var parts = temp.Split('|');
            if (parts.Length < 8) {
                CoreLog.Warn($"[sign.def] sign{i} 字段不足({parts.Length})");
                continue;
            }

            entry.BoardKind = int.Parse(parts[0].Trim());
            entry.Fall = bool.Parse(parts[1].Trim());
            entry.Short = bool.Parse(parts[2].Trim());
            entry.DecalMaterial = parts[3].Trim() == "-" ? "" : parts[3].Trim();
            if (entry.DecalMaterial.Length > 0) {
                entry.DecalSize = ParseFloats(parts[4], '-');
                entry.DecalOffset = ParseFloats(parts[5], '-');
            }
            entry.ModelPath = parts[6].Trim();
            entry.NoCollide = parts[7].Trim().Contains("nocollide", StringComparison.OrdinalIgnoreCase);
        }

        if (def.keys.TryGetValue("random_signs", out temp)) {
            var tokens = temp.Trim().Trim('"').Split('-', StringSplitOptions.RemoveEmptyEntries);
            var random = new List<uint>(tokens.Length);
            foreach (string token in tokens) {
                if (uint.TryParse(token.Trim(), out uint value)) {
                    random.Add(value);
                }
            }
            _randomSigns = random.ToArray();
        }
    }

    public static int Count {
        get {
            EnsureLoaded();
            return _signs.Length;
        }
    }

    public static SignDefEntry? GetSign(uint signNum) {
        EnsureLoaded();
        return signNum < _signs.Length ? _signs[signNum] : null;
    }

    static float[] ParseFloats(string text, char separator) {
        var tokens = text.Split(separator, StringSplitOptions.RemoveEmptyEntries);
        var values = new float[tokens.Length];
        for (int i = 0; i < tokens.Length; i++) {
            if (!float.TryParse(tokens[i].Trim(), out values[i])) {
                values[i] = 0f;
            }
        }
        return values;
    }
}
