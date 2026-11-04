using System;
using System.Collections.Generic;
using System.Globalization;
using BusDriver.Core;
using BusDriver.Core.Editor;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.Editor;

/// <summary>
/// Floating "Mission Model Item Properties" dialog for <see cref="MbdFile.MissionModel"/> origins
/// (map editor E5).
///
/// <para>Mirrors the original mission-model dialog (recon: template 120 in <c>busdriver.exe</c> .rsrc):
/// the placement triple rows (Position = the anchor <c>MbdNode</c> position, Rotation, Scale), the
/// model (<c>model.def</c> entry by PMD path) plus its material look ("Variant"), the origin's
/// Distance type (0..3) and the "Valid for these missions" list (original Token ulong mission ids,
/// shown through <see cref="MissionRefIndex.MissionIds"/>).</para>
///
/// <para>OK applies rotation/scale/missions/distance through
/// <see cref="IMapEditorDocument.ApplyMissionModelEdit"/> and a changed Position through
/// <see cref="IMapEditorDocument.MoveNode"/> (the node move is a separate undo step, as in the
/// original editor where position belongs to the node, not to the record); Cancel/Esc never writes.</para>
/// </summary>
public partial class MissionModelPropertyEditor : Node, IOriginPropertyPage {
    /// <summary>Exact dialog title (original "Mission Model Item Properties").</summary>
    public const string Title = "Mission Model Item Properties";

    const string UseAsDefaultsLabel = "Use as defaults";
    const string MissionsRowLabel = "Valid for these missions";

    readonly MapEditorController _controller;

    PropertyWindow? _window;
    IMapEditorDocument? _document;
    uint _originIndex;
    MissionModelSnapshot? _snapshot;
    Vec3 _snapshotPosition = Vec3.Zero;

    LineEdit[] _positionEdits = [];
    LineEdit[] _rotationEdits = [];
    LineEdit[] _scaleEdits = [];
    OptionButton? _modelCombo;
    OptionButton? _variantCombo;
    OptionButton? _distanceCombo;
    OptionButton? _missionCombo;
    ItemList? _missionList;
    readonly List<ModelDefEntry> _modelEntries = [];
    readonly List<ulong> _missionTokens = [];

    /// <summary>"Use as defaults" storage for the current session (per spec, kept on this class).</summary>
    public static MissionModelSnapshot? SessionDefault { get; set; }

    public MissionModelPropertyEditor(MapEditorController controller) {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
    }

    public bool IsOpen => _window?.IsOpen == true;

    public PropertyWindow? Window => _window;

    public uint OriginIndex => _originIndex;

    /// <summary>Snapshot read when the rows were last built (null when the origin is not readable).</summary>
    public MissionModelSnapshot? Snapshot => _snapshot;

    public string LastStatus { get; private set; } = "";

    public int SelectedModelNum => _modelCombo?.GetSelectedId() ?? -1;

    public int SelectedMatNum => _variantCombo?.GetSelectedId() ?? -1;

    public int SelectedDistance => _distanceCombo?.GetSelectedId() ?? -1;

    /// <summary>Number of missions currently listed in "Valid for these missions".</summary>
    public int MissionCount => _missionTokens.Count;

    /// <summary>Self-test: the ItemList exists and lists the same number of missions as the tokens.</summary>
    public ItemList? MissionList => _missionList;

    // ------------------------------------------------------------------ window lifecycle

    /// <summary>Creates the floating window under the controller (idempotent).</summary>
    public void EnsureWindow(Node parent) {
        if (_window != null) {
            return;
        }

        _window = new PropertyWindow { Name = "MissionModelPropertyWindow" };
        parent.AddChild(_window);
        _window.SetButtons(
            (PropertyWindow.OkLabel, () => Apply(out _), true),
            (UseAsDefaultsLabel, () => UseAsDefault(out _), false),
            (PropertyWindow.CancelLabel, () => Cancel(), false));
        _window.Cancelled += () => Cancel();
    }

    public bool OpenForSelection(IMapEditorDocument? document, uint? originIndex, out string message) {
        EnsureWindow(_controller);
        if (document == null || originIndex is not uint index || document.GetOrigin(index) is not MbdFile.MissionModel) {
            message = "properties: select a MissionModel origin first";
            return false;
        }

        _document = document;
        _originIndex = index;
        BuildRows();
        _window!.Open();
        message = _snapshot != null
            ? $"properties: editing MissionModel origin {index} (model {_snapshot.ModelNum}, " +
              $"{_snapshot.MissionNames.Length} mission(s))"
            : $"properties: MissionModel origin {index} is not readable (anchor node invalid)";
        SetStatus(message);
        return true;
    }

