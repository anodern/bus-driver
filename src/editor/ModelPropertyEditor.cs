using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BusDriver.Core;
using BusDriver.Core.Editor;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.Editor;

/// <summary>
/// E5 Model property editor: builds the Model schema rows inside the generic
/// <see cref="PropertyWindow"/> shell and applies them through <c>MbdDocument.ApplyModelEdit</c>.
///
/// <para>Fields (from the original "模型设置" dialog): Position (node position, 5 decimals),
/// Rotation (degrees, used verbatim as Godot RotationDegrees — <b>no</b> normalisation), Scale,
/// Model dropdown (<c>model.def</c> PmdPath, value = modelNum), Type dropdown (looks of the selected
/// PMD, value = matNum, falls back to <c>default (0)</c>), Depth dropdown (<c>Origin.distance</c>
/// 0..3). Buttons: OK / Use as Default / Cancel.</para>
///
/// <para>Non-Model selections open the same shell with a placeholder text row, so every future origin
/// type reuses this window frame and only adds a schema builder.</para>
/// </summary>
public sealed class ModelPropertyEditor {
    public const string ModelTitle = "Model Properties";
    public const string PlaceholderTitle = "Properties";

    readonly MapEditorController _controller;

    PropertyWindow? _window;
    IMapEditorDocument? _document;
    uint _originIndex;
    bool _isModel;
    ModelSnapshot _snapshot;

    LineEdit[] _position = [];
    LineEdit[] _rotation = [];
    LineEdit[] _scale = [];
    OptionButton? _modelCombo;
    OptionButton? _typeCombo;
    OptionButton? _depthCombo;
    readonly List<ModelDefEntry> _modelEntries = [];
    readonly List<string> _typeLookNames = [];

    public ModelPropertyEditor(MapEditorController controller) {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
    }

    public bool IsOpen => _window?.IsOpen == true;

    public PropertyWindow? Window => _window;

    /// <summary>Last read snapshot (null for non-Model/placeholder windows).</summary>
    public ModelSnapshot? Snapshot => _isModel ? _snapshot : null;

    public uint OriginIndex => _originIndex;

    public bool IsModelOrigin => _isModel;

    public string LastStatus { get; private set; } = "";

    // Self-test getters (window widget state).
    public IReadOnlyList<string> PositionTexts => _position.Select(e => e.Text).ToArray();
    public IReadOnlyList<string> RotationTexts => _rotation.Select(e => e.Text).ToArray();
    public IReadOnlyList<string> ScaleTexts => _scale.Select(e => e.Text).ToArray();
    public int SelectedModelNum => _modelCombo?.GetSelectedId() ?? 0;
    public int SelectedMatNum => _typeCombo?.GetSelectedId() ?? 0;
    public int SelectedDepth => _depthCombo?.GetSelectedId() ?? 0;
    public IReadOnlyList<string> TypeLookNames => _typeLookNames;

    /// <summary>Creates the floating window under the controller (idempotent).</summary>
    public void EnsureWindow(Node parent) {
        if (_window != null) {
            return;
        }

        _window = new PropertyWindow { Name = "PropertyWindow" };
        parent.AddChild(_window);
        _window.OkPressed += () => Apply(out _);
        _window.UseAsDefaultPressed += () => UseAsDefault(out _);
        _window.Cancelled += OnCancel;
    }

    // ------------------------------------------------------------------ open / refresh

    /// <summary>Opens the dialog for the given origin (Model → schema, others → placeholder).</summary>
    public bool OpenForSelection(IMapEditorDocument? document, uint? originIndex, out string message) {
        EnsureWindow(_controller);
        if (document == null) {
            message = "properties: no map open";
            return false;
        }

        if (originIndex is not uint index || document.GetOrigin(index) == null) {
            message = "properties: select an origin first";
            return false;
        }

        _document = document;
        _originIndex = index;
        BuildRows();
        _window!.Open();
        message = _isModel
            ? $"properties: editing Model origin {index} (node {_snapshot.NodeIndex})"
            : $"properties: origin {index} ({document.GetOrigin(index)!.nodeType}) not implemented in this phase";
        LastStatus = message;
        _window.SetStatus(message);
        return true;
    }

    /// <summary>Refreshes the rows after a selection change while the dialog stays open.</summary>
    public void RefreshForSelection(IMapEditorDocument? document, uint? originIndex) {
        if (!IsOpen) {
            return;
        }

        if (document == null || originIndex is not uint index) {
            Cancel();
            return;
        }

        _document = document;
        _originIndex = index;
        BuildRows();
    }

