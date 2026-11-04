using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BusDriver.Core;
using BusDriver.Core.Editor;
using BusDriver.Core.fs;

namespace BusDriver.Smoke;

/// <summary>
/// E2-lite 地图编辑器文档模型回归（不依赖 Godot）：
/// L1 合成 fixture（无 base 必须 PASS）：全 13 类型内存文档的 序列化/重解析、移动节点/平移 origin/
///     改起点/相机（V7 保留）、origin 删除 + 两套索引重映射 + 句柄稳定、Undo/Redo/事务合并、
///     校验器正负例、原子保存与重读、选择集。
/// L2 真实数据（挂了 base 时）：13 张可解析 base 图 + opalin/new1.mbd 的 doc 序列化逐字节保真与 0 error 校验；
///     test-default/test-move-camera/test-move-start 端到端（改起点/相机/移动节点 → 序列化重解析 → 临时目录保存 → 重读）。
/// 命名空间与 E1 的 <c>MbdEditorTests</c> 独立，入口由 <c>Program.cs</c> 的 <c>--mbd-editor-tests</c> 分支调用。
/// </summary>
static class MbdEditorDocumentTests {
    static int _failures;
    static int _checks;

    static readonly (string Name, string Rel)[] RealMaps = [
        ("as", "/map/as.mbd"),
        ("b", "/map/b.mbd"),
        ("bus1", "/map/bus1.mbd"),
        ("c", "/map/c.mbd"),
        ("col", "/map/col.mbd"),
        ("q", "/map/q.mbd"),
        ("r", "/map/r.mbd"),
        ("ui", "/map/ui.mbd"),
        ("v", "/map/v.mbd"),
        ("w", "/map/w.mbd"),
        ("test-default", "/map/test-default.mbd"),
        ("test-move-camera", "/map/test-move-camera.mbd"),
        ("test-move-start", "/map/test-move-start.mbd"),
        ("opalin/new1", "/vehicle/driveable/opalin/new1.mbd"),
    ];

    public static int Run(string? basePath = null) {
        _failures = 0;
        _checks = 0;
        Console.WriteLine("== MbdEditorDocumentTests (E2-lite: document model) ==");

        SyntheticRoundTrip();
        SyntheticMutations();
        SyntheticIndexRemap();
        SyntheticPrefabNodeIndexNotRemapped();
        SyntheticDeleteOrigin();
        DeleteOriginBlockedBySharedNode();
        UndoRedoAndTransient();
        UndoCapacityRing();
        ValidationChecks();
        AtomicSaveAndReload();
        SelectionAndHandleStability();
        ModelEditSynthetic();
        RoadEditSynthetic();
        SignListSynthetic();
        PrefabEditSynthetic();
        BusStopEditSynthetic();
        CityEditSynthetic();
        MoverEditSynthetic();
        MissionModelEditSynthetic();
        BuildingEditSynthetic();

        bool baseReady = MountBase(basePath);
        if (baseReady) {
            RealDocumentByteIdentity();
            RealEndToEnd();
            RealModelEdit();
            RealPrefabValidation();
            RealRoadPrefabSignEdit();
            RealOtherOriginEdits();
        } else {
            Console.WriteLine("  [SKIP] 真实地图/端到端断言（base 未挂载）");
        }

        Console.WriteLine(_failures == 0
            ? $"MbdEditorDocumentTests: PASS ({_checks} checks)"
            : $"MbdEditorDocumentTests: FAIL ({_failures}/{_checks})");
        return _failures;
    }

    // ==================================================================
    // L1：合成文档（不依赖 base）
    // ==================================================================

    /// <summary>
    /// 12 个 origin / 5 个节点的全类型合成图（不含 Prefab：Prefab 读取需要 prefab.def+PDD）。
    /// 覆盖 MbdIndexRemap 的全部 node 引用字段类型；node4 的 thisOrigin 用 0xFFFFFFFF 哨兵
    /// （真实 base 数据里存在该形态，必须允许）。
    /// </summary>
    static MbdFile BuildFullSyntheticMap(Vec3 start, Vec3 camera) {
        var nodes = new[] {
            NewNode(thisOrigin: 0, backOrigin: uint.MaxValue, position: V(0, 0, 0)),
            NewNode(thisOrigin: 1, backOrigin: uint.MaxValue, position: V(10, 0, 0)),
            NewNode(thisOrigin: 1, backOrigin: 1, position: V(20, 0, 0)),
            NewNode(thisOrigin: 2, backOrigin: uint.MaxValue, position: V(30, 0, 0)),
            NewNode(thisOrigin: uint.MaxValue, backOrigin: uint.MaxValue, position: V(40, 0, 0)),
        };

        var model = new MbdFile.Model(0) { nodeIndex = 0 };
        var road = new MbdFile.Road(1);
        var cutPlane = new MbdFile.CutPlane(2);
        var building = new MbdFile.Building(1);
        var mover = new MbdFile.Mover(1) {
            nodeCount = 3,
            nodeIndexs = [1, 2, 3],
        };
        var questPoint = new MbdFile.QuestPoint(2);
        var city = new MbdFile.City(4);
        var noWeather = new MbdFile.NoWeather(0);
        var busStop = new MbdFile.BusStop(3);
        var animatedModel = new MbdFile.AnimatedModel(2);
        var missionModel = new MbdFile.MissionModel(1);
        var missionPoint = new MbdFile.MissionPoint(0);

        Origin[] origins = [
            model, road, cutPlane, building, mover, questPoint,
            city, noWeather, busStop, animatedModel, missionModel, missionPoint,
        ];

        return new MbdFile {
            nodeCount = (uint)nodes.Length,
            originCount = (uint)origins.Length,
            nodes = nodes,
            origins = origins,
            // 尾块 V7 按原版公式由相机高度推导（否则校验器会报 tail.v7-camera-mismatch）。
            editorTail = MbdTailBlock.CreateDefault(start, camera,
                MbdTailBlock.DeriveCameraParamClamped(camera.y)).ToBytes(),
        };
    }

    /// <summary>小型删除用图：Model(0)/Model(1)/Road(2)，4 节点；n1.backOrigin 指 Road 用于测悬挂链。</summary>
    static MbdFile BuildDeletionMap() {
        var nodes = new[] {
            NewNode(thisOrigin: 0, backOrigin: uint.MaxValue, position: V(0, 0, 0)),
            NewNode(thisOrigin: 1, backOrigin: 2, position: V(5, 0, 0)),
            NewNode(thisOrigin: 2, backOrigin: uint.MaxValue, position: V(10, 0, 0)),
            NewNode(thisOrigin: 2, backOrigin: 2, position: V(15, 0, 0)),
        };
        var model0 = new MbdFile.Model(0) { nodeIndex = 0 };
        var model1 = new MbdFile.Model(1) { nodeIndex = 1 };
        var road = new MbdFile.Road(2);
        Vec3 camera = V(4, 5, 6);
        return new MbdFile {
            nodeCount = (uint)nodes.Length,
            originCount = 3,
            nodes = nodes,
            origins = [model0, model1, road],
            editorTail = MbdTailBlock.CreateDefault(V(1, 2, 3), camera,
                MbdTailBlock.DeriveCameraParamClamped(camera.y)).ToBytes(),
        };
    }

    /// <summary>只含 Prefab 的内存图（不序列化，验证 Prefab.nodeIndex 不被当 node 索引重映射）。</summary>
    static MbdFile BuildPrefabMap() {
        var nodes = new[] {
            NewNode(thisOrigin: 0, backOrigin: uint.MaxValue, position: V(0, 0, 0)),
            NewNode(thisOrigin: 0, backOrigin: 0, position: V(1, 0, 0)),
            NewNode(thisOrigin: 0, backOrigin: 1, position: V(2, 0, 0)),
            NewNode(thisOrigin: 0, backOrigin: 2, position: V(3, 0, 0)),
        };
        var prefab = new MbdFile.Prefab(0);
        prefab.nodeIndex = 2; // PDD 内节点号，不是 MBD node 索引
        return new MbdFile {
            nodeCount = (uint)nodes.Length,
            originCount = 1,
            nodes = nodes,
            origins = [prefab],
            editorTail = null,
        };
    }

    static MbdNode NewNode(uint thisOrigin, uint backOrigin, Vec3 position) =>
        new(thisOrigin) {
            position = position,
            direction = V(0, 0, 1),
            thisOrigin = thisOrigin,
            backOrigin = backOrigin,
            flag = 0x01,
            divF = 0xFF,
        };

    static void SyntheticRoundTrip() {
        Console.WriteLine("-- synthetic round-trip --");
        var start = V(1.5f, 0, -2.5f);
        var camera = V(0, 258.4f, 0);
        float expectedV7 = MbdTailBlock.DeriveCameraParamClamped(camera.y);
        var doc = new MbdDocument(BuildFullSyntheticMap(start, camera));

        Assert(doc.OriginCount == 12 && doc.NodeCount == 5, "synthetic counts = 12 origins / 5 nodes");
        Assert(doc.Tail != null && doc.Tail.HasValidMarker, "synthetic tail parsed + marker ok");
        Assert(!doc.IsDirty, "fresh document is not dirty");
        Assert(doc.UndoCount == 0, "fresh document has no undo steps");

        byte[] bytes = doc.Serialize();
        var back = MbdFile.FromBytes(bytes);
        Assert(back.originCount == 12 && back.nodeCount == 5, "serialize→parse counts");
        Assert(back.HasEditorTail && back.HasValidEditorTailMarker, "serialize→parse tail present + marker");
        Assert(back.origins[0] is MbdFile.Model, "origin[0] is Model");
        Assert(back.origins[1] is MbdFile.Road, "origin[1] is Road");
        Assert(back.origins[3] is MbdFile.Building, "origin[3] is Building");
        Assert(back.origins[4] is MbdFile.Mover, "origin[4] is Mover");
        Assert(back.origins[9] is MbdFile.AnimatedModel, "origin[9] is AnimatedModel");
        Assert(back.origins[11] is MbdFile.MissionPoint, "origin[11] is MissionPoint");

        MbdTailBlock tail = MbdTailBlock.FromMbd(back)!;
        Assert(VecNear(tail.RunMapStart, start), "tail start round-trip");
        Assert(VecNear(tail.EditorCamera, camera), "tail camera round-trip");
        Assert(tail.CameraParam == expectedV7, "tail V7 = DeriveCameraParam(cameraY) (bit exact)");
        Assert(Near(MbdTailBlock.CameraHeightForParam(tail.CameraParam), camera.y, 0.05f),
            "tail V7↔cameraY formula round-trip: |V7*10250-250 - cameraY| < 0.05");
        Assert(Near(expectedV7, 0.0496f, 1e-4f), "cameraY 258.4 → V7 ≈ 0.0496 (原版 A/B 样本)");

        var identity = MbdValidation.Validate(back, tail, bytes.Length);
        Assert(!identity.HasErrors, "synthetic round-trip validation 0 error: " + identity.Summary());
        Assert(doc.Validate().HasErrors == false, "document validate 0 error");
        Assert(doc.Validate(bytes.Length).HasErrors == false, "document validate with expected length 0 error");
        Assert(doc.Serialize().SequenceEqual(bytes), "serialize is stable/idempotent");
    }

    static void SyntheticMutations() {
        Console.WriteLine("-- synthetic mutations --");
        var start = V(1, 2, 3);
        var camera = V(4, 5, 6);
        float expectedV7 = MbdTailBlock.DeriveCameraParamClamped(camera.y);
        var doc = new MbdDocument(BuildFullSyntheticMap(start, camera));
        byte[] original = doc.Serialize();

        // 起点
        var newStart = V(12.5f, 0, -7.25f);
        Assert(doc.SetStartPosition(newStart), "SetStartPosition returns true on change");
        Assert(doc.IsDirty, "SetStartPosition marks dirty");
        Assert(doc.UndoCount == 1, "SetStartPosition records one undo step");
        Assert(VecNear(doc.Tail!.RunMapStart, newStart), "start updated");
        Assert(VecNear(doc.Tail.EditorCamera, camera), "start edit keeps camera");
        Assert(doc.Tail.CameraParam == expectedV7, "start edit keeps V7 (camera untouched)");
        Assert(!doc.SetStartPosition(newStart), "SetStartPosition with same value is a no-op");
        Assert(doc.UndoCount == 1, "no-op start edit adds no undo step");

        // 相机：按原版公式同步 V7 = (cameraY+250)/10250（V7 是 top_camera 高度参数）
        var newCamera = V(-49.0322f, 168.2002f, -42.5586f);
        float newV7 = MbdTailBlock.DeriveCameraParamClamped(newCamera.y);
        Assert(doc.SetEditorCamera(newCamera), "SetEditorCamera returns true on change");
        Assert(VecNear(doc.Tail.RunMapStart, newStart), "camera edit keeps start");
        Assert(doc.Tail.CameraParam == newV7, "camera edit derives V7 = (cameraY+250)/10250");
        Assert(Near(MbdTailBlock.CameraHeightForParam(doc.Tail.CameraParam), newCamera.y, 0.05f),
            "camera edit: |V7*10250-250 - cameraY| < 0.05");
        Assert(VecNear(doc.Tail.EditorCamera, newCamera), "camera updated");
        Assert(Near(newV7, 0.0408f, 1e-4f), "cameraY 168.2002 → V7 ≈ 0.0408 (原版 A/B 样本)");

        // 节点移动（索引 + 句柄两种入口）
        Vec3 p0 = doc.GetNode(0).position;
        Assert(doc.MoveNode(0, V(1, 2, 3)), "MoveNode(by index)");
        Assert(VecNear(doc.GetNode(0).position, V(p0.x + 1, p0.y + 2, p0.z + 3)), "node position translated");
        Vec3 p1 = doc.GetNode(0).position;
        Assert(doc.MoveNode(doc.HandleOfNode(0), V(-1, 0, 0)), "MoveNode(by handle)");
        Assert(VecNear(doc.GetNode(0).position, V(p1.x - 1, p1.y, p1.z)), "node handle move translated");
        Assert(!doc.MoveNode(0, Vec3.Zero), "zero-delta MoveNode is a no-op");

        // 序列化→重解析断言移动结果
        byte[] after = doc.Serialize();
        var back = MbdFile.FromBytes(after);
        MbdTailBlock tail = MbdTailBlock.FromMbd(back)!;
        Assert(VecNear(tail.RunMapStart, newStart), "reparsed start matches edited start");
        Assert(VecNear(tail.EditorCamera, newCamera), "reparsed camera matches edited camera");
        Assert(tail.CameraParam == newV7, "reparsed V7 = derived camera param");
        Assert(Near(MbdTailBlock.CameraHeightForParam(tail.CameraParam), newCamera.y, 0.05f),
            "reparsed V7↔cameraY formula holds");
        Assert(VecNear(back.nodes[0].position, doc.GetNode(0).position), "reparsed node position matches");

        // 平移 origin：Model(0) 只移动 node0；Road(1) 移动 node1/node2；其它不动
        Vec3[] before = doc.Payload.nodes.Select(n => n.position).ToArray();
        Assert(doc.TranslateOrigin(doc.HandleOfOrigin(0), V(0, 10, 0)), "TranslateOrigin(Model via handle)");
        Assert(VecNear(doc.GetNode(0).position, V(before[0].x, before[0].y + 10, before[0].z)),
            "Model translate moved node0");
        Assert(VecNear(doc.GetNode(1).position, before[1]), "Model translate left node1 untouched");
        Assert(doc.TranslateOrigin(1, V(0, 0, 5)), "TranslateOrigin(Road by index)");
        Assert(VecNear(doc.GetNode(1).position, V(before[1].x, before[1].y, before[1].z + 5)),
            "Road translate moved start node");
        Assert(VecNear(doc.GetNode(2).position, V(before[2].x, before[2].y, before[2].z + 5)),
            "Road translate moved end node");
        Assert(VecNear(doc.GetNode(4).position, before[4]), "Road translate left unrelated node untouched");
        Assert(!doc.TranslateOrigin(3, Vec3.Zero), "zero-delta TranslateOrigin is a no-op");
        Assert(doc.Serialize().Length == original.Length, "edits keep MBD record sizes (same byte length)");
    }

    static void SyntheticIndexRemap() {
        Console.WriteLine("-- synthetic index remap --");

        // (a) origin 重排：引用仍解析到同一 Origin 对象
        var mbd = BuildFullSyntheticMap(V(0, 0, 0), V(0, 100, 0));
        Origin model0 = mbd.origins[0];
        Origin road1 = mbd.origins[1];
        (mbd.origins[0], mbd.origins[1]) = (mbd.origins[1], mbd.origins[0]);
        MbdIndexRemap.RemapOrigins(mbd, old => old switch { 0 => 1, 1 => 0, _ => old }, mbd.originCount);
        Assert(ReferenceEquals(mbd.origins[mbd.nodes[0].thisOrigin], model0),
            "origin remap: node0.thisOrigin still resolves to the same Model object");
        Assert(ReferenceEquals(mbd.origins[mbd.nodes[1].thisOrigin], road1),
            "origin remap: node1.thisOrigin still resolves to the same Road object");
        Assert(ReferenceEquals(mbd.origins[mbd.nodes[2].thisOrigin], road1),
            "origin remap: node2.thisOrigin still resolves to the same Road object");
        Assert(mbd.nodes[4].thisOrigin == uint.MaxValue, "origin remap preserves 0xFFFFFFFF sentinel");

        // (b) node 重排：origin 记录中的引用仍解析到同一 MbdNode 对象
        var mbd2 = BuildFullSyntheticMap(V(0, 0, 0), V(0, 100, 0));
        MbdNode node1 = mbd2.nodes[1];
        MbdNode node2 = mbd2.nodes[2];
        (mbd2.nodes[1], mbd2.nodes[2]) = (node2, node1);
        MbdIndexRemap.RemapNodes(mbd2, old => old switch { 1 => 2, 2 => 1, _ => old }, mbd2.nodeCount);
        var road = (MbdFile.Road)mbd2.origins[1];
        Assert(ReferenceEquals(mbd2.nodes[road.startIndex], node1), "node remap: Road.startIndex keeps same node");
        Assert(ReferenceEquals(mbd2.nodes[road.endIndex], node2), "node remap: Road.endIndex keeps same node");
        var building = (MbdFile.Building)mbd2.origins[3];
        Assert(ReferenceEquals(mbd2.nodes[building.index0], node1), "node remap: Building.index0 keeps same node");
        Assert(ReferenceEquals(mbd2.nodes[building.index1], node2), "node remap: Building.index1 keeps same node");
        var mover = (MbdFile.Mover)mbd2.origins[4];
        Assert(ReferenceEquals(mbd2.nodes[mover.nodeIndexs[0]], node1), "node remap: Mover.nodeIndexs[0] keeps same node");
        Assert(ReferenceEquals(mbd2.nodes[mover.nodeIndexs[1]], node2), "node remap: Mover.nodeIndexs[1] keeps same node");
        var questPoint = (MbdFile.QuestPoint)mbd2.origins[5];
        Assert(ReferenceEquals(mbd2.nodes[questPoint.nodeIndexs[0]], node2),
            "node remap: QuestPoint.nodeIndexs[0] keeps same node");
        var missionPoint = (MbdFile.MissionPoint)mbd2.origins[11];
        Assert(ReferenceEquals(mbd2.nodes[missionPoint.nodeIndexs[1]], node1),
            "node remap: MissionPoint.nodeIndexs[1] keeps same node");
        Assert(ReferenceEquals(mbd2.nodes[missionPoint.nodeIndexs[2]], node2),
            "node remap: MissionPoint.nodeIndexs[2] keeps same node");

        // (c) 索引映射表构造
        uint[] map = MbdIndexRemap.BuildIndexMap(5, [1, 3]);
        Assert(map[0] == 0 && map[1] == uint.MaxValue && map[2] == 1 && map[3] == uint.MaxValue && map[4] == 2,
            "BuildIndexMap(5,[1,3]) = [0,None,1,None,2]");

        // (d) 节点引用枚举覆盖实际字段（总数 = Model1+Road2+CutPlane2+Building4+Mover3+QuestPoint2+
        //     City1+NoWeather1+BusStop1+Animated1+MissionModel1+MissionPoint3 = 22）
        int refCount = 0;
        foreach (Origin origin in BuildFullSyntheticMap(V(0, 0, 0), V(0, 0, 0)).origins) {
            refCount += MbdIndexRemap.EnumerateNodeReferences(origin).Count();
        }
        Assert(refCount == 22, $"EnumerateNodeReferences covers all fields (got {refCount}, want 22)");
        Assert(MbdIndexRemap.CollectOwnedNodeIndices(BuildFullSyntheticMap(
            V(0, 0, 0), V(0, 0, 0)), 1).Count == 2, "CollectOwnedNodeIndices(origin 1) = 2 nodes");
    }

