using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.World;

public sealed class CutPlaneOriginHandler : IOriginHandler {
    public OriginType OriginType => OriginType.CutPlane;

    public Node3D? Spawn(OriginSpawnContext ctx, Origin origin) {
        if (!ctx.ShowDebugMarkers || origin is not MbdFile.CutPlane cut) {
            return null;
        }

        if (cut.index1 >= ctx.Mbd.nodes.Length || cut.index2 >= ctx.Mbd.nodes.Length) {
            return null;
        }

        var p1 = FsVec.ToGodot(ctx.Mbd.nodes[cut.index1].position);
        var p2 = FsVec.ToGodot(ctx.Mbd.nodes[cut.index2].position);
        var center = (p1 + p2) * 0.5f;
        var extent = p2 - p1;

        var root = new Node3D {
            Name = $"cut_plane_{ctx.OriginIndex}",
            Position = center,
        };

        var mesh = new MeshInstance3D {
            Mesh = new BoxMesh { Size = new Vector3(Mathf.Max(Mathf.Abs(extent.X), 0.5f), 0.05f, Mathf.Max(Mathf.Abs(extent.Z), 0.5f)) },
            MaterialOverride = new StandardMaterial3D {
                Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                AlbedoColor = new Color(1f, 0.2f, 0.2f, 0.25f),
            },
        };
        root.AddChild(mesh);
        return root;
    }
}