    public void RefreshForSelection(IMapEditorDocument? document, uint? originIndex) {
        if (!IsOpen) {
            return;
        }

        if (document == null || originIndex is not uint index || document.GetOrigin(index) is not MbdFile.MissionModel) {
            Cancel();
            return;
        }

        _document = document;
        _originIndex = index;
        BuildRows();
    }

    void BuildRows() {
        if (_window == null) {
            return;
        }

        _positionEdits = [];
        _rotationEdits = [];
        _scaleEdits = [];
        _modelCombo = null;
        _variantCombo = null;
        _distanceCombo = null;
        _missionCombo = null;
        _missionList = null;
        _modelEntries.Clear();
        _missionTokens.Clear();
        _snapshot = null;

        if (_document == null || !_document.TryReadMissionModel(_originIndex, out MissionModelSnapshot snapshot)) {
            _window.ResetRows(Title);
            _window.AddTextRow("Mission model", "MissionModel origin is not readable (anchor node invalid).");
            SetStatus($"mission model: origin {_originIndex} is not readable");
            return;
        }

        _snapshot = snapshot;
        _snapshotPosition = ReadNodePosition(snapshot.NodeIndex);
        _window.ResetRows(Title);

        _positionEdits = _window.AddTripleRow("Position", AsList(_snapshotPosition), 5);
        _rotationEdits = _window.AddTripleRow("Rotation", AsList(snapshot.Rotation), 5);
        _scaleEdits = _window.AddTripleRow("Scale", AsList(snapshot.Scale), 5);

        _modelCombo = _window.AddComboRow("Model", BuildModelOptions(), (int)snapshot.ModelNum);
        _modelCombo.ItemSelected += _ => OnModelChanged();
        _variantCombo = _window.AddComboRow("Variant", BuildVariantOptions(snapshot.MatNum), (int)snapshot.MatNum);
        _distanceCombo = _window.AddComboRow("Distance type", BuildDistanceOptions(snapshot.Distance), snapshot.Distance);

        _missionCombo = _window.AddComboRow("Available missions", BuildMissionOptions(), -1);
        // The list pane is built from _missionTokens below, so seed it from the record first.
        foreach (ulong token in snapshot.MissionNames) {
            _missionTokens.Add(token);
        }

        _missionList = _window.AddListPane(MissionsRowLabel, BuildMissionItems(),
            () => AddSelectedMission(), () => RemoveSelectedMission());
    }

    Vec3 ReadNodePosition(int nodeIndex) {
        if (_document == null || nodeIndex < 0) {
            return Vec3.Zero;
        }

        try {
            return _document.GetNodePosition((uint)nodeIndex);
        } catch (Exception e) {
            GD.PushWarning($"mission model: node {nodeIndex} position unavailable: {e.Message}");
            return Vec3.Zero;
        }
    }

    static float[] AsList(Vec3 value) => [value.x, value.y, value.z];

    /// <summary>Model dropdown: <c>model.def</c> entries with a PMD path + a "(missing)" fallback.</summary>
    List<(string Text, int Value)> BuildModelOptions() {
        ModelDefLoader.EnsureLoaded();
        var options = new List<(string Text, int Value)>();
        _modelEntries.Clear();
        for (int i = 0; i < ModelDefLoader.Count; i++) {
            ModelDefEntry? entry = ModelDefLoader.GetEntry(i);
            if (entry == null || string.IsNullOrEmpty(entry.PmdPath)) {
                continue;
            }

            _modelEntries.Add(entry);
            options.Add((entry.PmdPath, (int)entry.ModelNum));
        }

        uint modelNum = _snapshot?.ModelNum ?? 0;
        if (options.Count == 0) {
            options.Add(($"(missing) model {modelNum}", (int)modelNum));
        } else if (options.TrueForAll(option => option.Value != (int)modelNum)) {
            options.Insert(0, ($"(missing) model {modelNum}", (int)modelNum));
        }

        return options;
    }

