using System;
using System.Collections.Generic;
using System.IO;
using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver.Core.Editor;

/// <summary>
/// 地图编辑器文档模型（E2-lite）：包装 <see cref="MbdFile"/> 线格式 + 40 B 编辑器尾块，
/// 提供稳定句柄、编辑操作、撤销/重做与原子保存。全部逻辑无 Godot 依赖，可在无头 smoke 中驱动。
///
/// 职责边界（与设计文档 D1/D2/D3 一致）：
/// <list type="bullet">
/// <item>文档只改内存 MBD 数据；视图/相机/选择高亮不进文档（选择集是独立的 <see cref="EditorSelection"/>）。</item>
/// <item>句柄（<see cref="OriginHandle"/>/<see cref="NodeHandle"/>）与对象身份绑定、单调递增不复用；索引重排后不变。</item>
/// <item>撤销用二进制快照环（<see cref="MbdUndoStack"/>，默认 32 步）；连续拖动用
/// <see cref="BeginTransient"/>/<see cref="CommitTransient"/> 合并成一步（见 <see cref="MbdEditCommands"/>）。</item>
/// <item>保存走 <see cref="MapFileWriter"/>（tmp → 读回校验 → .bak → 原子 Move），保存前
/// <see cref="MbdValidation"/> 有 Error 则拒绝落盘。</item>
/// </list>
///
/// 尾块语义（2026-10-29 observed，反汇编 0x501FD0 + 15/15 地图验证）：
/// <c>+0x00</c> = Run Map 起点；<c>+0x18</c> = 编辑器相机位置；<c>+0x24</c> = V7 =
/// 原版俯视相机 <c>top_camera</c> 的高度参数，<c>cameraY = V7×10250 − 250</c>。
/// 因此 <see cref="SetEditorCamera"/> 写相机 XYZ 的同时按公式重算 V7（clamp [0,1]，下限为项目假设）；
/// <see cref="SetStartPosition"/> 只改 <c>+0x00..+0x0B</c>，相机组与 V7 不动。
/// 注：原版 free_camera 模式是否会越界改写 <c>top_camera+0x58</c> 属 inferred，移植版统一按 top_camera 语义写。
///
/// 已知限制（E2-lite）：
/// <list type="bullet">
/// <item>不重算 <c>dataHead</c> 包围盒（节点移动后包围盒保持原值；流式加载归属由 E4 的
/// <c>RebuildChunkIndex</c> 处理）。</item>
/// <item>无尾块的旧文件：起点/相机不可编辑（<see cref="SetStartPosition"/>/<see cref="SetEditorCamera"/> 抛异常），
/// 需显式调用 <see cref="EnableEditorTail"/> 创建尾块，避免静默编造 40 B 数据。</item>
/// <item>V7 下限（相机高度 &lt; −250）未取证，按 0 钳制并告警；V7 上限 1.0（相机高度 10000）。</item>
/// <item>不支持新建/插入 origin（E2-lite 只做移动/改起点/相机/删除）。</item>
/// </list>
/// </summary>
public sealed class MbdDocument {
    public const int DefaultUndoCapacity = MbdUndoStack.DefaultCapacity;

    readonly MbdUndoStack _undo;

    bool _dirty;
    int _transientDepth;
    MbdUndoStack.Snapshot? _transientBase;

    uint _nextOriginHandle = 1;
    uint _nextNodeHandle = 1;
    OriginHandle[] _originHandles = [];
    NodeHandle[] _nodeHandles = [];

    // 句柄 ↔ 对象身份（引用相等，索引重排/Undo 重建对象后重新登记）
    Dictionary<Origin, OriginHandle> _originHandleByRef = new(ReferenceEqualityComparer.Instance);
    Dictionary<MbdNode, NodeHandle> _nodeHandleByRef = new(ReferenceEqualityComparer.Instance);

    // 句柄 → 当前索引
    readonly Dictionary<OriginHandle, uint> _originIndexByHandle = [];
    readonly Dictionary<NodeHandle, uint> _nodeIndexByHandle = [];

    /// <summary>用已解析/已构造的 <see cref="MbdFile"/> 建文档；不会自动写盘。</summary>
    public MbdDocument(MbdFile payload, string? sourcePath = null, int undoCapacity = DefaultUndoCapacity) {
        Payload = payload ?? throw new ArgumentNullException(nameof(payload));
        if (payload.origins == null) {
            throw new ArgumentException("MbdFile.origins 为 null", nameof(payload));
        }
        if (payload.nodes == null) {
            throw new ArgumentException("MbdFile.nodes 为 null", nameof(payload));
        }
        SourcePath = sourcePath ?? payload.sourcePath;
        Tail = MbdTailBlock.FromMbd(payload);
        _undo = new MbdUndoStack(undoCapacity);
        RebuildHandleTable();
        SyncTailToPayload();
        BaselineBytes = Serialize();
    }

    /// <summary>经 VFS 打开地图（与 <see cref="MbdFile(string)"/> 同一路径规则）。</summary>
    public static MbdDocument Open(string mapPath, int undoCapacity = DefaultUndoCapacity) {
        var mbd = new MbdFile(mapPath);
        return new MbdDocument(mbd, mbd.sourcePath ?? mapPath, undoCapacity);
    }

    /// <summary>从内存字节打开（测试/工具用，不经过 VFS）。</summary>
    public static MbdDocument FromBytes(byte[] bytes, string? sourcePath = null,
        int undoCapacity = DefaultUndoCapacity) {
        ArgumentNullException.ThrowIfNull(bytes);
        return new MbdDocument(MbdFile.FromBytes(bytes), sourcePath, undoCapacity);
    }

    public MbdFile Payload { get; private set; }
    public MbdTailBlock? Tail { get; private set; }
    public string? SourcePath { get; }
    public byte[] BaselineBytes { get; private set; }
    public string? LastSavedPath { get; private set; }

    public bool IsDirty => _dirty;
    public bool IsTransient => _transientDepth > 0;
    public bool CanUndo => _undo.CanUndo;
    public bool CanRedo => _undo.CanRedo;
    public int UndoCount => _undo.UndoCount;
    public int RedoCount => _undo.RedoCount;
    public int UndoCapacity => _undo.Capacity;

    public uint OriginCount => Payload.originCount;
    public uint NodeCount => Payload.nodeCount;
    public IReadOnlyList<OriginHandle> OriginHandles => _originHandles;
    public IReadOnlyList<NodeHandle> NodeHandles => _nodeHandles;

    /// <summary>默认保存路径（用户地图目录 + 源文件名；<c>BUSDRIVER_EDITOR_HOME</c> 可隔离）。</summary>
    public string SuggestedSavePath {
        get {
            string fileName = string.IsNullOrWhiteSpace(SourcePath)
                ? "untitled"
                : Path.GetFileNameWithoutExtension(SourcePath.Replace('\\', '/'));
            if (string.IsNullOrWhiteSpace(fileName)) {
                fileName = "untitled";
            }
            return MapFileWriter.UserMapPath(fileName);
        }
    }

    // ------------------------------------------------------------------
    // 序列化 / 校验 / 保存
    // ------------------------------------------------------------------

    /// <summary>把当前尾块写回 payload 并序列化为完整 MBD 字节（header + origins + nodes + 40 B 尾块）。</summary>
    public byte[] Serialize() {
        SyncTailToPayload();
        return Payload.ToBytes();
    }

    /// <summary>保存前校验（不改文档）。<paramref name="expectedFileLength"/> 用于断言长度恒等式。</summary>
    public MbdValidationReport Validate(int? expectedFileLength = null) {
        SyncTailToPayload();
        return MbdValidation.Validate(Payload, Tail, expectedFileLength);
    }

    /// <summary>
    /// 原子保存到指定路径：校验（Error 拒绝）→ 序列化 → tmp 写盘 → 读回逐字节校验 → .bak → 原子替换。
    /// 成功后更新 <see cref="BaselineBytes"/> 并清除 dirty 标记。
    /// </summary>
    public int SaveAtomic(string targetPath, bool backupExisting = true) {
        MbdValidationReport report = Validate();
        if (report.HasErrors) {
            throw new MbdValidationException(report, $"保存 {targetPath}");
        }
        byte[] bytes = Serialize();
        MapFileWriter.SaveAtomic(targetPath, bytes, backupExisting);
        BaselineBytes = bytes;
        _dirty = false;
        LastSavedPath = Path.GetFullPath(targetPath);
        return bytes.Length;
    }

    /// <summary>保存到默认用户目录（<see cref="SuggestedSavePath"/>）。</summary>
    public int SaveToUserDirectory(bool backupExisting = true) => SaveAtomic(SuggestedSavePath, backupExisting);

    /// <summary>重新比较当前序列化字节与打开/上次保存基线（重操作，供 UI 在保存后/Undo 时用）。</summary>
    public bool MatchesBaseline() => Serialize().AsSpan().SequenceEqual(BaselineBytes);

    // ------------------------------------------------------------------
    // 尾块（起点 / 编辑器相机；V7 永远原样保留）
    // ------------------------------------------------------------------

    /// <summary>
    /// 为无尾块的旧文件显式创建 40 B 编辑器尾块（口令固定为 <see cref="MbdTailBlock.MarkerText"/>）。
    /// V7 按原版公式由相机高度推导；默认不凭空生成，避免"保存出原版不认识的数据"。
    /// </summary>
    public void EnableEditorTail(Vec3 runMapStart, Vec3 editorCamera) {
        if (Tail != null) {
            throw new InvalidOperationException("文档已有 40 B 编辑器尾块，无需创建");
        }
        RecordBeforeMutation();
        Tail = MbdTailBlock.CreateDefault(runMapStart, editorCamera,
            MbdTailBlock.DeriveCameraParamClamped(editorCamera.y));
        _dirty = true;
    }

