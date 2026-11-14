using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using BusDriver.Core;

namespace BusDriver.Core.fs;

/// <summary>
/// A parsed <c>.mat</c> material instance.
///
/// <para>Full schema as shipped with the game (see docs/material-port-research.md):
/// <c>material</c>, <c>texture[i]</c>/<c>texture</c>, <c>texture_name[i]</c>, <c>normalmap[i]</c>,
/// <c>ambient/diffuse/specular/env_factor</c>, <c>shininess</c>, <c>tint/tint_opacity</c>,
/// <c>matter</c>, <c>aux[0..3]</c>, <c>queue_bias</c>, <c>alpha_ref</c>.</para>
/// </summary>
public class MatFile {
    /// <summary>Game-relative path of this material.</summary>
    public string matPath;
    /// <summary>Raw effect/shader name from the <c>material</c> key, e.g. <c>bus.dif_spec.add.env.fx</c>.</summary>
    public string shader = "";
    /// <summary>Texture <c>.tobj</c> paths in slot order.</summary>
    public string[] texturePaths = [];
    /// <summary>Optional explicit semantic names from <c>texture_name[i]</c> (e.g. <c>texture_base</c>).</summary>
    public string[] textureNames = [];
    /// <summary>Normal-map <c>.tobj</c> paths from <c>normalmap[i]</c>.</summary>
    public string[] normalMapPaths = [];
    public TobjFile[] tobjs = [];
    public TobjFile[] normalMapTobjs = [];
    /// <summary><c>aux[0..3]</c>; each entry may be 2–4 floats, or null when absent.</summary>
    public float[]?[] aux = new float[]?[4];
    public float[]? ambient;
    public float[]? diffuse;
    public float[]? specular;
    public float[]? env_factor;
    /// <summary>Blinn-Phong specular exponent. May be fractional (dataset contains <c>4.0001</c>).</summary>
    public float shininess = 100f;
    public float tint_opacity = 0.5f;
    public float[]? tint;
    /// <summary>Render-queue bias used by decals/projections (18 materials in the dataset).</summary>
    public int? queue_bias;
    /// <summary>Optional alpha-test override (1 material in the dataset: vegetation 0.5).</summary>
    public float? alpha_ref;
    /// <summary>Terrain/ground material class (see <c>material.db</c>), e.g. <c>road</c>/<c>grass</c>.</summary>
    public string? matter;
    /// <summary>
    /// SCS <c>eut2</c> lighting flag (0 or 1): when 1 the lit term also receives scene ambient.
    /// Scania TDS surface materials set 1 for most body parts, 0 for glass/decals/paint.
    /// </summary>
    public float add_ambient;
    /// <summary>
    /// SCS <c>eut2</c> reflection flag (0 or 1). Every Scania TDS automat ships 0, so the ported
    /// shader only adds the baked environment cubemap when <c>env_factor</c> is non-zero.
    /// </summary>
    public float reflection;