    /// <summary>Variant dropdown: material looks of the selected model's PMD ("default (0)" when absent).</summary>
    List<(string Text, int Value)> BuildVariantOptions(uint preferredMat) {
        var options = new List<(string Text, int Value)> { ("default (0)", 0) };
        ModelDefEntry? entry = FindModelEntry(_modelCombo?.GetSelectedId() ?? (int)(_snapshot?.ModelNum ?? 0));
        if (entry != null && !string.IsNullOrEmpty(entry.PmdPath)) {
            try {
                PmdFile pmd = Cache.LoadPmd(entry.PmdPath);
                if (pmd.looks is { Length: > 0 }) {
                    options.Clear();
                    for (int i = 0; i < pmd.looks.Length; i++) {
                        string name = pmd.looks[i].Text;
                        options.Add((string.IsNullOrEmpty(name) ? $"look {i}" : name, i));
                    }
                }
            } catch (Exception e) {
                GD.PushWarning($"[map-editor] MissionModel variant list for '{entry.PmdPath}' failed: {e.Message}");
            }
        }

        if (options.TrueForAll(option => option.Value != (int)preferredMat)) {
            // Keep the record's variant selectable so opening + OK never silently resets it to 0.
            options.Insert(0, ($"look {(int)preferredMat} (missing)", (int)preferredMat));
        }

        return options;
    }

    static List<(string Text, int Value)> BuildDistanceOptions(byte distance) {
        var options = new List<(string Text, int Value)> {
            ("Default", 0),
            ("Near", 1),
            ("Medium", 2),
            ("Far", 3),
        };
        if (distance > 3) {
            options.Insert(0, ($"(record) {distance}", distance));
        }

        return options;
    }

    /// <summary>Mission combo: every mission id known to <see cref="MissionRefIndex"/> (add candidates).</summary>
    static List<(string Text, int Value)> BuildMissionOptions() {
        var options = new List<(string Text, int Value)>();
        MissionRefIndex.EnsureLoaded();
        IReadOnlyList<string> ids = MissionRefIndex.MissionIds;
        for (int i = 0; i < ids.Count; i++) {
            if (Token.IsToken(ids[i])) {
                options.Add((ids[i], i));
            }
        }

        return options;
    }

    List<string> BuildMissionItems() {
        var items = new List<string>(_missionTokens.Count);
        foreach (ulong token in _missionTokens) {
            items.Add(FormatMissionToken(token));
        }

        return items;
    }

    static string FormatMissionToken(ulong token) {
        string text = Token.GetString(token);
        return string.IsNullOrEmpty(text) ? $"token 0x{token:X}" : text;
    }

    ModelDefEntry? FindModelEntry(int modelNum) =>
        _modelEntries.Find(entry => (int)entry.ModelNum == modelNum);

    void OnModelChanged() {
        if (_variantCombo == null) {
            return;
        }

        _variantCombo.Clear();
        List<(string Text, int Value)> options = BuildVariantOptions(0);
        foreach ((string text, int value) in options) {
            _variantCombo.AddItem(text, value);
        }

        _variantCombo.Select(0);
    }

    // ------------------------------------------------------------------ mission list

    /// <summary>Adds the mission selected in "Available missions" to the valid list (self-test + UI).</summary>
    public bool AddSelectedMission() {
        if (_missionCombo == null || _missionList == null) {
            return false;
        }

        int option = _missionCombo.GetSelectedId();
        MissionRefIndex.EnsureLoaded();
        IReadOnlyList<string> ids = MissionRefIndex.MissionIds;
        if (option < 0 || option >= ids.Count) {
            SetStatus("mission model: select a mission to add first");
            return false;
        }

        string mission = ids[option];
        ulong token;
        try {
            token = Token.StringToToken(mission);
        } catch (ArgumentException) {
            SetStatus($"mission model: '{mission}' is not a valid mission token");
            return false;
        }

        if (_missionTokens.Contains(token)) {
            SetStatus($"mission model: '{mission}' is already listed");
            return false;
        }

        _missionTokens.Add(token);
        _missionList.AddItem(mission);
        _missionList.Select(_missionTokens.Count - 1);
        SetStatus($"mission model: added mission '{mission}'");
        return true;
    }

    /// <summary>Removes the selected entry from "Valid for these missions".</summary>
    public bool RemoveSelectedMission() {
        if (_missionList == null) {
            return false;
        }

        int[] selected = _missionList.GetSelectedItems();
        if (selected.Length == 0) {
            SetStatus("mission model: select a mission to remove first");
            return false;
        }

        int index = selected[0];
        if (index < 0 || index >= _missionTokens.Count) {
            return false;
        }

        _missionTokens.RemoveAt(index);
        _missionList.RemoveItem(index);
        if (_missionList.ItemCount > 0) {
            _missionList.Select(Math.Min(index, _missionList.ItemCount - 1));
        }

        SetStatus("mission model: mission removed");
        return true;
    }