    static void SyntheticPrefabNodeIndexNotRemapped() {
        Console.WriteLine("-- prefab.nodeIndex is PDD-local, not remapped --");
        var mbd = BuildPrefabMap();
        var prefab = (MbdFile.Prefab)mbd.origins[0];
        Assert(prefab.indexs.SequenceEqual([0u, 1u, 2u, 3u]), "prefab indexs initial");
        MbdIndexRemap.RemapNodes(mbd, old => old + 1, null);
        Assert(prefab.indexs.SequenceEqual([1u, 2u, 3u, 4u]), "prefab indexs remapped");
        Assert(prefab.nodeIndex == 2, "prefab.nodeIndex (PDD-local) NOT remapped");
    }

    static void SyntheticDeleteOrigin() {
        Console.WriteLine("-- synthetic delete-origin + remap --");
        var doc = new MbdDocument(BuildDeletionMap());
        OriginHandle deletedHandle = doc.HandleOfOrigin(0);
        OriginHandle survivingHandle = doc.HandleOfOrigin(1); // Model(1)
        NodeHandle survivingNode = doc.HandleOfNode(1);        // n1（归属 Model(1)）
        MbdNode node1 = doc.GetNode(1);
        MbdNode node2 = doc.GetNode(2);

        int removed = doc.DeleteOrigin(0);
        Assert(removed == 1, "DeleteOrigin removed 1 owned node");
        Assert(doc.OriginCount == 2 && doc.NodeCount == 3, "counts after delete = 2 origins / 3 nodes");
        Assert(!doc.TryGetOriginIndex(deletedHandle, out _), "deleted origin handle no longer resolves");
        Assert(doc.TryGetOriginIndex(survivingHandle, out uint survivingIndex) && survivingIndex == 0,
            "surviving origin handle resolves to shifted index 0");
        Assert(doc.HandleOfOrigin(0) == survivingHandle, "surviving origin keeps its handle");
        Assert(doc.TryGetNodeIndex(survivingNode, out uint nodeIndex) && nodeIndex == 0,
            "surviving node handle resolves to shifted index 0");
        Assert(ReferenceEquals(doc.GetNode(0), node1), "surviving node object kept");
        Assert(node1.thisOrigin == 0, "node1.thisOrigin remapped 1 → 0");
        Assert(node1.backOrigin == 1, "node1.backOrigin remapped 2 → 1 (still points at Road)");
        Assert(ReferenceEquals(doc.GetOrigin(node1.backOrigin), doc.Payload.origins[1]), "backOrigin identity kept");
        Assert(node2.thisOrigin == 1, "node2.thisOrigin remapped 2 → 1");
        Assert(ReferenceEquals(doc.GetNode(0), node1), "node identity stable after remap");

        var model = (MbdFile.Model)doc.GetOrigin(0);
        Assert(model.nodeIndex == 0, "surviving Model.nodeIndex remapped 1 → 0");
        var road = (MbdFile.Road)doc.GetOrigin(1);
        Assert(road.startIndex == 1 && road.endIndex == 2, "Road start/end remapped 2/3 → 1/2");

        // 序列化→重解析后再断言引用
        byte[] after = doc.Serialize();
        var back = MbdFile.FromBytes(after);
        Assert(back.originCount == 2 && back.nodeCount == 3, "delete result reparses");
        var backModel = (MbdFile.Model)back.origins[0];
        var backRoad = (MbdFile.Road)back.origins[1];
        Assert(backModel.nodeIndex == 0, "reparsed Model.nodeIndex = 0");
        Assert(backRoad.startIndex == 1 && backRoad.endIndex == 2, "reparsed Road indices");
        Assert(back.nodes[0].thisOrigin == 0 && back.nodes[1].thisOrigin == 1, "reparsed node thisOrigin");
        Assert(back.nodes[0].backOrigin == 1, "reparsed node backOrigin");
        Assert(back.HasValidEditorTailMarker, "delete keeps tail");
        Assert(doc.Validate().HasErrors == false, "deleted document validates 0 error");

        // 删除链上的 origin → 存活节点的 backOrigin 变成 0xFFFFFFFF（合法"链首"哨兵）
        var doc2 = new MbdDocument(BuildDeletionMap());
        doc2.DeleteOrigin(2); // Road（拥有 node2/node3；node1.backOrigin 指向它）
        Assert(doc2.OriginCount == 2 && doc2.NodeCount == 2, "delete Road: counts = 2/2");
        Assert(doc2.GetNode(1).backOrigin == uint.MaxValue,
            "surviving node backOrigin → 0xFFFFFFFF after deleting its back origin");
        Assert(doc2.Validate().HasErrors == false, "dangling backOrigin is a legal chain-start sentinel");

        // 删除无归属节点的尾 origin（MissionPoint）不影响 nodes
        var full = new MbdDocument(BuildFullSyntheticMap(V(0, 0, 0), V(0, 1, 0)));
        int nodeCountBefore = (int)full.NodeCount;
        full.DeleteOrigin(11);
        Assert(full.OriginCount == 11 && full.NodeCount == nodeCountBefore, "delete tail origin keeps node count");
    }

    static void DeleteOriginBlockedBySharedNode() {
        Console.WriteLine("-- delete-origin safety (shared node) --");
        var doc = new MbdDocument(BuildFullSyntheticMap(V(0, 0, 0), V(0, 1, 0)));
        byte[] before = doc.Serialize();
        // Road(1) 拥有 node1/node2，但 Building.index0/index1 也引用它们 → 必须拒绝删除，且文档不变。
        ExpectThrows<InvalidOperationException>(() => doc.DeleteOrigin(1),
            "DeleteOrigin refused when another origin still references its nodes");
        Assert(doc.Serialize().SequenceEqual(before), "refused delete leaves document byte-identical");
        Assert(doc.OriginCount == 12 && doc.NodeCount == 5, "refused delete keeps counts");
        Assert(doc.UndoCount == 0, "refused delete adds no undo step");
    }

    static void UndoRedoAndTransient() {
        Console.WriteLine("-- undo / redo / transient --");
        var doc = new MbdDocument(BuildDeletionMap());
        byte[] bytes0 = doc.Serialize();
        var newStart = V(7, 8, 9);
        Assert(doc.SetStartPosition(newStart), "edit #1");
        Assert(doc.CanUndo, "CanUndo after edit");
        byte[] bytes1 = doc.Serialize();
        Assert(doc.Undo(), "Undo #1");
        Assert(doc.Serialize().SequenceEqual(bytes0), "Undo restores exact bytes");
        Assert(!doc.IsDirty, "Undo back to baseline clears dirty");
        Assert(doc.CanRedo, "CanRedo after undo");
        Assert(doc.Redo(), "Redo #1");
        Assert(doc.Serialize().SequenceEqual(bytes1), "Redo restores edited bytes");
        Assert(doc.IsDirty, "Redo re-marks dirty");
        Assert(doc.CanUndo, "undo available after redo");
        Assert(doc.Undo(), "second undo returns to baseline");
        Assert(doc.Serialize().SequenceEqual(bytes0), "second undo restores baseline bytes");
        Assert(!doc.Undo(), "Undo on empty stack returns false");

        // 结构编辑（删除 origin）的完整的 Undo 字节回滚 + 句柄复活
        var doc2 = new MbdDocument(BuildDeletionMap());
        byte[] structural0 = doc2.Serialize();
        OriginHandle handle0 = doc2.HandleOfOrigin(0);
        NodeHandle nodeHandle0 = doc2.HandleOfNode(0);
        doc2.DeleteOrigin(0);
        Assert(doc2.OriginCount == 2, "structural edit applied");
        Assert(!doc2.TryGetOriginIndex(handle0, out _), "deleted handle invalid after delete");
        Assert(doc2.Undo(), "Undo structural edit");
        Assert(doc2.OriginCount == 3 && doc2.NodeCount == 4, "Undo restores counts");
        Assert(doc2.Serialize().SequenceEqual(structural0), "Undo structural edit restores exact bytes");
        Assert(doc2.TryGetOriginIndex(handle0, out uint restoredOriginIndex) && restoredOriginIndex == 0,
            "Undo restores deleted origin handle at original index");
        Assert(doc2.TryGetNodeIndex(nodeHandle0, out uint restoredNodeIndex) && restoredNodeIndex == 0,
            "Undo restores deleted node handle");
        Assert(doc2.Redo(), "Redo structural edit");
        Assert(doc2.OriginCount == 2 && !doc2.TryGetOriginIndex(handle0, out _), "Redo re-applies structural edit");

        // 事务：多次拖动合并为一步
        var doc3 = new MbdDocument(BuildDeletionMap());
        var commands = new MbdEditCommands(doc3);
        byte[] transientBefore = doc3.Serialize();
        commands.BeginTransient();
        commands.MoveNode(0, V(1, 0, 0));
        commands.MoveNode(0, V(1, 0, 0));
        commands.SetStartPosition(V(9, 9, 9));
        Assert(commands.IsTransient, "commands.IsTransient while open");
        Assert(doc3.UndoCount == 0, "transient edits produce no undo step before commit");
        commands.CommitTransient();
        Assert(doc3.UndoCount == 1, "transient edits coalesce into exactly one undo step");
        Assert(doc3.Undo(), "Undo transient");
        Assert(doc3.Serialize().SequenceEqual(transientBefore), "Undo transient restores pre-drag bytes");
        Assert(doc3.Redo(), "Redo transient");

        // 取消事务：回滚且不产生撤销步
        var doc4 = new MbdDocument(BuildDeletionMap());
        var commands4 = new MbdEditCommands(doc4);
        byte[] cancelBefore = doc4.Serialize();
        commands4.BeginTransient();
        commands4.MoveNode(0, V(5, 5, 5));
        commands4.CancelTransient();
        Assert(doc4.Serialize().SequenceEqual(cancelBefore), "CancelTransient rolls back");
        Assert(doc4.UndoCount == 0, "CancelTransient adds no undo step");
        Assert(!commands4.IsTransient, "CancelTransient closes transaction");

        // 嵌套事务：只有最外层提交入栈
        var doc5 = new MbdDocument(BuildDeletionMap());
        var commands5 = new MbdEditCommands(doc5);
        commands5.BeginTransient();
        commands5.BeginTransient();
        commands5.MoveNode(0, V(1, 0, 0));
        commands5.CommitTransient();
        Assert(doc5.UndoCount == 0, "nested inner commit does not push undo");
        commands5.MoveNode(0, V(1, 0, 0));
        commands5.CommitTransient();
        Assert(doc5.UndoCount == 1, "nested outer commit pushes one undo step");

        // RunTransient 异常自动回滚
        var doc6 = new MbdDocument(BuildDeletionMap());
        var commands6 = new MbdEditCommands(doc6);
        byte[] exceptionBefore = doc6.Serialize();
        ExpectThrows<InvalidOperationException>(() => commands6.RunTransient(() => {
            doc6.MoveNode(0, V(100, 0, 0));
            throw new InvalidOperationException("boom");
        }), "RunTransient exception propagates");
        Assert(doc6.Serialize().SequenceEqual(exceptionBefore), "RunTransient exception rolls back");
        Assert(doc6.UndoCount == 0, "RunTransient exception adds no undo step");
    }

    static void UndoCapacityRing() {
        Console.WriteLine("-- undo capacity ring --");
        Assert(MbdUndoStack.DefaultCapacity == 32, "default undo capacity constant = 32");
        var defaultDoc = new MbdDocument(BuildDeletionMap());
        Assert(defaultDoc.UndoCapacity == 32, "document default undo capacity = 32");
        var doc = new MbdDocument(BuildDeletionMap(), undoCapacity: 4);
        Assert(doc.UndoCapacity == 4, "custom undo capacity stored");
        for (int i = 0; i < 6; i++) {
            doc.MoveNode(0, V(1, 0, 0));
        }
        Assert(doc.UndoCount == 4, "undo ring capped at capacity (4 of 6)");
        int undone = 0;
        while (doc.Undo()) {
            undone++;
        }
        Assert(undone == 4, "only 4 steps are undoable");
        Assert(doc.GetNode(0).position.x == 2f, "oldest dropped step cannot be undone (x == 2)");
        Assert(!doc.CanUndo, "undo stack empty");
        int redone = 0;
        while (doc.Redo()) {
            redone++;
        }
        Assert(redone == 4 && doc.GetNode(0).position.x == 6f, "redo restores all 4 undoable steps");

        // 新编辑清空 redo 分支
        doc.Undo();
        Assert(doc.CanRedo, "redo available before new edit");
        doc.SetStartPosition(V(1, 1, 1));
        Assert(!doc.CanRedo, "new edit clears redo branch");
    }

    static void ValidationChecks() {
        Console.WriteLine("-- validation --");
        var doc = new MbdDocument(BuildFullSyntheticMap(V(0, 0, 0), V(0, 1, 0)));
        Assert(doc.Validate().ErrorCount == 0 && doc.Validate().WarningCount == 0,
            "valid synthetic document has 0 errors / 0 warnings");

        // 引用越界（node → 被删 origin 之外的越界索引）
        var badOriginRef = new MbdDocument(BuildFullSyntheticMap(V(0, 0, 0), V(0, 1, 0)));
        badOriginRef.Payload.nodes[0].thisOrigin = 99;
        Assert(badOriginRef.Validate().HasCode("node.this-origin-out-of-range"), "validate detects thisOrigin out of range");

        var badNodeRef = new MbdDocument(BuildFullSyntheticMap(V(0, 0, 0), V(0, 1, 0)));
        ((MbdFile.Model)badNodeRef.Payload.origins[0]).nodeIndex = 99;
        Assert(badNodeRef.Validate().HasCode("origin.node-ref-out-of-range"), "validate detects node ref out of range");

        // 非单位方向 = warning（不静默修改、不阻止保存）；NaN = error
        var nonUnit = new MbdDocument(BuildFullSyntheticMap(V(0, 0, 0), V(0, 1, 0)));
        nonUnit.Payload.nodes[0].direction = V(0, 0, 2);
        MbdValidationReport nonUnitReport = nonUnit.Validate();
        Assert(!nonUnitReport.HasErrors && nonUnitReport.HasCode("node.direction-not-unit"),
            "non-unit direction is a warning, not an error");

        var nanDirection = new MbdDocument(BuildFullSyntheticMap(V(0, 0, 0), V(0, 1, 0)));
        nanDirection.Payload.nodes[0].direction = V(float.NaN, 0, 1);
        Assert(nanDirection.Validate().HasCode("node.direction-non-finite"), "validate detects NaN direction");

        // 变长数组长度恒等式
        var badArray = new MbdDocument(BuildFullSyntheticMap(V(0, 0, 0), V(0, 1, 0)));
        ((MbdFile.Road)badArray.Payload.origins[1]).signCount = 3;
        Assert(badArray.Validate().HasCode("origin.array-length-mismatch"), "validate detects signCount mismatch");

        var badMissionPoint = new MbdDocument(BuildFullSyntheticMap(V(0, 0, 0), V(0, 1, 0)));
        ((MbdFile.MissionPoint)badMissionPoint.Payload.origins[11]).nodeIndexs = new uint[2];
        Assert(badMissionPoint.Validate().HasCode("origin.missionpoint-node-count"),
            "validate detects MissionPoint node count != 3");

        // 尾块口令 / 缺失
        var badTailPayload = BuildFullSyntheticMap(V(0, 0, 0), V(0, 1, 0));
        badTailPayload.editorTail![MbdFile.EditorTailMarkerOffset] = (byte)'X';
        var badTailDoc = new MbdDocument(badTailPayload);
        Assert(badTailDoc.Validate().HasCode("tail.marker-invalid"), "validate detects tail marker corruption");

        var noTailPayload = BuildFullSyntheticMap(V(0, 0, 0), V(0, 1, 0));
        noTailPayload.editorTail = null;
        var noTailDoc = new MbdDocument(noTailPayload);
        MbdValidationReport noTailReport = noTailDoc.Validate();
        Assert(noTailDoc.Tail == null, "payload without tail → document Tail null");
        Assert(!noTailReport.HasErrors && noTailReport.HasCode("tail.missing"),
            "missing tail is a warning (old files still savable)");
        ExpectThrows<InvalidOperationException>(() => noTailDoc.SetStartPosition(V(1, 1, 1)),
            "SetStartPosition on tail-less document throws");
        noTailDoc.EnableEditorTail(V(1, 2, 3), V(4, 5, 6));
        Assert(noTailDoc.Tail != null && noTailDoc.Validate().ErrorCount == 0,
            "EnableEditorTail creates a valid tail");
        Assert(VecNear(noTailDoc.Tail!.RunMapStart, V(1, 2, 3)), "EnableEditorTail stores start");
        Assert(noTailDoc.Tail.CameraParam == MbdTailBlock.DeriveCameraParamClamped(5f),
            "EnableEditorTail derives V7 from camera Y");

        // V7 ↔ cameraY 公式校验（2026-10-29 observed）：不一致只告警
        var mismatchPayload = BuildFullSyntheticMap(V(0, 0, 0), V(0, 1, 0));
        mismatchPayload.editorTail = MbdTailBlock.CreateDefault(V(0, 0, 0), V(0, 258.4f, 0), 0.03f).ToBytes();
        var mismatchDoc = new MbdDocument(mismatchPayload);
        MbdValidationReport mismatchReport = mismatchDoc.Validate();
        Assert(!mismatchReport.HasErrors && mismatchReport.HasCode("tail.v7-camera-mismatch"),
            "V7↔cameraY mismatch is a warning (not a save blocker)");

        // SetEditorCamera 越界钳制：相机 Y = -1000 → V7 = 0；Y = 12000 → V7 = 1
        var clampDoc = new MbdDocument(BuildFullSyntheticMap(V(0, 0, 0), V(0, 1, 0)));
        clampDoc.SetEditorCamera(V(0, -1000f, 0));
        Assert(clampDoc.Tail!.CameraParam == 0f, "SetEditorCamera clamps V7 low bound to 0");
        Assert(VecNear(clampDoc.Tail.EditorCamera, V(0, -1000f, 0)), "clamped camera position still written");
        clampDoc.SetEditorCamera(V(0, 12000f, 0));
        Assert(clampDoc.Tail!.CameraParam == 1f, "SetEditorCamera clamps V7 high bound to 1");

        // 长度恒等式
        var lengthDoc = new MbdDocument(BuildFullSyntheticMap(V(0, 0, 0), V(0, 1, 0)));
        int actualLength = lengthDoc.Serialize().Length;
        Assert(lengthDoc.Validate(actualLength).HasCode("file.length-mismatch") == false,
            "expected length equal → no length error");
        Assert(lengthDoc.Validate(actualLength + 1).HasCode("file.length-mismatch"),
            "expected length mismatch detected");

        // EnsureSavable 抛异常并携带 report
        var saveGate = new MbdDocument(BuildFullSyntheticMap(V(0, 0, 0), V(0, 1, 0)));
        saveGate.Payload.nodes[0].thisOrigin = 999;
        MbdValidationException? caught = null;
        try {
            MbdValidation.EnsureSavable(saveGate.Payload, saveGate.Tail, null, "unit-test");
        } catch (MbdValidationException e) {
            caught = e;
        }
        Assert(caught != null && caught.Report.HasErrors, "EnsureSavable throws MbdValidationException with report");
    }

