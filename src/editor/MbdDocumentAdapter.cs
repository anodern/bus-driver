using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.Editor;
using BusDriver.Core.fs;

namespace BusDriver.Editor;

/// <summary>
/// <see cref="IMapEditorDocument"/> adapter over the core <c>BusDriver.Core.Editor.MbdDocument</c>
/// (E2-lite). This is the production path: undo/redo, index remapping, tail handling and save
/// validation all live in core and are covered by the core regression tests.
///
/// <para><b>E3 已知取舍</b>：E2 的 <c>MbdDocument.TranslateOrigin</c> 只移动节点，暂不重算
/// <c>dataHead</c> 包围盒（E4 负责）。为了让选择框/拾取中心在 E3 也跟随移动、且 Undo 后自动回到
/// 正确位置，本适配器在打开时记录每个 origin 的锚点节点位置，并在 <see cref="TryGetOriginCenter"/> /
/// <see cref="TryGetOriginBounds"/> 上叠加"当前锚点 − 打开时锚点"的偏移。该偏移是节点位置的导出值，
/// 因此 Undo/Redo 天然一致，无需额外状态。</para>
/// </summary>
public sealed class MbdDocumentAdapter : IMapEditorDocument {
    readonly MbdDocument _document;
    readonly Dictionary<uint, Vec3> _anchorAtOpen = [];

    MbdDocumentAdapter(MbdDocument document) {
        _document = document ?? throw new ArgumentNullException(nameof(document));
        for (uint i = 0; i < document.OriginCount; i++) {
            if (TryGetOriginAnchorNode(i, out uint node) && node < document.NodeCount) {
                _anchorAtOpen[i] = document.Payload.nodes[node].position;
            }
        }
    }

    /// <summary>Opens a map through the VFS (same rules as the runtime loader).</summary>
    public static MbdDocumentAdapter Open(string vfsPath) =>
        new(MbdDocument.Open(vfsPath));

    /// <summary>Opens already-loaded bytes (user directory saves, tests).</summary>
    public static MbdDocumentAdapter OpenBytes(byte[] bytes, string sourcePath) =>
        new(MbdDocument.FromBytes(bytes, sourcePath));

    public string SourcePath => _document.SourcePath ?? "";

    public MbdFile Map => _document.Payload;

    public int OriginCount => (int)_document.OriginCount;

    public int NodeCount => (int)_document.NodeCount;

    public bool IsDirty => _document.IsDirty;

    public bool CanUndo => _document.CanUndo;

    public bool CanRedo => _document.CanRedo;

    public MbdTailBlock? Tail => _document.Tail;

    /// <summary>The underlying core document (console state/描述, validation).</summary>
    public MbdDocument Core => _document;

    public Origin? GetOrigin(uint originIndex) =>
        originIndex < _document.OriginCount ? _document.Payload.origins[originIndex] : null;

    public bool TryReadModel(uint originIndex, out ModelSnapshot snapshot) =>
        _document.TryReadModel(originIndex, out snapshot);

    public bool ApplyModelEdit(uint originIndex, ModelEdit edit) => _document.ApplyModelEdit(originIndex, edit);

    public bool TryReadRoad(uint originIndex, out RoadSnapshot snapshot) =>
        _document.TryReadRoad(originIndex, out snapshot);

    public bool ApplyRoadEdit(uint originIndex, RoadEdit edit) => _document.ApplyRoadEdit(originIndex, edit);

    public bool TryReadPrefab(uint originIndex, out PrefabSnapshot snapshot) =>
        _document.TryReadPrefab(originIndex, out snapshot);

    public bool ApplyPrefabEdit(uint originIndex, PrefabEdit edit) => _document.ApplyPrefabEdit(originIndex, edit);

    public bool TryReadSigns(uint originIndex, out IReadOnlyList<SignSnapshot> signs) =>
        _document.TryReadSigns(originIndex, out signs);

    public bool ApplySignListEdit(uint originIndex, IReadOnlyList<SignEdit> signs) =>
        _document.ApplySignListEdit(originIndex, signs);

    public bool TryReadBusStop(uint originIndex, out BusStopSnapshot snapshot) =>
        _document.TryReadBusStop(originIndex, out snapshot);

    public bool ApplyBusStopEdit(uint originIndex, BusStopEdit edit) => _document.ApplyBusStopEdit(originIndex, edit);

    public bool TryReadCity(uint originIndex, out CitySnapshot snapshot) =>
        _document.TryReadCity(originIndex, out snapshot);

    public bool ApplyCityEdit(uint originIndex, CityEdit edit) => _document.ApplyCityEdit(originIndex, edit);

    public bool TryReadMover(uint originIndex, out MoverSnapshot snapshot) =>
        _document.TryReadMover(originIndex, out snapshot);

    public bool ApplyMoverEdit(uint originIndex, MoverEdit edit) => _document.ApplyMoverEdit(originIndex, edit);

    public bool TryReadMissionModel(uint originIndex, out MissionModelSnapshot snapshot) =>
        _document.TryReadMissionModel(originIndex, out snapshot);

    public bool ApplyMissionModelEdit(uint originIndex, MissionModelEdit edit) =>
        _document.ApplyMissionModelEdit(originIndex, edit);

    public bool TryReadBuilding(uint originIndex, out BuildingSnapshot snapshot) =>
        _document.TryReadBuilding(originIndex, out snapshot);

    public bool ApplyBuildingEdit(uint originIndex, BuildingEdit edit) => _document.ApplyBuildingEdit(originIndex, edit);

    public Vec3 GetNodePosition(uint nodeIndex) =>
        nodeIndex < _document.NodeCount
            ? _document.Payload.nodes[nodeIndex].position
            : throw new ArgumentOutOfRangeException(nameof(nodeIndex),
                $"nodeIndex {nodeIndex} 越界（nodeCount {_document.NodeCount}）");

