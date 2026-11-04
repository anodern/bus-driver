using System;
using System.Collections.Generic;
using System.Globalization;
using BusDriver.Core;
using BusDriver.Core.Editor;
using BusDriver.Core.fs;
using BusDriver.Core.world;
using Godot;

namespace BusDriver.Editor;

/// <summary>
/// Prefab Edge Properties dialog (original editor). Edits one <see cref="MbdFile.Prefab"/> origin:
/// prefab model/look, navigation, rotations, the origin flag checkboxes, node #/origin, the per-node
/// terrain shading group and the distance type.
///
/// <para><b>Rows (in dialog order):</b> Prefab model, Prefab look, Navigation, Y rotation, Z rotation,
/// No Boundary, Show in ui map, Use traffic light, State Border, Node #, Origin, Terrain shader,
/// Quad Count, Profile coef, Terrain profile, Vegetation, Node 0..3, Distance type. OK applies through
/// <see cref="IMapEditorDocument.ApplyPrefabEdit"/> and closes; "Use as defaults" stores
/// <see cref="SessionDefault"/>; Cancel/Esc never touches the document.</para>
///
/// <para><b>Field mappings:</b> Prefab model → <c>Prefab.prefabNum</c> (prefab.def PmdPath, value =
/// prefab index); Prefab look → <c>Prefab.lookNum</c> (looks of that PMD, value = look index);
/// rotations → <c>Prefab.rotY</c>/<c>Prefab.rotZ</c> (Y is stored negated by <see cref="MbdFile"/>,
/// so the dialog shows <c>-rotY</c> and writes it back negated); the four flag checkboxes map to the
/// <c>Origin.flag</c> bits verified against the shipped editor dialog (recon 2026-11-04, §4.2–§4.4):
/// No Boundary = bit16, Show in ui map = bit17 (inverted: checked clears the bit), State Border =
/// bit18, Use traffic light = bit19; Node # → <c>Prefab.nodeIndex</c>
/// (PDD origin number; it also selects which <c>Prefab.terrain[]</c> entry the terrain group edits);
/// the terrain group maps to <c>PrefabTerrain.terrMatNum/terrQuad/terCoef/terrType/tree</c>
/// (terrain.def material paths, vegetation.def scheme names).</para>
///
/// <para><b>TODO(recon):</b> Navigation and the map-node "Origin" dropdown are displayed but not
/// written back (the original init fills them from the navigation/light-model lists, but the apply
/// path for Navigation/Origin is still unknown: recon 2026-11-04 §8 U6/U7). The same recon shows
/// template 101 ids 1025..1028 "Node 0..3" are per-node <b>light model</b> indices packed into
/// <c>item+0xB4</c> nibbles (§4.2–§4.3), not terrain profiles: those rows currently edit the terrain
/// profile (<c>terrType</c>) of PDD node 0..3 of the same <c>Prefab.terrain[]</c> array the terrain
/// group uses (no extra MBD field is invented) pending a Lead decision. The terrain group stays
/// authoritative for the node selected in "Node #". Distance type writes <c>Origin.distance</c>
/// (0..3).</para>
/// </summary>
public sealed class PrefabPropertyEditor : IOriginPropertyPage {
    public const string Title = "Prefab Edge Properties";

    /// <summary>
    /// <c>Origin.flag</c> bit per checkbox, in dialog order; <c>Inverted</c> means the checkbox state
    /// is the negation of the bit (recon 2026-11-04: "Show in ui map" is checked while bit17 is clear).
    /// </summary>
    public static readonly (string Text, uint Mask, bool Inverted)[] FlagMasks = [
        ("No Boundary", 0x0001_0000u, false),       // bit16 (recon §4.2 init / §4.4 apply).
        ("Show in ui map", 0x0002_0000u, true),     // bit17, inverted: checked = clear.
        ("Use traffic light", 0x0008_0000u, false), // bit19.
        ("State Border", 0x0004_0000u, false),      // bit18.
    ];

    /// <summary>Union of the four verified checkbox bits (used to assert that other flag bits survive).</summary>
    public const uint FlagCheckboxMask = 0x000F_0000u;

    /// <summary>Last "Use as defaults" field set (session only, never persisted).</summary>
    public static PrefabSnapshot? SessionDefault { get; set; }

    readonly MapEditorController _controller;
    PropertyWindow? _window;
    IMapEditorDocument? _document;
    uint _originIndex;
    PrefabSnapshot? _snapshot;

