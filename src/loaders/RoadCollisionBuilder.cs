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
                int ia = indices[i];
                int ib = indices[i + 1];
                int ic = indices[i + 2];
                if (ia < 0 || ib < 0 || ic < 0
                    || ia >= vertices.Length || ib >= vertices.Length || ic >= vertices.Length) {
                    continue;
                }

                AddTriangleIfNonDegenerate(faces, vertices[ia], vertices[ib], vertices[ic]);
            }
        } else {
            for (int i = 0; i + 2 < vertices.Length; i += 3) {
                AddTriangleIfNonDegenerate(faces, vertices[i], vertices[i + 1], vertices[i + 2]);
            }
        }

        if (faces.Count == 0) {
            return null;
        }

        return new ConcavePolygonShape3D { Data = faces.ToArray() };
    }

    static void AddTriangleIfNonDegenerate(List<Vector3> faces, Vector3 a, Vector3 b, Vector3 c) {
        // Terrain transitions deliberately collapse missing rows onto a boundary.
        // Keep those triangles in the render mesh for stable strip indexing, but do
        // not submit zero-area faces to Jolt's concave-shape builder.
        if ((b - a).Cross(c - a).LengthSquared() <= 1e-10f) {
            return;
        }

        faces.Add(a);
        faces.Add(b);
        faces.Add(c);
    }
}