    void BuildRows() {
        if (_window == null || _document == null) {
            return;
        }

        _position = [];
        _rotation = [];
        _scale = [];
        _modelCombo = null;
        _typeCombo = null;
        _depthCombo = null;
        _modelEntries.Clear();
        _typeLookNames.Clear();

        Origin? origin = _document.GetOrigin(_originIndex);
        _isModel = origin is MbdFile.Model && _document.TryReadModel(_originIndex, out _snapshot);
        if (!_isModel) {
            BuildPlaceholder(origin);
            return;
        }

        _window.ResetRows(ModelTitle);
        _position = _window.AddTripleRow("Position",
            [_snapshot.Position.x, _snapshot.Position.y, _snapshot.Position.z]);
        _rotation = _window.AddTripleRow("Rotation",
            [_snapshot.RotationDegrees.x, _snapshot.RotationDegrees.y, _snapshot.RotationDegrees.z]);
        _scale = _window.AddTripleRow("Scale", [_snapshot.Scale.x, _snapshot.Scale.y, _snapshot.Scale.z]);
        _modelCombo = _window.AddComboRow("Model", BuildModelOptions(), (int)_snapshot.ModelNum);
        _typeCombo = _window.AddComboRow("Type", BuildTypeOptions(_snapshot.MatNum), (int)_snapshot.MatNum);
        _depthCombo = _window.AddComboRow("Depth", BuildDepthOptions(), _snapshot.Distance);
        if (_modelCombo != null) {
            _modelCombo.ItemSelected += _ => OnModelChanged();
        }

        SetStatus($"Model origin {_originIndex}: node {_snapshot.NodeIndex}, " +
                  $"model {_snapshot.ModelNum}, type {_snapshot.MatNum}, depth {_snapshot.Distance}");
    }

    void BuildPlaceholder(Origin? origin) {
        if (_window == null) {
            return;
        }

        string type = origin?.nodeType.ToString() ?? "None";
        _window.ResetRows(PlaceholderTitle);
        _window.AddTextRow("Item Type", type);
        _window.AddTextRow("Properties",
            $"Property editor for {type}: not implemented in this phase (framework ready for schema rows).");
        SetStatus($"origin {_originIndex} ({type}) — placeholder window (E5 scope: Model only)");
    }

    void SetStatus(string text) {
        LastStatus = text;
        _window?.SetStatus(text);
    }

    // ------------------------------------------------------------------ dropdown data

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

        if (options.Count == 0) {
            options.Add(($"(missing) model {_snapshot.ModelNum}", (int)_snapshot.ModelNum));
        } else if (options.All(o => o.Value != (int)_snapshot.ModelNum)) {
            // The record points at an empty/missing model.def slot: keep the raw number selectable.
            options.Insert(0, ($"(missing) model {_snapshot.ModelNum}", (int)_snapshot.ModelNum));
        }

