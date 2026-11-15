using System.Collections.Generic;
using Godot;

namespace BusDriver;

/// <summary>
/// Marks a moving object's meshes as non-GI-baking for SDFGI.
///
/// <para>SDFGI supports dynamic lights but <b>not dynamic occluders</b>. Godot's default
/// <see cref="GeometryInstance3D.GIModeEnum.Static"/> rasterises geometry into the cascade SDF; a
/// vehicle that was baked at its spawn pose stays in the SDF as a ghost occluder after it moves, so
/// the ambient light around it becomes blotchy/dark ("dark patches that appear after driving a short
/// distance"). <see cref="GeometryInstance3D.GIModeEnum.Disabled"/> keeps indirect lighting and
/// reflections but excludes the geometry from the SDF, which is the documented mode for moving
/// objects (characters, vehicles).</para>
/// </summary>
public static class DynamicGi {
    /// <summary>Set every <see cref="MeshInstance3D"/> below <paramref name="root"/> to GI mode Disabled.</summary>
    public static void MarkDisabled(Node? root) {
        if (root == null) {
            return;
        }
        var stack = new Stack<Node>();
        stack.Push(root);
        while (stack.Count > 0) {
            Node node = stack.Pop();
            if (node is MeshInstance3D mesh) {
                mesh.GIMode = GeometryInstance3D.GIModeEnum.Disabled;
            }
            foreach (Node child in node.GetChildren()) {
                stack.Push(child);
            }
        }
    }
}