    // Rows, in build order (null when the current row set is not a Prefab schema).
    OptionButton? _modelCombo;
    OptionButton? _lookCombo;
    OptionButton? _navigationCombo;
    LineEdit? _rotYEdit;
    LineEdit? _rotZEdit;
    CheckBox? _noBoundaryCheck;
    CheckBox? _showInUiMapCheck;
    CheckBox? _trafficLightCheck;
    CheckBox? _stateBorderCheck;
    OptionButton? _nodeCombo;
    OptionButton? _originCombo;
    OptionButton? _shaderCombo;
    LineEdit? _quadEdit;
    LineEdit? _coefEdit;
    OptionButton? _terrainProfileCombo;
    OptionButton? _vegetationCombo;
    readonly OptionButton?[] _nodeOverrideCombos = new OptionButton?[4];
    OptionButton? _distanceCombo;

    public PrefabPropertyEditor(MapEditorController controller) {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
    }

    public bool IsOpen => _window?.IsOpen == true;

    public PropertyWindow? Window => _window;

    public uint OriginIndex => _originIndex;

    /// <summary>Last read snapshot (null when the window is not showing a Prefab origin).</summary>
    public PrefabSnapshot? Snapshot => _snapshot;

    public string LastStatus { get; private set; } = "";

    // ------------------------------------------------------------------ self-test getters

    public int SelectedPrefabNum => _modelCombo?.GetSelectedId() ?? -1;
    public int SelectedLookNum => _lookCombo?.GetSelectedId() ?? -1;
    public int SelectedNodeIndex => _nodeCombo?.GetSelectedId() ?? -1;
    public int SelectedDistance => _distanceCombo?.GetSelectedId() ?? -1;
    public int SelectedTerrainMaterial => _shaderCombo?.GetSelectedId() ?? -1;
    public int SelectedTerrainProfile => _terrainProfileCombo?.GetSelectedId() ?? -1;
    public int SelectedVegetation => _vegetationCombo?.GetSelectedId() ?? -1;
    public string RotYText => _rotYEdit?.Text ?? "";
    public string RotZText => _rotZEdit?.Text ?? "";
    public string QuadCountText => _quadEdit?.Text ?? "";
    public string ProfileCoefText => _coefEdit?.Text ?? "";
    public bool NoBoundaryChecked => _noBoundaryCheck?.ButtonPressed == true;
    public bool ShowInUiMapChecked => _showInUiMapCheck?.ButtonPressed == true;
    public bool TrafficLightChecked => _trafficLightCheck?.ButtonPressed == true;
    public bool StateBorderChecked => _stateBorderCheck?.ButtonPressed == true;

    /// <summary>Number of "Node 0".."Node 3" terrain rows currently built (min(4, PDD node count)).</summary>
    public int NodeOverrideRowCount {
        get {
            int count = 0;
            foreach (OptionButton? combo in _nodeOverrideCombos) {
                if (combo != null) {
                    count++;
                }
            }

            return count;
        }
    }

    /// <summary>Selected terrain-profile id of the "Node {slot}" row (-1 when that row is not built).</summary>
    public int SelectedNodeOverride(int slot) {
        if (slot < 0 || slot >= _nodeOverrideCombos.Length) {
            return -1;
        }

        return _nodeOverrideCombos[slot]?.GetSelectedId() ?? -1;
    }

    /// <summary>Creates the floating window under the controller (idempotent).</summary>
    public void EnsureWindow(Node parent) {
        if (_window != null) {
            return;
        }

        _window = new PropertyWindow { Name = "PrefabPropertyWindow" };
        parent.AddChild(_window);
        _window.SetButtons(
            (PropertyWindow.OkLabel, () => Apply(out _), true),
            ("Use as defaults", () => UseAsDefault(out _), false),
            (PropertyWindow.CancelLabel, () => Cancel(), false));
        _window.Cancelled += OnCancel;
    }

    void OnCancel() => Cancel();

    // ------------------------------------------------------------------ open / refresh

    public bool OpenForSelection(IMapEditorDocument? document, uint? originIndex, out string message) {
        EnsureWindow(_controller);
        if (document == null || originIndex is not uint index || document.GetOrigin(index) is not MbdFile.Prefab) {
            message = "properties: select a Prefab origin first";
            return false;
        }

        _document = document;
        _originIndex = index;
        BuildRows();
        _window!.Open();
        message = $"properties: editing Prefab origin {index}";
        SetStatus(message);
        return true;
    }

    public void RefreshForSelection(IMapEditorDocument? document, uint? originIndex) {
        if (!IsOpen) {
            return;
        }

        if (document == null || originIndex is not uint index || document.GetOrigin(index) is not MbdFile.Prefab) {
            Cancel();
            return;
        }

        _document = document;
        _originIndex = index;
        BuildRows();
    }

    // ------------------------------------------------------------------ schema