    static void AtomicSaveAndReload() {
        Console.WriteLine("-- atomic save / reload --");
        string dir = CreateTempDir("save");
        string? previousEditorHome = Environment.GetEnvironmentVariable("BUSDRIVER_EDITOR_HOME");
        try {
            var doc = new MbdDocument(BuildFullSyntheticMap(V(0, 0, 0), V(0, 1, 0)), "/map/test-default.mbd");
            doc.SetStartPosition(V(3, 4, 5));
            doc.MoveNode(0, V(7, 0, -7));
            byte[] expected = doc.Serialize();
            string target = Path.Combine(dir, "out.mbd");
            Assert(doc.SaveAtomic(target) == expected.Length, "SaveAtomic returns byte count");
            Assert(File.Exists(target), "SaveAtomic writes target file");
            Assert(File.ReadAllBytes(target).SequenceEqual(expected), "saved bytes == serialized bytes");
            Assert(!File.Exists(target + ".tmp"), "no .tmp left behind");
            Assert(!doc.IsDirty, "SaveAtomic clears dirty");
            Assert(doc.BaselineBytes.SequenceEqual(expected), "SaveAtomic updates BaselineBytes");

            var reloaded = MbdDocument.FromBytes(File.ReadAllBytes(target));
            Assert(VecNear(reloaded.Tail!.RunMapStart, V(3, 4, 5)), "reload: start persisted");
            Assert(VecNear(reloaded.GetNode(0).position, doc.GetNode(0).position), "reload: moved node persisted");
            Assert(reloaded.Validate().HasErrors == false, "reload: validation ok");

            doc.SaveAtomic(target); // 二次保存 → .bak
            Assert(File.Exists(target + ".bak"), "second save creates .bak backup");

            // 校验失败时拒绝落盘
            var bad = new MbdDocument(BuildFullSyntheticMap(V(0, 0, 0), V(0, 1, 0)));
            bad.Payload.nodes[0].thisOrigin = 12345;
            string badTarget = Path.Combine(dir, "bad.mbd");
            ExpectThrows<MbdValidationException>(() => bad.SaveAtomic(badTarget),
                "SaveAtomic refuses document with validation errors");
            Assert(!File.Exists(badTarget), "refused save writes no file");

            // 默认用户目录（BUSDRIVER_EDITOR_HOME 隔离）
            Environment.SetEnvironmentVariable("BUSDRIVER_EDITOR_HOME", dir);
            var userDoc = new MbdDocument(BuildFullSyntheticMap(V(0, 0, 0), V(0, 1, 0)), "/map/test-default.mbd");
            string suggested = userDoc.SuggestedSavePath;
            string expectedPath = Path.Combine(dir, "map", "test-default.mbd");
            Assert(Path.GetFullPath(suggested) == Path.GetFullPath(expectedPath),
                "SuggestedSavePath under BUSDRIVER_EDITOR_HOME/map");
            Assert(userDoc.SaveToUserDirectory() > 0, "SaveToUserDirectory writes file");
            Assert(File.Exists(expectedPath), "user map file exists");
            Assert(!string.IsNullOrEmpty(userDoc.LastSavedPath), "LastSavedPath recorded");
        } finally {
            Environment.SetEnvironmentVariable("BUSDRIVER_EDITOR_HOME", previousEditorHome);
            CleanupDir(dir);
        }
    }

    static void SelectionAndHandleStability() {
        Console.WriteLine("-- selection / handle stability --");
        var doc = new MbdDocument(BuildDeletionMap());
        var selection = new EditorSelection();
        OriginHandle model0 = doc.HandleOfOrigin(0);
        OriginHandle model1 = doc.HandleOfOrigin(1);
        NodeHandle node0 = doc.HandleOfNode(0);
        NodeHandle node1 = doc.HandleOfNode(1);

        Assert(selection.IsEmpty, "selection starts empty");
        Assert(selection.Add(model0), "select origin");
        Assert(selection.Contains(model0) && selection.PrimaryOrigin == model0, "selection contains + primary");
        Assert(!selection.Add(model0), "re-adding is not a new selection");
        Assert(selection.Toggle(model1), "toggle selects second origin");
        Assert(selection.Toggle(model1) == false && !selection.Contains(model1), "toggle deselects");
        Assert(selection.Add(node0) && selection.Add(node1), "select nodes");
        Assert(selection.OriginCount == 1 && selection.NodeCount == 2 && selection.Count == 3, "selection counts");
        Assert(selection.Clone().Count == selection.Count, "selection clone");
        selection.Remove(node0);
        Assert(!selection.Contains(node0), "remove node");
        Assert(new OriginHandle(0).IsValid == false, "handle 0 is invalid");
        Assert(new OriginHandle(7) == new OriginHandle(7), "handle equality");

        // 结构编辑后：存活句柄仍有效，删除的句柄失效；PruneSelection 清掉失效项
        var structural = new MbdDocument(BuildDeletionMap());
        var prunedSelection = new EditorSelection();
        OriginHandle doomed = structural.HandleOfOrigin(0);
        OriginHandle kept = structural.HandleOfOrigin(1);
        prunedSelection.Add(doomed);
        prunedSelection.Add(kept);
        structural.DeleteOrigin(0);
        Assert(prunedSelection.Count == 2, "selection still holds stale handle before prune");
        structural.PruneSelection(prunedSelection);
        Assert(prunedSelection.Count == 1 && prunedSelection.Contains(kept),
            "PruneSelection drops deleted handle, keeps surviving handle");
        structural.Undo();
        Assert(structural.TryGetOriginIndex(doomed, out _), "Undo brings deleted origin handle back");
        Assert(prunedSelection.Count == 1, "prune does not resurrect pruned selection");

        // 无效句柄查询
        Assert(!structural.TryGetOriginIndex(new OriginHandle(424242), out _), "unknown origin handle unresolved");
        Assert(!structural.TryGetNodeIndex(new NodeHandle(424242), out _), "unknown node handle unresolved");
        ExpectThrows<KeyNotFoundException>(() => structural.OriginIndex(new OriginHandle(424242)),
            "OriginIndex on unknown handle throws");
    }

    // ------------------------------------------------------------------
    // Model 属性读取 API（合成文档；不触发 ModelDefLoader，无 base 安全）
    // ------------------------------------------------------------------

    static void ModelEditSynthetic() {
        Console.WriteLine("-- Model property read API (synthetic) --");
        var doc = new MbdDocument(BuildFullSyntheticMap(V(0, 0, 0), V(0, 258.4f, 0)));
        const uint modelOrigin = 0;

        Assert(doc.TryReadModel(modelOrigin, out ModelSnapshot read), "TryReadModel(Model origin) returns true");
        Assert(read.OriginIndex == modelOrigin && read.NodeIndex == 0, "ModelSnapshot.OriginIndex/NodeIndex");
        var model = (MbdFile.Model)doc.GetOrigin(modelOrigin);
        MbdNode node = doc.GetNode(model.nodeIndex);
        Assert(VecExact(read.Position, node.position), "ModelSnapshot.Position == Model.nodeIndex 节点位置");
        Assert(VecExact(read.RotationDegrees, model.rotation), "ModelSnapshot.RotationDegrees == Model.rotation");
        Assert(VecExact(read.Scale, model.scale), "ModelSnapshot.Scale == Model.scale");
        Assert(read.ModelNum == model.modelNum && read.MatNum == model.matNum && read.Distance == model.distance,
            "ModelSnapshot.ModelNum/MatNum/Distance == Model 记录");

        Assert(doc.TryReadModel(doc.HandleOfOrigin(modelOrigin), out ModelSnapshot readByHandle),
            "TryReadModel(OriginHandle) returns true");
        Assert(readByHandle.OriginIndex == read.OriginIndex && readByHandle.NodeIndex == read.NodeIndex
               && VecExact(readByHandle.Position, read.Position),
            "TryReadModel(handle) matches TryReadModel(index)");

        Assert(!doc.TryReadModel(1, out _), "TryReadModel(非 Model origin) returns false");
        Assert(!doc.TryReadModel(9999, out _), "TryReadModel(越界 originIndex) returns false");
        ExpectThrows<KeyNotFoundException>(() => { doc.TryReadModel(OriginHandle.None, out _); },
            "TryReadModel(无效句柄) throws KeyNotFoundException");

        // 快照/编辑对象纯数据往返（不写文档）
        ModelEdit cloned = ModelEdit.FromSnapshot(read);
        Assert(VecExact(cloned.Position, read.Position) && cloned.ModelNum == read.ModelNum
               && cloned.Distance == read.Distance, "ModelEdit.FromSnapshot copies fields");
    }

    // ------------------------------------------------------------------
    // Road / Signs / Prefab 属性 API（L1：合成文档；Prefab 的 Undo/序列化重解析依赖 PDD，见 L2）
    // ------------------------------------------------------------------

    static void RoadEditSynthetic() {
        Console.WriteLine("-- Road property read/edit API (synthetic) --");
        var doc = new MbdDocument(BuildFullSyntheticMap(V(0, 0, 0), V(0, 258.4f, 0)));
        const uint roadOrigin = 1;
        var road = (MbdFile.Road)doc.GetOrigin(roadOrigin);
        byte[] baseline = doc.Serialize();
        int undoBefore = doc.UndoCount;

        Assert(doc.TryReadRoad(roadOrigin, out RoadSnapshot before), "TryReadRoad(Road origin) 返回 true");
        Assert(before.OriginIndex == roadOrigin && before.NodeIndex == road.startIndex,
            "RoadSnapshot.OriginIndex/NodeIndex(=startIndex)");
        AssertRoadMatches(road, before, "TryReadRoad");
        Assert(before.Signs.Count == 0, "RoadSnapshot.Signs 初始为空");

        Assert(!doc.TryReadRoad(0, out _), "TryReadRoad(非 Road origin) 返回 false");
        Assert(!doc.TryReadRoad(9999, out _), "TryReadRoad(越界 originIndex) 返回 false");

        var edit = new RoadEdit {
            RoadNum = 7,
            MatNum = 3,
            CenterNum = 12,
            Flag = 0x000A0212,
            Distance = 2,
            Left = new RoadSideEdit {
                RailNum = 3, RailOffset = -4, ModelNum = 9, ModelOffset = 5, ModelDistance = 40,
                TerrMatNum = 6, TerrQuad = 1, TerrType = 2, TerrCoef = 2.5f, Tree = 11,
                Sidewalk = 12, Height = 77,
            },
            Right = new RoadSideEdit {
                RailNum = 65535, RailOffset = 7, ModelNum = 65534, ModelOffset = -8, ModelDistance = 25,
                TerrMatNum = 2, TerrQuad = 8, TerrType = 1, TerrCoef = 0.5f, Tree = 65535,
                Sidewalk = 65535, Height = 3,
            },
        };
        Assert(doc.ApplyRoadEdit(roadOrigin, edit), "ApplyRoadEdit 改 Road 记录 + 左右 RoadData 返回 true");
        Assert(doc.IsDirty && doc.UndoCount == undoBefore + 1, "ApplyRoadEdit 标记 dirty 且恰好记一步 Undo");
        Assert(doc.TryReadRoad(roadOrigin, out RoadSnapshot applied), "ApplyRoadEdit 后重读成功");
        Assert(applied.RoadNum == edit.RoadNum && applied.MatNum == edit.MatNum
               && applied.CenterNum == edit.CenterNum && applied.Flag == edit.Flag
               && applied.Distance == edit.Distance, "重读 Road 记录字段 == 编辑值");
        AssertRoadMatches(road, applied, "apply→re-read");
        Assert(RoadSideMatches(road.dataLeft, applied.Left), "重读左侧 RoadData == 写入值");
        Assert(RoadSideMatches(road.dataRight, applied.Right), "重读右侧 RoadData == 写入值");

        byte[] editedBytes = doc.Serialize();
        var reparsed = MbdFile.FromBytes(editedBytes);
        var reparsedRoad = (MbdFile.Road)reparsed.origins[(int)roadOrigin];
        Assert(reparsedRoad.roadNum == 7 && reparsedRoad.matNum == 3 && reparsedRoad.centerNum == 12
               && reparsedRoad.flag == 0x000A0212 && reparsedRoad.distance == 2,
            "serialize→reparse Road 记录字段");
        Assert(RoadSideMatches(reparsedRoad.dataLeft, applied.Left), "serialize→reparse 左侧 RoadData");
        Assert(RoadSideMatches(reparsedRoad.dataRight, applied.Right), "serialize→reparse 右侧 RoadData");

        Assert(!doc.ApplyRoadEdit(roadOrigin, RoadEditFrom(applied)), "无变化 RoadEdit 返回 false");
        Assert(doc.UndoCount == undoBefore + 1, "无变化 RoadEdit 不新增 Undo 步");

        Assert(doc.Undo(), "Undo Road 属性编辑");
        Assert(doc.Serialize().SequenceEqual(baseline), "Undo 后序列化字节 == 编辑前");
        Assert(doc.TryReadRoad(roadOrigin, out RoadSnapshot undone), "Undo 后重读成功");
        var undoneRoad = (MbdFile.Road)doc.GetOrigin(roadOrigin);
        AssertRoadMatches(undoneRoad, undone, "Undo 恢复 Road 字段");
        Assert(!doc.IsDirty, "Undo 回到基线清除 dirty");
        Assert(doc.Redo(), "Redo Road 属性编辑");
        Assert(doc.Serialize().SequenceEqual(editedBytes), "Redo 后字节 == 编辑后");

        byte[] beforeNegative = doc.Serialize();
        int undoBeforeNegative = doc.UndoCount;
        ExpectThrows<ArgumentNullException>(() => doc.ApplyRoadEdit(roadOrigin, null!),
            "ApplyRoadEdit(null) 抛 ArgumentNullException");
        ExpectThrows<ArgumentOutOfRangeException>(() => doc.ApplyRoadEdit(9999, edit),
            "ApplyRoadEdit(越界 originIndex) 抛 ArgumentOutOfRangeException");
        ExpectThrows<InvalidOperationException>(() => doc.ApplyRoadEdit(0, edit),
            "ApplyRoadEdit(非 Road origin) 抛 InvalidOperationException");
        ExpectThrows<InvalidOperationException>(
            () => doc.ApplyRoadEdit(roadOrigin, RoadEditFrom(applied, left: SideFrom(applied.Left, terrCoef: float.NaN))),
            "Road 左 TerrCoef=NaN 抛 InvalidOperationException");
        Assert(doc.Serialize().SequenceEqual(beforeNegative), "被拒绝的 Road 编辑不改变文档字节");
        Assert(doc.UndoCount == undoBeforeNegative, "被拒绝的 Road 编辑不新增 Undo 步");
    }

    static void SignListSynthetic() {
        Console.WriteLine("-- Signs property read/edit API (synthetic) --");
        var doc = new MbdDocument(BuildFullSyntheticMap(V(0, 0, 0), V(0, 258.4f, 0)));
        const uint roadOrigin = 1;
        var road = (MbdFile.Road)doc.GetOrigin(roadOrigin);
        byte[] baseline = doc.Serialize();

        Assert(doc.TryReadSigns(roadOrigin, out IReadOnlyList<SignSnapshot> initial), "TryReadSigns(Road) 返回 true");
        Assert(initial.Count == 0 && road.signCount == 0, "初始 sign 列表为空");
        Assert(!doc.TryReadSigns(0, out _), "TryReadSigns(非 Road) 返回 false");
        Assert(!doc.TryReadSigns(9999, out _), "TryReadSigns(越界) 返回 false");

        var signs = new List<SignEdit> {
            new() {
                SignNum = 3, Offset = 1.5f, Flag = 0x0101, PosCoef = 0.25f, Height = 2.5f, Rotation = 90f,
                Board1 = new SignBoardSnapshot { Road = 1, Text1 = 0x1111, Text2 = 0x2222 },
                Board2 = new SignBoardSnapshot { Road = 2, Text1 = 0x3333, Text2 = 0x4444 },
                Board3 = new SignBoardSnapshot { Road = 3, Text1 = 0x5555, Text2 = 0x6666 },
            },
            new() {
                SignNum = 7, Offset = -2f, Flag = 0x2004, PosCoef = 0.75f, Height = 1f, Rotation = -45f,
                Board1 = new SignBoardSnapshot { Road = 10, Text1 = 0xAAAA, Text2 = 0xBBBB },
                Board2 = new SignBoardSnapshot { Road = 11, Text1 = 0xCCCC, Text2 = 0xDDDD },
                Board3 = new SignBoardSnapshot { Road = 12, Text1 = 0xEEEE, Text2 = 0xFFFF },
            },
        };
        Assert(doc.ApplySignListEdit(roadOrigin, signs), "ApplySignListEdit 新增 2 个 sign 返回 true");
        Assert(road.signCount == 2 && road.signs.Length == 2, "ApplySignListEdit 同步 signCount = signs.Length");
        Assert(doc.IsDirty && doc.UndoCount == 1, "ApplySignListEdit 标记 dirty 且记一步 Undo");
        Assert(doc.TryReadSigns(roadOrigin, out IReadOnlyList<SignSnapshot> read), "ApplySignListEdit 后重读成功");
        Assert(read.Count == 2 && read[0].Index == 0 && read[1].Index == 1,
            "重读 SignSnapshot.Index = 列表序号");
        AssertSignMatches(road.signs[0], read[0], "apply sign[0]");
        AssertSignMatches(road.signs[1], read[1], "apply sign[1]");

        byte[] editedBytes = doc.Serialize();
        var reparsed = MbdFile.FromBytes(editedBytes);
        var reparsedRoad = (MbdFile.Road)reparsed.origins[(int)roadOrigin];
        Assert(reparsedRoad.signCount == 2 && reparsedRoad.signs.Length == 2,
            "serialize→reparse signCount=2 且 signs.Length=2");
        AssertSignMatches(reparsedRoad.signs[0], read[0], "reparse sign[0]");
        AssertSignMatches(reparsedRoad.signs[1], read[1], "reparse sign[1]");

        var roundTrip = new List<SignEdit>(read.Count);
        foreach (SignSnapshot snapshot in read) {
            roundTrip.Add(SignEditFrom(snapshot));
        }
        Assert(!doc.ApplySignListEdit(roadOrigin, roundTrip), "无变化整表替换返回 false");
        Assert(doc.UndoCount == 1, "无变化整表替换不新增 Undo 步");

        Assert(doc.ApplySignListEdit(roadOrigin, new[] { SignEditFrom(read[1]) }), "整表替换为 1 个 sign");
        var one = (MbdFile.Road)MbdFile.FromBytes(doc.Serialize()).origins[(int)roadOrigin];
        Assert(one.signCount == 1 && one.signs.Length == 1 && one.signs[0].signNum == 7,
            "替换后 serialize→reparse signCount=1 且保留 signNum=7");

        Assert(doc.ApplySignListEdit(roadOrigin, Array.Empty<SignEdit>()), "清空 sign 列表");
        var empty = (MbdFile.Road)MbdFile.FromBytes(doc.Serialize()).origins[(int)roadOrigin];
        Assert(empty.signCount == 0 && (empty.signs == null || empty.signs.Length == 0),
            "清空后 serialize→reparse signCount=0");

        Assert(doc.Undo() && doc.Undo() && doc.Undo(), "连续 Undo 3 步 sign 列表编辑");
        Assert(doc.Serialize().SequenceEqual(baseline), "Undo 全部 sign 编辑后字节 == 基线");
        Assert(doc.Redo() && doc.Redo() && doc.Redo(), "连续 Redo 3 步 sign 列表编辑");
        var redone = (MbdFile.Road)MbdFile.FromBytes(doc.Serialize()).origins[(int)roadOrigin];
        Assert(redone.signCount == 0 && (redone.signs == null || redone.signs.Length == 0),
            "Redo 3 步后 sign 列表为空");

        byte[] beforeNegative = doc.Serialize();
        int undoBeforeNegative = doc.UndoCount;
        ExpectThrows<ArgumentNullException>(() => doc.ApplySignListEdit(roadOrigin, null!),
            "ApplySignListEdit(null) 抛 ArgumentNullException");
        ExpectThrows<ArgumentOutOfRangeException>(() => doc.ApplySignListEdit(9999, signs),
            "ApplySignListEdit(越界) 抛 ArgumentOutOfRangeException");
        ExpectThrows<InvalidOperationException>(() => doc.ApplySignListEdit(0, signs),
            "ApplySignListEdit(非 Road) 抛 InvalidOperationException");
        ExpectThrows<ArgumentException>(() => doc.ApplySignListEdit(roadOrigin, new SignEdit[] { null! }),
            "ApplySignListEdit(列表含 null) 抛 ArgumentException");
        ExpectThrows<InvalidOperationException>(
            () => doc.ApplySignListEdit(roadOrigin, new[] { SignEditFrom(read[0], offset: float.NaN) }),
            "sign Offset=NaN 抛 InvalidOperationException");
        ExpectThrows<InvalidOperationException>(
            () => doc.ApplySignListEdit(roadOrigin, new[] { SignEditFrom(read[0], rotation: float.PositiveInfinity) }),
            "sign Rotation=Inf 抛 InvalidOperationException");
        Assert(doc.Serialize().SequenceEqual(beforeNegative), "被拒绝的 sign 编辑不改变文档字节");
        Assert(doc.UndoCount == undoBeforeNegative, "被拒绝的 sign 编辑不新增 Undo 步");
    }