    /// <summary>修改 Run Map 起点（尾块 +0x00）；相机与 V7 原样保留。</summary>
    public bool SetStartPosition(Vec3 position) {
        if (Tail == null) {
            throw new InvalidOperationException("文档无 40 B 编辑器尾块（旧格式）；先显式 EnableEditorTail 再编辑起点");
        }
        MbdTailBlock next = Tail.WithRunMapStart(position);
        if (next.ToBytes().AsSpan().SequenceEqual(Tail.ToBytes())) {
            return false;
        }
        RecordBeforeMutation();
        Tail = next;
        _dirty = true;
        return true;
    }

    /// <summary>
    /// 修改编辑器相机位置（尾块 +0x18），并按原版公式 <c>V7 = clamp((cameraY+250)/10250, 0, 1)</c>
    /// 同步写 <c>+0x24</c>（V7 = 原版 top_camera 高度参数：<c>cameraY = V7×10250 − 250</c>）。
    /// 起点原样保留；V7 越界（相机 Y &lt; −250 或 &gt; 10000）时钳制并告警。
    /// </summary>
    public bool SetEditorCamera(Vec3 position) {
        if (Tail == null) {
            throw new InvalidOperationException("文档无 40 B 编辑器尾块（旧格式）；先显式 EnableEditorTail 再编辑相机");
        }
        float rawParam = MbdTailBlock.DeriveCameraParam(position.y);
        float clampedParam = MbdTailBlock.DeriveCameraParamClamped(position.y);
        if (clampedParam != rawParam) {
            CoreLog.Warn($"编辑器相机高度 {position.y:F2} 超出 V7 合法范围（V7={rawParam:F6}，钳制为 {clampedParam:F4}）；" +
                "相机 Y 仍按输入写入，V7 与 cameraY 公式将不再精确一致（下限 0 为项目假设）");
        }
        MbdTailBlock next = Tail.WithEditorCameraAndDerivedParam(position);
        if (next.ToBytes().AsSpan().SequenceEqual(Tail.ToBytes())) {
            return false;
        }
        RecordBeforeMutation();
        Tail = next;
        _dirty = true;
        return true;
    }

    // ------------------------------------------------------------------
    // 移动节点 / 平移 origin
    // ------------------------------------------------------------------

    /// <summary>按节点索引平移节点位置（不做 Grid 吸附/包围盒重算，由调用方负责）。</summary>
    public bool MoveNode(uint nodeIndex, Vec3 delta) {
        if (nodeIndex >= Payload.nodeCount) {
            throw new ArgumentOutOfRangeException(nameof(nodeIndex), nodeIndex,
                $"nodeIndex 越界（nodeCount={Payload.nodeCount}）");
        }
        if (IsZero(delta)) {
            return false;
        }
        RecordBeforeMutation();
        MbdNode node = Payload.nodes[nodeIndex] ??
            throw new InvalidOperationException($"nodes[{nodeIndex}] 为 null");
        node.position = Add(node.position, delta);
        _dirty = true;
        return true;
    }

    public bool MoveNode(NodeHandle handle, Vec3 delta) => MoveNode(RequireNodeIndex(handle), delta);

    /// <summary>
    /// 平移一个 origin：移动它记录中引用的全部节点 + <c>thisOrigin</c> 归属它的节点（去重）。
    /// 例：Model 移动其 nodeIndex；Road 移动 start/end；Mover 移动整条路径。
    /// </summary>
    public bool TranslateOrigin(uint originIndex, Vec3 delta) {
        if (originIndex >= Payload.originCount) {
            throw new ArgumentOutOfRangeException(nameof(originIndex), originIndex,
                $"originIndex 越界（originCount={Payload.originCount}）");
        }
        if (IsZero(delta)) {
            return false;
        }
        var indices = new HashSet<uint>();
        foreach ((string _, uint value) in MbdIndexRemap.EnumerateNodeReferences(Payload.origins[originIndex])) {
            if (value != MbdIndexRemap.None && value < Payload.nodeCount) {
                indices.Add(value);
            }
        }
        foreach (uint owned in MbdIndexRemap.CollectOwnedNodeIndices(Payload, originIndex)) {
            indices.Add(owned);
        }
        if (indices.Count == 0) {
            return false;
        }
        RecordBeforeMutation();
        foreach (uint index in indices) {
            MbdNode node = Payload.nodes[index] ??
                throw new InvalidOperationException($"nodes[{index}] 为 null");
            node.position = Add(node.position, delta);
        }
        _dirty = true;
        return true;
    }

    public bool TranslateOrigin(OriginHandle handle, Vec3 delta) =>
        TranslateOrigin(RequireOriginIndex(handle), delta);

    // ------------------------------------------------------------------
    // 属性编辑：Model（E5 初版属性窗口的核心 API）
    // ------------------------------------------------------------------

    /// <summary>读取 Model origin 的可编辑字段；origin 不是 Model 或索引越界时返回 false。</summary>
    public bool TryReadModel(uint originIndex, out ModelSnapshot snapshot) {
        snapshot = default;
        if (originIndex >= Payload.originCount) {
            return false;
        }
        if (Payload.origins[originIndex] is not MbdFile.Model model) {
            return false;
        }
        if (model.nodeIndex >= Payload.nodeCount || Payload.nodes[model.nodeIndex] == null) {
            return false;
        }
        MbdNode node = Payload.nodes[model.nodeIndex]!;
        snapshot = new ModelSnapshot {
            OriginIndex = originIndex,
            NodeIndex = model.nodeIndex,
            Position = node.position,
            RotationDegrees = model.rotation,
            Scale = model.scale,
            ModelNum = model.modelNum,
            MatNum = model.matNum,
            Distance = model.distance,
        };
        return true;
    }

    public bool TryReadModel(OriginHandle handle, out ModelSnapshot snapshot) =>
        TryReadModel(RequireOriginIndex(handle), out snapshot);

    /// <summary>
    /// 应用一次 Model 属性编辑：位置写节点、旋转/缩放/模型编号/外观编号/distance 写 Model 记录。
    /// 任何字段变化都记一步撤销；无变化返回 false（不产生撤销步）。
    /// </summary>
    public bool ApplyModelEdit(uint originIndex, ModelEdit edit) {
        if (edit == null) {
            throw new ArgumentNullException(nameof(edit));
        }
        if (originIndex >= Payload.originCount) {
            throw new ArgumentOutOfRangeException(nameof(originIndex), originIndex,
                $"originIndex 越界（originCount={Payload.originCount}）");
        }
        if (Payload.origins[originIndex] is not MbdFile.Model model) {
            throw new InvalidOperationException($"origin[{originIndex}] 不是 Model（实际 {Payload.origins[originIndex]?.nodeType}）");
        }
        if (model.nodeIndex >= Payload.nodeCount || Payload.nodes[model.nodeIndex] == null) {
            throw new InvalidOperationException(
                $"Model origin[{originIndex}] 的 nodeIndex {model.nodeIndex} 无效（nodeCount={Payload.nodeCount}）");
        }

        CheckFinite(edit.Position, "位置");
        CheckFinite(edit.RotationDegrees, "旋转");
        CheckFinite(edit.Scale, "缩放");
        if (ModelDefLoader.Count > 0 && edit.ModelNum >= ModelDefLoader.Count) {
            throw new InvalidOperationException(
                $"模型编号 {edit.ModelNum} 超出 model.def 条目数 {ModelDefLoader.Count}");
        }
        if (MathF.Abs(edit.Scale.x) + MathF.Abs(edit.Scale.y) + MathF.Abs(edit.Scale.z) < 1e-6f) {
            CoreLog.Warn($"Model origin[{originIndex}] 缩放宽高深全为 0；保存后原版可能按退化变换处理");
        }
        if (edit.Distance > 3) {
            CoreLog.Warn($"Model origin[{originIndex}] distance={edit.Distance} 超出原版钳制范围 0..3（仍按输入写入）");
        }

        MbdNode node = Payload.nodes[model.nodeIndex]!;
        bool changed = !Vec3Equals(node.position, edit.Position)
            || !Vec3Equals(model.rotation, edit.RotationDegrees)
            || !Vec3Equals(model.scale, edit.Scale)
            || model.modelNum != edit.ModelNum
            || model.matNum != edit.MatNum
            || model.distance != edit.Distance;
        if (!changed) {
            return false;
        }

        RecordBeforeMutation();
        node.position = edit.Position;
        model.rotation = edit.RotationDegrees;
        model.scale = edit.Scale;
        model.modelNum = edit.ModelNum;
        model.matNum = edit.MatNum;
        model.distance = edit.Distance;
        _dirty = true;
        return true;
    }

    public bool ApplyModelEdit(OriginHandle handle, ModelEdit edit) =>
        ApplyModelEdit(RequireOriginIndex(handle), edit);

    // ------------------------------------------------------------------
    // 属性编辑：Road / Prefab / Signs（原版三个属性对话框的 core 侧）
    // ------------------------------------------------------------------

    /// <summary>
    /// 读取 Road origin 的属性快照（Road Edge Properties）。origin 越界、不是 Road、
    /// 或 startIndex 指向越界/空节点时返回 false。
    /// </summary>
    public bool TryReadRoad(uint originIndex, out RoadSnapshot snapshot) {
        snapshot = null!;
        if (originIndex >= Payload.originCount) {
            return false;
        }
        if (Payload.origins[originIndex] is not MbdFile.Road road) {
            return false;
        }
        if (road.startIndex >= Payload.nodeCount || Payload.nodes[road.startIndex] == null) {
            return false;
        }

        var signSnapshots = new List<SignSnapshot>(road.signs?.Length ?? 0);
        if (road.signs != null) {
            for (int i = 0; i < road.signs.Length; i++) {
                if (road.signs[i] == null) {
                    return false;
                }
                signSnapshots.Add(ToSignSnapshot(i, road.signs[i]));
            }
        }

        snapshot = new RoadSnapshot {
            OriginIndex = originIndex,
            NodeIndex = road.startIndex,
            RoadNum = unchecked((int)road.roadNum),
            MatNum = unchecked((int)road.matNum),
            CenterNum = road.centerNum,
            Flag = road.flag,
            Distance = road.distance,
            StartIndex = road.startIndex,
            EndIndex = road.endIndex,
            Tangent = new Vec3(road.tangent, 0f, 0f),
            Unknown = unchecked((ushort)road.unknown),
            Left = ToRoadSideSnapshot(road.dataLeft),
            Right = ToRoadSideSnapshot(road.dataRight),
            Signs = signSnapshots,
        };
        return true;
    }