    void BuildRows() {
        if (_window == null || _document == null) {
            return;
        }

        ResetFieldRefs();
        _snapshot = null;
        _window.ResetRows(Title);

        if (!_document.TryReadPrefab(_originIndex, out PrefabSnapshot snapshot)
            || _document.GetOrigin(_originIndex) is not MbdFile.Prefab prefab) {
            _window.AddTextRow("Prefab", "Prefab schema unavailable for this origin.");
            SetStatus($"prefab: origin {_originIndex} could not be read");
            return;
        }

        _snapshot = snapshot;
        EnsurePrefabTables();

        int nodeCount = Math.Max(1, snapshot.Terrain.Count);
        int nodeIndex = Math.Clamp((int)snapshot.NodeIndex, 0, nodeCount - 1);
        PrefabTerrainSnapshot terrain = TerrainAt(snapshot, nodeIndex);

        _modelCombo = _window.AddComboRow("Prefab model", BuildModelOptions(snapshot.PrefabNum), snapshot.PrefabNum);
        _lookCombo = _window.AddComboRow("Prefab look", BuildLookOptions(snapshot.PrefabNum, snapshot.LookNum),
            snapshot.LookNum);
        if (_modelCombo != null) {
            _modelCombo.ItemSelected += _ => OnModelChanged();
        }

        // TODO(recon): navigation values are unknown (original template is in game.dll); a single
        // "Default" option keeps the row present without changing the MBD record.
        _navigationCombo = _window.AddComboRow("Navigation", [("Default", 0)], 0);
        _navigationCombo.Disabled = true;

        // Y rotation is stored negated in MBD (Prefab.Read does `-br.ReadInt16()`), so the authored
        // value shown to the user is -rotY and is written back with the same negation.
        _rotYEdit = _window.AddNumberRow("Y rotation", -snapshot.RotY, 0);
        _rotZEdit = _window.AddNumberRow("Z rotation", snapshot.RotZ, 0);

        _noBoundaryCheck = _window.AddCheckRow(FlagMasks[0].Text, CheckboxState(snapshot.Flag, FlagMasks[0]));
        _showInUiMapCheck = _window.AddCheckRow(FlagMasks[1].Text, CheckboxState(snapshot.Flag, FlagMasks[1]));
        _trafficLightCheck = _window.AddCheckRow(FlagMasks[2].Text, CheckboxState(snapshot.Flag, FlagMasks[2]));
        _stateBorderCheck = _window.AddCheckRow(FlagMasks[3].Text, CheckboxState(snapshot.Flag, FlagMasks[3]));

        _nodeCombo = _window.AddComboRow("Node #", BuildNodeOptions(nodeCount), nodeIndex);
        _nodeCombo.ItemSelected += _ => OnNodeChanged();

        _originCombo = _window.AddComboRow("Origin", BuildOriginOptions(snapshot), OriginSelection(snapshot));
        _originCombo.Disabled = true;

        _shaderCombo = _window.AddComboRow("Terrain shader", BuildShaderOptions(terrain.TerrMatNum), terrain.TerrMatNum);
        _quadEdit = _window.AddNumberRow("Quad Count", terrain.TerrQuad, 0);
        _coefEdit = _window.AddNumberRow("Profile coef", terrain.TerCoef, 5);
        _terrainProfileCombo = _window.AddComboRow("Terrain profile",
            BuildTerrainProfileOptions(terrain.TerrType), terrain.TerrType);
        _vegetationCombo = _window.AddComboRow("Vegetation", BuildVegetationOptions(terrain.Tree), terrain.Tree);

        // Per-PDD-node terrain rows ("Node 0".."Node 3" in the original dialog). Prefab.terrain[] has one
        // PrefabTerrain per PDD node (same length as indexs), so each row edits that node's terrain
        // profile (terrType) directly — no extra MBD field is invented. TODO(recon): the original
        // dialog's exact per-node control (profile only? full terrain?) is not verified in the exe.
        int overrideCount = Math.Min(_nodeOverrideCombos.Length, nodeCount);
        for (int i = 0; i < overrideCount; i++) {
            PrefabTerrainSnapshot nodeTerrain = TerrainAt(snapshot, i);
            int slot = i;
            _nodeOverrideCombos[i] = _window.AddComboRow($"Node {i}",
                BuildTerrainProfileOptions(nodeTerrain.TerrType), nodeTerrain.TerrType);
            _nodeOverrideCombos[i]!.ItemSelected += _ => OnNodeOverrideChanged(slot);
        }

        _distanceCombo = _window.AddComboRow("Distance type", BuildDistanceOptions(snapshot.Distance),
            snapshot.Distance);

        SetStatus($"Prefab origin {_originIndex}: model {snapshot.PrefabNum}, look {snapshot.LookNum}, " +
                  $"node {nodeIndex}/{nodeCount - 1}, rotY {snapshot.RotY}, rotZ {snapshot.RotZ}");
    }