    static void PrefabEditSynthetic() {
        Console.WriteLine("-- Prefab property read/edit API (synthetic; 内存读写) --");
        var doc = new MbdDocument(BuildPrefabMap());
        const uint prefabOrigin = 0;
        var prefab = (MbdFile.Prefab)doc.GetOrigin(prefabOrigin);
        byte[] baseline = doc.Serialize();

        Assert(doc.TryReadPrefab(prefabOrigin, out PrefabSnapshot before), "TryReadPrefab(Prefab) 返回 true");
        Assert(before.OriginIndex == prefabOrigin && before.PrefabNum == (int)prefab.prefabNum
               && before.LookNum == (int)prefab.lookNum, "PrefabSnapshot OriginIndex/PrefabNum/LookNum");
        Assert(before.Unknown == prefab.unknown && before.NodeIndex == prefab.nodeIndex
               && before.RotY == prefab.rotY && before.RotZ == prefab.rotZ && before.Flag == prefab.flag,
            "PrefabSnapshot 标量字段 == Prefab 记录（rotY/rotZ 直传）");
        Assert(before.Distance == prefab.distance, "PrefabSnapshot.Distance == Origin.distance");
        Assert(before.NodeIndexes.SequenceEqual(prefab.indexs), "PrefabSnapshot.NodeIndexes == prefab.indexs");
        Assert(before.Terrain.Count == prefab.terrain.Length, "PrefabSnapshot.Terrain 长度 == prefab.terrain");
        AssertPrefabTerrainMatches(prefab.terrain[0], before.Terrain[0], "TryReadPrefab terrain[0]");

        var full = new MbdDocument(BuildFullSyntheticMap(V(0, 0, 0), V(0, 258.4f, 0)));
        Assert(!full.TryReadPrefab(0, out _), "TryReadPrefab(非 Prefab origin) 返回 false");
        Assert(!doc.TryReadPrefab(9999, out _), "TryReadPrefab(越界 originIndex) 返回 false");

        var reversedIndexes = before.NodeIndexes.Reverse().ToArray();
        var terrain = before.Terrain.ToArray();
        terrain[0] = new PrefabTerrainSnapshot {
            TerrQuad = 7, TerrType = 3, Reserved = 9, TerrMatNum = 4, TerCoef = 2.25f, Tree = 5,
        };
        var edit = new PrefabEdit {
            PrefabNum = before.PrefabNum,
            LookNum = before.LookNum + 1,
            Unknown = 1,
            NodeIndex = 2,
            RotY = 123,
            RotZ = -45,
            Flag = 0x1000A,
            Distance = 2,
            NodeIndexes = reversedIndexes,
            Terrain = terrain,
        };
        Assert(doc.ApplyPrefabEdit(prefabOrigin, edit), "ApplyPrefabEdit 改 Prefab 记录 + indexs + terrain + Distance");
        Assert(doc.IsDirty && doc.UndoCount == 1, "ApplyPrefabEdit 标记 dirty 且记一步 Undo");
        Assert(prefab.lookNum == (uint)edit.LookNum && prefab.unknown == edit.Unknown
               && prefab.nodeIndex == edit.NodeIndex && prefab.rotY == edit.RotY && prefab.rotZ == edit.RotZ
               && prefab.flag == edit.Flag, "ApplyPrefabEdit 写回标量字段（rotY/rotZ 直传）");
        Assert(prefab.distance == edit.Distance, "ApplyPrefabEdit 写回 Origin.distance");
        Assert(prefab.indexs.SequenceEqual(reversedIndexes), "ApplyPrefabEdit 写回 indexs");
        Assert(prefab.terrain[0].terCoef == 2.25f && prefab.terrain[0].terrQuad == 7
               && prefab.terrain[0].terrType == 3 && prefab.terrain[0].reserved == 9,
            "ApplyPrefabEdit 写回 terrain[0]");
        Assert(doc.TryReadPrefab(prefabOrigin, out PrefabSnapshot applied), "ApplyPrefabEdit 后重读成功");
        AssertPrefabMatches(prefab, applied, "apply→re-read");
        Assert(applied.Distance == edit.Distance, "重读 Distance == 编辑值");

        Assert(!doc.ApplyPrefabEdit(prefabOrigin, PrefabEditFrom(applied)), "无变化 PrefabEdit 返回 false");
        Assert(doc.UndoCount == 1, "无变化 PrefabEdit 不新增 Undo 步");

        byte[] beforeNegative = doc.Serialize();
        ExpectThrows<ArgumentNullException>(() => doc.ApplyPrefabEdit(prefabOrigin, null!),
            "ApplyPrefabEdit(null) 抛 ArgumentNullException");
        ExpectThrows<ArgumentOutOfRangeException>(() => doc.ApplyPrefabEdit(9999, edit),
            "ApplyPrefabEdit(越界) 抛 ArgumentOutOfRangeException");
        ExpectThrows<InvalidOperationException>(() => full.ApplyPrefabEdit(0, edit),
            "ApplyPrefabEdit(非 Prefab origin) 抛 InvalidOperationException");
        ExpectThrows<ArgumentException>(() => doc.ApplyPrefabEdit(prefabOrigin, new PrefabEdit {
            NodeIndexes = null!, Terrain = terrain,
        }), "PrefabEdit.NodeIndexes=null 抛 ArgumentException");
        ExpectThrows<InvalidOperationException>(() => doc.ApplyPrefabEdit(prefabOrigin, new PrefabEdit {
            NodeIndexes = reversedIndexes.Take(2).ToArray(), Terrain = terrain,
        }), "indexs 与 terrain 长度不等抛 InvalidOperationException");
        ExpectThrows<InvalidOperationException>(() => doc.ApplyPrefabEdit(prefabOrigin,
                PrefabEditFrom(applied, nodeIndexes: new[] { doc.NodeCount, 0u, 1u })),
            "indexs 元素 >= nodeCount 抛 InvalidOperationException");
        ExpectThrows<InvalidOperationException>(() => doc.ApplyPrefabEdit(prefabOrigin,
                PrefabEditFrom(applied, terrain: new[] {
                    new PrefabTerrainSnapshot { TerCoef = float.NaN },
                    applied.Terrain[1], applied.Terrain[2],
                })),
            "terrain TerCoef=NaN 抛 InvalidOperationException");
        Assert(doc.Serialize().SequenceEqual(beforeNegative), "被拒绝的 Prefab 编辑不改变文档字节");
        Assert(doc.UndoCount == 1, "被拒绝的 Prefab 编辑不新增 Undo 步");
    }

    static void BusStopEditSynthetic() {
        Console.WriteLine("-- BusStop property read/edit API (synthetic) --");
        var doc = new MbdDocument(BuildFullSyntheticMap(V(1, 2, 3), V(0, 258, 0)));
        const uint origin = 8; // BuildFullSyntheticMap: BusStop(3)
        byte[] original = doc.Serialize();

        Assert(doc.TryReadBusStop(origin, out BusStopSnapshot snapshot), "synthetic: TryReadBusStop(BusStop) true");
        Assert(snapshot.OriginIndex == origin && snapshot.NodeIndex == 3, "synthetic: BusStop OriginIndex/NodeIndex");
        Assert(snapshot.StopNum == 0 && snapshot.StopId == 0, "synthetic: BusStop 初始 stopNum/stopId");
        Assert(!doc.TryReadBusStop(0, out _), "synthetic: TryReadBusStop(Model) false");
        Assert(!doc.TryReadBusStop(99, out _), "synthetic: TryReadBusStop(越界) false");
        Assert(!doc.TryReadCity(origin, out _), "synthetic: TryReadCity(BusStop) false");

        var edit = new BusStopEdit { StopNum = 12, StopId = 0xABCDEF01 };
        Assert(doc.ApplyBusStopEdit(origin, edit), "synthetic: ApplyBusStopEdit true");
        Assert(doc.UndoCount == 1, "synthetic: ApplyBusStopEdit 记一步 Undo");
        Assert(doc.TryReadBusStop(origin, out BusStopSnapshot applied), "synthetic: ApplyBusStopEdit 后重读成功");
        Assert(applied.StopNum == 12 && applied.StopId == 0xABCDEF01, "synthetic: BusStop 重读 == 编辑值");
        var parsed = (MbdFile.BusStop)MbdFile.FromBytes(doc.Serialize()).origins[origin];
        Assert(parsed.stopNum == 12 && parsed.stopID == 0xABCDEF01, "synthetic: BusStop 序列化往返字段");
        byte[] editedBytes = doc.Serialize();

        Assert(!doc.ApplyBusStopEdit(origin, BusStopEdit.FromSnapshot(applied)), "synthetic: BusStop 无变化返回 false");
        Assert(doc.UndoCount == 1, "synthetic: BusStop 无变化不新增 Undo 步");
        Assert(doc.Undo(), "synthetic: Undo BusStop 编辑");
        Assert(doc.Serialize().SequenceEqual(original), "synthetic: Undo BusStop 恢复原始字节");
        Assert(doc.Redo() && doc.Serialize().SequenceEqual(editedBytes), "synthetic: Redo BusStop 恢复编辑字节");

        ExpectThrows<ArgumentNullException>(() => doc.ApplyBusStopEdit(origin, null!),
            "synthetic: ApplyBusStopEdit(null) 抛 ArgumentNullException");
        ExpectThrows<ArgumentOutOfRangeException>(() => doc.ApplyBusStopEdit(99, edit),
            "synthetic: ApplyBusStopEdit(越界) 抛 ArgumentOutOfRangeException");
        ExpectThrows<InvalidOperationException>(() => doc.ApplyBusStopEdit(0, edit),
            "synthetic: ApplyBusStopEdit(Model) 抛 InvalidOperationException");
    }

    static void CityEditSynthetic() {
        Console.WriteLine("-- City property read/edit API (synthetic) --");
        var doc = new MbdDocument(BuildFullSyntheticMap(V(1, 2, 3), V(0, 258, 0)));
        const uint origin = 6; // BuildFullSyntheticMap: City(4)
        byte[] original = doc.Serialize();

        Assert(doc.TryReadCity(origin, out CitySnapshot snapshot), "synthetic: TryReadCity(City) true");
        Assert(snapshot.OriginIndex == origin && snapshot.NodeIndex == 4, "synthetic: City OriginIndex/NodeIndex");
        Assert(snapshot.CityName == 0 && snapshot.Width == 100f && snapshot.Height == 100f,
            "synthetic: City 初始 width/height/name");
        Assert(!doc.TryReadCity(0, out _), "synthetic: TryReadCity(Model) false");
        Assert(!doc.TryReadCity(99, out _), "synthetic: TryReadCity(越界) false");
        Assert(!doc.TryReadBusStop(origin, out _), "synthetic: TryReadBusStop(City) false");

        var edit = new CityEdit { CityName = 0x1122334455667788UL, Width = 120.5f, Height = 90.25f };
        Assert(doc.ApplyCityEdit(origin, edit), "synthetic: ApplyCityEdit true");
        Assert(doc.UndoCount == 1, "synthetic: ApplyCityEdit 记一步 Undo");
        Assert(doc.TryReadCity(origin, out CitySnapshot applied), "synthetic: ApplyCityEdit 后重读成功");
        Assert(applied.CityName == edit.CityName && applied.Width == edit.Width && applied.Height == edit.Height,
            "synthetic: City 重读 == 编辑值");
        var parsed = (MbdFile.City)MbdFile.FromBytes(doc.Serialize()).origins[origin];
        Assert(parsed.cityName.Value == edit.CityName && parsed.width == edit.Width && parsed.height == edit.Height,
            "synthetic: City 序列化往返字段");

        Assert(!doc.ApplyCityEdit(origin, CityEdit.FromSnapshot(applied)), "synthetic: City 无变化返回 false");
        Assert(doc.UndoCount == 1, "synthetic: City 无变化不新增 Undo 步");
        Assert(doc.Undo(), "synthetic: Undo City 编辑");
        Assert(doc.Serialize().SequenceEqual(original), "synthetic: Undo City 恢复原始字节");

        ExpectThrows<ArgumentNullException>(() => doc.ApplyCityEdit(origin, null!),
            "synthetic: ApplyCityEdit(null) 抛 ArgumentNullException");
        ExpectThrows<ArgumentOutOfRangeException>(() => doc.ApplyCityEdit(99, edit),
            "synthetic: ApplyCityEdit(越界) 抛 ArgumentOutOfRangeException");
        ExpectThrows<InvalidOperationException>(() => doc.ApplyCityEdit(0, edit),
            "synthetic: ApplyCityEdit(Model) 抛 InvalidOperationException");
        ExpectThrows<InvalidOperationException>(() => doc.ApplyCityEdit(origin,
                new CityEdit { Width = float.NaN, Height = 1f }),
            "synthetic: City Width=NaN 抛 InvalidOperationException");
        ExpectThrows<InvalidOperationException>(() => doc.ApplyCityEdit(origin,
                new CityEdit { Width = 1f, Height = float.PositiveInfinity }),
            "synthetic: City Height=Inf 抛 InvalidOperationException");
    }

    static void MoverEditSynthetic() {
        Console.WriteLine("-- Mover property read/edit API (synthetic) --");
        MbdFile map = BuildFullSyntheticMap(V(1, 2, 3), V(0, 258, 0));
        var moverRecord = (MbdFile.Mover)map.origins[4];
        moverRecord.tangentCount = 1;
        moverRecord.tangents = [2.0f];
        moverRecord.nodeCount = 2;
        moverRecord.nodeIndexs = [1, 2];
        var doc = new MbdDocument(map);
        const uint origin = 4;
        byte[] original = doc.Serialize();

        Assert(doc.TryReadMover(origin, out MoverSnapshot snapshot), "synthetic: TryReadMover(Mover) true");
        Assert(snapshot.OriginIndex == origin && snapshot.NodeIndex == 1, "synthetic: Mover OriginIndex/NodeIndex=首节点");
        Assert(snapshot.NodeCount == 2 && snapshot.TangentCount == 1, "synthetic: Mover NodeCount=2/TangentCount=1");
        Assert(snapshot.NodeIndexes.SequenceEqual(new uint[] { 1, 2 }) && snapshot.Tangents.SequenceEqual(new[] { 2.0f }),
            "synthetic: Mover 初始 tangents/nodeIndexs");
        Assert(!doc.TryReadMover(0, out _), "synthetic: TryReadMover(Model) false");
        Assert(!doc.TryReadMover(99, out _), "synthetic: TryReadMover(越界) false");
        Assert(!doc.TryReadBuilding(origin, out _), "synthetic: TryReadBuilding(Mover) false");

        var edit = new MoverEdit {
            MoverNum = 7,
            Speed = 3.5f,
            Delay = 1.25f,
            Flag = 0x08,
            Distance = 3,
            Tangents = [1.5f, 2.5f],
            NodeIndexes = [2, 3],
        };
        Assert(doc.ApplyMoverEdit(origin, edit), "synthetic: ApplyMoverEdit true（2 节点边界）");
        Assert(doc.UndoCount == 1, "synthetic: ApplyMoverEdit 记一步 Undo");
        Assert(doc.TryReadMover(origin, out MoverSnapshot applied), "synthetic: ApplyMoverEdit 后重读成功");
        Assert(applied.MoverNum == 7 && applied.Speed == 3.5f && applied.Delay == 1.25f && applied.Flag == 0x08,
            "synthetic: Mover 重读记录字段 == 编辑值");
        Assert(applied.Distance == 3, "synthetic: Mover 重读 Distance == 3");
        Assert(applied.NodeIndexes.SequenceEqual(new uint[] { 2, 3 }) && applied.Tangents.SequenceEqual(new[] { 1.5f, 2.5f }),
            "synthetic: Mover 重读数组 == 编辑值");
        var parsed = (MbdFile.Mover)MbdFile.FromBytes(doc.Serialize()).origins[origin];
        Assert(parsed.tangentCount == 2 && parsed.tangents.SequenceEqual(new[] { 1.5f, 2.5f })
               && parsed.nodeCount == 2 && parsed.nodeIndexs.SequenceEqual(new uint[] { 2, 3 })
               && parsed.moverNum == 7 && parsed.flag == 0x08 && parsed.distance == 3,
            "synthetic: Mover 序列化按数组长度同步 tangentCount/nodeCount 并往返");

        Assert(!doc.ApplyMoverEdit(origin, MoverEdit.FromSnapshot(applied)), "synthetic: Mover 无变化返回 false");
        Assert(doc.UndoCount == 1, "synthetic: Mover 无变化不新增 Undo 步");
        Assert(doc.Undo(), "synthetic: Undo Mover 编辑");
        Assert(doc.Serialize().SequenceEqual(original), "synthetic: Undo Mover 恢复原始字节");

        ExpectThrows<ArgumentNullException>(() => doc.ApplyMoverEdit(origin, null!),
            "synthetic: ApplyMoverEdit(null) 抛 ArgumentNullException");
        ExpectThrows<ArgumentOutOfRangeException>(() => doc.ApplyMoverEdit(99, edit),
            "synthetic: ApplyMoverEdit(越界) 抛 ArgumentOutOfRangeException");
        ExpectThrows<InvalidOperationException>(() => doc.ApplyMoverEdit(0, edit),
            "synthetic: ApplyMoverEdit(Model) 抛 InvalidOperationException");
        ExpectThrows<InvalidOperationException>(() => doc.ApplyMoverEdit(origin,
                MoverEditFrom(snapshot, nodeIndexes: [1])),
            "synthetic: Mover 节点数 < 2 抛 InvalidOperationException");
        ExpectThrows<InvalidOperationException>(() => doc.ApplyMoverEdit(origin,
                MoverEditFrom(snapshot, nodeIndexes: [2, (uint)doc.NodeCount])),
            "synthetic: Mover 节点越界抛 InvalidOperationException");
        ExpectThrows<InvalidOperationException>(() => doc.ApplyMoverEdit(origin,
                MoverEditFrom(snapshot, speed: float.NaN)),
            "synthetic: Mover Speed=NaN 抛 InvalidOperationException");
        ExpectThrows<InvalidOperationException>(() => doc.ApplyMoverEdit(origin,
                MoverEditFrom(snapshot, tangents: [float.PositiveInfinity])),
            "synthetic: Mover Tangent=Inf 抛 InvalidOperationException");
        ExpectThrows<ArgumentException>(() => doc.ApplyMoverEdit(origin, new MoverEdit {
                MoverNum = snapshot.MoverNum, Speed = snapshot.Speed, Delay = snapshot.Delay,
                Flag = snapshot.Flag, Distance = snapshot.Distance,
                Tangents = null!, NodeIndexes = (uint[])snapshot.NodeIndexes.Clone(),
            }),
            "synthetic: Mover Tangents=null 抛 ArgumentException");
        ExpectThrows<ArgumentException>(() => doc.ApplyMoverEdit(origin, new MoverEdit {
                MoverNum = snapshot.MoverNum, Speed = snapshot.Speed, Delay = snapshot.Delay,
                Flag = snapshot.Flag, Distance = snapshot.Distance,
                Tangents = (float[])snapshot.Tangents.Clone(), NodeIndexes = null!,
            }),
            "synthetic: Mover NodeIndexes=null 抛 ArgumentException");
        ExpectThrows<ArgumentOutOfRangeException>(() => doc.ApplyMoverEdit(origin,
                MoverEditFrom(snapshot, distance: 4)),
            "synthetic: Mover Distance=4 抛 ArgumentOutOfRangeException");
    }

