using System;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.Godot;

/// <summary>可从 UI 下的 Node 挂载；道路网格挂到场景 MapRoot（Node3D）下。</summary>
public partial class MbdSceneBuilder : Node {
    [Export] public string MapPath = "/map/bus1.mbd";
    [Export] public uint MaxOrigins = 300;
    [Export] public bool SpawnPrefabs = false;
    [Export] public bool SpawnModels = true;
    [Export] public NodePath MapRootPath = new NodePath("../../MapRoot");

    MbdFile? _mbd;

    public async void LoadMapAsync() {
        RoadDefLoader.EnsureLoaded();
        TerrainDefLoader.EnsureLoaded();
        RailingDefLoader.EnsureLoaded();
        ModelDefLoader.EnsureLoaded();
        MbdModelSpawner.ClearTemplateCache();

        var mapRoot = ResolveMapRoot();
        var fullPath = GamePaths.CombineBase(MapPath);
        _mbd = new MbdFile(fullPath);
        var limit = Math.Min(MaxOrigins, _mbd.originCount);
        int roadCount = 0;
        int modelCount = 0;

        for (uint i = 0; i < limit; i++) {
            switch (_mbd.origins[i].nodeType) {
                case OriginType.Road:
                    var road = (MbdFile.Road)_mbd.origins[i];
                    try {
                        var roadRoot = RoadMeshGenerator.BuildRoadSegment(_mbd, road);
                        if (roadRoot != null) {
                            mapRoot.AddChild(roadRoot);
                            roadCount++;
                        }
                    } catch (Exception e) {
                        GD.PushWarning($"Road {i} mesh failed: {e.Message}");
                    }
                    break;
                case OriginType.Model when SpawnModels:
                    try {
                        var modelRoot = MbdModelSpawner.Spawn(_mbd, (MbdFile.Model)_mbd.origins[i], i);
                        if (modelRoot != null) {
                            mapRoot.AddChild(modelRoot);
                            modelCount++;
                        }
                    } catch (Exception e) {
                        GD.PushWarning($"Model {i} spawn failed: {e.Message}");
                    }
                    break;
                case OriginType.Prefab when SpawnPrefabs:
                    TrySpawnPrefab((MbdFile.Prefab)_mbd.origins[i], mapRoot);
                    break;
            }

            if (i % 5 == 0) {
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }
        }

        GD.Print($"Map load finished. Roads spawned: {roadCount}, Models spawned: {modelCount}");
    }

    Node3D ResolveMapRoot() {
        if (!MapRootPath.IsEmpty && HasNode(MapRootPath)) {
            GD.Print($"-指定根节点");
            return GetNode<Node3D>(MapRootPath);
        }
        var scene = GetTree().CurrentScene;
        if (scene != null) {
            var existing = scene.GetNodeOrNull<Node3D>("MapRoot");
            if (existing != null) {
                GD.Print($"-根据名称找到根节点");
                return existing;
            }
            var created = new Node3D { Name = "MapRoot" };
            scene.AddChild(created);
            GD.Print($"-创建根节点");
            return created;
        }
        var fallback = new Node3D { Name = "MapRoot" };
        AddChild(fallback);
        GD.Print($"-创建fallback根节点");
        return fallback;
    }

    void TrySpawnPrefab(MbdFile.Prefab prefab, Node3D mapRoot) {
        if (prefab.prefabNum >= Cache.GetPddCount()) {
            return;
        }
        var pdd = Cache.GetPdd(prefab.prefabNum);
        if (pdd == null) {
            return;
        }

        int nodeIndex = prefab.indexs.Length > 0 ? (int)prefab.indexs[0] : 0;
        var pos = _mbd!.nodes[prefab.indexs[nodeIndex]].position;
        var root = new Node3D {
            Name = $"prefab_{prefab.prefabNum}",
            Position = FsVec.ToGodot(pos),
            RotationDegrees = new Vector3(0, prefab.rotY, prefab.rotZ),
        };
        mapRoot.AddChild(root);
    }
}
