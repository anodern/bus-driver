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

        bool baseReady = MountBase(basePath);
        if (baseReady) {
            RealDocumentByteIdentity();
            RealEndToEnd();
            RealModelEdit();
            RealPrefabValidation();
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