    /// <summary>
    /// 应用一次 Road 属性编辑（Road Edge Properties）：Road 记录 + 左右 RoadData。
    /// 任何字段变化记一步撤销；无变化返回 false。startIndex/endIndex/tangent/unknown/signs
    /// 属结构/派生/sign 列表字段，不在本编辑范围内（sign 列表见 <see cref="ApplySignListEdit"/>）。
    /// </summary>
    public bool ApplyRoadEdit(uint originIndex, RoadEdit edit) {
        ArgumentNullException.ThrowIfNull(edit);
        if (originIndex >= Payload.originCount) {
            throw new ArgumentOutOfRangeException(nameof(originIndex), originIndex,
                $"originIndex 越界（originCount={Payload.originCount}）");
        }
        if (Payload.origins[originIndex] is not MbdFile.Road road) {
            throw new InvalidOperationException($"origin[{originIndex}] 不是 Road（实际 {Payload.origins[originIndex]?.nodeType}）");
        }

        int roadNum = ClampNonNegative(edit.RoadNum, nameof(edit.RoadNum), "Road", originIndex);
        int matNum = ClampNonNegative(edit.MatNum, nameof(edit.MatNum), "Road", originIndex);
        ValidateRoadSide(edit.Left, "左侧", originIndex);
        ValidateRoadSide(edit.Right, "右侧", originIndex);

        int lookCount = SafeRoadLookCount();
        if (lookCount > 0 && matNum >= lookCount) {
            CoreLog.Warn($"Road origin[{originIndex}] matNum={matNum} 超出 road.def look 条目数 {lookCount}（仍按输入写入）");
        }

        bool changed = road.roadNum != (uint)roadNum
            || road.matNum != (uint)matNum
            || road.centerNum != edit.CenterNum
            || road.flag != edit.Flag
            || road.distance != edit.Distance
            || !RoadSideEquals(road.dataLeft, edit.Left)
            || !RoadSideEquals(road.dataRight, edit.Right);
        if (!changed) {
            return false;
        }

        RecordBeforeMutation();
        road.roadNum = (uint)roadNum;
        road.matNum = (uint)matNum;
        road.centerNum = edit.CenterNum;
        road.flag = edit.Flag;
        road.distance = edit.Distance;
        road.dataLeft = WriteRoadSide(road.dataLeft, edit.Left);
        road.dataRight = WriteRoadSide(road.dataRight, edit.Right);
        _dirty = true;
        return true;
    }

    /// <summary>
    /// 读取 Prefab origin 的属性快照（Prefab Edge Properties）。origin 越界或不是 Prefab 时返回 false。
    /// indexs/terrain 长度以当前记录为准（正常文件应等于对应 PDD 的 nodeCount）。
    /// </summary>
    public bool TryReadPrefab(uint originIndex, out PrefabSnapshot snapshot) {
        snapshot = null!;
        if (originIndex >= Payload.originCount) {
            return false;
        }
        if (Payload.origins[originIndex] is not MbdFile.Prefab prefab) {
            return false;
        }

        uint[] nodeIndexes = prefab.indexs ?? [];
        var nodeIndexesCopy = new uint[nodeIndexes.Length];
        Array.Copy(nodeIndexes, nodeIndexesCopy, nodeIndexes.Length);

        MbdFile.PrefabTerrain[] terrain = prefab.terrain ?? [];
        var terrainSnapshots = new PrefabTerrainSnapshot[terrain.Length];
        for (int i = 0; i < terrain.Length; i++) {
            terrainSnapshots[i] = ToPrefabTerrainSnapshot(terrain[i]);
        }

        snapshot = new PrefabSnapshot {
            OriginIndex = originIndex,
            PrefabNum = unchecked((int)prefab.prefabNum),
            LookNum = unchecked((int)prefab.lookNum),
            Unknown = prefab.unknown,
            NodeIndex = prefab.nodeIndex,
            RotY = prefab.rotY,
            RotZ = prefab.rotZ,
            Flag = prefab.flag,
            Distance = prefab.distance,
            NodeIndexes = nodeIndexesCopy,
            Terrain = terrainSnapshots,
        };
        return true;
    }

    /// <summary>
    /// 应用一次 Prefab 属性编辑（Prefab Edge Properties）：Prefab 记录 + indexs + terrain。
    /// <para>校验：<c>indexs</c>/<c>terrain</c> 必须等长；每个 <c>indexs</c> 必须 &lt; nodeCount；
    /// 能取到 prefab.def/PDD 时，<c>prefabNum</c> 必须有效且节点数必须与 PDD 的 nodeCount 一致
    /// （否则保存后 <see cref="MbdFile"/> 无法再解析该记录）。<c>rotY/rotZ</c> 按 MbdFile 现有
    /// 读写的取反约定直传字段（读-改-写不产生漂移）。</para>
    /// </summary>
    public bool ApplyPrefabEdit(uint originIndex, PrefabEdit edit) {
        ArgumentNullException.ThrowIfNull(edit);
        if (originIndex >= Payload.originCount) {
            throw new ArgumentOutOfRangeException(nameof(originIndex), originIndex,
                $"originIndex 越界（originCount={Payload.originCount}）");
        }
        if (Payload.origins[originIndex] is not MbdFile.Prefab prefab) {
            throw new InvalidOperationException($"origin[{originIndex}] 不是 Prefab（实际 {Payload.origins[originIndex]?.nodeType}）");
        }
        if (edit.NodeIndexes == null) {
            throw new ArgumentException("PrefabEdit.NodeIndexes 不能为 null", nameof(edit));
        }
        if (edit.Terrain == null) {
            throw new ArgumentException("PrefabEdit.Terrain 不能为 null", nameof(edit));
        }
        if (edit.NodeIndexes.Count != edit.Terrain.Count) {
            throw new InvalidOperationException(
                $"Prefab origin[{originIndex}] indexs 数 {edit.NodeIndexes.Count} 与 terrain 数 {edit.Terrain.Count} 不一致（记录要求等长）");
        }

        int prefabNum = ClampNonNegative(edit.PrefabNum, nameof(edit.PrefabNum), "Prefab", originIndex);
        int lookNum = ClampNonNegative(edit.LookNum, nameof(edit.LookNum), "Prefab", originIndex);

        int pddCount = KnownPddCount();
        if (pddCount > 0) {
            if (prefabNum >= pddCount) {
                throw new InvalidOperationException(
                    $"Prefab origin[{originIndex}] prefabNum {prefabNum} 超出 prefab.def 条目数 {pddCount}");
            }
            PddFile? pdd = Cache.GetPdd((uint)prefabNum);
            if (pdd == null) {
                throw new InvalidOperationException(
                    $"Prefab origin[{originIndex}] prefabNum {prefabNum} 在 prefab.def 中未启用（无 PDD），保存后不可解析");
            }
            if (pdd.nodeCount != edit.NodeIndexes.Count) {
                throw new InvalidOperationException(
                    $"Prefab origin[{originIndex}] 节点数 {edit.NodeIndexes.Count} 与 PDD（prefabNum {prefabNum}）nodeCount {pdd.nodeCount} 不一致");
            }
        }

        var nodeIndexes = new uint[edit.NodeIndexes.Count];
        for (int i = 0; i < nodeIndexes.Length; i++) {
            uint nodeIndex = edit.NodeIndexes[i];
            if (nodeIndex >= Payload.nodeCount) {
                throw new InvalidOperationException(
                    $"Prefab origin[{originIndex}] indexs[{i}]={nodeIndex} 越界（nodeCount={Payload.nodeCount}）");
            }
            nodeIndexes[i] = nodeIndex;
        }

        var terrain = new MbdFile.PrefabTerrain[edit.Terrain.Count];
        for (int i = 0; i < terrain.Length; i++) {
            PrefabTerrainSnapshot terrainSnapshot = edit.Terrain[i];
            CheckFinite(terrainSnapshot.TerCoef, $"Prefab origin[{originIndex}] terrain[{i}].TerCoef");
            terrain[i] = WritePrefabTerrain(null, terrainSnapshot);
        }

        bool changed = prefab.prefabNum != (uint)prefabNum
            || prefab.lookNum != (uint)lookNum
            || prefab.unknown != edit.Unknown
            || prefab.nodeIndex != edit.NodeIndex
            || prefab.rotY != edit.RotY
            || prefab.rotZ != edit.RotZ
            || prefab.flag != edit.Flag
            || prefab.distance != edit.Distance
            || !UIntArrayEquals(prefab.indexs, nodeIndexes)
            || !PrefabTerrainArrayEquals(prefab.terrain, terrain);
        if (!changed) {
            return false;
        }

        RecordBeforeMutation();
        prefab.prefabNum = (uint)prefabNum;
        prefab.lookNum = (uint)lookNum;
        prefab.unknown = edit.Unknown;
        prefab.nodeIndex = edit.NodeIndex;
        prefab.rotY = edit.RotY;
        prefab.rotZ = edit.RotZ;
        prefab.flag = edit.Flag;
        prefab.distance = edit.Distance;
        prefab.indexs = nodeIndexes;
        prefab.terrain = terrain;
        _dirty = true;
        return true;
    }

    /// <summary>
    /// 读取 Road origin 的 sign 列表（Signs Properties）。origin 越界或不是 Road 时返回 false。
    /// <see cref="SignSnapshot.Index"/> 为列表内序号。
    /// </summary>
    public bool TryReadSigns(uint originIndex, out IReadOnlyList<SignSnapshot> signs) {
        signs = Array.Empty<SignSnapshot>();
        if (originIndex >= Payload.originCount) {
            return false;
        }
        if (Payload.origins[originIndex] is not MbdFile.Road road) {
            return false;
        }

        MbdFile.SignData[] source = road.signs ?? [];
        var list = new List<SignSnapshot>(source.Length);
        for (int i = 0; i < source.Length; i++) {
            if (source[i] == null) {
                return false;
            }
            list.Add(ToSignSnapshot(i, source[i]));
        }
        signs = list;
        return true;
    }

