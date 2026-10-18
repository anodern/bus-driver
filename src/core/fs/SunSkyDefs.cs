using System;
using System.Collections.Generic;
using System.Globalization;
using BusDriver.Core;

namespace BusDriver.Core.fs;

/// <summary>One entry of <c>/def/sun_data.def</c> (37 entries in the shipped data).</summary>
public sealed class SunDef {
    public int Index;
    public string Name = "";
    /// <summary>Ambient colour (0–255+; values above 255 are intentional over-bright values).</summary>
    public int[] Ambient = [0, 0, 0];
    /// <summary>Diffuse (sun) colour, 0–255+ (up to 409 in the shipped data).</summary>
    public int[] Diffuse = [0, 0, 0];
    /// <summary>Specular colour, 0–255+ (90–300 in the shipped data).</summary>
    public int[] Specular = [0, 0, 0];
    /// <summary>Environment/reflection tint, 0–255+ (59–331 in the shipped data).</summary>
    public int[] Environment = [255, 255, 255];
    public int[] SkyboxColor = [255, 255, 255];
    /// <summary>World-space light propagation direction, not normalized (e.g. <c>0 -0.95 -1</c>).</summary>
    public float[] Direction = [0f, -1f, 0f];
    public bool Lamps;
    public bool Night;
    public string? SunModel;
}

/// <summary>One entry of <c>/def/sky_data.def</c> (14 entries in the shipped data).</summary>
public sealed class SkyDef {
    public int Index;
    public string Name = "";
    /// <summary>Skybox side texture (<c>.tobj</c> relative to <see cref="SunSkyDatabase.SkyboxPrefix"/>).</summary>
    public string? SideTexture;
    /// <summary>Skybox top texture.</summary>
    public string? TopTexture;
    /// <summary>Fog colour, 0–255.</summary>
    public int[] FogColor = [0, 0, 0];
    /// <summary>Square-exponential fog density used by the original shaders (<c>exp(-(density·d)²)</c>).</summary>
    public float FogDensity;
    public bool Rain;
    public bool Snow;
}

/// <summary>
/// Lazily parsed <c>sun_data.def</c>/<c>sky_data.def</c> tables (engine-independent).
///
/// <para>Format (single-line records, <c>|</c>-separated):
/// <c>sunN: "name | ambient | diffuse | specular | environment | skybox colour | sun direction | lamps | night | sun model"</c>
/// and
/// <c>skyNN: "name | side tobj | top tobj | fog rgb | fog density | rain | snow"</c>.</para>
/// </summary>
public static class SunSkyDatabase {
    /// <summary>Diagnostic message from the last load attempt (empty on success).</summary>
    public static string LastError { get; private set; } = "";

    static SunDef[]? _suns;
    static SkyDef[]? _skies;
    static string _skyboxPrefix = "/model/skybox/";

    public static string SkyboxPrefix => _skyboxPrefix;
    public static IReadOnlyList<SunDef> Suns => _suns ??= LoadSuns();
    public static IReadOnlyList<SkyDef> Skies => _skies ??= LoadSkies();

    public static void Reload() {
        _suns = null;
        _skies = null;
        LastError = "";
    }

    public static bool TryGetSun(int index, out SunDef sun) {
        var suns = Suns;
        if (index >= 0 && index < suns.Count) {
            sun = suns[index];
            return true;
        }
        sun = new SunDef();
        return false;
    }

    public static bool TryGetSky(int index, out SkyDef sky) {
        var skies = Skies;
        if (index >= 0 && index < skies.Count) {
            sky = skies[index];
            return true;
        }
        sky = new SkyDef();
        return false;
    }

    static SunDef[] LoadSuns() {
        var list = new List<SunDef>();
        try {
            var reader = new DefReader("/def/sun_data.def");
            for (int i = 0; reader.keys.TryGetValue("sun" + i, out string? raw); i++) {
                if (TryParseSun(i, raw, out SunDef sun)) {
                    list.Add(sun);
                }
            }
        } catch (Exception e) {
            LastError = "sun_data.def: " + e.Message;
        }
        return [.. list];
    }

