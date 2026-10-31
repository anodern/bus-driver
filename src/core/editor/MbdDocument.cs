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