    void ResetFieldRefs() {
        _modelCombo = null;
        _lookCombo = null;
        _navigationCombo = null;
        _rotYEdit = null;
        _rotZEdit = null;
        _noBoundaryCheck = null;
        _showInUiMapCheck = null;
        _trafficLightCheck = null;
        _stateBorderCheck = null;
        _nodeCombo = null;
        _originCombo = null;
        _shaderCombo = null;
        _quadEdit = null;
        _coefEdit = null;
        _terrainProfileCombo = null;
        _vegetationCombo = null;
        for (int i = 0; i < _nodeOverrideCombos.Length; i++) {
            _nodeOverrideCombos[i] = null;
        }

        _distanceCombo = null;
    }

    /// <summary>Repopulates the look list when the Prefab model dropdown changes (looks belong to the PMD).</summary>
    void OnModelChanged() {
        if (_snapshot == null || _lookCombo == null) {
            return;
        }

        int prefabNum = _modelCombo?.GetSelectedId() ?? _snapshot.PrefabNum;
        _lookCombo.Clear();
        foreach ((string text, int value) in BuildLookOptions(prefabNum, 0)) {
            _lookCombo.AddItem(text, value);
        }

        _lookCombo.Select(0);
        SetStatus($"prefab: model {prefabNum} selected (look list refreshed)");
    }

    /// <summary>Rebinds the terrain group to the terrain entry of the newly selected Node #.</summary>
    void OnNodeChanged() {
        if (_snapshot == null) {
            return;
        }

        int nodeIndex = _nodeCombo?.GetSelectedId() ?? Math.Clamp((int)_snapshot.NodeIndex, 0,
            Math.Max(1, _snapshot.Terrain.Count) - 1);
        PrefabTerrainSnapshot terrain = TerrainAt(_snapshot, nodeIndex);

        SelectComboValue(_shaderCombo, terrain.TerrMatNum);
        if (_quadEdit != null) {
            _quadEdit.Text = terrain.TerrQuad.ToString(CultureInfo.InvariantCulture);
        }

        if (_coefEdit != null) {
            _coefEdit.Text = terrain.TerCoef.ToString("F5", CultureInfo.InvariantCulture);
        }

        SelectComboValue(_terrainProfileCombo, terrain.TerrType);
        SelectComboValue(_vegetationCombo, terrain.Tree);
        SetStatus($"prefab: node {nodeIndex} selected (terrain group rebound)");
    }

    /// <summary>
    /// Mirrors a per-node terrain-profile row into the main terrain group when that node is the one the
    /// group is currently bound to, so the two views never disagree for the selected node.
    /// </summary>
    void OnNodeOverrideChanged(int slot) {
        if (_snapshot == null || slot < 0 || slot >= _nodeOverrideCombos.Length) {
            return;
        }

        int nodeIndex = _nodeCombo?.GetSelectedId() ?? -1;
        if (nodeIndex != slot) {
            return;
        }

        int profile = _nodeOverrideCombos[slot]?.GetSelectedId() ?? -1;
        if (profile >= 0) {
            SelectComboValue(_terrainProfileCombo, profile);
        }

        SetStatus($"prefab: node {slot} terrain profile {profile} selected");
    }

    // ------------------------------------------------------------------ dropdown data

    static void EnsurePrefabTables() {
        try {
            if (Cache.GetPddCount() == 0) {
                Cache.PreLoadPrefabDef();
            }
        } catch (Exception e) {
            GD.PushWarning($"[map-editor] prefab.def/PDD tables unavailable: {e.Message}");
        }

        PrefabDefLoader.EnsureLoaded();
    }

    List<(string Text, int Value)> BuildModelOptions(int selectedPrefabNum) {
        var options = new List<(string Text, int Value)>();
        for (int i = 0; i < PrefabDefLoader.Count; i++) {
            PrefabDefEntry? entry = PrefabDefLoader.GetPrefab((uint)i);
            options.Add((string.IsNullOrWhiteSpace(entry?.PmdPath) ? $"(missing) prefab {i}" : entry!.PmdPath, i));
        }

        if (options.Count == 0) {
            options.Add(($"(missing) prefab {selectedPrefabNum}", selectedPrefabNum));
        } else if (!ContainsValue(options, selectedPrefabNum)) {
            options.Insert(0, ($"(missing) prefab {selectedPrefabNum}", selectedPrefabNum));
        }

        return options;
    }

    List<(string Text, int Value)> BuildLookOptions(int prefabNum, int selectedLookNum) {
        var options = new List<(string Text, int Value)>();
        PrefabDefEntry? entry = prefabNum >= 0 ? PrefabDefLoader.GetPrefab((uint)prefabNum) : null;
        if (entry != null && !string.IsNullOrEmpty(entry.PmdPath)) {
            try {
                PmdFile pmd = Cache.LoadPmd(entry.PmdPath);
                if (pmd.looks is { Length: > 0 }) {
                    for (int i = 0; i < pmd.looks.Length; i++) {
                        string name = string.IsNullOrEmpty(pmd.looks[i].Text) ? $"look {i}" : pmd.looks[i].Text;
                        options.Add((name, i));
                    }
                }
            } catch (Exception e) {
                GD.PushWarning($"[map-editor] Prefab look list for '{entry.PmdPath}' failed: {e.Message}");
            }
        }

        if (options.Count == 0) {
            options.Add(("default (0)", 0));
        }

        if (!ContainsValue(options, selectedLookNum)) {
            options.Insert(0, ($"(missing) look {selectedLookNum}", selectedLookNum));
        }

        return options;
    }