    public bool TryGetOriginAnchorNode(uint originIndex, out uint nodeIndex) {
        nodeIndex = 0;
        Origin? origin = GetOrigin(originIndex);
        if (origin == null) {
            return false;
        }

        switch (origin) {
            case MbdFile.Road road:
                nodeIndex = road.startIndex;
                return nodeIndex < _document.NodeCount;
            case MbdFile.Prefab prefab:
                if (prefab.indexs is { Length: > 0 } && prefab.indexs[0] < _document.NodeCount) {
                    nodeIndex = prefab.indexs[0];
                    return true;
                }

                return false;
            case MbdFile.Building building:
                nodeIndex = building.index0;
                return nodeIndex < _document.NodeCount;
            case MbdFile.CutPlane cutPlane:
                nodeIndex = cutPlane.index1;
                return nodeIndex < _document.NodeCount;
            case MbdFile.Mover mover:
                if (mover.nodeIndexs is { Length: > 0 } && mover.nodeIndexs[0] < _document.NodeCount) {
                    nodeIndex = mover.nodeIndexs[0];
                    return true;
                }

                return false;
            case MbdFile.QuestPoint questPoint:
                if (questPoint.nodeIndexs is { Length: > 0 } && questPoint.nodeIndexs[0] < _document.NodeCount) {
                    nodeIndex = questPoint.nodeIndexs[0];
                    return true;
                }

                return false;
            case MbdFile.MissionPoint missionPoint:
                if (missionPoint.nodeIndexs is { Length: > 0 } && missionPoint.nodeIndexs[0] < _document.NodeCount) {
                    nodeIndex = missionPoint.nodeIndexs[0];
                    return true;
                }

                return false;
            case MbdFile.Model model:
                nodeIndex = model.nodeIndex;
                return nodeIndex < _document.NodeCount;
            case MbdFile.AnimatedModel animated:
                nodeIndex = animated.nodeIndex;
                return nodeIndex < _document.NodeCount;
            case MbdFile.MissionModel missionModel:
                nodeIndex = missionModel.nodeIndex;
                return nodeIndex < _document.NodeCount;
            case MbdFile.City city:
                nodeIndex = city.nodeIndex;
                return nodeIndex < _document.NodeCount;
            case MbdFile.NoWeather noWeather:
                nodeIndex = noWeather.nodeIndex;
                return nodeIndex < _document.NodeCount;
            case MbdFile.BusStop busStop:
                nodeIndex = busStop.nodeIndex;
                return nodeIndex < _document.NodeCount;
            default:
                return false;
        }
    }

    public bool TryGetOriginCenter(uint originIndex, out Vec3 center) {
        center = Vec3.Zero;
        Origin? origin = GetOrigin(originIndex);
        if (origin == null) {
            return false;
        }

        Vec3 authored;
        if (origin is MbdFile.Mover) {
            if (!TryGetOriginAnchorNode(originIndex, out uint moverNode)) {
                return false;
            }

            authored = _document.Payload.nodes[moverNode].position;
        } else {
            Vec3 b1 = origin.dataHead.bound1;
            Vec3 b2 = origin.dataHead.bound2;
            authored = MathF.Abs(b1.x - b2.x) > 0.01f
                       || MathF.Abs(b1.y - b2.y) > 0.01f
                       || MathF.Abs(b1.z - b2.z) > 0.01f
                ? new Vec3((b1.x + b2.x) * 0.5f, (b1.y + b2.y) * 0.5f, (b1.z + b2.z) * 0.5f)
                : TryGetOriginAnchorNode(originIndex, out uint anchor)
                    ? _document.Payload.nodes[anchor].position
                    : Vec3.Zero;
        }

        center = Add(authored, EditorOffset(originIndex));
        return true;
    }

    public bool TryGetOriginBounds(uint originIndex, out Vec3 min, out Vec3 max) {
        min = Vec3.Zero;
        max = Vec3.Zero;
        Origin? origin = GetOrigin(originIndex);
        if (origin == null) {
            return false;
        }

        Vec3 offset = EditorOffset(originIndex);
        min = Add(origin.dataHead.bound1, offset);
        max = Add(origin.dataHead.bound2, offset);
        return true;
    }

    public void BeginTransient() => _document.BeginTransient();

    public void CommitTransient() => _document.CommitTransient();

    public void MoveNode(uint nodeIndex, Vec3 delta) => _document.MoveNode(nodeIndex, delta);

    public void TranslateOrigin(uint originIndex, Vec3 delta) => _document.TranslateOrigin(originIndex, delta);

    public void SetStartPosition(Vec3 position) => _document.SetStartPosition(position);

    public void SetEditorCamera(Vec3 position) => _document.SetEditorCamera(position);

    public bool Undo() => _document.Undo();

    public bool Redo() => _document.Redo();

    public byte[] Serialize() => _document.Serialize();

    public void SaveAtomic(string path, bool backupExisting = true) =>
        _document.SaveAtomic(path, backupExisting);

    /// <summary>Anchor-node displacement accumulated by editor moves (bounds are recomputed in E4).</summary>
    Vec3 EditorOffset(uint originIndex) {
        if (!_anchorAtOpen.TryGetValue(originIndex, out Vec3 openedAt)
            || !TryGetOriginAnchorNode(originIndex, out uint anchor)) {
            return Vec3.Zero;
        }

        Vec3 current = _document.Payload.nodes[anchor].position;
        return new Vec3(current.x - openedAt.x, current.y - openedAt.y, current.z - openedAt.z);
    }

    static Vec3 Add(Vec3 a, Vec3 b) => new(a.x + b.x, a.y + b.y, a.z + b.z);
}
