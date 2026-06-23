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
        string normalized = GamePaths.NormalizeRelativePath(relativePath);
        Info($"{label}: {normalized}");
        Info($"  base: {GamePaths.BasePath}");
        Info($"  vfs exists: {GamePaths.Vfs.Exists(normalized)}");
        if (relativePath.EndsWith(".pmd", StringComparison.OrdinalIgnoreCase)) {
            string pmg = normalized.Replace(".pmd", ".pmg", StringComparison.OrdinalIgnoreCase);
            Info($"  pmg exists: {GamePaths.Vfs.Exists(pmg)} → {pmg}");
            if (label.Contains("model", StringComparison.OrdinalIgnoreCase)) {
                string pmc = normalized.Replace(".pmd", ".pmc", StringComparison.OrdinalIgnoreCase);
                Info($"  pmc exists: {GamePaths.Vfs.Exists(pmc)} → {pmc}");
            }
        } else if (relativePath.EndsWith(".pmc", StringComparison.OrdinalIgnoreCase)) {
            Info("  (pmc collision file)");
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