    static void MissionModelEditSynthetic() {
        Console.WriteLine("-- MissionModel property read/edit API (synthetic) --");
        var doc = new MbdDocument(BuildFullSyntheticMap(V(1, 2, 3), V(0, 258, 0)));
        const uint origin = 10; // BuildFullSyntheticMap: MissionModel(1)
        byte[] original = doc.Serialize();

        Assert(doc.TryReadMissionModel(origin, out MissionModelSnapshot snapshot),
            "synthetic: TryReadMissionModel(MissionModel) true");
        Assert(snapshot.OriginIndex == origin && snapshot.NodeIndex == 1, "synthetic: MissionModel OriginIndex/NodeIndex");
        Assert(snapshot.MissionNames.Length == 0 && VecExact(snapshot.Scale, Vec3.One),
            "synthetic: MissionModel 初始 names/scale");
        Assert(!doc.TryReadMissionModel(0, out _), "synthetic: TryReadMissionModel(Model) false");
        Assert(!doc.TryReadMissionModel(99, out _), "synthetic: TryReadMissionModel(越界) false");
        Assert(!doc.TryReadMover(origin, out _), "synthetic: TryReadMover(MissionModel) false");

        var edit = new MissionModelEdit {
            ModelNum = 0,
            MatNum = 3,
            Rotation = V(10, 20, 30),
            Scale = V(2, 1, 1),
            Distance = 2,
            MissionNames = [0x1122334455667788UL, 0x42UL],
        };
        Assert(doc.ApplyMissionModelEdit(origin, edit), "synthetic: ApplyMissionModelEdit true");
        Assert(doc.UndoCount == 1, "synthetic: ApplyMissionModelEdit 记一步 Undo");
        Assert(doc.TryReadMissionModel(origin, out MissionModelSnapshot applied),
            "synthetic: ApplyMissionModelEdit 后重读成功");
        Assert(applied.MatNum == 3 && VecExact(applied.Rotation, edit.Rotation) && VecExact(applied.Scale, edit.Scale)
               && applied.MissionNames.SequenceEqual(edit.MissionNames),
            "synthetic: MissionModel 重读 == 编辑值");
        Assert(applied.Distance == 2, "synthetic: MissionModel 重读 Distance == 2");
        var parsed = (MbdFile.MissionModel)MbdFile.FromBytes(doc.Serialize()).origins[origin];
        Assert(parsed.matNum == 3 && parsed.missionCount == 2 && parsed.missionName.SequenceEqual(edit.MissionNames)
               && parsed.distance == 2,
            "synthetic: MissionModel 序列化 missionCount 按列表长度同步并往返");

        Assert(!doc.ApplyMissionModelEdit(origin, MissionModelEdit.FromSnapshot(applied)),
            "synthetic: MissionModel 无变化返回 false");
        Assert(doc.UndoCount == 1, "synthetic: MissionModel 无变化不新增 Undo 步");
        Assert(doc.Undo(), "synthetic: Undo MissionModel 编辑");
        Assert(doc.Serialize().SequenceEqual(original), "synthetic: Undo MissionModel 恢复原始字节");

        ExpectThrows<ArgumentNullException>(() => doc.ApplyMissionModelEdit(origin, null!),
            "synthetic: ApplyMissionModelEdit(null) 抛 ArgumentNullException");
        ExpectThrows<ArgumentOutOfRangeException>(() => doc.ApplyMissionModelEdit(99, edit),
            "synthetic: ApplyMissionModelEdit(越界) 抛 ArgumentOutOfRangeException");
        ExpectThrows<InvalidOperationException>(() => doc.ApplyMissionModelEdit(0, edit),
            "synthetic: ApplyMissionModelEdit(Model) 抛 InvalidOperationException");
        ExpectThrows<ArgumentException>(() => doc.ApplyMissionModelEdit(origin, new MissionModelEdit {
                ModelNum = snapshot.ModelNum, MatNum = snapshot.MatNum, Rotation = snapshot.Rotation,
                Scale = snapshot.Scale, Distance = snapshot.Distance, MissionNames = null!,
            }),
            "synthetic: MissionNames=null 抛 ArgumentException");
        ExpectThrows<InvalidOperationException>(() => doc.ApplyMissionModelEdit(origin,
                MissionModelEditFrom(snapshot, rotation: new Vec3(float.NaN, 0, 0))),
            "synthetic: MissionModel Rotation=NaN 抛 InvalidOperationException");
        ExpectThrows<InvalidOperationException>(() => doc.ApplyMissionModelEdit(origin,
                MissionModelEditFrom(snapshot, scale: new Vec3(1, 1, float.PositiveInfinity))),
            "synthetic: MissionModel Scale=Inf 抛 InvalidOperationException");
        ExpectThrows<ArgumentOutOfRangeException>(() => doc.ApplyMissionModelEdit(origin,
                MissionModelEditFrom(snapshot, distance: 4)),
            "synthetic: MissionModel Distance=4 抛 ArgumentOutOfRangeException");
    }

    static void BuildingEditSynthetic() {
        Console.WriteLine("-- Building property read/edit API (synthetic) --");
        var doc = new MbdDocument(BuildFullSyntheticMap(V(1, 2, 3), V(0, 258, 0)));
        const uint origin = 3; // BuildFullSyntheticMap: Building(1)
        byte[] original = doc.Serialize();

        Assert(doc.TryReadBuilding(origin, out BuildingSnapshot snapshot), "synthetic: TryReadBuilding(Building) true");
        Assert(snapshot.OriginIndex == origin && snapshot.NodeIndex == 1, "synthetic: Building OriginIndex/NodeIndex");
        Assert(snapshot.Index0 == 1 && snapshot.Index1 == 2 && snapshot.Index2 == 3 && snapshot.Index3 == 4,
            "synthetic: Building index0..3");
        Assert(snapshot.FirstBuilding == 0xFFFFFFFF && snapshot.FbLook == 0xFFFFFFFF,
            "synthetic: Building 初始 firstBuilding/fbLook=0xFFFFFFFF（无）");
        Assert(snapshot.Models.Length == 0 && snapshot.Adds.Length == 0, "synthetic: Building 初始 models/adds 空");
        Assert(!doc.TryReadBuilding(0, out _), "synthetic: TryReadBuilding(Model) false");
        Assert(!doc.TryReadBuilding(99, out _), "synthetic: TryReadBuilding(越界) false");
        Assert(!doc.TryReadCity(origin, out _), "synthetic: TryReadCity(Building) false");

        var edit = new BuildingEdit {
            BuildingNum = 5,
            FirstBuilding = 0xFFFFFFFF,
            FbLook = 0xFFFFFFFF,
            Seed = 7,
            Float1 = 2.5f,
            Flag = 0x10,
            Distance = 2,
            Models = [
                new BuildingModelSnapshot(1, 2, 3, 4),
                new BuildingModelSnapshot(5, 6, 7, 8),
            ],
            Adds = [new BuildingAddSnapshot(9, 10, 11, 12)],
        };
        Assert(doc.ApplyBuildingEdit(origin, edit), "synthetic: ApplyBuildingEdit true");
        Assert(doc.UndoCount == 1, "synthetic: ApplyBuildingEdit 记一步 Undo");
        Assert(doc.TryReadBuilding(origin, out BuildingSnapshot applied), "synthetic: ApplyBuildingEdit 后重读成功");
        Assert(applied.BuildingNum == 5 && applied.Seed == 7 && applied.Float1 == 2.5f
               && applied.Flag == 0x10 && applied.Distance == 2,
            "synthetic: Building 重读记录字段 == 编辑值");
        Assert(applied.FirstBuilding == 0xFFFFFFFF && applied.FbLook == 0xFFFFFFFF,
            "synthetic: Building 无 first building 可写回（0xFFFFFFFF 保留）");
        Assert(applied.Models.Length == 2 && applied.Adds.Length == 1
               && applied.Models[0].ModelNum == 1 && applied.Models[1].AccLook == 8
               && applied.Adds[0].Unbyte == 12,
            "synthetic: Building 重读 models/adds == 编辑值");
        var parsed = (MbdFile.Building)MbdFile.FromBytes(doc.Serialize()).origins[origin];
        Assert(parsed.modelCount == 2 && parsed.models.Length == 2 && parsed.models[0].baseLook == 2
               && parsed.addCount == 1 && parsed.adds.Length == 1 && parsed.adds[0].topModel == 10
               && parsed.firstBuilding == 0xFFFFFFFF && parsed.fbLook == 0xFFFFFFFF,
            "synthetic: Building 序列化按数组长度同步 modelCount/addCount 并往返");

        Assert(!doc.ApplyBuildingEdit(origin, BuildingEdit.FromSnapshot(applied)),
            "synthetic: Building 无变化返回 false");
        Assert(doc.UndoCount == 1, "synthetic: Building 无变化不新增 Undo 步");
        Assert(doc.Undo(), "synthetic: Undo Building 编辑");
        Assert(doc.Serialize().SequenceEqual(original), "synthetic: Undo Building 恢复原始字节");

        ExpectThrows<ArgumentNullException>(() => doc.ApplyBuildingEdit(origin, null!),
            "synthetic: ApplyBuildingEdit(null) 抛 ArgumentNullException");
        ExpectThrows<ArgumentOutOfRangeException>(() => doc.ApplyBuildingEdit(99, edit),
            "synthetic: ApplyBuildingEdit(越界) 抛 ArgumentOutOfRangeException");
        ExpectThrows<InvalidOperationException>(() => doc.ApplyBuildingEdit(0, edit),
            "synthetic: ApplyBuildingEdit(Model) 抛 InvalidOperationException");
        ExpectThrows<ArgumentException>(() => doc.ApplyBuildingEdit(origin, new BuildingEdit {
                BuildingNum = snapshot.BuildingNum, FirstBuilding = snapshot.FirstBuilding,
                FbLook = snapshot.FbLook, Seed = snapshot.Seed, Float1 = snapshot.Float1,
                Flag = snapshot.Flag, Distance = snapshot.Distance,
                Models = null!, Adds = (BuildingAddSnapshot[])snapshot.Adds.Clone(),
            }),
            "synthetic: Building Models=null 抛 ArgumentException");
        ExpectThrows<ArgumentException>(() => doc.ApplyBuildingEdit(origin, new BuildingEdit {
                BuildingNum = snapshot.BuildingNum, FirstBuilding = snapshot.FirstBuilding,
                FbLook = snapshot.FbLook, Seed = snapshot.Seed, Float1 = snapshot.Float1,
                Flag = snapshot.Flag, Distance = snapshot.Distance,
                Models = (BuildingModelSnapshot[])snapshot.Models.Clone(), Adds = null!,
            }),
            "synthetic: Building Adds=null 抛 ArgumentException");
        ExpectThrows<InvalidOperationException>(() => doc.ApplyBuildingEdit(origin,
                BuildingEditFrom(snapshot, float1: float.NaN)),
            "synthetic: Building Float1=NaN 抛 InvalidOperationException");
    }

    // ==================================================================
    // L2：真实数据（挂 base）
    // ==================================================================

    static void RealDocumentByteIdentity() {
        Console.WriteLine("-- real maps: document byte identity + validation --");
        int passed = 0;
        foreach ((string name, string rel) in RealMaps) {
            if (!GamePaths.Vfs.Exists(rel)) {
                Console.WriteLine($"  [SKIP] {name}: not in base");
                continue;
            }
            byte[] original = ReadVfs(rel);
            try {
                MbdDocument doc = MbdDocument.FromBytes(original, rel);
                Assert(doc.Serialize().SequenceEqual(original),
                    $"{name}: document serialize == original bytes ({original.Length} B)");
                Assert(doc.Tail != null && doc.Tail.HasValidMarker, $"{name}: tail + marker");
                if (doc.Tail != null) {
                    Assert(Near(MbdTailBlock.CameraHeightForParam(doc.Tail.CameraParam),
                            doc.Tail.EditorCamera.y, 0.05f),
                        $"{name}: V7↔cameraY formula |V7*10250-250 - cameraY| < 0.05");
                }
                MbdValidationReport report = doc.Validate(original.Length);
                Assert(!report.HasErrors, $"{name}: validation 0 error: {report.Summary()}");
                passed++;
            } catch (Exception e) {
                Fail($"{name}: unexpected document error {e.GetType().Name}: {e.Message}");
            }
        }
        Console.WriteLine($"  real maps: {passed} document-level byte-identical + valid");
    }

    static void RealEndToEnd() {
        Console.WriteLine("-- real maps: end-to-end edit → serialize → save → reload --");
        const string defaultPath = "/map/test-default.mbd";
        const string cameraPath = "/map/test-move-camera.mbd";
        const string startPath = "/map/test-move-start.mbd";
        if (!GamePaths.Vfs.Exists(defaultPath)) {
            Console.WriteLine("  [SKIP] test-default.mbd not in base");
            return;
        }
        string dir = CreateTempDir("real");
        try {
            byte[] defaults = ReadVfs(defaultPath);
            MbdDocument defDoc = MbdDocument.Open(defaultPath);
            Assert(defDoc.OriginCount == 1 && defDoc.NodeCount == 1, "test-default counts = 1/1");
            MbdTailBlock defTail = defDoc.Tail!;
            Assert(VecNear(defTail.RunMapStart, Vec3.Zero), "test-default start = (0,0,0)");
            Assert(Near(defTail.EditorCamera.y, 258.4f, 0.01f), "test-default camera Y = 258.4");
            Assert(Near(defTail.CameraParam, 0.0496f, 1e-4f), "test-default V7 = 0.0496");
            Assert(Near(MbdTailBlock.CameraHeightForParam(defTail.CameraParam), 258.4f, 0.05f),
                "test-default: V7*10250-250 = 258.4");
            Assert(defDoc.Serialize().SequenceEqual(defaults), "test-default unmodified serialize is byte-identical");

            // 改起点：只改尾块 +0x00；地图体逐字节不变；V7/相机保留
            var newStart = V(50.8876f, 0f, -39.1963f);
            Assert(defDoc.SetStartPosition(newStart), "test-default: set start");
            byte[] edited = defDoc.Serialize();
            var editedBack = MbdFile.FromBytes(edited);
            MbdTailBlock editedTail = MbdTailBlock.FromMbd(editedBack)!;
            Assert(VecNear(editedTail.RunMapStart, newStart, 1e-4f), "test-default: reparsed start = edited start");
            Assert(VecNear(editedTail.EditorCamera, defTail.EditorCamera), "test-default: camera preserved");
            Assert(editedTail.CameraParam == defTail.CameraParam, "test-default: V7 preserved (start edit only)");
            Assert(Near(MbdTailBlock.CameraHeightForParam(editedTail.CameraParam), editedTail.EditorCamera.y, 0.05f),
                "test-default: V7↔cameraY formula still holds after start edit");
            Assert(edited.AsSpan(0, edited.Length - MbdFile.EditorTailSize)
                    .SequenceEqual(defaults.AsSpan(0, defaults.Length - MbdFile.EditorTailSize)),
                "test-default: map body byte-identical after start edit");
            string target = Path.Combine(dir, "test-default-edited.mbd");
            defDoc.SaveAtomic(target);
            MbdDocument reloaded = MbdDocument.FromBytes(File.ReadAllBytes(target));
            Assert(VecNear(reloaded.Tail!.RunMapStart, newStart, 1e-4f), "test-default: saved+reloaded start");
            Assert(reloaded.Tail.HasValidMarker, "test-default: saved+reloaded tail marker");

            // 移动节点：序列化重解析 + 保存重读
            Vec3 originalPos = defDoc.GetNode(0).position;
            var delta = V(2.5f, -1.25f, 3.75f);
            Assert(defDoc.MoveNode(0, delta), "test-default: move node");
            var movedBack = MbdFile.FromBytes(defDoc.Serialize());
            Assert(VecNear(movedBack.nodes[0].position, V(originalPos.x + delta.x, originalPos.y + delta.y,
                originalPos.z + delta.z)), "test-default: reparse node position after move");
            string nodeTarget = Path.Combine(dir, "test-default-moved.mbd");
            defDoc.SaveAtomic(nodeTarget);
            MbdDocument movedReloaded = MbdDocument.FromBytes(File.ReadAllBytes(nodeTarget));
            Assert(VecNear(movedReloaded.GetNode(0).position, defDoc.GetNode(0).position),
                "test-default: saved+reloaded node position");
            Assert(movedReloaded.Validate().HasErrors == false, "test-default: edited document validates");

            // test-move-camera：改起点 → 相机/V7 保留（原版 A/B 语义）
            if (GamePaths.Vfs.Exists(cameraPath)) {
                byte[] camBytes = ReadVfs(cameraPath);
                MbdDocument camDoc = MbdDocument.Open(cameraPath);
                MbdTailBlock camTail = camDoc.Tail!;
                Assert(Near(camTail.CameraParam, 0.0408f, 1e-4f), "test-move-camera: V7 = 0.0408");
                Assert(Near(MbdTailBlock.CameraHeightForParam(camTail.CameraParam), 168.2f, 0.05f),
                    "test-move-camera: V7*10250-250 = 168.2");
                Assert(VecNear(camTail.RunMapStart, Vec3.Zero), "test-move-camera: start = (0,0,0)");
                var camStart = V(-20.5f, 0f, 12.25f);
                camDoc.SetStartPosition(camStart);
                MbdTailBlock camAfter = MbdTailBlock.FromMbd(MbdFile.FromBytes(camDoc.Serialize()))!;
                Assert(VecNear(camAfter.RunMapStart, camStart, 1e-4f), "test-move-camera: start updated");
                Assert(VecNear(camAfter.EditorCamera, camTail.EditorCamera), "test-move-camera: camera preserved");
                Assert(camAfter.CameraParam == camTail.CameraParam, "test-move-camera: V7 preserved");
                Assert(Near(MbdTailBlock.CameraHeightForParam(camAfter.CameraParam), camAfter.EditorCamera.y, 0.05f),
                    "test-move-camera: V7↔cameraY formula holds");
                Assert(camDoc.Serialize().AsSpan(0, camBytes.Length - MbdFile.EditorTailSize)
                        .SequenceEqual(camBytes.AsSpan(0, camBytes.Length - MbdFile.EditorTailSize)),
                    "test-move-camera: map body untouched");
            }

            // test-move-start：改相机 → 起点/V7 保留
            if (GamePaths.Vfs.Exists(startPath)) {
                byte[] startBytes = ReadVfs(startPath);
                MbdDocument startDoc = MbdDocument.Open(startPath);
                MbdTailBlock startTail = startDoc.Tail!;
                Assert(Near(startTail.RunMapStart.x, 50.8876f, 0.01f), "test-move-start: start X = 50.888");
                Assert(Near(startTail.RunMapStart.z, -39.1963f, 0.01f), "test-move-start: start Z = -39.196");
                Assert(Near(startTail.CameraParam, 0.0496f, 1e-4f), "test-move-start: V7 = 0.0496");
                var newCamera = V(-60.5f, 150.25f, -40.75f);
                float newV7 = MbdTailBlock.DeriveCameraParamClamped(newCamera.y);
                startDoc.SetEditorCamera(newCamera);
                MbdTailBlock startAfter = MbdTailBlock.FromMbd(MbdFile.FromBytes(startDoc.Serialize()))!;
                Assert(VecNear(startAfter.EditorCamera, newCamera), "test-move-start: camera updated");
                Assert(VecNear(startAfter.RunMapStart, startTail.RunMapStart), "test-move-start: start preserved");
                Assert(startAfter.CameraParam == newV7, "test-move-start: V7 re-derived from new camera Y");
                Assert(Near(MbdTailBlock.CameraHeightForParam(startAfter.CameraParam), newCamera.y, 0.05f),
                    "test-move-start: |V7*10250-250 - cameraY| < 0.05 after camera edit");
                Assert(startDoc.Serialize().AsSpan(0, startBytes.Length - MbdFile.EditorTailSize)
                        .SequenceEqual(startBytes.AsSpan(0, startBytes.Length - MbdFile.EditorTailSize)),
                    "test-move-start: map body untouched");
            }
        } finally {
            CleanupDir(dir);
        }
    }

