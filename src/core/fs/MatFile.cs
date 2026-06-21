using System;
using System.Collections.Generic;
using System.IO;
using BusDriver.Core;

namespace BusDriver.Core.fs;

public class MatFile {
    public string matPath;
    public string shader = "";
    public string[] texturePaths = [];
    public TobjFile[] tobjs = [];
    public float[]? ambient;
    public float[]? diffuse;
    public float[]? specular;
    public float[]? env_factor;
    public long shininess = 100;
    public float tint_opacity = 0.5f;
    public float[]? tint;

    public MatFile(string path) {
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
        shader = temp[1..temp.LastIndexOf('"')];

        var tobjPath = new List<string>(3);
        for (int i = 0; reader.keys.ContainsKey("texture[" + i + "]"); i++) {
            if (reader.keys.TryGetValue("texture[" + i + "]", out temp)) {
                tobjPath.Add(GamePaths.NormalizeRelativePath(temp[1..^1]));
            }
        }

        texturePaths = [.. tobjPath];
        if (texturePaths.Length < 1 && reader.keys.TryGetValue("texture", out temp)) {
            texturePaths = [GamePaths.NormalizeRelativePath(temp[1..^1])];
            if (texturePaths[0].IndexOf('/') < 0) {
                string matDir = matPath.Contains('/')
                    ? matPath[..(matPath.LastIndexOf('/') + 1)]
                    : "";
                texturePaths[0] = GamePaths.NormalizeRelativePath(matDir + texturePaths[0]);
            }
        }

        if (reader.keys.TryGetValue("ambient", out temp)) ambient = ParseFloat3(temp);
        if (reader.keys.TryGetValue("diffuse", out temp)) diffuse = ParseFloat3(temp);
        if (reader.keys.TryGetValue("specular", out temp)) specular = ParseFloat3(temp);
        if (reader.keys.TryGetValue("env_factor", out temp)) env_factor = ParseFloat3(temp);
        if (reader.keys.TryGetValue("tint", out temp)) tint = ParseFloat3(temp);
        if (reader.keys.TryGetValue("shininess", out temp)) shininess = long.Parse(temp);
        if (reader.keys.TryGetValue("tint_opacity", out temp)) tint_opacity = float.Parse(temp);

        if (texturePaths.Length > 0) {
            tobjs = new TobjFile[texturePaths.Length];
            for (int i = 0; i < texturePaths.Length; i++) {
                if (texturePaths[i].IndexOf('/') < 0) {
                    string matDir = matPath.Contains('/')
                        ? matPath[..(matPath.LastIndexOf('/') + 1)]
                        : "";
                    texturePaths[i] = GamePaths.NormalizeRelativePath(matDir + texturePaths[i]);
                } else {
                    texturePaths[i] = GamePaths.NormalizeRelativePath(texturePaths[i]);
                }
                tobjs[i] = Cache.LoadTobj(texturePaths[i]);
            }
        }
    }

    static float[] ParseFloat3(string str) {
        int startIndex = str.IndexOf('{');
        string[] temps = str.Substring(startIndex + 1, str.IndexOf('}') - startIndex - 1).Split(',');
        return [float.Parse(temps[0].Trim()), float.Parse(temps[1].Trim()), float.Parse(temps[2].Trim())];
    }
}