    /// <summary>
    /// 整表替换 Road 的 sign 列表（Signs Properties）；允许增删，序列化时同步
    /// <c>Road.signCount</c>（MbdFile.Road.Write 按 signCount 写 signs，必须保持一致）。
    /// 列表内容无变化返回 false（不产生撤销步）。
    /// </summary>
    public bool ApplySignListEdit(uint originIndex, IReadOnlyList<SignEdit> signs) {
        ArgumentNullException.ThrowIfNull(signs);
        if (originIndex >= Payload.originCount) {
            throw new ArgumentOutOfRangeException(nameof(originIndex), originIndex,
                $"originIndex 越界（originCount={Payload.originCount}）");
        }
        if (Payload.origins[originIndex] is not MbdFile.Road road) {
            throw new InvalidOperationException($"origin[{originIndex}] 不是 Road（实际 {Payload.origins[originIndex]?.nodeType}）");
        }

        int signDefCount = SafeSignCount();
        var newSigns = new MbdFile.SignData[signs.Count];
        for (int i = 0; i < signs.Count; i++) {
            SignEdit entry = signs[i] ?? throw new ArgumentException($"signs[{i}] 为 null", nameof(signs));
            CheckFinite(entry.Offset, $"signs[{i}].Offset");
            CheckFinite(entry.PosCoef, $"signs[{i}].PosCoef");
            CheckFinite(entry.Height, $"signs[{i}].Height");
            CheckFinite(entry.Rotation, $"signs[{i}].Rotation");
            uint unknownFlagBits = entry.Flag & ~KnownSignFlagMask;
            if (unknownFlagBits != 0) {
                CoreLog.Warn($"signs[{i}] flag=0x{entry.Flag:X8} 含未知位 0x{unknownFlagBits:X8}（已知掩码 0x{KnownSignFlagMask:X8}；仍按输入写入）");
            }
            if (signDefCount > 0 && entry.SignNum >= signDefCount) {
                CoreLog.Warn($"signs[{i}] signNum={entry.SignNum} 超出 sign.def 条目数 {signDefCount}（仍按输入写入）");
            }
            newSigns[i] = new MbdFile.SignData {
                signNum = entry.SignNum,
                offset = entry.Offset,
                flag = entry.Flag,
                posCoef = entry.PosCoef,
                height = entry.Height,
                rotation = entry.Rotation,
                data1 = ToSignSubData(entry.Board1),
                data2 = ToSignSubData(entry.Board2),
                data3 = ToSignSubData(entry.Board3),
            };
        }

        MbdFile.SignData[] existing = road.signs ?? [];
        bool changed = existing.Length != newSigns.Length;
        if (!changed) {
            for (int i = 0; i < existing.Length; i++) {
                if (existing[i] == null || !SignDataEquals(existing[i], newSigns[i])) {
                    changed = true;
                    break;
                }
            }
        }
        if (!changed) {
            return false;
        }

        RecordBeforeMutation();
        road.signs = newSigns;
        road.signCount = (uint)newSigns.Length;
        _dirty = true;
        return true;
    }

    // ------------------------------------------------------------------
    // 其余原版属性对话框：BusStop / City / Mover / MissionModel / Building
    // ------------------------------------------------------------------

    /// <summary>
    /// 读取 BusStop origin 的属性快照（BusStop Properties）。origin 越界、不是 BusStop、
    /// 或 nodeIndex 指向越界/空节点时返回 false。
    /// </summary>
    public bool TryReadBusStop(uint originIndex, out BusStopSnapshot snapshot) {
        snapshot = null!;
        if (originIndex >= Payload.originCount) {
            return false;
        }
        if (Payload.origins[originIndex] is not MbdFile.BusStop busStop) {
            return false;
        }
        if (!IsValidNodeReference(busStop.nodeIndex)) {
            return false;
        }

        snapshot = new BusStopSnapshot(originIndex, unchecked((int)busStop.nodeIndex), busStop.stopNum, busStop.stopID);
        return true;
    }

    /// <summary>应用一次 BusStop 属性编辑；无变化返回 false（不产生撤销步）。nodeIndex 属结构字段，不在此编辑范围内。</summary>
    public bool ApplyBusStopEdit(uint originIndex, BusStopEdit edit) {
        ArgumentNullException.ThrowIfNull(edit);
        if (originIndex >= Payload.originCount) {
            throw new ArgumentOutOfRangeException(nameof(originIndex), originIndex,
                $"originIndex 越界（originCount={Payload.originCount}）");
        }
        if (Payload.origins[originIndex] is not MbdFile.BusStop busStop) {
            throw new InvalidOperationException($"origin[{originIndex}] 不是 BusStop（实际 {Payload.origins[originIndex]?.nodeType}）");
        }
        if (!IsValidNodeReference(busStop.nodeIndex)) {
            throw new InvalidOperationException(
                $"BusStop origin[{originIndex}] nodeIndex={busStop.nodeIndex} 不存在（nodeCount={Payload.nodeCount}）");
        }

        bool changed = busStop.stopNum != edit.StopNum || busStop.stopID != edit.StopId;
        if (!changed) {
            return false;
        }

        RecordBeforeMutation();
        busStop.stopNum = edit.StopNum;
        busStop.stopID = edit.StopId;
        _dirty = true;
        return true;
    }

    /// <summary>
    /// 读取 City origin 的属性快照（City Properties）。origin 越界、不是 City、
    /// 或 nodeIndex 指向越界/空节点时返回 false。
    /// </summary>
    public bool TryReadCity(uint originIndex, out CitySnapshot snapshot) {
        snapshot = null!;
        if (originIndex >= Payload.originCount) {
            return false;
        }
        if (Payload.origins[originIndex] is not MbdFile.City city) {
            return false;
        }
        if (!IsValidNodeReference(city.nodeIndex)) {
            return false;
        }

        snapshot = new CitySnapshot(originIndex, unchecked((int)city.nodeIndex), city.cityName?.Value ?? 0,
            city.width, city.height);
        return true;
    }

    /// <summary>应用一次 City 属性编辑（宽度/高度必须有限值）；无变化返回 false。nodeIndex 属结构字段，不在此编辑范围内。</summary>
    public bool ApplyCityEdit(uint originIndex, CityEdit edit) {
        ArgumentNullException.ThrowIfNull(edit);
        if (originIndex >= Payload.originCount) {
            throw new ArgumentOutOfRangeException(nameof(originIndex), originIndex,
                $"originIndex 越界（originCount={Payload.originCount}）");
        }
        if (Payload.origins[originIndex] is not MbdFile.City city) {
            throw new InvalidOperationException($"origin[{originIndex}] 不是 City（实际 {Payload.origins[originIndex]?.nodeType}）");
        }
        if (!IsValidNodeReference(city.nodeIndex)) {
            throw new InvalidOperationException(
                $"City origin[{originIndex}] nodeIndex={city.nodeIndex} 不存在（nodeCount={Payload.nodeCount}）");
        }

        CheckFinite(edit.Width, $"City origin[{originIndex}].Width");
        CheckFinite(edit.Height, $"City origin[{originIndex}].Height");

        bool changed = (city.cityName?.Value ?? 0) != edit.CityName
            || !city.width.Equals(edit.Width)
            || !city.height.Equals(edit.Height);
        if (!changed) {
            return false;
        }

        RecordBeforeMutation();
        city.cityName = new Token(edit.CityName);
        city.width = edit.Width;
        city.height = edit.Height;
        _dirty = true;
        return true;
    }

    /// <summary>
    /// 读取 Mover origin 的属性快照（Mover Properties）。origin 越界、不是 Mover、
    /// 航线节点为空或有越界引用时返回 false。<see cref="MoverSnapshot.NodeIndex"/> 取首节点。
    /// </summary>
    public bool TryReadMover(uint originIndex, out MoverSnapshot snapshot) {
        snapshot = null!;
        if (originIndex >= Payload.originCount) {
            return false;
        }
        if (Payload.origins[originIndex] is not MbdFile.Mover mover) {
            return false;
        }
        if (mover.nodeIndexs is not { Length: > 0 } nodeIndexes) {
            return false;
        }
        for (int i = 0; i < nodeIndexes.Length; i++) {
            if (!IsValidNodeReference(nodeIndexes[i])) {
                return false;
            }
        }

        float[] tangents = mover.tangents ?? [];
        snapshot = new MoverSnapshot(
            originIndex,
            unchecked((int)nodeIndexes[0]),
            mover.moverNum,
            mover.speed,
            mover.delay,
            unchecked((byte)mover.flag),
            mover.distance,
            tangents.Length,
            (float[])tangents.Clone(),
            nodeIndexes.Length,
            (uint[])nodeIndexes.Clone());
        return true;
    }