    // ------------------------------------------------------------------
    // Model 属性编辑 API（需 base：ApplyModelEdit 的 ModelNum 校验依赖 model.def）
    // ------------------------------------------------------------------

    static void RealModelEdit() {
        Console.WriteLine("-- Model property edit API (base) --");
        int modelDefCount = ModelDefLoader.Count;
        Assert(modelDefCount > 0, "model.def loaded → ModelNum 越界校验可用");
        if (modelDefCount <= 0) {
            Console.WriteLine("  [SKIP] model.def 为空，跳过 ApplyModelEdit 断言");
            return;
        }

        SyntheticModelApplyEdit(modelDefCount);
        TestDefaultModelSaveReload();
    }

    /// <summary>
    /// 合成文档上的 ApplyModelEdit 全路径（挂 base 后 model.def 可加载，才能测 ModelNum 越界）。
    /// 覆盖：改 6 个字段 → 重读一致 + node.position 同步；无变化不产生 Undo；Undo/Redo 字节回滚；
    /// NaN/Inf 与类型/索引/ModelNum 负例（拒绝时文档字节与 Undo 数均不变）；Distance&gt;3 仍写入。
    /// </summary>
    static void SyntheticModelApplyEdit(int modelDefCount) {
        var doc = new MbdDocument(BuildFullSyntheticMap(V(0, 0, 0), V(0, 258.4f, 0)));
        const uint modelOrigin = 0;
        Assert(doc.TryReadModel(modelOrigin, out ModelSnapshot before), "synthetic: TryReadModel before edit");
        uint modelNodeIndex = before.NodeIndex;
        byte[] baselineBytes = doc.Serialize();
        int undoBefore = doc.UndoCount;

        uint validModelNum = modelDefCount > 3 ? 3u : 0u;
        var edit = new ModelEdit {
            Position = V(123.5f, -4.25f, 67.75f),
            RotationDegrees = V(10f, 20.5f, -30.25f),
            Scale = V(1.5f, 2f, 0.75f),
            ModelNum = validModelNum,
            MatNum = 2,
            Distance = 2,
        };
        Assert(doc.ApplyModelEdit(modelOrigin, edit), "ApplyModelEdit 改 6 字段返回 true");
        Assert(doc.IsDirty, "ApplyModelEdit 标记 dirty");
        Assert(doc.UndoCount == undoBefore + 1, "ApplyModelEdit 恰好记一步 Undo");
        byte[] editedBytes = doc.Serialize();
        Assert(!editedBytes.SequenceEqual(baselineBytes), "编辑后序列化字节与基线不同");
        Assert(VecExact(doc.GetNode(modelNodeIndex).position, edit.Position),
            "ApplyModelEdit 同步 node.position（Position 来源）");

        Assert(doc.TryReadModel(modelOrigin, out ModelSnapshot applied), "ApplyModelEdit 后重读成功");
        Assert(applied.OriginIndex == modelOrigin && applied.NodeIndex == modelNodeIndex,
            "ApplyModelEdit 保持 OriginIndex/NodeIndex");
        AssertModelMatches(applied, edit, "apply → re-read");

        // 无变化再次 Apply → false，且不新增 Undo 步
        Assert(!doc.ApplyModelEdit(modelOrigin, ModelEdit.FromSnapshot(applied)),
            "无变化 ModelEdit.FromSnapshot 重放返回 false");
        Assert(doc.UndoCount == undoBefore + 1, "无变化 Apply 不新增 Undo 步");

        // Undo → 字节精确回到编辑前；Redo 恢复编辑后字节
        Assert(doc.Undo(), "Undo Model 属性编辑");
        Assert(doc.Serialize().SequenceEqual(baselineBytes), "Undo 后序列化字节 == 编辑前");
        Assert(doc.TryReadModel(modelOrigin, out ModelSnapshot undone), "Undo 后重读成功");
        AssertModelMatches(undone, ModelEdit.FromSnapshot(before), "Undo 恢复全部 Model 字段");
        Assert(!doc.IsDirty, "Undo 回到基线清除 dirty");
        Assert(doc.Redo(), "Redo Model 属性编辑");
        Assert(doc.Serialize().SequenceEqual(editedBytes), "Redo 后序列化字节 == 编辑后");
        Assert(doc.TryReadModel(modelOrigin, out ModelSnapshot redone), "Redo 后重读成功");
        AssertModelMatches(redone, edit, "Redo 恢复全部 Model 字段");

        // OriginHandle 入口
        var handleEdit = EditFrom(redone, position: V(1, 2, 3), distance: 1);
        Assert(doc.ApplyModelEdit(doc.HandleOfOrigin(modelOrigin), handleEdit), "ApplyModelEdit(handle) 返回 true");
        Assert(doc.TryReadModel(doc.HandleOfOrigin(modelOrigin), out ModelSnapshot handleRead),
            "TryReadModel(handle) 重读成功");
        AssertModelMatches(handleRead, handleEdit, "handle apply → re-read");

        // Distance > 3：原版钳制范围外仍按输入写入（仅告警）
        var farEdit = EditFrom(handleRead, distance: 5);
        Assert(doc.ApplyModelEdit(modelOrigin, farEdit), "Distance>3 仍写入（只告警）");
        Assert(doc.TryReadModel(modelOrigin, out ModelSnapshot farRead), "Distance>3 重读成功");
        Assert(farRead.Distance == 5, "Distance>3 原样写入");
        var farReparsed = MbdFile.FromBytes(doc.Serialize());
        Assert(((MbdFile.Model)farReparsed.origins[(int)modelOrigin]).distance == 5,
            "Distance>3 serialize→reparse 保留");
        Assert(VecExact(farReparsed.nodes[(int)modelNodeIndex].position, farRead.Position),
            "serialize→reparse 节点位置一致");

        // 负例：拒绝时文档字节与 Undo 数不变
        byte[] beforeNegative = doc.Serialize();
        int undoBeforeNegative = doc.UndoCount;
        ExpectThrows<InvalidOperationException>(
            () => doc.ApplyModelEdit(modelOrigin, EditFrom(farRead, position: V(float.NaN, 0, 0))),
            "NaN Position 抛 InvalidOperationException");
        ExpectThrows<InvalidOperationException>(
            () => doc.ApplyModelEdit(modelOrigin, EditFrom(farRead, rotation: V(0, float.PositiveInfinity, 0))),
            "Inf Rotation 抛 InvalidOperationException");
        ExpectThrows<InvalidOperationException>(
            () => doc.ApplyModelEdit(modelOrigin, EditFrom(farRead, scale: V(1, float.NaN, 1))),
            "NaN Scale 抛 InvalidOperationException");
        ExpectThrows<InvalidOperationException>(() => doc.ApplyModelEdit(1, farEdit),
            "ApplyModelEdit(非 Model origin) 抛 InvalidOperationException");
        ExpectThrows<ArgumentOutOfRangeException>(() => doc.ApplyModelEdit(9999, farEdit),
            "ApplyModelEdit(越界 originIndex) 抛 ArgumentOutOfRangeException");
        ExpectThrows<ArgumentNullException>(() => doc.ApplyModelEdit(modelOrigin, null!),
            "ApplyModelEdit(null) 抛 ArgumentNullException");
        ExpectThrows<InvalidOperationException>(
            () => doc.ApplyModelEdit(modelOrigin, EditFrom(farRead, modelNum: (uint)modelDefCount)),
            "ModelNum >= ModelDefLoader.Count 抛 InvalidOperationException");
        Assert(doc.Serialize().SequenceEqual(beforeNegative), "被拒绝的编辑不改变文档字节");
        Assert(doc.UndoCount == undoBeforeNegative, "被拒绝的编辑不新增 Undo 步");
    }

    /// <summary>test-default 的 Model origin：改属性 → 序列化 → SaveAtomic 临时目录 → 重读断言一致。</summary>
    static void TestDefaultModelSaveReload() {
        const string path = "/map/test-default.mbd";
        if (!GamePaths.Vfs.Exists(path)) {
            Console.WriteLine("  [SKIP] test-default.mbd not in base");
            return;
        }
        string dir = CreateTempDir("model-edit");
        try {
            byte[] originalBytes = ReadVfs(path);
            MbdDocument doc = MbdDocument.Open(path);
            Assert(doc.TryReadModel(0, out ModelSnapshot original), "test-default: TryReadModel(origin 0)");
            var modelRecord = (MbdFile.Model)doc.GetOrigin(0);
            Assert(original.NodeIndex == modelRecord.nodeIndex, "test-default: snapshot.NodeIndex == record.nodeIndex");
            Assert(VecExact(original.Position, doc.GetNode(modelRecord.nodeIndex).position),
                "test-default: snapshot.Position == node.position");
            Assert(VecExact(original.RotationDegrees, modelRecord.rotation)
                   && VecExact(original.Scale, modelRecord.scale),
                "test-default: snapshot rotation/scale == Model 记录");
            Assert(original.ModelNum == modelRecord.modelNum && original.MatNum == modelRecord.matNum
                   && original.Distance == modelRecord.distance,
                "test-default: snapshot ModelNum/MatNum/Distance == Model 记录");

            var edit = new ModelEdit {
                Position = V(original.Position.x + 3.5f, original.Position.y + 0.25f, original.Position.z - 1.75f),
                RotationDegrees = V(15f, -45.5f, 90.25f),
                Scale = V(1.25f, 1f, 0.5f),
                ModelNum = original.ModelNum,
                MatNum = original.MatNum,
                Distance = 1,
            };
            Assert(doc.ApplyModelEdit(0, edit), "test-default: ApplyModelEdit 返回 true");
            Assert(VecExact(doc.GetNode(modelRecord.nodeIndex).position, edit.Position),
                "test-default: ApplyModelEdit 同步 node.position");

            byte[] editedBytes = doc.Serialize();
            var reparsed = MbdFile.FromBytes(editedBytes);
            var reparsedModel = (MbdFile.Model)reparsed.origins[0];
            Assert(VecExact(reparsed.nodes[(int)reparsedModel.nodeIndex].position, edit.Position),
                "test-default: serialize→reparse 节点位置");
            Assert(VecExact(reparsedModel.rotation, edit.RotationDegrees), "test-default: serialize→reparse 旋转");
            Assert(VecExact(reparsedModel.scale, edit.Scale), "test-default: serialize→reparse 缩放");
            Assert(reparsedModel.modelNum == edit.ModelNum && reparsedModel.matNum == edit.MatNum
                   && reparsedModel.distance == edit.Distance,
                "test-default: serialize→reparse ModelNum/MatNum/Distance");

            string target = Path.Combine(dir, "test-default-model.mbd");
            int saved = doc.SaveAtomic(target);
            Assert(saved > 0 && File.Exists(target), "test-default: SaveAtomic 写盘");
            Assert(File.ReadAllBytes(target).SequenceEqual(editedBytes), "test-default: 落盘字节 == 序列化字节");

            MbdDocument reloaded = MbdDocument.FromBytes(File.ReadAllBytes(target));
            Assert(reloaded.TryReadModel(0, out ModelSnapshot reloadedSnap), "reloaded: TryReadModel");
            AssertModelMatches(reloadedSnap, edit, "reloaded Model 字段");
            Assert(reloadedSnap.OriginIndex == 0 && reloadedSnap.NodeIndex == original.NodeIndex,
                "reloaded: OriginIndex/NodeIndex 保持");
            Assert(!reloaded.Validate().HasErrors, "reloaded: 校验 0 error");
            Assert(reloaded.Serialize().SequenceEqual(editedBytes), "reloaded: 序列化字节与保存时一致");

            Assert(doc.Undo(), "test-default: Undo Model 属性编辑");
            Assert(doc.Serialize().SequenceEqual(originalBytes), "test-default: Undo 后字节 == 原始文件");
        } finally {
            CleanupDir(dir);
        }
    }

    static void RealPrefabValidation() {
        Console.WriteLine("-- real maps: Prefab ↔ PDD validation --");
        string? rel = null;
        byte[]? data = null;
        MbdDocument? doc = null;
        MbdFile.Prefab? prefab = null;
        foreach (string candidate in new[] { "/map/as.mbd", "/map/bus1.mbd", "/map/ui.mbd", "/map/b.mbd" }) {
            if (!GamePaths.Vfs.Exists(candidate)) {
                continue;
            }
            byte[] candidateData = ReadVfs(candidate);
            MbdDocument candidateDoc = MbdDocument.FromBytes(candidateData, candidate);
            MbdFile.Prefab? candidatePrefab = candidateDoc.Payload.origins.OfType<MbdFile.Prefab>().FirstOrDefault();
            if (candidatePrefab == null) {
                continue;
            }
            rel = candidate;
            data = candidateData;
            doc = candidateDoc;
            prefab = candidatePrefab;
            break;
        }
        if (rel == null || data == null || doc == null || prefab == null) {
            Console.WriteLine("  [SKIP] no parseable base map with Prefab origin");
            return;
        }
        Assert(doc.Validate().HasErrors == false, $"{rel}: Prefab ↔ PDD validation passes");

        prefab.indexs = new uint[prefab.indexs.Length + 1];
        Assert(doc.Validate().HasCode("prefab.pdd-node-count-mismatch") ||
               doc.Validate().HasCode("origin.array-length-mismatch"),
            "prefab node-count mismatch detected");

        var outOfRange = MbdDocument.FromBytes(data, rel);
        var badPrefab = outOfRange.Payload.origins.OfType<MbdFile.Prefab>().First();
        badPrefab.prefabNum = 999_999;
        Assert(outOfRange.Validate().HasCode("prefab.def-missing"),
            "prefabNum outside prefab.def detected");
    }

    // ------------------------------------------------------------------
    // Road / Prefab / Sign 属性编辑 API（base：as.mbd / v.mbd / ui|bus1）
    // ------------------------------------------------------------------

    static void RealRoadPrefabSignEdit() {
        RealRoadEdit();
        RealSignEdits();
        RealPrefabEdit();
    }

    static void RealRoadEdit() {
        Console.WriteLine("-- Road property edit API (base: as.mbd) --");
        const string path = "/map/as.mbd";
        if (!GamePaths.Vfs.Exists(path)) {
            Console.WriteLine("  [SKIP] as.mbd not in base");
            return;
        }
        byte[] original = ReadVfs(path);
        MbdDocument doc = MbdDocument.Open(path);
        if (FindOriginIndex<MbdFile.Road>(doc.Payload) is not uint roadOrigin) {
            Console.WriteLine("  [SKIP] as.mbd has no Road origin");
            return;
        }
        var road = (MbdFile.Road)doc.GetOrigin(roadOrigin);
        Assert(doc.TryReadRoad(roadOrigin, out RoadSnapshot before), "as: TryReadRoad(Road) 返回 true");
        AssertRoadMatches(road, before, "as TryReadRoad");
        Assert(before.Signs.Count == (road.signs?.Length ?? 0), "as: RoadSnapshot.Signs 数量 == road.signs");

        int lookCount = RoadDefLoader.GetLookCount();
        Assert(lookCount > 0, "as: road.def 已加载（matNum 越界告警可用）");
        var edit = RoadEditFrom(before,
            roadNum: before.RoadNum + 1,
            matNum: lookCount + 5,
            centerNum: (ushort)(before.CenterNum + 2),
            flag: before.Flag ^ (uint)MbdFile.Road.Flag.Cracks,
            distance: (byte)Math.Min(3, before.Distance + 1),
            left: SideFrom(before.Left, terrCoef: 1.75f));
        Assert(doc.ApplyRoadEdit(roadOrigin, edit), "as: ApplyRoadEdit（matNum 超 road.def 仅告警不拒绝）");
        Assert(doc.UndoCount == 1, "as: ApplyRoadEdit 记一步 Undo");
        Assert(doc.TryReadRoad(roadOrigin, out RoadSnapshot applied), "as: ApplyRoadEdit 后重读成功");
        Assert(applied.RoadNum == edit.RoadNum && applied.MatNum == edit.MatNum
               && applied.CenterNum == edit.CenterNum && applied.Flag == edit.Flag
               && applied.Distance == edit.Distance, "as: 重读 Road 记录字段 == 编辑值");
        Assert(road.dataLeft.terrCoef == 1.75f, "as: 左侧 TerrCoef 写入");
        Assert(RoadSideMatches(road.dataLeft, applied.Left), "as: 重读左侧 RoadData == 写入值");

        byte[] editedBytes = doc.Serialize();
        var reparsed = MbdFile.FromBytes(editedBytes);
        var reparsedRoad = (MbdFile.Road)reparsed.origins[(int)roadOrigin];
        Assert(reparsedRoad.roadNum == (uint)edit.RoadNum && reparsedRoad.matNum == (uint)edit.MatNum
               && reparsedRoad.centerNum == edit.CenterNum && reparsedRoad.flag == edit.Flag
               && reparsedRoad.distance == edit.Distance, "as: serialize→reparse Road 记录字段");
        Assert(RoadSideMatches(reparsedRoad.dataLeft, applied.Left), "as: serialize→reparse 左侧 RoadData");

        Assert(!doc.ApplyRoadEdit(roadOrigin, RoadEditFrom(applied)), "as: 无变化 RoadEdit 返回 false");
        Assert(doc.UndoCount == 1, "as: 无变化 RoadEdit 不新增 Undo 步");

        string dir = CreateTempDir("road-edit");
        try {
            string target = Path.Combine(dir, "as-road.mbd");
            Assert(doc.SaveAtomic(target) > 0 && File.Exists(target), "as: SaveAtomic 写盘");
            Assert(File.ReadAllBytes(target).SequenceEqual(editedBytes), "as: 落盘字节 == 序列化字节");
            MbdDocument reloaded = MbdDocument.FromBytes(File.ReadAllBytes(target));
            Assert(reloaded.TryReadRoad(roadOrigin, out RoadSnapshot reloadedSnap), "as: reloaded TryReadRoad");
            var reloadedRoad = reloaded.GetOrigin(roadOrigin) as MbdFile.Road;
            Assert(reloadedRoad != null, "as: reloaded Road 记录");
            if (reloadedRoad != null) {
                AssertRoadMatches(reloadedRoad, reloadedSnap, "as reloaded");
            }
            Assert(!reloaded.Validate().HasErrors, "as: reloaded 校验 0 error");
        } finally {
            CleanupDir(dir);
        }

        Assert(doc.Undo(), "as: Undo Road 编辑");
        Assert(doc.Serialize().SequenceEqual(original), "as: Undo 后字节 == 原始文件");
    }