    /// <summary>
    /// Parses a material. <paramref name="loadTextures"/> = false parses paths/parameters only
    /// (used by offline coverage tools that must not decode megabytes of DDS data).
    /// </summary>
    public MatFile(string path, bool loadTextures = true) {
        matPath = GamePaths.NormalizeRelativePath(path);
        DefReader reader;
        try {
            reader = new DefReader(matPath);
        } catch (FileNotFoundException e) {
            CoreLog.Error("[fs] Unable to open file for reading. (" + matPath + ") |" + e);
            throw;
        }

        if (!reader.keys.TryGetValue("material", out var temp)) {
            CoreLog.Error("[material] Can not open '" + matPath + "'");
            return;
        }
        shader = Unquote(temp);

        // texture[i] slot list (contiguous from 0), falling back to the single "texture" key.
        var tobjPaths = new List<string>(3);
        for (int i = 0; reader.keys.ContainsKey("texture[" + i + "]"); i++) {
            if (reader.keys.TryGetValue("texture[" + i + "]", out temp)) {
                tobjPaths.Add(ResolveTexturePath(Unquote(temp)));
            }
        }
        if (tobjPaths.Count < 1 && reader.keys.TryGetValue("texture", out temp)) {
            tobjPaths.Add(ResolveTexturePath(Unquote(temp)));
        }
        texturePaths = [.. tobjPaths];

        // texture_name[i] overrides the semantic slot name (23 materials in the dataset).
        var names = new List<string>(3);
        for (int i = 0; reader.keys.ContainsKey("texture_name[" + i + "]"); i++) {
            if (reader.keys.TryGetValue("texture_name[" + i + "]", out temp)) {
                names.Add(Unquote(temp));
            }
        }
        textureNames = [.. names];

        // normalmap[i] (2 materials in the dataset).
        var normalPaths = new List<string>(1);
        for (int i = 0; reader.keys.ContainsKey("normalmap[" + i + "]"); i++) {
            if (reader.keys.TryGetValue("normalmap[" + i + "]", out temp)) {
                normalPaths.Add(ResolveTexturePath(Unquote(temp)));
            }
        }
        normalMapPaths = [.. normalPaths];

        if (reader.keys.TryGetValue("ambient", out temp)) ambient = ParseFloats(temp, 3);
        if (reader.keys.TryGetValue("diffuse", out temp)) diffuse = ParseFloats(temp, 3);
        if (reader.keys.TryGetValue("specular", out temp)) specular = ParseFloats(temp, 3);
        if (reader.keys.TryGetValue("env_factor", out temp)) env_factor = ParseFloats(temp, 3);
        if (reader.keys.TryGetValue("tint", out temp)) tint = ParseFloats(temp, 3);
        if (reader.keys.TryGetValue("shininess", out temp)) shininess = ParseFloat(temp, 100f);
        if (reader.keys.TryGetValue("tint_opacity", out temp)) tint_opacity = ParseFloat(temp, 0.5f);
        if (reader.keys.TryGetValue("queue_bias", out temp)) queue_bias = (int)ParseFloat(temp, 0f);
        if (reader.keys.TryGetValue("alpha_ref", out temp)) alpha_ref = ParseFloat(temp, 0f);
        if (reader.keys.TryGetValue("matter", out temp)) matter = Unquote(temp);
        if (reader.keys.TryGetValue("add_ambient", out temp)) add_ambient = ParseFloat(temp, 0f);
        if (reader.keys.TryGetValue("reflection", out temp)) reflection = ParseFloat(temp, 0f);
        for (int i = 0; i < aux.Length; i++) {
            if (reader.keys.TryGetValue("aux[" + i + "]", out temp)) {
                aux[i] = ParseFloats(temp, 0);
            }
        }

        if (loadTextures && texturePaths.Length > 0) {
            tobjs = new TobjFile[texturePaths.Length];
            for (int i = 0; i < texturePaths.Length; i++) {
                tobjs[i] = Cache.LoadTobj(texturePaths[i]);
            }
        }
        if (loadTextures && normalMapPaths.Length > 0) {
            normalMapTobjs = new TobjFile[normalMapPaths.Length];
            for (int i = 0; i < normalMapPaths.Length; i++) {
                normalMapTobjs[i] = Cache.LoadTobj(normalMapPaths[i]);
            }
        }
    }

    /// <summary>Resolves a texture reference the same way the engine does: absolute game path, or relative to this .mat.</summary>
    string ResolveTexturePath(string texturePath) {
        if (string.IsNullOrEmpty(texturePath)) {
            return texturePath;
        }
        if (texturePath.IndexOf('/') < 0) {
            string matDir = matPath.Contains('/') ? matPath[..(matPath.LastIndexOf('/') + 1)] : "";
            return GamePaths.NormalizeRelativePath(matDir + texturePath);
        }
        return GamePaths.NormalizeRelativePath(texturePath);
    }

    static string Unquote(string value) {
        value = value.Trim();
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"') {
            return value[1..^1];
        }
        // Some values look like: "name" { ... } (same-line body); keep only the quoted part.
        int first = value.IndexOf('"');
        int last = value.LastIndexOf('"');
        if (first >= 0 && last > first) {
            return value[(first + 1)..last];
        }
        return value;
    }

    static float ParseFloat(string value, float fallback) {
        return float.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed)
            ? parsed
            : fallback;
    }

    /// <summary>Parses <c>{ a, b, c }</c> (or trailing/leading variants) into floats. <paramref name="expected"/> 0 = any count.</summary>
    static float[]? ParseFloats(string value, int expected) {
        int start = value.IndexOf('{');
        int end = value.IndexOf('}');
        if (start < 0 || end <= start) {
            return null;
        }
        string[] parts = value[(start + 1)..end].Split(',');
        var result = new List<float>(parts.Length);
        foreach (string part in parts) {
            if (float.TryParse(part.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed)) {
                result.Add(parsed);
            }
        }
        if (expected > 0 && result.Count < expected) {
            return null;
        }
        return result.Count > 0 ? [.. result] : null;
    }
}
