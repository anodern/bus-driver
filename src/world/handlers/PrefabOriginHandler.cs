using System;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.World;

public sealed class PrefabOriginHandler : IOriginHandler {
    public OriginType OriginType => OriginType.Prefab;

    public Node3D? Spawn(OriginSpawnContext ctx, Origin origin) {
        if (origin is not MbdFile.Prefab prefab) {
            return null;
        }

        try {
            var root = PrefabSpawner.Spawn(ctx.Mbd, prefab, ctx.OriginIndex);
            if (root == null) {
                return null;
            }

            if (ctx.ShowDebugMarkers) {
                var pdd = Cache.GetPdd(prefab.prefabNum);
                var mesh = root.GetNodeOrNull<Node3D>(PrefabSpawner.MeshChildName);
                if (pdd != null && mesh != null) {
                    PrefabLaneDebugBuilder.Build(mesh, pdd);
                }
            }

            return root;
        } catch (Exception e) {
            GD.PushWarning($"Prefab {ctx.OriginIndex} spawn failed: {e.Message}");
            return null;
        }
    }
}
