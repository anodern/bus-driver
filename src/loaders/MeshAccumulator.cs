using System.Collections.Generic;
using Godot;

namespace BusDriver;

/// <summary>Collects triangle mesh data for road/world procedural geometry.</summary>
public sealed class MeshAccumulator {
    readonly List<Vector3> _vertices = [];
    readonly List<Vector2> _uvs = [];
    readonly List<int> _indices = [];

    public int VertexCount => _vertices.Count;
    public int IndexCount => _indices.Count;

    public void Add(Vector3 vertex) => _vertices.Add(vertex);

    public void AddUv(Vector2 uv) => _uvs.Add(uv);

    public void AddTriangle(int a, int b, int c) {
        _indices.Add(a);
        _indices.Add(b);
        _indices.Add(c);
    }

    public ArrayMesh BuildArrayMesh() {
        while (_uvs.Count < _vertices.Count) {
            _uvs.Add(Vector2.Zero);
        }

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = _vertices.ToArray();
        arrays[(int)Mesh.ArrayType.TexUV] = _uvs.ToArray();
        arrays[(int)Mesh.ArrayType.Index] = _indices.ToArray();
        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
    }
}