    static SkyDef[] LoadSkies() {
        var list = new List<SkyDef>();
        try {
            var reader = new DefReader("/def/sky_data.def");
            if (reader.keys.TryGetValue("skybox_prefix", out string? prefix)) {
                _skyboxPrefix = Unquote(prefix);
            }
            for (int i = 0; reader.keys.TryGetValue("sky" + i.ToString("00", CultureInfo.InvariantCulture), out string? raw); i++) {
                if (TryParseSky(i, raw, out SkyDef sky)) {
                    list.Add(sky);
                }
            }
        } catch (Exception e) {
            LastError = "sky_data.def: " + e.Message;
        }
        return [.. list];
    }

    static bool TryParseSun(int index, string? raw, out SunDef sun) {
        sun = new SunDef { Index = index };
        if (string.IsNullOrWhiteSpace(raw)) {
            return false;
        }
        string[] columns = SplitColumns(raw);
        if (columns.Length < 9) {
            return false;
        }
        sun.Name = columns[0];
        sun.Ambient = ParseInts(columns[1], 3) ?? sun.Ambient;
        sun.Diffuse = ParseInts(columns[2], 3) ?? sun.Diffuse;
        sun.Specular = ParseInts(columns[3], 3) ?? sun.Specular;
        sun.Environment = ParseInts(columns[4], 3) ?? sun.Environment;
        sun.SkyboxColor = ParseInts(columns[5], 3) ?? sun.SkyboxColor;
        sun.Direction = ParseFloats(columns[6], 3) ?? sun.Direction;
        sun.Lamps = ParseBool(columns[7]);
        sun.Night = ParseBool(columns[8]);
        if (columns.Length > 9 && columns[9].Length > 0) {
            sun.SunModel = columns[9];
        }
        return true;
    }

    static bool TryParseSky(int index, string? raw, out SkyDef sky) {
        sky = new SkyDef { Index = index };
        if (string.IsNullOrWhiteSpace(raw)) {
            return false;
        }
        string[] columns = SplitColumns(raw);
        if (columns.Length < 6) {
            return false;
        }
        sky.Name = columns[0];
        sky.SideTexture = NullIfEmpty(columns[1]);
        sky.TopTexture = NullIfEmpty(columns[2]);
        sky.FogColor = ParseInts(columns[3], 3) ?? sky.FogColor;
        sky.FogDensity = ParseFloats(columns[4], 1) is { Length: > 0 } density ? density[0] : 0f;
        sky.Rain = ParseBool(columns[5]);
        sky.Snow = columns.Length > 6 && ParseBool(columns[6]);
        return true;
    }

    static string[] SplitColumns(string raw) {
        string value = Unquote(raw);
        string[] parts = value.Split('|');
        var columns = new string[parts.Length];
        for (int i = 0; i < parts.Length; i++) {
            columns[i] = parts[i].Trim();
            if (columns[i].EndsWith('"')) {
                columns[i] = columns[i][..^1].Trim();
            }
        }
        return columns;
    }

    static string Unquote(string value) {
        value = value.Trim();
        int first = value.IndexOf('"');
        int last = value.LastIndexOf('"');
        if (first >= 0 && last > first) {
            return value[(first + 1)..last];
        }
        return value;
    }

    static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;

    static int[]? ParseInts(string value, int count) {
        string[] parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < count) {
            return null;
        }
        var result = new int[count];
        for (int i = 0; i < count; i++) {
            if (!int.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out result[i])) {
                return null;
            }
        }
        return result;
    }

    static float[]? ParseFloats(string value, int count) {
        string[] parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < count) {
            return null;
        }
        var result = new float[count];
        for (int i = 0; i < count; i++) {
            if (!float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out result[i])) {
                return null;
            }
        }
        return result;
    }

    static bool ParseBool(string value) {
        return value.Trim().ToLowerInvariant() switch {
            "true" or "t" or "1" => true,
            _ => false,
        };
    }
}
