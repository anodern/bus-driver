using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.World;

/// <summary>Instantiates prefab PMD meshes at MBD junction origins (Unity MbdLoader.LoadPrefab).</summary>
public static class PrefabSpawner {
    public const string MeshChildName = PrefabLaneDebugBuilder.MeshChildName;

    public static Node3D? Spawn(MbdFile mbd, MbdFile.Prefab prefab, uint originIndex) {

        if (prefab.prefabNum >= Cache.GetPddCount()) {
            return null;
        }

        var pdd = Cache.GetPdd(prefab.prefabNum);
        if (pdd == null) {
            return null;
        }

        var template = PrefabLibrary.GetTemplate(prefab.prefabNum, prefab.lookNum);
        if (template == null) {
            return null;
        }

        short nodeIndex = prefab.nodeIndex;
        int isOrigin = 0;
        if (nodeIndex >= 0 && nodeIndex < prefab.indexs.Length) {
            for (int i = 0; i < prefab.indexs.Length; i++) {
                uint nodeIdx = prefab.indexs[nodeIndex];
                if (nodeIdx >= mbd.nodes.Length) {
                    continue;
                }

                uint thisOrigin = mbd.nodes[nodeIdx].thisOrigin;
                if (thisOrigin >= mbd.origins.Length) {
                    continue;
                }

                if (mbd.origins[thisOrigin].nodeType == OriginType.Prefab) {
                    isOrigin = i;
                    break;
                }
            }
        }

        if (prefab.indexs[isOrigin] >= mbd.nodes.Length) {
            return null;
        }

        var anchorNode = mbd.nodes[prefab.indexs[isOrigin]];
        var root = new Node3D {
            Name = $"prefab_{originIndex}_{prefab.prefabNum}",
            Position = FsVec.ToGodot(anchorNode.position),
            Basis = WorldCoordinateFix.UnityPrefabRotationBasis(
                System.Environment.GetEnvironmentVariable("BUSDRIVER_PREFAB_NEG_ROT") == "1" ? -prefab.rotY : prefab.rotY,
                prefab.rotZ),
        };

        var instance = template.Duplicate() as Node3D;
        if (instance == null) {
            return null;
        }

        instance.Name = MeshChildName;
        if (nodeIndex >= 0 && nodeIndex < pdd.node.Length) {
            instance.Position = WorldCoordinateFix.UnityPrefabLocalOffset(pdd.node[nodeIndex].pos);
        }

        root.AddChild(instance);
        // PDD 程序化路面是移植期的占位几何：原版路口路面由 Prefab PMD 自带。
        // 默认关闭，避免它覆盖真实道路/标线；需要调试时设 BUSDRIVER_PDD_ROADS=1。
        if (System.Environment.GetEnvironmentVariable("BUSDRIVER_PDD_ROADS") == "1") {
            try {
                PrefabMeshBuilder.Build(instance, pdd, prefab.lookNum);
            } catch (Exception e) {
                CoreLog.Warn($"Prefab {originIndex} PDD road mesh failed: {e.Message}");
            }
        }

        PrefabTerrainMeshBuilder.Build(instance, mbd, prefab, pdd, root.Transform);
        return root;
    }
}