    static void RealSignEdits() {
        Console.WriteLine("-- Signs property edit API (base) --");
        const string path = "/map/as.mbd";
        if (!GamePaths.Vfs.Exists(path)) {
            Console.WriteLine("  [SKIP] as.mbd not in base");
            return;
        }
        byte[] original = ReadVfs(path);
        MbdDocument doc = MbdDocument.Open(path);
        if (FindOriginIndex<MbdFile.Road>(doc.Payload) is not uint roadOrigin) {
            Console.WriteLine("  [SKIP] as.mbd has no Road origin");
            return;
        }
        var road = (MbdFile.Road)doc.GetOrigin(roadOrigin);
        Assert(doc.TryReadSigns(roadOrigin, out IReadOnlyList<SignSnapshot> initial),
            "as: TryReadSigns(Road) 返回 true");
        Assert(initial.Count == (road.signs?.Length ?? 0), "as: TryReadSigns 数量 == road.signs");

        int signDefCount = 0;
        try {
            signDefCount = SignDefLoader.Count;
        } catch {
            /* base 缺 sign.def 时按宽松策略继续 */
        }
        uint signNum = signDefCount > 0 ? (uint)Math.Min(3, signDefCount - 1) : 42;
        var signs = new List<SignEdit> {
            new() {
                SignNum = signNum, Offset = 3.25f, Flag = 0x0101, PosCoef = 0.5f, Height = 2f, Rotation = 180f,
                Board1 = new SignBoardSnapshot { Road = 1, Text1 = 0x1234, Text2 = 0x5678 },
                Board2 = new SignBoardSnapshot { Road = 2, Text1 = 0x9ABC, Text2 = 0xDEF0 },
                Board3 = new SignBoardSnapshot { Road = 3, Text1 = 0x0F0F, Text2 = 0xF0F0 },
            },
            new() {
                SignNum = 0, Offset = -1.5f, Flag = 0x2004, PosCoef = 0.125f, Height = 1.25f, Rotation = -90f,
                Board1 = new SignBoardSnapshot { Road = 4, Text1 = 0xAAAA, Text2 = 0xBBBB },
                Board2 = new SignBoardSnapshot { Road = 5, Text1 = 0xCCCC, Text2 = 0xDDDD },
                Board3 = new SignBoardSnapshot { Road = 6, Text1 = 0xEEEE, Text2 = 0xFFFF },
            },
        };
        Assert(doc.ApplySignListEdit(roadOrigin, signs), "as: ApplySignListEdit 新增 2 个 sign");
        Assert(road.signCount == 2 && road.signs.Length == 2, "as: signCount 同步");
        Assert(doc.TryReadSigns(roadOrigin, out IReadOnlyList<SignSnapshot> read), "as: 重读 signs");
        Assert(read.Count == 2, "as: 重读 signs 数量 = 2");

        byte[] editedBytes = doc.Serialize();
        var reparsedRoad = (MbdFile.Road)MbdFile.FromBytes(editedBytes).origins[(int)roadOrigin];
        Assert(reparsedRoad.signCount == 2 && reparsedRoad.signs.Length == 2,
            "as: serialize→reparse signCount=2");
        AssertSignMatches(reparsedRoad.signs[0], read[0], "as reparse sign[0]");
        AssertSignMatches(reparsedRoad.signs[1], read[1], "as reparse sign[1]");

        string dir = CreateTempDir("sign-edit");
        try {
            string target = Path.Combine(dir, "as-signs.mbd");
            Assert(doc.SaveAtomic(target) > 0 && File.Exists(target), "as: SaveAtomic 写盘（signs）");
            MbdDocument reloaded = MbdDocument.FromBytes(File.ReadAllBytes(target));
            Assert(reloaded.TryReadSigns(roadOrigin, out IReadOnlyList<SignSnapshot> reloadedSigns),
                "as: reloaded TryReadSigns");
            Assert(reloadedSigns.Count == 2, "as: reloaded signs 数量 = 2");
            AssertSignMatches(((MbdFile.Road)reloaded.GetOrigin(roadOrigin)).signs[0], reloadedSigns[0],
                "as reloaded sign[0]");
        } finally {
            CleanupDir(dir);
        }

        Assert(doc.Undo(), "as: Undo sign 列表编辑");
        Assert(doc.Serialize().SequenceEqual(original), "as: Undo 后字节 == 原始文件");

        // 真实既有 sign：扫描 ui/bus1 中第一个带 sign 的 Road，读快照并与记录比对 + 无变化 false。
        foreach (string candidate in new[] { "/map/ui.mbd", "/map/bus1.mbd" }) {
            if (!GamePaths.Vfs.Exists(candidate)) {
                continue;
            }
            MbdDocument signDoc = MbdDocument.Open(candidate);
            if (FindRoadWithSigns(signDoc.Payload) is not uint signOrigin) {
                continue;
            }
            var signRoad = (MbdFile.Road)signDoc.GetOrigin(signOrigin);
            Assert(signDoc.TryReadSigns(signOrigin, out IReadOnlyList<SignSnapshot> existing),
                $"{candidate}: TryReadSigns(Road origin {signOrigin})");
            Assert(existing.Count == signRoad.signs.Length && existing.Count > 0,
                $"{candidate}: 快照数量 == road.signs 且 > 0（{existing.Count} 个）");
            bool allMatch = existing.Count == signRoad.signs.Length;
            for (int i = 0; i < existing.Count && i < signRoad.signs.Length; i++) {
                allMatch &= SignDataMatches(signRoad.signs[i], existing[i]);
            }
            Assert(allMatch, $"{candidate}: 快照字段 == SignData 记录");
            var reEdits = new List<SignEdit>(existing.Count);
            foreach (SignSnapshot snapshot in existing) {
                reEdits.Add(SignEditFrom(snapshot));
            }
            int undoBefore = signDoc.UndoCount;
            Assert(!signDoc.ApplySignListEdit(signOrigin, reEdits),
                $"{candidate}: 真实 sign 整表无变化返回 false");
            Assert(signDoc.UndoCount == undoBefore, $"{candidate}: 无变化不新增 Undo 步");
            break;
        }
    }

    static void RealPrefabEdit() {
        Console.WriteLine("-- Prefab property edit API (base: v.mbd) --");
        const string path = "/map/v.mbd";
        if (!GamePaths.Vfs.Exists(path)) {
            Console.WriteLine("  [SKIP] v.mbd not in base");
            return;
        }
        byte[] original = ReadVfs(path);
        MbdDocument doc = MbdDocument.Open(path);
        if (FindOriginIndex<MbdFile.Prefab>(doc.Payload) is not uint prefabOrigin) {
            Console.WriteLine("  [SKIP] v.mbd has no Prefab origin");
            return;
        }
        var prefab = (MbdFile.Prefab)doc.GetOrigin(prefabOrigin);
        int pddCount = Cache.GetPddCount();
        if (pddCount <= 0) {
            Console.WriteLine("  [SKIP] prefab.def/PDD 未加载，跳过 ApplyPrefabEdit 断言");
            return;
        }
        PddFile? pdd = Cache.GetPdd(prefab.prefabNum);
        Assert(pdd != null, "v: Cache.GetPdd(prefabNum) 非 null");
        Assert(doc.TryReadPrefab(prefabOrigin, out PrefabSnapshot before), "v: TryReadPrefab 返回 true");
        AssertPrefabMatches(prefab, before, "v TryReadPrefab");
        Assert(before.NodeIndexes.Count == pdd!.nodeCount, "v: indexs 数量 == PDD nodeCount");

        var reversedIndexes = before.NodeIndexes.Reverse().ToArray();
        var terrain = before.Terrain.ToArray();
        Array.Reverse(terrain);
        terrain[0] = new PrefabTerrainSnapshot {
            TerrQuad = 6, TerrType = 2, Reserved = 1, TerrMatNum = 3, TerCoef = 1.5f, Tree = 42,
        };
        var edit = PrefabEditFrom(before,
            lookNum: before.LookNum + 1, unknown: 2, nodeIndex: 1, rotY: 321, rotZ: -12,
            flag: before.Flag ^ 0x08u, distance: 3,
            nodeIndexes: reversedIndexes, terrain: terrain);
        Assert(doc.ApplyPrefabEdit(prefabOrigin, edit), "v: ApplyPrefabEdit");
        Assert(doc.UndoCount == 1, "v: ApplyPrefabEdit 记一步 Undo");
        Assert(doc.TryReadPrefab(prefabOrigin, out PrefabSnapshot applied), "v: ApplyPrefabEdit 后重读");
        Assert(applied.LookNum == edit.LookNum && applied.Unknown == edit.Unknown
               && applied.NodeIndex == edit.NodeIndex && applied.RotY == edit.RotY
               && applied.RotZ == edit.RotZ && applied.Flag == edit.Flag,
            "v: 重读 Prefab 标量字段 == 编辑值");
        Assert(applied.Distance == edit.Distance, "v: 重读 Distance == 编辑值");
        Assert(applied.NodeIndexes.SequenceEqual(reversedIndexes), "v: 重读 indexs == 编辑值");
        Assert(applied.Terrain[0].TerCoef == 1.5f && applied.Terrain[0].TerrQuad == 6,
            "v: 重读 terrain[0]");

        byte[] editedBytes = doc.Serialize();
        var reparsedPrefab = (MbdFile.Prefab)MbdFile.FromBytes(editedBytes).origins[(int)prefabOrigin];
        Assert(reparsedPrefab.lookNum == (uint)edit.LookNum && reparsedPrefab.unknown == edit.Unknown
               && reparsedPrefab.nodeIndex == edit.NodeIndex && reparsedPrefab.rotY == edit.RotY
               && reparsedPrefab.rotZ == edit.RotZ && reparsedPrefab.flag == edit.Flag
               && reparsedPrefab.distance == edit.Distance,
            "v: serialize→reparse Prefab 标量字段（rotY/rotZ 直传 + Distance）");
        Assert(reparsedPrefab.indexs.SequenceEqual(reversedIndexes), "v: serialize→reparse indexs");
        Assert(reparsedPrefab.terrain[0].terCoef == 1.5f && reparsedPrefab.terrain[0].terrQuad == 6,
            "v: serialize→reparse terrain[0]");

        string dir = CreateTempDir("prefab-edit");
        try {
            string target = Path.Combine(dir, "v-prefab.mbd");
            Assert(doc.SaveAtomic(target) > 0 && File.Exists(target), "v: SaveAtomic 写盘");
            MbdDocument reloaded = MbdDocument.FromBytes(File.ReadAllBytes(target));
            Assert(reloaded.TryReadPrefab(prefabOrigin, out PrefabSnapshot reloadedSnap),
                "v: reloaded TryReadPrefab");
            var reloadedPrefab = reloaded.GetOrigin(prefabOrigin) as MbdFile.Prefab;
            Assert(reloadedPrefab != null, "v: reloaded Prefab 记录");
            if (reloadedPrefab != null) {
                AssertPrefabMatches(reloadedPrefab, reloadedSnap, "v reloaded");
                Assert(reloadedSnap.Distance == edit.Distance, "v: reloaded Distance");
            }
            Assert(!reloaded.Validate().HasErrors, "v: reloaded 校验 0 error");
        } finally {
            CleanupDir(dir);
        }

        Assert(!doc.ApplyPrefabEdit(prefabOrigin, PrefabEditFrom(applied)), "v: 无变化 PrefabEdit 返回 false");
        Assert(doc.UndoCount == 1, "v: 无变化不新增 Undo 步");

        byte[] beforeNegative = doc.Serialize();
        int undoBeforeNegative = doc.UndoCount;
        ExpectThrows<InvalidOperationException>(() => doc.ApplyPrefabEdit(prefabOrigin,
                PrefabEditFrom(applied, prefabNum: 999_999)),
            "v: prefabNum 超出 prefab.def 抛 InvalidOperationException");
        ExpectThrows<InvalidOperationException>(() => doc.ApplyPrefabEdit(prefabOrigin,
                PrefabEditFrom(applied, nodeIndexes: applied.NodeIndexes.Take(1).ToArray(),
                    terrain: applied.Terrain.ToArray())),
            "v: indexs/terrain 长度不等抛 InvalidOperationException");
        ExpectThrows<InvalidOperationException>(() => doc.ApplyPrefabEdit(prefabOrigin,
                PrefabEditFrom(applied, nodeIndexes: new[] { doc.NodeCount, 0u, 1u })),
            "v: indexs 元素 >= MBD nodeCount 抛 InvalidOperationException");
        ExpectThrows<InvalidOperationException>(() => doc.ApplyPrefabEdit(prefabOrigin,
                PrefabEditFrom(applied, terrain: new[] {
                    new PrefabTerrainSnapshot { TerCoef = float.NaN },
                    applied.Terrain[1], applied.Terrain[2],
                })),
            "v: terrain TerCoef=NaN 抛 InvalidOperationException");
        Assert(doc.Serialize().SequenceEqual(beforeNegative), "v: 被拒绝的 Prefab 编辑不改变文档字节");
        Assert(doc.UndoCount == undoBeforeNegative, "v: 被拒绝的 Prefab 编辑不新增 Undo 步");

        Assert(doc.Undo(), "v: Undo Prefab 编辑");
        Assert(doc.Serialize().SequenceEqual(original), "v: Undo 后字节 == 原始文件");
    }

    static void RealOtherOriginEdits() {
        Console.WriteLine("-- BusStop/City/Mover/MissionModel/Building property edit API (base: bus1.mbd) --");
        const string path = "/map/bus1.mbd";
        if (!GamePaths.Vfs.Exists(path)) {
            Console.WriteLine("  [SKIP] bus1.mbd not in base");
            return;
        }
        MbdDocument doc = MbdDocument.Open(path);
        byte[] original = doc.Serialize();

        if (FindOriginIndex<MbdFile.BusStop>(doc.Payload) is uint busStopOrigin) {
            Assert(doc.TryReadBusStop(busStopOrigin, out BusStopSnapshot before), "bus1: TryReadBusStop 返回 true");
            Assert(!doc.TryReadCity(busStopOrigin, out _), "bus1: TryReadCity(BusStop) false");
            var edit = new BusStopEdit {
                StopNum = unchecked((ushort)(before.StopNum + 1)),
                StopId = before.StopId ^ 1u,
            };
            Assert(doc.ApplyBusStopEdit(busStopOrigin, edit), "bus1: ApplyBusStopEdit");
            Assert(doc.TryReadBusStop(busStopOrigin, out BusStopSnapshot applied), "bus1: ApplyBusStopEdit 后重读");
            Assert(applied.StopNum == edit.StopNum && applied.StopId == edit.StopId,
                "bus1: BusStop 重读 == 编辑值");
            var parsed = (MbdFile.BusStop)MbdFile.FromBytes(doc.Serialize()).origins[busStopOrigin];
            Assert(parsed.stopNum == edit.StopNum && parsed.stopID == edit.StopId,
                "bus1: BusStop 序列化往返");
            Assert(!doc.ApplyBusStopEdit(busStopOrigin, BusStopEdit.FromSnapshot(applied)),
                "bus1: BusStop 无变化返回 false");
            Assert(doc.Undo(), "bus1: Undo BusStop 编辑");
            Assert(doc.Serialize().SequenceEqual(original), "bus1: Undo BusStop 字节还原");
        } else {
            Console.WriteLine("  [SKIP] bus1 has no BusStop origin");
        }

        if (FindOriginIndex<MbdFile.City>(doc.Payload) is uint cityOrigin) {
            Assert(doc.TryReadCity(cityOrigin, out CitySnapshot before), "bus1: TryReadCity 返回 true");
            Assert(!doc.TryReadBusStop(cityOrigin, out _), "bus1: TryReadBusStop(City) false");
            var edit = new CityEdit {
                CityName = before.CityName,
                Width = before.Width + 5f,
                Height = before.Height + 7f,
            };
            Assert(doc.ApplyCityEdit(cityOrigin, edit), "bus1: ApplyCityEdit");
            Assert(doc.TryReadCity(cityOrigin, out CitySnapshot applied), "bus1: ApplyCityEdit 后重读");
            Assert(applied.Width == edit.Width && applied.Height == edit.Height && applied.CityName == edit.CityName,
                "bus1: City 重读 == 编辑值");
            var parsed = (MbdFile.City)MbdFile.FromBytes(doc.Serialize()).origins[cityOrigin];
            Assert(parsed.width == edit.Width && parsed.height == edit.Height
                   && parsed.cityName.Value == edit.CityName,
                "bus1: City 序列化往返");
            Assert(!doc.ApplyCityEdit(cityOrigin, CityEdit.FromSnapshot(applied)),
                "bus1: City 无变化返回 false");
            Assert(doc.Undo(), "bus1: Undo City 编辑");
            Assert(doc.Serialize().SequenceEqual(original), "bus1: Undo City 字节还原");
        } else {
            Console.WriteLine("  [SKIP] bus1 has no City origin");
        }

        if (FindOriginIndex<MbdFile.Mover>(doc.Payload) is uint moverOrigin) {
            Assert(doc.TryReadMover(moverOrigin, out MoverSnapshot before), "bus1: TryReadMover 返回 true");
            Assert(!doc.TryReadBuilding(moverOrigin, out _), "bus1: TryReadBuilding(Mover) false");
            var tangents = (float[])before.Tangents.Clone();
            if (tangents.Length > 0) {
                tangents[0] += 0.5f;
            }
            byte moverDistance = (byte)((before.Distance + 1) % 4);
            var edit = MoverEditFrom(before,
                speed: before.Speed + 1.5f,
                delay: before.Delay + 0.25f,
                flag: (byte)(before.Flag ^ 0x08),
                distance: moverDistance,
                tangents: tangents,
                nodeIndexes: (uint[])before.NodeIndexes.Clone());
            Assert(doc.ApplyMoverEdit(moverOrigin, edit), "bus1: ApplyMoverEdit");
            Assert(doc.TryReadMover(moverOrigin, out MoverSnapshot applied), "bus1: ApplyMoverEdit 后重读");
            Assert(applied.Speed == edit.Speed && applied.Delay == edit.Delay
                   && applied.Flag == edit.Flag && applied.Distance == edit.Distance,
                "bus1: Mover 重读记录字段 == 编辑值");
            Assert(applied.NodeIndexes.SequenceEqual(edit.NodeIndexes)
                   && applied.Tangents.SequenceEqual(edit.Tangents),
                "bus1: Mover 重读数组 == 编辑值");
            var parsed = (MbdFile.Mover)MbdFile.FromBytes(doc.Serialize()).origins[moverOrigin];
            Assert(parsed.speed == edit.Speed && parsed.delay == edit.Delay && parsed.flag == edit.Flag
                   && parsed.distance == edit.Distance
                   && parsed.tangents.SequenceEqual(edit.Tangents)
                   && parsed.nodeIndexs.SequenceEqual(edit.NodeIndexes),
                "bus1: Mover 序列化往返");
            Assert(!doc.ApplyMoverEdit(moverOrigin, MoverEdit.FromSnapshot(applied)),
                "bus1: Mover 无变化返回 false");
            ExpectThrows<ArgumentOutOfRangeException>(() => doc.ApplyMoverEdit(moverOrigin,
                    MoverEditFrom(applied, distance: 4)),
                "bus1: Mover Distance=4 抛 ArgumentOutOfRangeException");
            Assert(doc.Undo(), "bus1: Undo Mover 编辑");
            Assert(doc.Serialize().SequenceEqual(original), "bus1: Undo Mover 字节还原");
        } else {
            Console.WriteLine("  [SKIP] bus1 has no Mover origin");
        }

        if (FindOriginIndex<MbdFile.MissionModel>(doc.Payload) is uint missionOrigin) {
            Assert(doc.TryReadMissionModel(missionOrigin, out MissionModelSnapshot before),
                "bus1: TryReadMissionModel 返回 true");
            Assert(!doc.TryReadMover(missionOrigin, out _), "bus1: TryReadMover(MissionModel) false");
            int modelDefCount = ModelDefLoader.Count;
            if (modelDefCount > 0 && before.ModelNum < modelDefCount) {
                var names = before.MissionNames.Concat(new[] { 0UL }).ToArray();
                byte missionDistance = (byte)((before.Distance + 1) % 4);
                var edit = MissionModelEditFrom(before,
                    matNum: before.MatNum + 1,
                    rotation: new Vec3(before.Rotation.x + 1f, before.Rotation.y, before.Rotation.z),
                    distance: missionDistance,
                    missionNames: names);
                Assert(doc.ApplyMissionModelEdit(missionOrigin, edit), "bus1: ApplyMissionModelEdit");
                Assert(doc.TryReadMissionModel(missionOrigin, out MissionModelSnapshot applied),
                    "bus1: ApplyMissionModelEdit 后重读");
                Assert(applied.MatNum == edit.MatNum && applied.Distance == edit.Distance
                       && applied.MissionNames.SequenceEqual(edit.MissionNames),
                    "bus1: MissionModel 重读 == 编辑值");
                var parsed = (MbdFile.MissionModel)MbdFile.FromBytes(doc.Serialize()).origins[missionOrigin];
                Assert(parsed.matNum == edit.MatNum && parsed.distance == edit.Distance
                       && parsed.missionCount == edit.MissionNames.Length
                       && parsed.missionName.SequenceEqual(edit.MissionNames),
                    "bus1: MissionModel 序列化（missionCount 同步）往返");
                Assert(!doc.ApplyMissionModelEdit(missionOrigin, MissionModelEditFrom(applied)),
                    "bus1: MissionModel 无变化返回 false");
                ExpectThrows<ArgumentOutOfRangeException>(() => doc.ApplyMissionModelEdit(missionOrigin,
                        MissionModelEditFrom(applied, distance: 4)),
                    "bus1: MissionModel Distance=4 抛 ArgumentOutOfRangeException");
                Assert(doc.Undo(), "bus1: Undo MissionModel 编辑");
                Assert(doc.Serialize().SequenceEqual(original), "bus1: Undo MissionModel 字节还原");
            } else {
                Console.WriteLine($"  [SKIP] bus1 MissionModel modelNum={before.ModelNum} 超出 model.def 数 {modelDefCount}");
            }
        } else {
            Console.WriteLine("  [SKIP] bus1 has no MissionModel origin");
        }

        if (FindOriginIndex<MbdFile.Building>(doc.Payload) is uint buildingOrigin) {
            Assert(doc.TryReadBuilding(buildingOrigin, out BuildingSnapshot before),
                "bus1: TryReadBuilding 返回 true");
            Assert(!doc.TryReadCity(buildingOrigin, out _), "bus1: TryReadCity(Building) false");
            var models = (BuildingModelSnapshot[])before.Models.Clone();
            if (models.Length > 0) {
                models[0] = new BuildingModelSnapshot(
                    unchecked((byte)(models[0].ModelNum + 1)), models[0].BaseLook,
                    models[0].TopLook, models[0].AccLook);
            } else {
                models = [new BuildingModelSnapshot(1, 2, 3, 4)];
            }
            var adds = (BuildingAddSnapshot[])before.Adds.Clone();
            if (adds.Length > 0) {
                adds[0] = new BuildingAddSnapshot(adds[0].BaseModel, adds[0].TopModel,
                    unchecked((byte)(adds[0].AccModel + 1)), adds[0].Unbyte);
            }
            var edit = BuildingEditFrom(before,
                buildingNum: before.BuildingNum + 1,
                seed: before.Seed + 1,
                float1: before.Float1 + 0.5f,
                flag: before.Flag ^ 0x10u,
                distance: (byte)((before.Distance + 1) % 4),
                models: models,
                adds: adds);
            Assert(doc.ApplyBuildingEdit(buildingOrigin, edit), "bus1: ApplyBuildingEdit");
            Assert(doc.TryReadBuilding(buildingOrigin, out BuildingSnapshot applied),
                "bus1: ApplyBuildingEdit 后重读");
            Assert(applied.BuildingNum == edit.BuildingNum && applied.Seed == edit.Seed
                   && applied.Float1 == edit.Float1 && applied.Flag == edit.Flag
                   && applied.Distance == edit.Distance,
                "bus1: Building 重读记录字段 == 编辑值");
            Assert(applied.Models.Length == models.Length && applied.Adds.Length == adds.Length
                   && applied.Models[0].ModelNum == models[0].ModelNum,
                "bus1: Building 重读 models/adds 长度与首项");
            var parsed = (MbdFile.Building)MbdFile.FromBytes(doc.Serialize()).origins[buildingOrigin];
            Assert(parsed.buildingNum == edit.BuildingNum && parsed.seed == edit.Seed
                   && parsed.float1 == edit.Float1 && parsed.flag == edit.Flag && parsed.distance == edit.Distance
                   && parsed.modelCount == (uint)models.Length && parsed.addCount == (uint)adds.Length,
                "bus1: Building 序列化（modelCount/addCount 同步）往返");
            Assert(!doc.ApplyBuildingEdit(buildingOrigin, BuildingEdit.FromSnapshot(applied)),
                "bus1: Building 无变化返回 false");
            Assert(doc.Undo(), "bus1: Undo Building 编辑");
            Assert(doc.Serialize().SequenceEqual(original), "bus1: Undo Building 字节还原");
        } else {
            Console.WriteLine("  [SKIP] bus1 has no Building origin");
        }
    }

