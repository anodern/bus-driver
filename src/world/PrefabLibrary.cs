using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.World;

/// <summary>Caches prefab PMD mesh templates from prefab.def.</summary>
public static class PrefabLibrary {
    static readonly Dictionary<string, Node3D> Templates = new();

    public static void EnsureLoaded() {
        PrefabDefLoader.EnsureLoaded();
    }

    public static Node3D? GetTemplate(uint prefabNum, uint lookNum = 0) {
        var entry = PrefabDefLoader.GetPrefab(prefabNum);
        if (entry == null) {
            return null;
        }

        string cacheKey = $"{prefabNum}|{lookNum}|{entry.PmdPath}";
        if (Templates.TryGetValue(cacheKey, out var template)) {
            return template;
        }

        try {
            template = PmgMeshBuilder.Build(entry.PmdPath, (int)lookNum);
            Templates[cacheKey] = template;
            return template;
        } catch (Exception e) {
            CoreLog.Warn($"Prefab template {prefabNum} pmd={entry.PmdPath}: {e.Message}");
            return null;
        }
    }

    public static int LoadedTemplateCount => Templates.Count;

    public static void ClearCache() => Templates.Clear();
}