    static List<(string Text, int Value)> BuildNodeOptions(int nodeCount) {
        var options = new List<(string Text, int Value)>(nodeCount);
        for (int i = 0; i < nodeCount; i++) {
            options.Add(($"Node {i}", i));
        }

        return options;
    }

    /// <summary>
    /// "Origin" row: lists the MBD map-node index bound to each PDD prefab node (<c>Prefab.indexs</c>).
    /// TODO(recon): the original field's exact meaning/editing rule is unknown, so it is display-only.
    /// </summary>
    static List<(string Text, int Value)> BuildOriginOptions(PrefabSnapshot snapshot) {
        var options = new List<(string Text, int Value)>();
        IReadOnlyList<uint> indexes = snapshot.NodeIndexes ?? Array.Empty<uint>();
        for (int i = 0; i < indexes.Count; i++) {
            options.Add(($"origin {i} → node {indexes[i]}", i));
        }

        if (options.Count == 0) {
            options.Add(("origin 0 → node ?", 0));
        }

        return options;
    }

    static int OriginSelection(PrefabSnapshot snapshot) {
        int count = snapshot.NodeIndexes?.Count ?? 0;
        if (count == 0) {
            return 0;
        }

        return Math.Clamp((int)snapshot.NodeIndex, 0, count - 1);
    }

    static List<(string Text, int Value)> BuildShaderOptions(ushort selectedMatNum) {
        var options = new List<(string Text, int Value)>();
        try {
            var def = new DefReader("/def/world/terrain.def");
            int count = ReadDefInt(def, "material_count");
            for (int i = 0; i < count; i++) {
                string text = $"(material {i})";
                if (def.keys.TryGetValue("material" + i, out string? value) && value != "\"\"") {
                    string path = value.Trim().Trim('"').Trim();
                    if (!string.IsNullOrEmpty(path)) {
                        text = path;
                    }
                }

                options.Add((text, i));
            }
        } catch (Exception e) {
            GD.PushWarning($"[map-editor] terrain.def material list failed: {e.Message}");
        }

        if (options.Count == 0) {
            options.Add(("(material 0)", 0));
        }

        if (!ContainsValue(options, selectedMatNum)) {
            options.Insert(0, ($"(missing) material {selectedMatNum}", selectedMatNum));
        }

        return options;
    }

    static List<(string Text, int Value)> BuildTerrainProfileOptions(ushort selectedTerrType) {
        var options = new List<(string Text, int Value)>();
        try {
            var def = new DefReader("/def/world/terrain.def");
            int count = ReadDefInt(def, "profile_count");
            for (int i = 0; i < count; i++) {
                if (def.keys.TryGetValue("profile_name" + i, out string? value)) {
                    string name = value.Trim().Trim('"').Trim();
                    options.Add((string.IsNullOrEmpty(name) ? $"profile {i}" : name, i));
                } else {
                    options.Add(($"profile {i}", i));
                }
            }
        } catch (Exception e) {
            GD.PushWarning($"[map-editor] terrain.def profile list failed: {e.Message}");
        }

        if (options.Count == 0) {
            options.Add(("profile 0", 0));
        }

        if (!ContainsValue(options, selectedTerrType)) {
            options.Insert(0, ($"(missing) profile {selectedTerrType}", selectedTerrType));
        }

        return options;
    }

    static List<(string Text, int Value)> BuildVegetationOptions(ushort selectedTree) {
        var options = new List<(string Text, int Value)> { ("(none)", 0xFFFF) };
        int schemeCount = VegetationDefLoader.Def.Schemes.Length;
        for (int i = 0; i < schemeCount; i++) {
            VegetationScheme? scheme = VegetationDefLoader.GetScheme((ushort)i);
            options.Add((string.IsNullOrEmpty(scheme?.Name) ? $"scheme {i}" : scheme!.Name, i));
        }

        if (!ContainsValue(options, selectedTree)) {
            options.Insert(0, ($"(missing) vegetation {selectedTree}", selectedTree));
        }

        return options;
    }

    static List<(string Text, int Value)> BuildDistanceOptions(byte selected) {
        var options = new List<(string Text, int Value)> {
            ("Default", 0), ("Near", 1), ("Medium", 2), ("Far", 3),
        };
        // Out-of-range records (original editor clamps to 0..3) are shown as-is so opening + OK does not
        // silently rewrite a value this dialog does not understand.
        if (selected > 3) {
            options.Insert(0, ($"(record) {selected}", selected));
        }

        return options;
    }