    // ==================================================================
    // 辅助
    // ==================================================================

    static bool MountBase(string? basePath) {
        try {
            GamePaths.MountGameData(basePath);
            bool ready = GamePaths.ValidateBase(out string message);
            Console.WriteLine($"  base: {message}");
            return ready;
        } catch (Exception e) {
            Console.WriteLine($"  base mount skipped: {e.Message}");
            return false;
        }
    }

    static byte[] ReadVfs(string rel) {
        using var stream = GamePaths.Vfs.OpenRead(rel);
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    static Vec3 V(float x, float y, float z) => new(x, y, z);

    static bool Near(float a, float b, float eps = 1e-5f) => Math.Abs(a - b) <= eps;

    static bool VecNear(Vec3 a, Vec3 b, float eps = 1e-5f) =>
        Near(a.x, b.x, eps) && Near(a.y, b.y, eps) && Near(a.z, b.z, eps);

    /// <summary>逐分量精确相等（Model 属性写/读/序列化都是 f32 直传，不应有误差）。</summary>
    static bool VecExact(Vec3 a, Vec3 b) => a.x.Equals(b.x) && a.y.Equals(b.y) && a.z.Equals(b.z);

    static void AssertModelMatches(ModelSnapshot actual, ModelEdit expected, string name) {
        Assert(VecExact(actual.Position, expected.Position), $"{name}: Position");
        Assert(VecExact(actual.RotationDegrees, expected.RotationDegrees), $"{name}: RotationDegrees");
        Assert(VecExact(actual.Scale, expected.Scale), $"{name}: Scale");
        Assert(actual.ModelNum == expected.ModelNum, $"{name}: ModelNum");
        Assert(actual.MatNum == expected.MatNum, $"{name}: MatNum");
        Assert(actual.Distance == expected.Distance, $"{name}: Distance");
    }

    /// <summary>基于快照构造 ModelEdit，只覆盖显式给出的字段（其余沿用快照）。</summary>
    static ModelEdit EditFrom(ModelSnapshot snapshot, Vec3? position = null, Vec3? rotation = null,
        Vec3? scale = null, uint? modelNum = null, uint? matNum = null, byte? distance = null) => new() {
        Position = position ?? snapshot.Position,
        RotationDegrees = rotation ?? snapshot.RotationDegrees,
        Scale = scale ?? snapshot.Scale,
        ModelNum = modelNum ?? snapshot.ModelNum,
        MatNum = matNum ?? snapshot.MatNum,
        Distance = distance ?? snapshot.Distance,
    };

    static uint? FindOriginIndex<T>(MbdFile payload) where T : Origin {
        for (uint i = 0; i < payload.originCount; i++) {
            if (payload.origins[i] is T) {
                return i;
            }
        }
        return null;
    }

    static uint? FindRoadWithSigns(MbdFile payload) {
        for (uint i = 0; i < payload.originCount; i++) {
            if (payload.origins[i] is MbdFile.Road { signs.Length: > 0 }) {
                return i;
            }
        }
        return null;
    }

    static RoadSideEdit SideFrom(RoadSideSnapshot snapshot, float? terrCoef = null) => new() {
        RailNum = snapshot.RailNum,
        RailOffset = snapshot.RailOffset,
        ModelNum = snapshot.ModelNum,
        ModelOffset = snapshot.ModelOffset,
        ModelDistance = snapshot.ModelDistance,
        TerrMatNum = snapshot.TerrMatNum,
        TerrQuad = snapshot.TerrQuad,
        TerrType = snapshot.TerrType,
        TerrCoef = terrCoef ?? snapshot.TerrCoef,
        Tree = snapshot.Tree,
        Sidewalk = snapshot.Sidewalk,
        Height = snapshot.Height,
    };

    static RoadEdit RoadEditFrom(RoadSnapshot snapshot, int? roadNum = null, int? matNum = null,
        ushort? centerNum = null, uint? flag = null, byte? distance = null,
        RoadSideEdit? left = null, RoadSideEdit? right = null) => new() {
        RoadNum = roadNum ?? snapshot.RoadNum,
        MatNum = matNum ?? snapshot.MatNum,
        CenterNum = centerNum ?? snapshot.CenterNum,
        Flag = flag ?? snapshot.Flag,
        Distance = distance ?? snapshot.Distance,
        Left = left ?? SideFrom(snapshot.Left),
        Right = right ?? SideFrom(snapshot.Right),
    };

    static SignEdit SignEditFrom(SignSnapshot snapshot, uint? signNum = null, float? offset = null,
        uint? flag = null, float? posCoef = null, float? height = null, float? rotation = null) => new() {
        SignNum = signNum ?? snapshot.SignNum,
        Offset = offset ?? snapshot.Offset,
        Flag = flag ?? snapshot.Flag,
        PosCoef = posCoef ?? snapshot.PosCoef,
        Height = height ?? snapshot.Height,
        Rotation = rotation ?? snapshot.Rotation,
        Board1 = snapshot.Board1,
        Board2 = snapshot.Board2,
        Board3 = snapshot.Board3,
    };

    static PrefabEdit PrefabEditFrom(PrefabSnapshot snapshot, int? prefabNum = null, int? lookNum = null,
        short? unknown = null, short? nodeIndex = null, short? rotY = null, short? rotZ = null,
        uint? flag = null, byte? distance = null, IReadOnlyList<uint>? nodeIndexes = null,
        IReadOnlyList<PrefabTerrainSnapshot>? terrain = null) => new() {
        PrefabNum = prefabNum ?? snapshot.PrefabNum,
        LookNum = lookNum ?? snapshot.LookNum,
        Unknown = unknown ?? snapshot.Unknown,
        NodeIndex = nodeIndex ?? snapshot.NodeIndex,
        RotY = rotY ?? snapshot.RotY,
        RotZ = rotZ ?? snapshot.RotZ,
        Flag = flag ?? snapshot.Flag,
        Distance = distance ?? snapshot.Distance,
        NodeIndexes = nodeIndexes ?? snapshot.NodeIndexes,
        Terrain = terrain ?? snapshot.Terrain,
    };

    static MoverEdit MoverEditFrom(MoverSnapshot snapshot, ushort? moverNum = null, float? speed = null,
        float? delay = null, byte? flag = null, byte? distance = null, float[]? tangents = null,
        uint[]? nodeIndexes = null) => new() {
        MoverNum = moverNum ?? snapshot.MoverNum,
        Speed = speed ?? snapshot.Speed,
        Delay = delay ?? snapshot.Delay,
        Flag = flag ?? snapshot.Flag,
        Distance = distance ?? snapshot.Distance,
        Tangents = tangents ?? (float[])snapshot.Tangents.Clone(),
        NodeIndexes = nodeIndexes ?? (uint[])snapshot.NodeIndexes.Clone(),
    };

    static MissionModelEdit MissionModelEditFrom(MissionModelSnapshot snapshot, uint? modelNum = null,
        uint? matNum = null, Vec3? rotation = null, Vec3? scale = null, byte? distance = null,
        ulong[]? missionNames = null) => new() {
        ModelNum = modelNum ?? snapshot.ModelNum,
        MatNum = matNum ?? snapshot.MatNum,
        Rotation = rotation ?? snapshot.Rotation,
        Scale = scale ?? snapshot.Scale,
        Distance = distance ?? snapshot.Distance,
        MissionNames = missionNames ?? (ulong[])snapshot.MissionNames.Clone(),
    };

    static BuildingEdit BuildingEditFrom(BuildingSnapshot snapshot, uint? buildingNum = null,
        uint? firstBuilding = null, uint? fbLook = null, uint? seed = null, float? float1 = null,
        uint? flag = null, byte? distance = null, BuildingModelSnapshot[]? models = null,
        BuildingAddSnapshot[]? adds = null) => new() {
        BuildingNum = buildingNum ?? snapshot.BuildingNum,
        FirstBuilding = firstBuilding ?? snapshot.FirstBuilding,
        FbLook = fbLook ?? snapshot.FbLook,
        Seed = seed ?? snapshot.Seed,
        Float1 = float1 ?? snapshot.Float1,
        Flag = flag ?? snapshot.Flag,
        Distance = distance ?? snapshot.Distance,
        Models = models ?? (BuildingModelSnapshot[])snapshot.Models.Clone(),
        Adds = adds ?? (BuildingAddSnapshot[])snapshot.Adds.Clone(),
    };

    static bool RoadSideMatches(MbdFile.RoadData? side, RoadSideSnapshot snapshot) =>
        side != null
        && snapshot.RailNum == side.railNum
        && snapshot.RailOffset == side.railOffset
        && snapshot.ModelNum == side.modelNum
        && snapshot.ModelOffset == side.modelOffset
        && snapshot.ModelDistance == side.modelDistance
        && snapshot.TerrMatNum == side.terrMatNum
        && snapshot.TerrQuad == side.terrQuad
        && snapshot.TerrType == side.terrType
        && snapshot.TerrCoef.Equals(side.terrCoef)
        && snapshot.Tree == side.tree
        && snapshot.Sidewalk == side.sidewalk
        && snapshot.Height == side.height;

    static void AssertRoadMatches(MbdFile.Road road, RoadSnapshot snapshot, string name) {
        Assert(snapshot.RoadNum == unchecked((int)road.roadNum)
               && snapshot.MatNum == unchecked((int)road.matNum)
               && snapshot.CenterNum == road.centerNum
               && snapshot.Flag == road.flag
               && snapshot.Distance == road.distance
               && snapshot.StartIndex == road.startIndex
               && snapshot.EndIndex == road.endIndex
               && snapshot.Unknown == unchecked((ushort)road.unknown),
            $"{name}: RoadSnapshot 记录字段 == Road");
        Assert(snapshot.NodeIndex == road.startIndex, $"{name}: RoadSnapshot.NodeIndex == startIndex");
        Assert(VecExact(snapshot.Tangent, new Vec3(road.tangent, 0f, 0f)),
            $"{name}: RoadSnapshot.Tangent == (tangent,0,0)");
        Assert(RoadSideMatches(road.dataLeft, snapshot.Left), $"{name}: Left == dataLeft");
        Assert(RoadSideMatches(road.dataRight, snapshot.Right), $"{name}: Right == dataRight");
    }

    static bool BoardMatches(MbdFile.SignData.SignSubData? sub, SignBoardSnapshot board) =>
        sub != null
        && board.Road == sub.road
        && board.Text1 == (sub.text1?.Value ?? 0)
        && board.Text2 == (sub.text2?.Value ?? 0);

    static bool SignDataMatches(MbdFile.SignData record, SignSnapshot snapshot) =>
        snapshot.SignNum == record.signNum
        && snapshot.Offset.Equals(record.offset)
        && snapshot.Flag == record.flag
        && snapshot.PosCoef.Equals(record.posCoef)
        && snapshot.Height.Equals(record.height)
        && snapshot.Rotation.Equals(record.rotation)
        && BoardMatches(record.data1, snapshot.Board1)
        && BoardMatches(record.data2, snapshot.Board2)
        && BoardMatches(record.data3, snapshot.Board3);

    static void AssertSignMatches(MbdFile.SignData record, SignSnapshot snapshot, string name) =>
        Assert(SignDataMatches(record, snapshot),
            $"{name}: SignSnapshot 字段（signNum/offset/flag/posCoef/height/rotation/boards） == SignData");

    static bool PrefabTerrainMatches(MbdFile.PrefabTerrain? terrain, PrefabTerrainSnapshot snapshot) =>
        terrain != null
        && snapshot.TerrQuad == terrain.terrQuad
        && snapshot.TerrType == unchecked((byte)terrain.terrType)
        && snapshot.Reserved == terrain.reserved
        && snapshot.TerrMatNum == terrain.terrMatNum
        && snapshot.TerCoef.Equals(terrain.terCoef)
        && snapshot.Tree == terrain.tree;

    static void AssertPrefabTerrainMatches(MbdFile.PrefabTerrain? terrain, PrefabTerrainSnapshot snapshot,
        string name) =>
        Assert(PrefabTerrainMatches(terrain, snapshot), $"{name}: PrefabTerrainSnapshot 字段 == PrefabTerrain");

    static void AssertPrefabMatches(MbdFile.Prefab prefab, PrefabSnapshot snapshot, string name) {
        Assert(snapshot.PrefabNum == unchecked((int)prefab.prefabNum)
               && snapshot.LookNum == unchecked((int)prefab.lookNum)
               && snapshot.Unknown == prefab.unknown
               && snapshot.NodeIndex == prefab.nodeIndex
               && snapshot.RotY == prefab.rotY
               && snapshot.RotZ == prefab.rotZ
               && snapshot.Flag == prefab.flag
               && snapshot.Distance == prefab.distance,
            $"{name}: PrefabSnapshot 标量字段 == Prefab 记录");
        Assert(snapshot.NodeIndexes.SequenceEqual(prefab.indexs), $"{name}: NodeIndexes == indexs");
        Assert(snapshot.Terrain.Count == prefab.terrain.Length, $"{name}: Terrain 数量 == prefab.terrain");
        if (snapshot.Terrain.Count == prefab.terrain.Length) {
            bool ok = true;
            for (int i = 0; i < prefab.terrain.Length; i++) {
                if (!PrefabTerrainMatches(prefab.terrain[i], snapshot.Terrain[i])) {
                    ok = false;
                    break;
                }
            }
            Assert(ok, $"{name}: Terrain 字段 == prefab.terrain");
        }
    }

    static string CreateTempDir(string tag) {
        string dir = Path.Combine(Path.GetTempPath(),
            "busdriver-mbd-e2-" + tag + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    static void CleanupDir(string dir) {
        try {
            Directory.Delete(dir, recursive: true);
        } catch {
            /* best-effort */
        }
    }

    static void ExpectThrows<T>(Action action, string name) where T : Exception {
        try {
            action();
            Fail($"{name}（未抛异常）");
        } catch (T) {
            _checks++;
        } catch (Exception e) {
            Fail($"{name}（抛了 {e.GetType().Name} 而非 {typeof(T).Name}: {e.Message}）");
        }
    }

    static void Assert(bool condition, string name) {
        _checks++;
        if (!condition) {
            Fail(name);
        }
    }

    static void Fail(string name) {
        _failures++;
        Console.WriteLine($"  FAIL {name}");
    }
}
