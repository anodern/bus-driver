using System;
using System.IO;
using BusDriver.Core;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>Structured diagnostics for <see cref="VehicleLoader"/> — filter console with [VehicleLoad].</summary>
public static class VehicleLoadLog {
    const string Tag = "[VehicleLoad]";

    public static void Section(string title) {
        GD.Print($"{Tag} ── {title} ──");
    }

    public static void Info(string message) => GD.Print($"{Tag} {message}");

    public static void Warn(string message) => GD.PushWarning($"{Tag} {message}");

    public static void Path(string label, string relativePath) {
        if (string.IsNullOrWhiteSpace(relativePath)) {
            Info($"{label}: (empty)");
            return;
        }
        string full = GamePaths.CombineBase(relativePath);
        Info($"{label}: {GamePaths.NormalizeRelativePath(relativePath)}");
        Info($"  base: {GamePaths.BasePath}");
        Info($"  full exists: {File.Exists(full)} → {full}");
        if (relativePath.EndsWith(".pmd", StringComparison.OrdinalIgnoreCase)) {
            string pmg = System.IO.Path.ChangeExtension(full, ".pmg");
            Info($"  pmg exists: {File.Exists(pmg)} → {pmg}");
            if (label.Contains("model", StringComparison.OrdinalIgnoreCase)) {
                string pmc = System.IO.Path.ChangeExtension(full, ".pmc");
                Info($"  pmc exists: {File.Exists(pmc)} → {pmc}");
            }
        } else if (relativePath.EndsWith(".pmc", StringComparison.OrdinalIgnoreCase)) {
            Info($"  (pmc collision file)");
        }
    }

    public static void NodeTree(Node node, int maxDepth = 4, int depth = 0) {
        if (node == null || depth > maxDepth) {
            return;
        }
        string indent = new string(' ', depth * 2);
        string extra = node switch {
            MeshInstance3D mi => mi.Mesh != null
                ? $", verts≈{mi.Mesh.GetSurfaceCount()} surf"
                : ", mesh=null",
            CollisionShape3D cs => cs.Shape != null ? $", shape={cs.Shape.GetType().Name}" : ", shape=null",
            _ => "",
        };
        Info($"{indent}{node.GetType().Name} '{node.Name}'{extra}");
        foreach (Node child in node.GetChildren()) {
            NodeTree(child, maxDepth, depth + 1);
        }
    }
}