    static int ReadDefInt(DefReader def, string key) {
        if (!def.keys.TryGetValue(key, out string? value) || value == null) {
            return 0;
        }

        return int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int result)
            ? result
            : 0;
    }

    static bool ContainsValue(List<(string Text, int Value)> options, int value) {
        foreach ((_, int optionValue) in options) {
            if (optionValue == value) {
                return true;
            }
        }

        return false;
    }

    static bool HasFlag(uint flag, uint mask) => mask != 0 && (flag & mask) != 0;

    /// <summary>Checkbox state for a flag row; <c>Inverted</c> rows are checked while the bit is clear.</summary>
    static bool CheckboxState(uint flag, (string Text, uint Mask, bool Inverted) box) =>
        HasFlag(flag, box.Mask) != box.Inverted;

    static uint ApplyFlag(uint flag, (string Text, uint Mask, bool Inverted) box, bool pressed) {
        bool bit = pressed != box.Inverted;
        return bit ? flag | box.Mask : flag & ~box.Mask;
    }

    static PrefabTerrainSnapshot TerrainAt(PrefabSnapshot snapshot, int nodeIndex) {
        IReadOnlyList<PrefabTerrainSnapshot> terrain = snapshot.Terrain ?? Array.Empty<PrefabTerrainSnapshot>();
        if (terrain.Count == 0) {
            return new PrefabTerrainSnapshot { TerCoef = 1f, Tree = 0xFFFF };
        }

        int index = Math.Clamp(nodeIndex, 0, terrain.Count - 1);
        return terrain[index];
    }

    static void SelectComboValue(OptionButton? combo, int value) {
        if (combo == null) {
            return;
        }

        for (int i = 0; i < combo.ItemCount; i++) {
            if (combo.GetItemId(i) == value) {
                combo.Select(i);
                return;
            }
        }
    }

    // ------------------------------------------------------------------ actions

    /// <summary>Reads the widgets into a <see cref="PrefabEdit"/> (node counts are validated by the core).</summary>
    public bool TryBuildEdit(out PrefabEdit edit, out string error) {
        edit = new PrefabEdit();
        error = "";
        if (_snapshot == null || _modelCombo == null || _nodeCombo == null) {
            error = "properties: not a Prefab origin";
            return false;
        }

        if (!TryParseShort(_rotYEdit, "Y rotation", out short rotYDisplay, out error) ||
            !TryParseShort(_rotZEdit, "Z rotation", out short rotZ, out error) ||
            !TryParseByte(_quadEdit, "Quad Count", out byte terrQuad, out error)) {
            return false;
        }

        if (!TryParseFloat(_coefEdit, "Profile coef", out float terCoef, out error)) {
            return false;
        }

        int nodeCount = Math.Max(1, _snapshot.Terrain.Count);
        int nodeIndex = Math.Clamp(_nodeCombo.GetSelectedId(), 0, nodeCount - 1);
        PrefabTerrainSnapshot previous = TerrainAt(_snapshot, nodeIndex);

        var terrain = new List<PrefabTerrainSnapshot>(_snapshot.Terrain.Count);
        for (int i = 0; i < _snapshot.Terrain.Count; i++) {
            terrain.Add(_snapshot.Terrain[i]);
        }

        if (terrain.Count == 0) {
            terrain.Add(previous);
        }

        // "Node 0".."Node 3" rows write the terrain profile of that PDD node (terrain[i].terrType).
        for (int i = 0; i < _nodeOverrideCombos.Length && i < terrain.Count; i++) {
            OptionButton? nodeCombo = _nodeOverrideCombos[i];
            if (nodeCombo == null) {
                continue;
            }

            int profile = nodeCombo.GetSelectedId();
            if (profile < 0) {
                continue;
            }

            terrain[i] = new PrefabTerrainSnapshot {
                TerrQuad = terrain[i].TerrQuad,
                TerrType = (byte)Math.Clamp(profile, 0, byte.MaxValue),
                Reserved = terrain[i].Reserved,
                TerrMatNum = terrain[i].TerrMatNum,
                TerCoef = terrain[i].TerCoef,
                Tree = terrain[i].Tree,
            };
        }

        // The terrain group stays authoritative for the node selected in "Node #".
        terrain[nodeIndex] = new PrefabTerrainSnapshot {
            TerrQuad = terrQuad,
            TerrType = (byte)Math.Clamp(_terrainProfileCombo?.GetSelectedId() ?? previous.TerrType, 0, byte.MaxValue),
            Reserved = previous.Reserved,
            TerrMatNum = (ushort)Math.Clamp(_shaderCombo?.GetSelectedId() ?? previous.TerrMatNum, 0, ushort.MaxValue),
            TerCoef = terCoef,
            Tree = (ushort)Math.Clamp(_vegetationCombo?.GetSelectedId() ?? previous.Tree, 0, ushort.MaxValue),
        };

        // Flag checkboxes: the four verified bits are written from the widget state; every other
        // Origin.flag bit keeps the value read back from the record.
        uint flag = _snapshot.Flag;
        flag = ApplyFlag(flag, FlagMasks[0], _noBoundaryCheck?.ButtonPressed == true);
        flag = ApplyFlag(flag, FlagMasks[1], _showInUiMapCheck?.ButtonPressed == true);
        flag = ApplyFlag(flag, FlagMasks[2], _trafficLightCheck?.ButtonPressed == true);
        flag = ApplyFlag(flag, FlagMasks[3], _stateBorderCheck?.ButtonPressed == true);

        edit = new PrefabEdit {
            PrefabNum = Math.Max(0, _modelCombo.GetSelectedId()),
            LookNum = Math.Max(0, _lookCombo?.GetSelectedId() ?? _snapshot.LookNum),
            Unknown = _snapshot.Unknown,
            // The dialog shows -rotY (authored value); the record stores the negated value.
            NodeIndex = (short)nodeIndex,
            Distance = (byte)Math.Clamp(_distanceCombo?.GetSelectedId() ?? _snapshot.Distance, 0, byte.MaxValue),
            RotY = NegateShort(rotYDisplay),
            RotZ = rotZ,
            Flag = flag,
            NodeIndexes = _snapshot.NodeIndexes ?? Array.Empty<uint>(),
            Terrain = terrain,
        };
        return true;
    }

    static short NegateShort(int value) {
        int clamped = Math.Clamp(value, short.MinValue + 1, short.MaxValue);
        return unchecked((short)-clamped);
    }

    static bool TryParseShort(LineEdit? edit, string field, out short value, out string error) {
        value = 0;
        error = "";
        string text = (edit?.Text ?? "0").Trim();
        if (text.Length == 0) {
            text = "0";
        }

        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)) {
            error = $"prefab: {field} is not an integer ('{text}')";
            return false;
        }

        if (parsed < short.MinValue || parsed > short.MaxValue) {
            error = $"prefab: {field} {parsed} is outside the 16-bit range";
            return false;
        }

        value = (short)parsed;
        return true;
    }

    static bool TryParseByte(LineEdit? edit, string field, out byte value, out string error) {
        value = 0;
        error = "";
        string text = (edit?.Text ?? "0").Trim();
        if (text.Length == 0) {
            text = "0";
        }

        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
            || parsed < byte.MinValue || parsed > byte.MaxValue) {
            error = $"prefab: {field} must be an integer 0..255 ('{text}')";
            return false;
        }

        value = (byte)parsed;
        return true;
    }

    static bool TryParseFloat(LineEdit? edit, string field, out float value, out string error) {
        value = 0f;
        error = "";
        string text = (edit?.Text ?? "0").Trim();
        if (text.Length == 0) {
            text = "0";
        }

        if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            || float.IsNaN(value) || float.IsInfinity(value)) {
            error = $"prefab: {field} is not a finite number ('{text}')";
            return false;
        }

        return true;
    }

    /// <summary>Applies the edited fields through <c>IMapEditorDocument.ApplyPrefabEdit</c> and closes the dialog.</summary>
    public bool Apply(out string message) {
        if (!IsOpen) {
            message = "properties: window is not open";
            return false;
        }

        if (_snapshot == null || _document == null) {
            message = "properties: not a Prefab origin";
            SetStatus(message);
            return false;
        }

        if (!TryBuildEdit(out PrefabEdit edit, out string error)) {
            message = error;
            SetStatus(error);
            _controller.SetStatus(error, false);
            return false;
        }

        int expectedNodes = NodeCountForPrefab(edit.PrefabNum);
        if (expectedNodes >= 0 && expectedNodes != edit.Terrain.Count) {
            message = $"prefab: prefab {edit.PrefabNum} has {expectedNodes} PDD nodes but this origin stores " +
                      $"{edit.Terrain.Count}; changing to a prefab with a different node count is not supported yet";
            SetStatus(message);
            _controller.SetStatus(message, false);
            return false;
        }

        try {
            bool applied = _document.ApplyPrefabEdit(_originIndex, edit);
            message = applied
                ? $"prefab: applied origin {_originIndex} (model {edit.PrefabNum}, look {edit.LookNum}, " +
                  $"node {edit.NodeIndex}, rotY {edit.RotY}, rotZ {edit.RotZ})"
                : $"prefab: origin {_originIndex} unchanged";
        } catch (Exception e) {
            message = $"prefab: apply failed: {e.Message}";
            SetStatus(message);
            _controller.SetStatus(message, false);
            return false;
        }

        SetStatus(message);
        _controller.SetStatus(message, true);
        _window?.CloseSilently();
        return true;
    }

    static int NodeCountForPrefab(int prefabNum) {
        try {
            if (prefabNum < 0 || prefabNum >= Cache.GetPddCount()) {
                return -1;
            }

            PddFile? pdd = Cache.GetPdd((uint)prefabNum);
            return pdd?.nodeCount ?? -1;
        } catch (Exception e) {
            GD.PushWarning($"[map-editor] PDD lookup for prefab {prefabNum} failed: {e.Message}");
            return -1;
        }
    }

    /// <summary>Stores the current fields as the session Prefab defaults (Use as defaults).</summary>
    public bool UseAsDefault(out string message) {
        if (!IsOpen || _snapshot == null) {
            message = "properties: Use as defaults is only available for a Prefab origin";
            SetStatus(message);
            return false;
        }

        if (!TryBuildEdit(out PrefabEdit edit, out string error)) {
            message = error;
            SetStatus(error);
            return false;
        }

        SessionDefault = new PrefabSnapshot {
            OriginIndex = _originIndex,
            PrefabNum = edit.PrefabNum,
            LookNum = edit.LookNum,
            Unknown = edit.Unknown,
            NodeIndex = edit.NodeIndex,
            Distance = edit.Distance,
            RotY = edit.RotY,
            RotZ = edit.RotZ,
            Flag = edit.Flag,
            NodeIndexes = edit.NodeIndexes,
            Terrain = edit.Terrain,
        };
        message = $"prefab: defaults stored (model {edit.PrefabNum}, look {edit.LookNum}, node {edit.NodeIndex})";
        SetStatus(message);
        _controller.SetStatus(message, true);
        return true;
    }

    /// <summary>Closes the dialog without touching the document (Cancel/Esc/close button).</summary>
    public bool Cancel() {
        bool wasOpen = _window?.IsOpen == true;
        _window?.CloseSilently();
        if (wasOpen) {
            SetStatus("prefab: cancelled");
            _controller.SetStatus("prefab: cancelled", true);
        }

        return wasOpen;
    }

    void SetStatus(string text) {
        LastStatus = text;
        _window?.SetStatus(text);
    }

    // ------------------------------------------------------------------ self-test hooks

    /// <summary>
    /// Sets the scalar widgets from test code. <paramref name="rotY"/> is the <b>authored</b> value shown
    /// in the dialog (i.e. <c>-Prefab.rotY</c>); the apply negates it back. Negative node/index/prefab
    /// arguments leave that widget untouched.
    /// </summary>
    public bool SetFieldsForTest(short rotY, short rotZ, int nodeIndex = -1, int prefabNum = -1, int lookNum = -1,
        int distance = -1, bool? noBoundary = null, bool? showInUiMap = null, bool? trafficLight = null,
        bool? stateBorder = null) {
        if (_snapshot == null || _rotYEdit == null || _rotZEdit == null) {
            return false;
        }

        _rotYEdit.Text = rotY.ToString(CultureInfo.InvariantCulture);
        _rotZEdit.Text = rotZ.ToString(CultureInfo.InvariantCulture);
        if (prefabNum >= 0) {
            SelectComboValue(_modelCombo, prefabNum);
        }

        if (lookNum >= 0) {
            SelectComboValue(_lookCombo, lookNum);
        }

        if (nodeIndex >= 0) {
            SelectComboValue(_nodeCombo, nodeIndex);
            OnNodeChanged();
        }

        if (distance >= 0) {
            SelectComboValue(_distanceCombo, distance);
        }

        if (noBoundary is bool noBoundaryValue) {
            _noBoundaryCheck!.ButtonPressed = noBoundaryValue;
        }

        if (showInUiMap is bool showInUiMapValue) {
            _showInUiMapCheck!.ButtonPressed = showInUiMapValue;
        }

        if (trafficLight is bool trafficLightValue) {
            _trafficLightCheck!.ButtonPressed = trafficLightValue;
        }

        if (stateBorder is bool stateBorderValue) {
            _stateBorderCheck!.ButtonPressed = stateBorderValue;
        }

        return true;
    }

    /// <summary>Sets the terrain-schema widgets (Terrain shader / Quad Count / Profile coef / profile / vegetation).</summary>
    public bool SetTerrainFieldsForTest(int terrQuad, float terCoef, int terrMatNum, int terrType, int tree) {
        if (_snapshot == null || _quadEdit == null || _coefEdit == null) {
            return false;
        }

        _quadEdit.Text = terrQuad.ToString(CultureInfo.InvariantCulture);
        _coefEdit.Text = terCoef.ToString("F5", CultureInfo.InvariantCulture);
        SelectComboValue(_shaderCombo, terrMatNum);
        SelectComboValue(_terrainProfileCombo, terrType);
        SelectComboValue(_vegetationCombo, tree);
        return true;
    }
}
