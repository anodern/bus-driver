using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.Editor;
using BusDriver.Core.fs;

namespace BusDriver.Editor;

/// <summary>
/// Editing surface used by the Godot map-editor scene. Deliberately engine-free types only
/// (<see cref="Vec3"/>, <see cref="MbdTailBlock"/>, <see cref="Origin"/>) so the scene/controller do
/// not depend on a specific document implementation.
///
/// <para><b>E3 过渡实现</b>：当前由 <see cref="MbdFileEditorDocument"/> 直接包装 <see cref="MbdFile"/>
/// + <see cref="MbdTailBlock"/>（E2-lite `MbdDocument` 尚未落地时使用）。E2 的
/// <c>BusDriver.Core.Editor.MbdDocument</c> 完成后，新增一个薄适配器实现本接口并替换
/// <see cref="MapEditorController.CreateDocument"/> 的工厂即可，场景/HUD/控制台/自检不变。</para>
/// </summary>
public interface IMapEditorDocument {
    /// <summary>VFS path the document was opened from (<c>/map/…mbd</c>).</summary>
    string SourcePath { get; }

    /// <summary>Underyling MBD data (read-only use: counts, node positions, origin records).</summary>
    MbdFile Map { get; }

    int OriginCount { get; }
    int NodeCount { get; }

    /// <summary>True when edits have not been written since the last save.</summary>
    bool IsDirty { get; }

    bool CanUndo { get; }
    bool CanRedo { get; }

    /// <summary>40 B editor tail (null for old files without one).</summary>
    MbdTailBlock? Tail { get; }

    Origin? GetOrigin(uint originIndex);

    /// <summary>Reads the editable fields of a Model origin (E5 property window).</summary>
    bool TryReadModel(uint originIndex, out ModelSnapshot snapshot);

    /// <summary>
    /// Applies Model fields: position → MBD node, rotation/scale/modelNum/matNum/distance → Model record.
    /// Returns false when nothing changed; validation/Undo are handled by the core document.
    /// </summary>
    bool ApplyModelEdit(uint originIndex, ModelEdit edit);

    /// <summary>Reads the editable fields of a Road origin (Road Edge Properties).</summary>
    bool TryReadRoad(uint originIndex, out RoadSnapshot snapshot);

    /// <summary>
    /// Applies Road fields: Road record + left/right RoadData. Returns false when nothing changed;
    /// signs are edited through <see cref="ApplySignListEdit"/>.
    /// </summary>
    bool ApplyRoadEdit(uint originIndex, RoadEdit edit);

    /// <summary>Reads the editable fields of a Prefab origin (Prefab Edge Properties).</summary>
    bool TryReadPrefab(uint originIndex, out PrefabSnapshot snapshot);

    /// <summary>Applies Prefab record + indexs + terrain; rejects PDD node-count mismatches.</summary>
    bool ApplyPrefabEdit(uint originIndex, PrefabEdit edit);

    /// <summary>Reads the sign list of a Road origin (Signs Properties); false when it is not a Road.</summary>
    bool TryReadSigns(uint originIndex, out IReadOnlyList<SignSnapshot> signs);

    /// <summary>Replaces the whole sign list (signCount follows the list length).</summary>
    bool ApplySignListEdit(uint originIndex, IReadOnlyList<SignEdit> signs);

    Vec3 GetNodePosition(uint nodeIndex);

    /// <summary>First node a spawner anchors the origin to (Model → nodeIndex, Road → startIndex, …).</summary>
    bool TryGetOriginAnchorNode(uint originIndex, out uint nodeIndex);

    /// <summary>World-space center used for picking/selection overlays (same rule as WorldChunkIndex).</summary>
    bool TryGetOriginCenter(uint originIndex, out Vec3 center);

    /// <summary>Authored bounding box (dataHead); false when it is degenerate.</summary>
    bool TryGetOriginBounds(uint originIndex, out Vec3 min, out Vec3 max);

    /// <summary>Groups the following mutations into a single undo step (mouse drag).</summary>
    void BeginTransient();

    void CommitTransient();

    void MoveNode(uint nodeIndex, Vec3 delta);

    /// <summary>Moves every node referenced by the origin (and its authored bounds) by <paramref name="delta"/>.</summary>
    void TranslateOrigin(uint originIndex, Vec3 delta);

    /// <summary>Writes the tail "Run Map start" (Place Start Position).</summary>
    void SetStartPosition(Vec3 position);

    /// <summary>Writes the tail editor-camera position (V7 preserved).</summary>
    void SetEditorCamera(Vec3 position);

    bool Undo();

    bool Redo();

    byte[] Serialize();

    /// <summary>Atomic save through <see cref="MapFileWriter"/> (tmp → verify → backup → move).</summary>
    void SaveAtomic(string path, bool backupExisting = true);
}
