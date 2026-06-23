using System.Collections.Generic;
using Godot;
using BusDriver.World;

namespace BusDriver;

/// <summary>Builds concave triangle-mesh collision bodies from procedural road meshes.</summary>
public static class RoadCollisionBuilder {
    public static StaticBody3D CreateStaticBody(ArrayMesh mesh, uint collisionLayer, string name) {
        var body = new StaticBody3D {
            Name = name,
            CollisionLayer = collisionLayer,
            CollisionMask = 0,
        };

        var shape = CreateConcaveShape(mesh);
        if (shape == null) {
            return body;
        }

        body.AddChild(new CollisionShape3D { Shape = shape });
        return body;
    }

    public static ConcavePolygonShape3D? CreateConcaveShape(ArrayMesh mesh, int surface = 0) {
        if (mesh.GetSurfaceCount() <= surface) {
            return null;
        }

        var arrays = mesh.SurfaceGetArrays(surface);
        if (arrays.Count <= (int)Mesh.ArrayType.Vertex) {
            return null;
        }

        var vertices = arrays[(int)Mesh.ArrayType.Vertex].AsVector3Array();
        if (vertices.Length == 0) {
            return null;
        }

        var faces = new List<Vector3>();
        if (arrays.Count > (int)Mesh.ArrayType.Index && arrays[(int)Mesh.ArrayType.Index].VariantType != Variant.Type.Nil) {
            var indices = arrays[(int)Mesh.ArrayType.Index].AsInt32Array();
            for (int i = 0; i + 2 < indices.Length; i += 3) {
                faces.Add(vertices[indices[i]]);
                faces.Add(vertices[indices[i + 1]]);
                faces.Add(vertices[indices[i + 2]]);
            }
        } else {
            for (int i = 0; i + 2 < vertices.Length; i += 3) {
                faces.Add(vertices[i]);
                faces.Add(vertices[i + 1]);
                faces.Add(vertices[i + 2]);
            }
        }

        if (faces.Count == 0) {
            return null;
        }

        return new ConcavePolygonShape3D { Data = faces.ToArray() };
    }
}