    /// <summary>Self-test: clears the "Valid for these missions" list (empty-list apply coverage).</summary>
    public void ClearMissionsForTest() {
        _missionTokens.Clear();
        _missionList?.Clear();
    }

    /// <summary>Self-test: selects a mission id in the "Available missions" dropdown.</summary>
    public bool SelectMissionCandidateForTest(string mission) {
        if (_missionCombo == null) {
            return false;
        }

        MissionRefIndex.EnsureLoaded();
        IReadOnlyList<string> ids = MissionRefIndex.MissionIds;
        for (int i = 0; i < ids.Count; i++) {
            if (string.Equals(ids[i], mission, StringComparison.Ordinal)) {
                for (int item = 0; item < _missionCombo.ItemCount; item++) {
                    if (_missionCombo.GetItemId(item) == i) {
                        _missionCombo.Select(item);
                        return true;
                    }
                }
            }
        }

        return false;
    }

    // ------------------------------------------------------------------ edit building

    bool TryBuildEdit(out MissionModelEdit edit, out Vec3 position, out string error) {
        edit = new MissionModelEdit();
        position = _snapshotPosition;
        error = "";

        if (_snapshot == null) {
            error = "mission model: not a readable MissionModel origin";
            return false;
        }

        int modelNum = _modelCombo?.GetSelectedId() ?? -1;
        if (modelNum < 0) {
            error = $"mission model: no model selected (value {modelNum})";
            return false;
        }

        int matNum = _variantCombo?.GetSelectedId() ?? 0;
        if (matNum < 0) {
            error = $"mission model: no variant selected (value {matNum})";
            return false;
        }

        int distance = _distanceCombo?.GetSelectedId() ?? _snapshot.Distance;
        if (distance is < 0 or > 3) {
            error = $"mission model: Distance type value {distance} is out of range (0..3)";
            return false;
        }

        if (!TryParseTriple(_positionEdits, "Position", out Vec3 parsedPosition, out error) ||
            !TryParseTriple(_rotationEdits, "Rotation", out Vec3 rotation, out error) ||
            !TryParseTriple(_scaleEdits, "Scale", out Vec3 scale, out error)) {
            return false;
        }

        edit = new MissionModelEdit {
            ModelNum = (uint)modelNum,
            MatNum = (uint)matNum,
            Rotation = PreserveTriple(_rotationEdits, _snapshot.Rotation, rotation),
            Scale = PreserveTriple(_scaleEdits, _snapshot.Scale, scale),
            Distance = (byte)distance,
            MissionNames = _missionTokens.ToArray(),
        };
        position = PreserveTriple(_positionEdits, _snapshotPosition, parsedPosition);
        return true;
    }

    // ------------------------------------------------------------------ actions

    /// <summary>
    /// Applies the edited fields: rotation/scale/missions/distance through
    /// <see cref="IMapEditorDocument.ApplyMissionModelEdit"/>, a changed Position through
    /// <see cref="IMapEditorDocument.MoveNode"/> (separate undo step). Closes on success.
    /// </summary>
    public bool Apply(out string message) {
        if (!IsOpen) {
            message = "properties: window is not open";
            return false;
        }

        if (_snapshot == null || _document == null) {
            message = "properties: not a readable MissionModel origin";
            SetStatus(message);
            return false;
        }

        if (!TryBuildEdit(out MissionModelEdit edit, out Vec3 position, out string error)) {
            message = error;
            SetStatus(error);
            _controller.SetStatus(error, false);
            return false;
        }

        Vec3 current = ReadNodePosition(_snapshot.NodeIndex);
        var delta = new Vec3(position.x - current.x, position.y - current.y, position.z - current.z);
        bool positionMoved = Math.Abs(delta.x) > 1e-6f || Math.Abs(delta.y) > 1e-6f || Math.Abs(delta.z) > 1e-6f;

        bool applied;
        try {
            if (positionMoved) {
                _document.MoveNode((uint)_snapshot.NodeIndex, delta);
            }

            applied = _document.ApplyMissionModelEdit(_originIndex, edit);
        } catch (Exception e) {
            message = $"mission model: apply failed: {e.Message}";
            SetStatus(message);
            _controller.SetStatus(message, false);
            return false;
        }

        if (!applied && !positionMoved) {
            message = "mission model: no changes to apply";
            SetStatus(message);
            _window?.CloseSilently();
            return true;
        }

        message = $"mission model: applied origin {_originIndex} (model {edit.ModelNum}, type {edit.MatNum}, " +
                  $"distance {edit.Distance}, {edit.MissionNames.Length} mission(s)" +
                  $"{(positionMoved ? ", anchor node moved" : "")})";
        LastStatus = message;
        _controller.SetStatus(message, true);
        _window?.CloseSilently();
        return true;
    }