    /// <summary>
    /// 应用一次 Mover 属性编辑（Mover Properties）：记录字段 + 控制线数组 + 航线节点数组。
    /// <para>校验：控制线/节点数组不能为 null；航线至少 2 个节点且每个引用都存在；
    /// 速度/延迟/控制线必须有限；flag 高位（已知位 0x1F 之外）只告警。写下时
    /// <c>tangentCount</c>/<c>nodeCount</c> 按数组长度同步。无变化返回 false。</para>
    /// </summary>
    public bool ApplyMoverEdit(uint originIndex, MoverEdit edit) {
        ArgumentNullException.ThrowIfNull(edit);
        if (originIndex >= Payload.originCount) {
            throw new ArgumentOutOfRangeException(nameof(originIndex), originIndex,
                $"originIndex 越界（originCount={Payload.originCount}）");
        }
        if (Payload.origins[originIndex] is not MbdFile.Mover mover) {
            throw new InvalidOperationException($"origin[{originIndex}] 不是 Mover（实际 {Payload.origins[originIndex]?.nodeType}）");
        }
        if (!IsValidNodeReference(mover.nodeIndexs is { Length: > 0 } existingNodes ? existingNodes[0] : uint.MaxValue)) {
            throw new InvalidOperationException(
                $"Mover origin[{originIndex}] 航线首节点不存在（nodeCount={Payload.nodeCount}）");
        }
        if (edit.Tangents == null) {
            throw new ArgumentException("MoverEdit.Tangents 不能为 null", nameof(edit));
        }
        if (edit.NodeIndexes == null) {
            throw new ArgumentException("MoverEdit.NodeIndexes 不能为 null", nameof(edit));
        }
        if (edit.NodeIndexes.Length < 2) {
            throw new InvalidOperationException(
                $"Mover origin[{originIndex}] 航线节点数 {edit.NodeIndexes.Length} < 2（原版 mover 至少 2 个节点）");
        }
        for (int i = 0; i < edit.NodeIndexes.Length; i++) {
            if (!IsValidNodeReference(edit.NodeIndexes[i])) {
                throw new InvalidOperationException(
                    $"Mover origin[{originIndex}] nodeIndexs[{i}]={edit.NodeIndexes[i]} 越界（nodeCount={Payload.nodeCount}）");
            }
        }
        CheckFinite(edit.Speed, $"Mover origin[{originIndex}].Speed");
        CheckFinite(edit.Delay, $"Mover origin[{originIndex}].Delay");
        for (int i = 0; i < edit.Tangents.Length; i++) {
            CheckFinite(edit.Tangents[i], $"Mover origin[{originIndex}].Tangents[{i}]");
        }

        uint unknownFlagBits = (uint)(edit.Flag & ~KnownMoverFlagMask);
        if (unknownFlagBits != 0) {
            CoreLog.Warn(
                $"Mover origin[{originIndex}] flag=0x{edit.Flag:X2} 含未知位 0x{unknownFlagBits:X2}（已知掩码 0x{KnownMoverFlagMask:X2}；仍按输入写入）");
        }
        if (edit.Distance > 3) {
            throw new ArgumentOutOfRangeException(nameof(edit.Distance), edit.Distance,
                $"Mover origin[{originIndex}] distance={edit.Distance} 超出 0..3（Default/Near/Medium/Far）");
        }

        var tangents = (float[])edit.Tangents.Clone();
        var nodeIndexes = (uint[])edit.NodeIndexes.Clone();
        byte currentFlag = unchecked((byte)mover.flag);
        bool changed = mover.moverNum != edit.MoverNum
            || !mover.speed.Equals(edit.Speed)
            || !mover.delay.Equals(edit.Delay)
            || currentFlag != edit.Flag
            || mover.distance != edit.Distance
            || mover.tangentCount != (uint)tangents.Length
            || !FloatArrayEquals(mover.tangents, tangents)
            || mover.nodeCount != (uint)nodeIndexes.Length
            || !UIntArrayEquals(mover.nodeIndexs, nodeIndexes);
        if (!changed) {
            return false;
        }

        RecordBeforeMutation();
        mover.moverNum = edit.MoverNum;
        mover.speed = edit.Speed;
        mover.delay = edit.Delay;
        mover.flag = (mover.flag & ~0xFFu) | edit.Flag;
        mover.distance = edit.Distance;
        mover.tangents = tangents;
        mover.tangentCount = (uint)tangents.Length;
        mover.nodeIndexs = nodeIndexes;
        mover.nodeCount = (uint)nodeIndexes.Length;
        _dirty = true;
        return true;
    }

    /// <summary>
    /// 读取 MissionModel origin 的属性快照（Mission Model Properties）。origin 越界、不是
    /// MissionModel、或 nodeIndex 指向越界/空节点时返回 false。
    /// </summary>
    public bool TryReadMissionModel(uint originIndex, out MissionModelSnapshot snapshot) {
        snapshot = null!;
        if (originIndex >= Payload.originCount) {
            return false;
        }
        if (Payload.origins[originIndex] is not MbdFile.MissionModel missionModel) {
            return false;
        }
        if (!IsValidNodeReference(missionModel.nodeIndex)) {
            return false;
        }

        ulong[] names = missionModel.missionName ?? [];
        snapshot = new MissionModelSnapshot(
            originIndex,
            unchecked((int)missionModel.nodeIndex),
            missionModel.modelNum,
            missionModel.matNum,
            missionModel.rotation,
            missionModel.scale,
            missionModel.distance,
            (ulong[])names.Clone());
        return true;
    }

    /// <summary>
    /// 应用一次 MissionModel 属性编辑（Mission Model Properties）：模型/材质/旋转/缩放 + 线路名列表。
    /// <para>校验：旋转/缩放必须有限；能取到 model.def 时 <c>ModelNum</c> 必须有效；
    /// 写下时 <c>missionCount</c> 按列表长度同步（原版记录要求两值一致）。无变化返回 false。</para>
    /// </summary>
    public bool ApplyMissionModelEdit(uint originIndex, MissionModelEdit edit) {
        ArgumentNullException.ThrowIfNull(edit);
        if (originIndex >= Payload.originCount) {
            throw new ArgumentOutOfRangeException(nameof(originIndex), originIndex,
                $"originIndex 越界（originCount={Payload.originCount}）");
        }
        if (Payload.origins[originIndex] is not MbdFile.MissionModel missionModel) {
            throw new InvalidOperationException(
                $"origin[{originIndex}] 不是 MissionModel（实际 {Payload.origins[originIndex]?.nodeType}）");
        }
        if (!IsValidNodeReference(missionModel.nodeIndex)) {
            throw new InvalidOperationException(
                $"MissionModel origin[{originIndex}] nodeIndex={missionModel.nodeIndex} 不存在（nodeCount={Payload.nodeCount}）");
        }
        if (edit.MissionNames == null) {
            throw new ArgumentException("MissionModelEdit.MissionNames 不能为 null", nameof(edit));
        }

        int modelDefCount = SafeModelDefCount();
        if (modelDefCount > 0 && edit.ModelNum >= modelDefCount) {
            throw new InvalidOperationException(
                $"MissionModel origin[{originIndex}] modelNum {edit.ModelNum} 超出 model.def 条目数 {modelDefCount}");
        }
        CheckFinite(edit.Rotation, $"MissionModel origin[{originIndex}].Rotation");
        CheckFinite(edit.Scale, $"MissionModel origin[{originIndex}].Scale");
        if (edit.Distance > 3) {
            throw new ArgumentOutOfRangeException(nameof(edit.Distance), edit.Distance,
                $"MissionModel origin[{originIndex}] distance={edit.Distance} 超出 0..3（Default/Near/Medium/Far）");
        }

        var names = (ulong[])edit.MissionNames.Clone();
        bool changed = missionModel.modelNum != edit.ModelNum
            || missionModel.matNum != edit.MatNum
            || !Vec3Equals(missionModel.rotation, edit.Rotation)
            || !Vec3Equals(missionModel.scale, edit.Scale)
            || missionModel.distance != edit.Distance
            || missionModel.missionCount != (uint)names.Length
            || !ULongArrayEquals(missionModel.missionName, names);
        if (!changed) {
            return false;
        }

        RecordBeforeMutation();
        missionModel.modelNum = edit.ModelNum;
        missionModel.matNum = edit.MatNum;
        missionModel.rotation = edit.Rotation;
        missionModel.scale = edit.Scale;
        missionModel.distance = edit.Distance;
        missionModel.missionName = names;
        missionModel.missionCount = (uint)names.Length;
        _dirty = true;
        return true;
    }

    /// <summary>
    /// 读取 Building origin 的属性快照（Building Properties）。origin 越界、不是 Building、
    /// 或 index0 指向越界/空节点时返回 false。
    /// </summary>
    public bool TryReadBuilding(uint originIndex, out BuildingSnapshot snapshot) {
        snapshot = null!;
        if (originIndex >= Payload.originCount) {
            return false;
        }
        if (Payload.origins[originIndex] is not MbdFile.Building building) {
            return false;
        }
        if (!IsValidNodeReference(building.index0)) {
            return false;
        }

        MbdFile.Building.ModelData[] models = building.models ?? [];
        MbdFile.Building.AddData[] adds = building.adds ?? [];
        var modelSnapshots = new BuildingModelSnapshot[models.Length];
        for (int i = 0; i < models.Length; i++) {
            modelSnapshots[i] = new BuildingModelSnapshot(
                models[i].modelNum, models[i].baseLook, models[i].topLook, models[i].accLook);
        }
        var addSnapshots = new BuildingAddSnapshot[adds.Length];
        for (int i = 0; i < adds.Length; i++) {
            addSnapshots[i] = new BuildingAddSnapshot(
                adds[i].baseModel, adds[i].topModel, adds[i].accModel, adds[i].unbyte);
        }

        snapshot = new BuildingSnapshot(
            originIndex,
            unchecked((int)building.index0),
            building.buildingNum,
            building.index0,
            building.index1,
            building.index2,
            building.index3,
            building.length,
            building.firstBuilding,
            building.fbLook,
            building.seed,
            building.float1,
            building.flag,
            building.distance,
            modelSnapshots,
            addSnapshots);
        return true;
    }