        return options;
    }

    List<(string Text, int Value)> BuildTypeOptions(uint preferredMat) {
        var options = new List<(string Text, int Value)> { ($"default (0)", 0) };
        _typeLookNames.Clear();
        _typeLookNames.Add("default (0)");

        ModelDefEntry? entry = FindModelEntry(_modelCombo?.GetSelectedId() ?? (int)_snapshot.ModelNum);
        if (entry != null && !string.IsNullOrEmpty(entry.PmdPath)) {
            try {
                PmdFile pmd = Cache.LoadPmd(entry.PmdPath);
                if (pmd.looks is { Length: > 0 }) {
                    options.Clear();
                    _typeLookNames.Clear();
                    for (int i = 0; i < pmd.looks.Length; i++) {
                        string name = pmd.looks[i].Text;
                        if (string.IsNullOrEmpty(name)) {
                            name = $"look {i}";
                        }

                        options.Add((name, i));
                        _typeLookNames.Add(name);
                    }
                }
            } catch (Exception e) {
                GD.PushWarning($"[map-editor] Model type list for '{entry.PmdPath}' failed: {e.Message}");
            }
        }

        if (options.Count == 0) {
            options.Add(($"default (0)", 0));
            _typeLookNames.Add("default (0)");
        }

        // Keep the record's material-look if it exists, otherwise fall back to default (0).
        if (options.All(o => o.Value != (int)preferredMat)) {
            options.Insert(0, ($"default (0)", 0));
        }

        return options;
    }

    static List<(string Text, int Value)> BuildDepthOptions() => [
        ("Default (0)", 0), ("1", 1), ("2", 2), ("3", 3),
    ];

    ModelDefEntry? FindModelEntry(int modelNum) =>
        _modelEntries.FirstOrDefault(entry => (int)entry.ModelNum == modelNum);

    void OnModelChanged() {
        if (_typeCombo == null) {
            return;
        }

        _typeCombo.Clear();
        List<(string Text, int Value)> options = BuildTypeOptions(0);
        for (int i = 0; i < options.Count; i++) {
            _typeCombo.AddItem(options[i].Text, options[i].Value);
        }

        _typeCombo.Select(0);
    }

    // ------------------------------------------------------------------ actions

    /// <summary>Reads the widgets into a <see cref="ModelEdit"/> (finite-checked by the core on apply).</summary>
    public bool TryBuildEdit(out ModelEdit edit, out string error) {
        edit = new ModelEdit();
        error = "";
        if (!_isModel || _position.Length != 3 || _rotation.Length != 3 || _scale.Length != 3) {
            error = "properties: not a Model origin";
            return false;
        }

        if (!TryParseTriple(_position, "Position", out Vec3 position, out error)
            || !TryParseTriple(_rotation, "Rotation", out Vec3 rotation, out error)
            || !TryParseTriple(_scale, "Scale", out Vec3 scale, out error)) {
            return false;
        }

        edit = new ModelEdit {
            Position = position,
            RotationDegrees = rotation,
            Scale = scale,
            ModelNum = (uint)Math.Max(0, _modelCombo?.GetSelectedId() ?? 0),
            MatNum = (uint)Math.Max(0, _typeCombo?.GetSelectedId() ?? 0),
            Distance = (byte)Math.Clamp(_depthCombo?.GetSelectedId() ?? 0, 0, 3),
        };
        return true;
    }

    static bool TryParseTriple(LineEdit[] edits, string field, out Vec3 value, out string error) {
        value = Vec3.Zero;
        error = "";
        var components = new float[3];
        for (int i = 0; i < 3; i++) {
            string text = edits[i].Text.Trim();
            if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out components[i])) {
                error = $"properties: {field}[{i}] is not a number ('{text}')";
                return false;
            }
        }

        value = new Vec3(components[0], components[1], components[2]);
        return true;
    }

    /// <summary>Applies the edited fields through <c>MbdDocument.ApplyModelEdit</c> and closes the dialog.</summary>
    public bool Apply(out string message) {
        if (!IsOpen) {
            message = "properties: window is not open";
            return false;
        }

        if (!_isModel || _document == null) {
            message = "properties: not implemented for this item type";
            SetStatus(message);
            return false;
        }

        if (!TryBuildEdit(out ModelEdit edit, out string error)) {
            message = error;
            SetStatus(error);
            return false;
        }

        try {
            bool changed = _document.ApplyModelEdit(_originIndex, edit);
            _controller.SyncModelView(_originIndex);
            message = changed
                ? $"properties: applied Model origin {_originIndex} " +
                  $"(model {edit.ModelNum}, type {edit.MatNum}, depth {edit.Distance})"
                : $"properties: no changes for Model origin {_originIndex}";
            SetStatus(message);
            _controller.SetStatus(message, true);
        } catch (Exception e) {
            message = $"properties: apply failed: {e.Message}";
            SetStatus(message);
            _controller.SetStatus(message, false);
            return false;
        }

        _window?.CloseSilently();
        return true;
    }

    /// <summary>Stores the current fields as the session Model defaults (Use as Default).</summary>
    public bool UseAsDefault(out string message) {
        if (!IsOpen || !_isModel) {
            message = "properties: Use as Default is only available for a Model origin";
            SetStatus(message);
            return false;
        }

        if (!TryBuildEdit(out ModelEdit edit, out string error)) {
            message = error;
            SetStatus(error);
            return false;
        }

        EditorPropertyDefaults.Model = new ModelSnapshot {
            OriginIndex = _originIndex,
            NodeIndex = _snapshot.NodeIndex,
            Position = edit.Position,
            RotationDegrees = edit.RotationDegrees,
            Scale = edit.Scale,
            ModelNum = edit.ModelNum,
            MatNum = edit.MatNum,
            Distance = edit.Distance,
        };
        message = $"properties: Model defaults stored (model {edit.ModelNum}, type {edit.MatNum}, " +
                  $"depth {edit.Distance})";
        SetStatus(message);
        _controller.SetStatus(message, true);
        return true;
    }

    /// <summary>Closes the dialog without touching the document (Cancel/Esc/close button).</summary>
    public bool Cancel() {
        if (!IsOpen) {
            return false;
        }

        _window!.CloseSilently();
        SetStatus("properties: cancelled");
        _controller.SetStatus("properties: cancelled", true);
        return true;
    }

    void OnCancel() {
        _window?.CloseSilently();
        SetStatus("properties: cancelled");
        _controller.SetStatus("properties: cancelled", true);
    }

    /// <summary>Sets the editable widgets (self-test path for editing fields programmatically).</summary>
    public bool SetFieldsForTest(Vec3 position, Vec3 rotationDegrees, Vec3 scale, uint modelNum, uint matNum,
        byte depth) {
        if (!_isModel || _position.Length != 3) {
            return false;
        }

        SetTriple(_position, position);
        SetTriple(_rotation, rotationDegrees);
        SetTriple(_scale, scale);
        SelectComboValue(_modelCombo, (int)modelNum);
        OnModelChanged();
        SelectComboValue(_typeCombo, (int)matNum);
        SelectComboValue(_depthCombo, depth);
        return true;
    }

    static void SetTriple(LineEdit[] edits, Vec3 value) {
        if (edits.Length != 3) {
            return;
        }

        edits[0].Text = value.x.ToString("F5", CultureInfo.InvariantCulture);
        edits[1].Text = value.y.ToString("F5", CultureInfo.InvariantCulture);
        edits[2].Text = value.z.ToString("F5", CultureInfo.InvariantCulture);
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
}