    /// <summary>Stores the current fields as this session's MissionModel defaults (Use as defaults).</summary>
    public bool UseAsDefault(out string message) {
        if (!IsOpen || _snapshot == null) {
            message = "properties: Use as defaults is only available for a readable MissionModel origin";
            SetStatus(message);
            return false;
        }

        if (!TryBuildEdit(out MissionModelEdit edit, out _, out string error)) {
            message = error;
            SetStatus(error);
            return false;
        }

        SessionDefault = new MissionModelSnapshot(
            _snapshot.OriginIndex,
            _snapshot.NodeIndex,
            edit.ModelNum,
            edit.MatNum,
            edit.Rotation,
            edit.Scale,
            edit.Distance,
            edit.MissionNames);
        message = "mission model defaults stored";
        SetStatus(message);
        _controller.SetStatus(message, true);
        return true;
    }

    /// <summary>Closes the dialog without touching the document (Cancel/Esc/close button).</summary>
    public bool Cancel() {
        if (!IsOpen) {
            return false;
        }

        _window?.CloseSilently();
        SetStatus("properties: cancelled");
        _controller.SetStatus("properties: cancelled", true);
        return true;
    }

    void SetStatus(string text) {
        LastStatus = text;
        _window?.SetStatus(text);
    }

    // ------------------------------------------------------------------ self-test helpers

    /// <summary>Self-test: fills the editable rows (triples, model/variant/distance, no mission changes).</summary>
    public void SetFieldsForTest(Vec3 position, Vec3 rotation, Vec3 scale, int modelNum, int matNum, int distance) {
        SetTriple(_positionEdits, position);
        SetTriple(_rotationEdits, rotation);
        SetTriple(_scaleEdits, scale);
        SelectComboValue(_modelCombo, modelNum);
        OnModelChanged();
        SelectComboValue(_variantCombo, matNum);
        SelectComboValue(_distanceCombo, distance);
    }

    /// <summary>Self-test: replaces the Rotation text with raw input (invalid-number coverage).</summary>
    public void SetRotationTextForTest(string text) {
        if (_rotationEdits.Length == 3) {
            _rotationEdits[0].Text = text;
        }
    }

    static void SetTriple(LineEdit[] edits, Vec3 value) {
        if (edits.Length != 3) {
            return;
        }

        edits[0].Text = value.x.ToString("F5", CultureInfo.InvariantCulture);
        edits[1].Text = value.y.ToString("F5", CultureInfo.InvariantCulture);
        edits[2].Text = value.z.ToString("F5", CultureInfo.InvariantCulture);
    }

    static bool SelectComboValue(OptionButton? combo, int value) {
        if (combo == null) {
            return false;
        }

        for (int i = 0; i < combo.ItemCount; i++) {
            if (combo.GetItemId(i) == value) {
                combo.Select(i);
                return true;
            }
        }

        return false;
    }

    static bool TryParseTriple(LineEdit[] edits, string field, out Vec3 value, out string error) {
        value = Vec3.Zero;
        error = "";
        if (edits.Length != 3) {
            error = $"mission model: {field} row is missing";
            return false;
        }

        Span<float> parsed = stackalloc float[3];
        for (int i = 0; i < 3; i++) {
            string text = edits[i].Text.Trim();
            if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed[i])) {
                error = $"mission model: {field} is not a number ('{text}')";
                return false;
            }

            if (!float.IsFinite(parsed[i])) {
                error = $"mission model: {field} is not finite ('{text}')";
                return false;
            }
        }

        value = new Vec3(parsed[0], parsed[1], parsed[2]);
        return true;
    }

    /// <summary>
    /// Keeps the record's original vector when the user did not change the displayed text, so a
    /// rounded display never rewrites the stored floats on OK.
    /// </summary>
    static Vec3 PreserveTriple(LineEdit[] edits, Vec3 original, Vec3 parsed) {
        if (edits.Length != 3) {
            return parsed;
        }

        bool unchanged = edits[0].Text.Trim() == original.x.ToString("F5", CultureInfo.InvariantCulture)
            && edits[1].Text.Trim() == original.y.ToString("F5", CultureInfo.InvariantCulture)
            && edits[2].Text.Trim() == original.z.ToString("F5", CultureInfo.InvariantCulture);
        return unchanged ? original : parsed;
    }
}