    /// <summary>
    /// 应用一次 Building 属性编辑（Building Properties）：记录字段 + models/adds 数组。
    /// <para>校验：models/adds 数组不能为 null；length/float1 必须有限；index0 节点必须存在；
    /// <c>firstBuilding</c>/<c>fbLook</c>=0xFFFFFFFF 表示「无」。写下时
    /// <c>modelCount</c>/<c>addCount</c> 按数组长度同步。无变化返回 false。</para>
    /// </summary>
    public bool ApplyBuildingEdit(uint originIndex, BuildingEdit edit) {
        ArgumentNullException.ThrowIfNull(edit);
        if (originIndex >= Payload.originCount) {
            throw new ArgumentOutOfRangeException(nameof(originIndex), originIndex,
                $"originIndex 越界（originCount={Payload.originCount}）");
        }
        if (Payload.origins[originIndex] is not MbdFile.Building building) {
            throw new InvalidOperationException($"origin[{originIndex}] 不是 Building（实际 {Payload.origins[originIndex]?.nodeType}）");
        }
        if (!IsValidNodeReference(building.index0)) {
            throw new InvalidOperationException(
                $"Building origin[{originIndex}] index0={building.index0} 不存在（nodeCount={Payload.nodeCount}）");
        }
        if (edit.Models == null) {
            throw new ArgumentException("BuildingEdit.Models 不能为 null", nameof(edit));
        }
        if (edit.Adds == null) {
            throw new ArgumentException("BuildingEdit.Adds 不能为 null", nameof(edit));
        }
        CheckFinite(building.length, $"Building origin[{originIndex}].Length");
        CheckFinite(edit.Float1, $"Building origin[{originIndex}].Float1");

        var models = new MbdFile.Building.ModelData[edit.Models.Length];
        for (int i = 0; i < models.Length; i++) {
            models[i] = new MbdFile.Building.ModelData {
                modelNum = edit.Models[i].ModelNum,
                baseLook = edit.Models[i].BaseLook,
                topLook = edit.Models[i].TopLook,
                accLook = edit.Models[i].AccLook,
            };
        }
        var adds = new MbdFile.Building.AddData[edit.Adds.Length];
        for (int i = 0; i < adds.Length; i++) {
            adds[i] = new MbdFile.Building.AddData {
                baseModel = edit.Adds[i].BaseModel,
                topModel = edit.Adds[i].TopModel,
                accModel = edit.Adds[i].AccModel,
                unbyte = edit.Adds[i].Unbyte,
            };
        }

        bool changed = building.buildingNum != edit.BuildingNum
            || building.firstBuilding != edit.FirstBuilding
            || building.fbLook != edit.FbLook
            || building.seed != edit.Seed
            || !building.float1.Equals(edit.Float1)
            || building.flag != edit.Flag
            || building.distance != edit.Distance
            || building.modelCount != (uint)models.Length
            || !BuildingModelArrayEquals(building.models, models)
            || building.addCount != (uint)adds.Length
            || !BuildingAddArrayEquals(building.adds, adds);
        if (!changed) {
            return false;
        }

        RecordBeforeMutation();
        building.buildingNum = edit.BuildingNum;
        building.firstBuilding = edit.FirstBuilding;
        building.fbLook = edit.FbLook;
        building.seed = edit.Seed;
        building.float1 = edit.Float1;
        building.flag = edit.Flag;
        building.distance = edit.Distance;
        building.models = models;
        building.modelCount = (uint)models.Length;
        building.adds = adds;
        building.addCount = (uint)adds.Length;
        _dirty = true;
        return true;
    }

    /// <summary>nodeIndex 是否指向一个存在的 MBD 节点。</summary>
    bool IsValidNodeReference(uint nodeIndex) =>
        nodeIndex < Payload.nodeCount && Payload.nodes[nodeIndex] != null;

    /// <summary>Mover.Flag 已知位并集（UseCurve/ActiveDay/ActiveNight/BounceAtEnd/FollowDir）。</summary>
    const byte KnownMoverFlagMask = 0x1F;

    /// <summary>model.def 条目数；无 base/def 或读取失败时返回 0（跳过 modelNum 范围校验）。</summary>
    static int SafeModelDefCount() {
        try {
            return GamePaths.Vfs.Exists("def/world/model.def") ? ModelDefLoader.Count : 0;
        } catch (Exception ex) {
            CoreLog.Warn($"model.def 读取失败，跳过 MissionModel modelNum 范围校验：{ex.Message}");
            return 0;
        }
    }

    static bool FloatArrayEquals(float[]? actual, float[] expected) {
        if (actual == null || actual.Length != expected.Length) {
            return false;
        }
        for (int i = 0; i < expected.Length; i++) {
            if (!actual[i].Equals(expected[i])) {
                return false;
            }
        }
        return true;
    }

    static bool ULongArrayEquals(ulong[]? actual, ulong[] expected) {
        if (actual == null || actual.Length != expected.Length) {
            return false;
        }
        for (int i = 0; i < expected.Length; i++) {
            if (actual[i] != expected[i]) {
                return false;
            }
        }
        return true;
    }

    static bool BuildingModelArrayEquals(MbdFile.Building.ModelData[]? actual, MbdFile.Building.ModelData[] expected) {
        if (actual == null || actual.Length != expected.Length) {
            return false;
        }
        for (int i = 0; i < expected.Length; i++) {
            if (actual[i].modelNum != expected[i].modelNum
                || actual[i].baseLook != expected[i].baseLook
                || actual[i].topLook != expected[i].topLook
                || actual[i].accLook != expected[i].accLook) {
                return false;
            }
        }
        return true;
    }

    static bool BuildingAddArrayEquals(MbdFile.Building.AddData[]? actual, MbdFile.Building.AddData[] expected) {
        if (actual == null || actual.Length != expected.Length) {
            return false;
        }
        for (int i = 0; i < expected.Length; i++) {
            if (actual[i].baseModel != expected[i].baseModel
                || actual[i].topModel != expected[i].topModel
                || actual[i].accModel != expected[i].accModel
                || actual[i].unbyte != expected[i].unbyte) {
                return false;
            }
        }
        return true;
    }

    /// <summary>MbdFile.SignData.Flag 已知位并集（0x01..0x20、0x0100..0x0400、0x1000..0x4000、0x010000..0x040000、FollowRoad）。</summary>
    const uint KnownSignFlagMask = 0x0107773F;

    static void CheckFinite(float value, string field) {
        if (!float.IsFinite(value)) {
            throw new InvalidOperationException($"属性 {field} 含 NaN/Inf：{value}");
        }
    }

    static int ClampNonNegative(int value, string field, string type, uint originIndex) {
        if (value >= 0) {
            return value;
        }
        CoreLog.Warn($"{type} origin[{originIndex}] {field}={value} 为负，按 0 写入");
        return 0;
    }

    static RoadSideSnapshot ToRoadSideSnapshot(MbdFile.RoadData? side) {
        if (side == null) {
            return default;
        }
        return new RoadSideSnapshot {
            RailNum = side.railNum,
            RailOffset = side.railOffset,
            ModelNum = side.modelNum,
            ModelOffset = side.modelOffset,
            ModelDistance = side.modelDistance,
            TerrMatNum = side.terrMatNum,
            TerrQuad = side.terrQuad,
            TerrType = side.terrType,
            TerrCoef = side.terrCoef,
            Tree = side.tree,
            Sidewalk = side.sidewalk,
            Height = side.height,
        };
    }

    static bool RoadSideEquals(MbdFile.RoadData? side, RoadSideEdit edit) {
        if (side == null) {
            return false;
        }
        return side.railNum == edit.RailNum
            && side.railOffset == edit.RailOffset
            && side.modelNum == edit.ModelNum
            && side.modelOffset == edit.ModelOffset
            && side.modelDistance == edit.ModelDistance
            && side.terrMatNum == edit.TerrMatNum
            && side.terrQuad == edit.TerrQuad
            && side.terrType == edit.TerrType
            && side.terrCoef.Equals(edit.TerrCoef)
            && side.tree == edit.Tree
            && side.sidewalk == edit.Sidewalk
            && side.height == edit.Height;
    }

    static MbdFile.RoadData WriteRoadSide(MbdFile.RoadData? side, RoadSideEdit edit) {
        side ??= new MbdFile.RoadData();
        side.railNum = edit.RailNum;
        side.railOffset = edit.RailOffset;
        side.modelNum = edit.ModelNum;
        side.modelOffset = edit.ModelOffset;
        side.modelDistance = edit.ModelDistance;
        side.terrMatNum = edit.TerrMatNum;
        side.terrQuad = edit.TerrQuad;
        side.terrType = edit.TerrType;
        side.terrCoef = edit.TerrCoef;
        side.tree = edit.Tree;
        side.sidewalk = edit.Sidewalk;
        side.height = edit.Height;
        return side;
    }

    static void ValidateRoadSide(RoadSideEdit side, string which, uint originIndex) {
        CheckFinite(side.TerrCoef, $"Road origin[{originIndex}] {which}.TerrCoef");
    }

    /// <summary>road.def look 条目数；无 base/def 或读取失败时返回 0（跳过范围告警）。</summary>
    static int SafeRoadLookCount() {
        try {
            return GamePaths.Vfs.Exists("def/world/road.def") ? RoadDefLoader.GetLookCount() : 0;
        } catch (Exception ex) {
            CoreLog.Warn($"road.def 读取失败，跳过 Road 材质编号范围校验：{ex.Message}");
            return 0;
        }
    }

    /// <summary>sign.def 条目数；无 base/def 或读取失败时返回 0（跳过范围告警）。</summary>
    static int SafeSignCount() {
        try {
            return GamePaths.Vfs.Exists("def/world/sign.def") ? SignDefLoader.Count : 0;
        } catch (Exception ex) {
            CoreLog.Warn($"sign.def 读取失败，跳过 sign 编号范围校验：{ex.Message}");
            return 0;
        }
    }

    /// <summary>
    /// prefab.def 条目数（PDD 未加载时尝试按 base 加载一次）；无 base/def 或读取失败时返回 0
    /// （此时无法做 Prefab↔PDD 一致性校验，按宽松策略放行）。
    /// </summary>
    static int KnownPddCount() {
        int count = Cache.GetPddCount();
        if (count > 0) {
            return count;
        }
        try {
            if (!GamePaths.Vfs.Exists("def/world/prefab.def")) {
                return 0;
            }
            Cache.PreLoadPrefabDef();
            return Cache.GetPddCount();
        } catch (Exception ex) {
            CoreLog.Warn($"prefab.def/PDD 读取失败，跳过 Prefab 编号/节点数校验：{ex.Message}");
            return 0;
        }
    }

    static SignSnapshot ToSignSnapshot(int index, MbdFile.SignData sign) => new() {
        Index = index,
        SignNum = sign.signNum,
        Offset = sign.offset,
        Flag = sign.flag,
        PosCoef = sign.posCoef,
        Height = sign.height,
        Rotation = sign.rotation,
        Board1 = ToSignBoardSnapshot(sign.data1),
        Board2 = ToSignBoardSnapshot(sign.data2),
        Board3 = ToSignBoardSnapshot(sign.data3),
    };

    static SignBoardSnapshot ToSignBoardSnapshot(MbdFile.SignData.SignSubData? sub) {
        if (sub == null) {
            return default;
        }
        return new SignBoardSnapshot {
            Road = sub.road,
            Text1 = sub.text1?.Value ?? 0,
            Text2 = sub.text2?.Value ?? 0,
        };
    }

    static MbdFile.SignData.SignSubData ToSignSubData(SignBoardSnapshot board) => new() {
        road = board.Road,
        text1 = new Token(board.Text1),
        text2 = new Token(board.Text2),
    };

    static bool SignDataEquals(MbdFile.SignData a, MbdFile.SignData b) =>
        a.signNum == b.signNum
        && a.offset.Equals(b.offset)
        && a.flag == b.flag
        && a.posCoef.Equals(b.posCoef)
        && a.height.Equals(b.height)
        && a.rotation.Equals(b.rotation)
        && SignSubDataEquals(a.data1, b.data1)
        && SignSubDataEquals(a.data2, b.data2)
        && SignSubDataEquals(a.data3, b.data3);

    static bool SignSubDataEquals(MbdFile.SignData.SignSubData? a, MbdFile.SignData.SignSubData? b) {
        if (a == null || b == null) {
            return ReferenceEquals(a, b);
        }
        return a.road == b.road
            && (a.text1?.Value ?? 0) == (b.text1?.Value ?? 0)
            && (a.text2?.Value ?? 0) == (b.text2?.Value ?? 0);
    }

    static PrefabTerrainSnapshot ToPrefabTerrainSnapshot(MbdFile.PrefabTerrain? terrain) {
        if (terrain == null) {
            return default;
        }
        return new PrefabTerrainSnapshot {
            TerrQuad = terrain.terrQuad,
            TerrType = unchecked((byte)terrain.terrType),
            Reserved = terrain.reserved,
            TerrMatNum = terrain.terrMatNum,
            TerCoef = terrain.terCoef,
            Tree = terrain.tree,
        };
    }

    static MbdFile.PrefabTerrain WritePrefabTerrain(MbdFile.PrefabTerrain? terrain, PrefabTerrainSnapshot snapshot) {
        terrain ??= new MbdFile.PrefabTerrain();
        terrain.terrQuad = snapshot.TerrQuad;
        terrain.terrType = snapshot.TerrType;
        terrain.reserved = snapshot.Reserved;
        terrain.terrMatNum = snapshot.TerrMatNum;
        terrain.terCoef = snapshot.TerCoef;
        terrain.tree = snapshot.Tree;
        return terrain;
    }

    static bool PrefabTerrainEquals(MbdFile.PrefabTerrain? actual, MbdFile.PrefabTerrain expected) {
        if (actual == null) {
            return false;
        }
        return actual.terrQuad == expected.terrQuad
            && unchecked((byte)actual.terrType) == expected.terrType
            && actual.reserved == expected.reserved
            && actual.terrMatNum == expected.terrMatNum
            && actual.terCoef.Equals(expected.terCoef)
            && actual.tree == expected.tree;
    }

    static bool PrefabTerrainArrayEquals(MbdFile.PrefabTerrain[]? actual, MbdFile.PrefabTerrain[] expected) {
        if (actual == null || actual.Length != expected.Length) {
            return false;
        }
        for (int i = 0; i < expected.Length; i++) {
            if (!PrefabTerrainEquals(actual[i], expected[i])) {
                return false;
            }
        }
        return true;
    }

    static bool UIntArrayEquals(uint[]? actual, uint[] expected) {
        if (actual == null || actual.Length != expected.Length) {
            return false;
        }
        for (int i = 0; i < expected.Length; i++) {
            if (actual[i] != expected[i]) {
                return false;
            }
        }
        return true;
    }

    static void CheckFinite(Vec3 value, string field) {
        if (!float.IsFinite(value.x) || !float.IsFinite(value.y) || !float.IsFinite(value.z)) {
            throw new InvalidOperationException($"Model 属性 {field} 含 NaN/Inf：({value.x}, {value.y}, {value.z})");
        }
    }

    static bool Vec3Equals(Vec3 a, Vec3 b) =>
        a.x.Equals(b.x) && a.y.Equals(b.y) && a.z.Equals(b.z);

    // ------------------------------------------------------------------
    // 结构编辑：删除 origin（连带删除其独占节点，并做两套索引重映射）
    // ------------------------------------------------------------------

    /// <summary>
    /// 删除一个 origin：
    /// <list type="number">
    /// <item>连带删除 <c>thisOrigin == originIndex</c> 的节点（MBD 中节点归属唯一 origin）；</item>
    /// <item>若其它 origin 记录仍直接引用这些节点 → 拒绝删除（抛 <see cref="InvalidOperationException"/>）；</item>
    /// <item>对存活元素做 origin/node 两套索引重映射，并重建句柄表（存活对象句柄不变）。</item>
    /// </list>
    /// 返回被删除的节点数；文档未修改时不产生撤销步。
    /// </summary>
    public int DeleteOrigin(uint originIndex) {
        if (originIndex >= Payload.originCount) {
            throw new ArgumentOutOfRangeException(nameof(originIndex), originIndex,
                $"originIndex 越界（originCount={Payload.originCount}）");
        }

        List<uint> owned = MbdIndexRemap.CollectOwnedNodeIndices(Payload, originIndex);
        var ownedSet = new HashSet<uint>(owned);
        uint newOriginCount = Payload.originCount - 1;
        uint newNodeCount = Payload.nodeCount - (uint)owned.Count;

        // 1) 被删节点不能被其它 origin 直接引用（否则会写出悬空引用）。
        for (uint i = 0; i < Payload.originCount; i++) {
            if (i == originIndex) {
                continue;
            }
            foreach ((string field, uint value) in MbdIndexRemap.EnumerateNodeReferences(Payload.origins[i])) {
                if (value != MbdIndexRemap.None && ownedSet.Contains(value)) {
                    throw new InvalidOperationException(
                        $"无法删除 origin {originIndex}：origin {i} 的 {field} 仍引用其节点 {value}；请先修改引用");
                }
            }
        }

        // 2) 先建映射表并**完整预校验**，避免中途抛异常留下半改文档。
        uint[] originMap = MbdIndexRemap.BuildIndexMap(Payload.originCount, [originIndex]);
        uint[] nodeMap = MbdIndexRemap.BuildIndexMap(Payload.nodeCount, owned);
        for (uint i = 0; i < Payload.nodeCount; i++) {
            if (ownedSet.Contains(i)) {
                continue;
            }
            MbdNode node = Payload.nodes[i];
            CheckMappedOrigin(node.thisOrigin, originMap, newOriginCount, $"node[{i}].thisOrigin");
            CheckMappedOrigin(node.backOrigin, originMap, newOriginCount, $"node[{i}].backOrigin");
        }
        for (uint i = 0; i < Payload.originCount; i++) {
            if (i == originIndex) {
                continue;
            }
            foreach ((string field, uint value) in MbdIndexRemap.EnumerateNodeReferences(Payload.origins[i])) {
                if (value == MbdIndexRemap.None) {
                    continue;
                }
                uint mapped = nodeMap[value];
                if (mapped == MbdIndexRemap.None || mapped >= newNodeCount) {
                    throw new InvalidOperationException(
                        $"无法删除 origin {originIndex}：origin {i} 的 {field} 引用节点 {value} 无法安全重映射");
                }
            }
        }

        // 3) 应用（此段不抛异常）。
        RecordBeforeMutation();
        var newOrigins = new Origin[newOriginCount];
        uint originCursor = 0;
        for (uint i = 0; i < Payload.originCount; i++) {
            if (i == originIndex) {
                continue;
            }
            newOrigins[originCursor++] = Payload.origins[i];
        }
        var newNodes = new MbdNode[newNodeCount];
        uint nodeCursor = 0;
        for (uint i = 0; i < Payload.nodeCount; i++) {
            if (ownedSet.Contains(i)) {
                continue;
            }
            newNodes[nodeCursor++] = Payload.nodes[i];
        }
        Payload.origins = newOrigins;
        Payload.originCount = newOriginCount;
        Payload.nodes = newNodes;
        Payload.nodeCount = newNodeCount;
        MbdIndexRemap.RemapOrigins(Payload, value => originMap[value], newOriginCount);
        MbdIndexRemap.RemapNodes(Payload, value => nodeMap[value], newNodeCount);
        RebuildHandleTable();
        _dirty = true;
        return owned.Count;
    }

    public int DeleteOrigin(OriginHandle handle) => DeleteOrigin(RequireOriginIndex(handle));

    static void CheckMappedOrigin(uint value, uint[] map, uint newOriginCount, string field) {
        if (value == MbdIndexRemap.None) {
            return;
        }
        uint mapped = map[value];
        if (mapped != MbdIndexRemap.None && mapped >= newOriginCount) {
            throw new InvalidOperationException($"origin 重映射越界：{field} 旧值 {value} → 新值 {mapped}");
        }
    }

    // ------------------------------------------------------------------
    // 撤销 / 重做 / 事务（拖动合并为一步）
    // ------------------------------------------------------------------

    /// <summary>开始一个连续编辑事务（如鼠标拖动）：期间所有修改合并为一条撤销步。</summary>
    public void BeginTransient() {
        if (_transientDepth == 0) {
            _transientBase = CaptureSnapshot();
        }
        _transientDepth++;
    }

    /// <summary>提交事务：内容有变化时压入一条撤销步（无变化不产生撤销步）。</summary>
    public void CommitTransient() {
        if (_transientDepth <= 0) {
            throw new InvalidOperationException("没有进行中的事务，CommitTransient 无效");
        }
        _transientDepth--;
        if (_transientDepth > 0) {
            return;
        }
        if (_transientBase is { } baseSnapshot) {
            MbdUndoStack.Snapshot after = CaptureSnapshot();
            if (!after.Bytes.AsSpan().SequenceEqual(baseSnapshot.Bytes)) {
                _undo.Push(baseSnapshot);
            }
            _transientBase = null;
        }
    }

    /// <summary>取消事务：恢复到 BeginTransient 时的状态，且不产生撤销步。</summary>
    public void CancelTransient() {
        if (_transientDepth <= 0) {
            throw new InvalidOperationException("没有进行中的事务，CancelTransient 无效");
        }
        _transientDepth = 0;
        if (_transientBase is { } baseSnapshot) {
            RestoreSnapshot(baseSnapshot);
            _transientBase = null;
            _dirty = !baseSnapshot.Bytes.AsSpan().SequenceEqual(BaselineBytes);
        }
    }

    /// <summary>撤销一步；无可用步骤返回 false。</summary>
    public bool Undo() {
        if (_transientDepth > 0) {
            throw new InvalidOperationException("事务进行中不能 Undo；先 CommitTransient 或 CancelTransient");
        }
        MbdUndoStack.Snapshot current = CaptureSnapshot();
        if (!_undo.TryUndo(current, out MbdUndoStack.Snapshot? previous) || previous == null) {
            return false;
        }
        RestoreSnapshot(previous);
        _dirty = !previous.Bytes.AsSpan().SequenceEqual(BaselineBytes);
        return true;
    }

    /// <summary>重做一步；无可用步骤返回 false。</summary>
    public bool Redo() {
        if (_transientDepth > 0) {
            throw new InvalidOperationException("事务进行中不能 Redo；先 CommitTransient 或 CancelTransient");
        }
        MbdUndoStack.Snapshot current = CaptureSnapshot();
        if (!_undo.TryRedo(current, out MbdUndoStack.Snapshot? next) || next == null) {
            return false;
        }
        RestoreSnapshot(next);
        _dirty = !next.Bytes.AsSpan().SequenceEqual(BaselineBytes);
        return true;
    }

    // ------------------------------------------------------------------
    // 句柄 / 选择
    // ------------------------------------------------------------------

    public OriginHandle HandleOfOrigin(uint index) {
        if (index >= _originHandles.Length) {
            throw new ArgumentOutOfRangeException(nameof(index), index,
                $"origin 索引越界（originCount={Payload.originCount}）");
        }
        return _originHandles[index];
    }

    public NodeHandle HandleOfNode(uint index) {
        if (index >= _nodeHandles.Length) {
            throw new ArgumentOutOfRangeException(nameof(index), index,
                $"node 索引越界（nodeCount={Payload.nodeCount}）");
        }
        return _nodeHandles[index];
    }

    public bool TryGetOriginIndex(OriginHandle handle, out uint index) =>
        _originIndexByHandle.TryGetValue(handle, out index);

    public bool TryGetNodeIndex(NodeHandle handle, out uint index) =>
        _nodeIndexByHandle.TryGetValue(handle, out index);

    public uint OriginIndex(OriginHandle handle) => RequireOriginIndex(handle);
    public uint NodeIndex(NodeHandle handle) => RequireNodeIndex(handle);

    public uint RequireOriginIndex(OriginHandle handle) {
        if (!_originIndexByHandle.TryGetValue(handle, out uint index)) {
            throw new KeyNotFoundException($"{handle} 不在当前文档句柄表中（可能已被删除）");
        }
        return index;
    }

    public uint RequireNodeIndex(NodeHandle handle) {
        if (!_nodeIndexByHandle.TryGetValue(handle, out uint index)) {
            throw new KeyNotFoundException($"{handle} 不在当前文档句柄表中（可能已被删除）");
        }
        return index;
    }

    public Origin GetOrigin(uint index) {
        if (index >= Payload.originCount) {
            throw new ArgumentOutOfRangeException(nameof(index), index,
                $"origin 索引越界（originCount={Payload.originCount}）");
        }
        return Payload.origins[index];
    }

    public MbdNode GetNode(uint index) {
        if (index >= Payload.nodeCount) {
            throw new ArgumentOutOfRangeException(nameof(index), index,
                $"node 索引越界（nodeCount={Payload.nodeCount}）");
        }
        return Payload.nodes[index];
    }

    /// <summary>结构编辑/撤销后调用：清掉选择集中已失效的句柄（存活对象句柄保持有效）。</summary>
    public void PruneSelection(EditorSelection selection) {
        ArgumentNullException.ThrowIfNull(selection);
        selection.RetainOrigins(handle => _originIndexByHandle.ContainsKey(handle));
        selection.RetainNodes(handle => _nodeIndexByHandle.ContainsKey(handle));
    }

    // ------------------------------------------------------------------
    // 内部：快照 / 恢复 / 句柄表
    // ------------------------------------------------------------------

    void RecordBeforeMutation() {
        if (_transientDepth > 0) {
            return; // 事务已捕获 BeginTransient 时的基线，提交时统一入栈
        }
        _undo.Push(CaptureSnapshot());
    }

    void SyncTailToPayload() {
        Payload.editorTail = Tail?.ToBytes();
    }

    MbdUndoStack.Snapshot CaptureSnapshot() {
        var originHandles = new uint[_originHandles.Length];
        for (int i = 0; i < _originHandles.Length; i++) {
            originHandles[i] = _originHandles[i].Value;
        }
        var nodeHandles = new uint[_nodeHandles.Length];
        for (int i = 0; i < _nodeHandles.Length; i++) {
            nodeHandles[i] = _nodeHandles[i].Value;
        }
        return new MbdUndoStack.Snapshot(Serialize(), originHandles, nodeHandles,
            _nextOriginHandle, _nextNodeHandle);
    }

    void RestoreSnapshot(MbdUndoStack.Snapshot snapshot) {
        ArgumentNullException.ThrowIfNull(snapshot);
        MbdFile mbd = MbdFile.FromBytes(snapshot.Bytes);
        Payload = mbd;
        Tail = MbdTailBlock.FromMbd(mbd);
        RestoreHandleTable(snapshot);
    }

    void RestoreHandleTable(MbdUndoStack.Snapshot snapshot) {
        if (snapshot.OriginHandles.Length != Payload.originCount ||
            snapshot.NodeHandles.Length != Payload.nodeCount) {
            RebuildHandleTable(); // 元数据缺失/不匹配：退化为按当前对象重建
            return;
        }

        var originByRef = new Dictionary<Origin, OriginHandle>(ReferenceEqualityComparer.Instance);
        _originHandles = new OriginHandle[Payload.originCount];
        _originIndexByHandle.Clear();
        for (uint i = 0; i < Payload.originCount; i++) {
            var handle = new OriginHandle(snapshot.OriginHandles[i]);
            _originHandles[i] = handle;
            _originIndexByHandle[handle] = i;
            originByRef[Payload.origins[i]] = handle;
        }
        _originHandleByRef = originByRef;

        var nodeByRef = new Dictionary<MbdNode, NodeHandle>(ReferenceEqualityComparer.Instance);
        _nodeHandles = new NodeHandle[Payload.nodeCount];
        _nodeIndexByHandle.Clear();
        for (uint i = 0; i < Payload.nodeCount; i++) {
            var handle = new NodeHandle(snapshot.NodeHandles[i]);
            _nodeHandles[i] = handle;
            _nodeIndexByHandle[handle] = i;
            nodeByRef[Payload.nodes[i]] = handle;
        }
        _nodeHandleByRef = nodeByRef;

        _nextOriginHandle = Math.Max(_nextOriginHandle, snapshot.NextOriginHandle);
        _nextNodeHandle = Math.Max(_nextNodeHandle, snapshot.NextNodeHandle);
        _nextOriginHandle = Math.Max(_nextOriginHandle, MaxOriginHandleValue() + 1);
        _nextNodeHandle = Math.Max(_nextNodeHandle, MaxNodeHandleValue() + 1);
    }

    void RebuildHandleTable() {
        var originByRef = new Dictionary<Origin, OriginHandle>(ReferenceEqualityComparer.Instance);
        _originHandles = new OriginHandle[Payload.originCount];
        _originIndexByHandle.Clear();
        for (uint i = 0; i < Payload.originCount; i++) {
            Origin origin = Payload.origins[i];
            if (!_originHandleByRef.TryGetValue(origin, out OriginHandle handle)) {
                handle = new OriginHandle(_nextOriginHandle++);
            }
            originByRef[origin] = handle;
            _originHandles[i] = handle;
            _originIndexByHandle[handle] = i;
        }
        _originHandleByRef = originByRef;

        var nodeByRef = new Dictionary<MbdNode, NodeHandle>(ReferenceEqualityComparer.Instance);
        _nodeHandles = new NodeHandle[Payload.nodeCount];
        _nodeIndexByHandle.Clear();
        for (uint i = 0; i < Payload.nodeCount; i++) {
            MbdNode node = Payload.nodes[i];
            if (!_nodeHandleByRef.TryGetValue(node, out NodeHandle handle)) {
                handle = new NodeHandle(_nextNodeHandle++);
            }
            nodeByRef[node] = handle;
            _nodeHandles[i] = handle;
            _nodeIndexByHandle[handle] = i;
        }
        _nodeHandleByRef = nodeByRef;
    }

    uint MaxOriginHandleValue() {
        uint max = 0;
        foreach (OriginHandle handle in _originHandles) {
            if (handle.Value > max) {
                max = handle.Value;
            }
        }
        return max;
    }

    uint MaxNodeHandleValue() {
        uint max = 0;
        foreach (NodeHandle handle in _nodeHandles) {
            if (handle.Value > max) {
                max = handle.Value;
            }
        }
        return max;
    }

    // ------------------------------------------------------------------
    // 内部：Vec3 小工具（core 的 Vec3 只有字段，没有运算符）
    // ------------------------------------------------------------------

    static Vec3 Add(Vec3 a, Vec3 b) => new(a.x + b.x, a.y + b.y, a.z + b.z);

    static bool IsZero(Vec3 v) => v.x == 0f && v.y == 0f && v.z == 0f;
}
