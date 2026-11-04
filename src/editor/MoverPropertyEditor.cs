using System;
using System.Collections.Generic;
using System.Globalization;
using BusDriver.Core;
using BusDriver.Core.Editor;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.Editor;

/// <summary>
/// Floating "Mover Properties" dialog for <see cref="MbdFile.Mover"/> origins (map editor E5).
///
/// <para>Mirrors the original editor's mover dialog (recon: dialog template 108 in
/// <c>busdriver.exe</c> .rsrc): the mover model (a <c>mover.def</c> slot, displayed by its PMD path),
/// the speed / delay-at-end floats, the five flag checkboxes (Active during day/night, Bounce at end,
/// Follow dir, Use curved path — the low byte of <c>Mover.flag</c>, preserved bits kept) and the
/// origin's Distance type (Default/Near/Medium/Far = <c>Origin.distance</c> 0..3). The route node list
/// itself is structural: "Append node" needs the node-creation API that does not exist yet
/// (E2-lite), while "Remove last node" is applied immediately through
/// <see cref="IMapEditorDocument.ApplyMoverEdit"/> and keeps the original mover minimum of two nodes.</para>
///
/// <para>OK applies through <see cref="IMapEditorDocument.ApplyMoverEdit"/> and closes; Cancel/Esc
/// leaves the document untouched. Every value is read from a <see cref="MoverSnapshot"/> so the rows
/// always show what the document holds.</para>
/// </summary>
public partial class MoverPropertyEditor : Node, IOriginPropertyPage {
    /// <summary>Exact dialog title (original "Mover Properties").</summary>
    public const string Title = "Mover Properties";

    readonly MapEditorController _controller;

    PropertyWindow? _window;
    IMapEditorDocument? _document;
    uint _originIndex;
    MoverSnapshot? _snapshot;

    OptionButton? _moverCombo;
    LineEdit? _speedEdit;
    LineEdit? _delayEdit;
    OptionButton? _distanceCombo;
    Button? _appendButton;
    Button? _removeButton;
    readonly List<(byte Bit, CheckBox Box)> _flagChecks = [];

    /// <summary>"Use as defaults" storage for the current session (per spec, kept on this class).</summary>
    public static MoverSnapshot? SessionDefault { get; set; }

    static MoverDefLoader? _moverTable;
    static bool _moverTableFailed;

    public MoverPropertyEditor(MapEditorController controller) {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
    }

    public bool IsOpen => _window?.IsOpen == true;

    public PropertyWindow? Window => _window;

    public uint OriginIndex => _originIndex;

    /// <summary>Snapshot read when the rows were last built (null when the mover is not readable).</summary>
    public MoverSnapshot? Snapshot => _snapshot;

    public string LastStatus { get; private set; } = "";

    /// <summary>Selected mover slot value in the "Mover model" dropdown (-1 when no window).</summary>
    public int SelectedMoverNum => _moverCombo?.GetSelectedId() ?? -1;

    /// <summary>Selected distance type value in the "Distance type" dropdown (-1 when no window).</summary>
    public int SelectedDistance => _distanceCombo?.GetSelectedId() ?? -1;

    public string SpeedText => _speedEdit?.Text ?? "";

    public string DelayText => _delayEdit?.Text ?? "";

    /// <summary>Self-test: the "Append node" button exists and is disabled (E2-lite has no node creation).</summary>
    public bool AppendDisabled => _appendButton?.Disabled == true;

    /// <summary>Self-test: the "Remove last node" button is enabled only when the mover keeps > 2 nodes.</summary>
    public bool RemoveEnabled => _removeButton?.Disabled == false;

    public int NodeCount => _snapshot?.NodeCount ?? 0;

    public int TangentCount => _snapshot?.TangentCount ?? 0;

    // ------------------------------------------------------------------ window lifecycle

    /// <summary>Creates the floating window under the controller (idempotent).</summary>
    public void EnsureWindow(Node parent) {
        if (_window != null) {
            return;
        }

        _window = new PropertyWindow { Name = "MoverPropertyWindow" };
        parent.AddChild(_window);
        _window.SetButtons(
            (PropertyWindow.OkLabel, () => Apply(out _), true),
            (PropertyWindow.CancelLabel, () => Cancel(), false));
        _window.Cancelled += () => Cancel();
    }

    public bool OpenForSelection(IMapEditorDocument? document, uint? originIndex, out string message) {
        EnsureWindow(_controller);
        if (document == null || originIndex is not uint index || document.GetOrigin(index) is not MbdFile.Mover) {
            message = "properties: select a Mover origin first";
            return false;
        }

        _document = document;
        _originIndex = index;
        BuildRows();
        _window!.Open();
        message = _snapshot != null
            ? $"properties: editing Mover origin {index} (mover {_snapshot.MoverNum}, {_snapshot.NodeCount} node(s))"
            : $"properties: Mover origin {index} is not readable (route nodes invalid)";
        SetStatus(message);
        return true;
    }

    public void RefreshForSelection(IMapEditorDocument? document, uint? originIndex) {
        if (!IsOpen) {
            return;
        }

        if (document == null || originIndex is not uint index || document.GetOrigin(index) is not MbdFile.Mover) {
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

        _moverCombo = null;
        _speedEdit = null;
        _delayEdit = null;
        _distanceCombo = null;
        _appendButton = null;
        _removeButton = null;
        _flagChecks.Clear();
        _snapshot = null;

        if (_document == null || !_document.TryReadMover(_originIndex, out MoverSnapshot snapshot)) {
            _window.ResetRows(Title);
            _window.AddTextRow("Mover", "Mover origin is not readable (route nodes invalid).");
            SetStatus($"mover: origin {_originIndex} is not a readable Mover");
            return;
        }

        _snapshot = snapshot;
        _window.ResetRows(Title);

        VBoxContainer[] columns = _window.AddColumns("Motion", "Path");
        VBoxContainer motion = columns[0];
        VBoxContainer path = columns[1];

        _moverCombo = _window.AddComboRow(motion, "Mover model", BuildMoverOptions(snapshot.MoverNum), snapshot.MoverNum);
        _speedEdit = _window.AddNumberRow(motion, "Speed", snapshot.Speed, 5);
        _delayEdit = _window.AddNumberRow(motion, "Delay at end", snapshot.Delay, 5);

        _flagChecks.Add((0x02, _window.AddCheckRow(motion, "Active during day", (snapshot.Flag & 0x02) != 0)));
        _flagChecks.Add((0x04, _window.AddCheckRow(motion, "Active during night", (snapshot.Flag & 0x04) != 0)));
        _flagChecks.Add((0x08, _window.AddCheckRow(motion, "Bounce at end", (snapshot.Flag & 0x08) != 0)));
        _flagChecks.Add((0x10, _window.AddCheckRow(motion, "Follow dir", (snapshot.Flag & 0x10) != 0)));
        _flagChecks.Add((0x01, _window.AddCheckRow(motion, "Use curved path", (snapshot.Flag & 0x01) != 0)));

        _window.AddTextRow(path, "Route", $"{snapshot.NodeCount} node(s), {snapshot.TangentCount} tangent(s)");
        _appendButton = new Button {
            Name = "btn_append_node",
            Text = "Append node",
            Disabled = true,
            TooltipText = "Needs node creation (E2-lite link); not implemented yet",
            CustomMinimumSize = new Vector2(140f, 30f),
        };
        _appendButton.Pressed += () => AppendNode(out _);
        path.AddChild(_appendButton);

        _removeButton = new Button {
            Name = "btn_remove_last_node",
            Text = "Remove last node",
            Disabled = snapshot.NodeCount <= 2,
            CustomMinimumSize = new Vector2(140f, 30f),
        };
        _removeButton.Pressed += () => RemoveLastNode(out _);
        path.AddChild(_removeButton);

        _distanceCombo = _window.AddComboRow("Distance type", BuildDistanceOptions(snapshot.Distance), snapshot.Distance);
    }

    /// <summary>Mover dropdown: used <c>mover.def</c> slots by PMD path + a "(missing)" fallback.</summary>
    static (string Text, int Value)[] BuildMoverOptions(ushort moverNum) {
        var options = new List<(string Text, int Value)>();
        MoverDefLoader? table = MoverTable();
        if (table == null) {
            options.Add(($"(mover.def unavailable) mover {moverNum}", moverNum));
            return options.ToArray();
        }

        foreach (MoverDefLoader.MoverDef mover in table.Movers) {
            if (mover.IsUsed) {
                options.Add((string.IsNullOrEmpty(mover.PmdPath) ? $"(mover {mover.Index})" : mover.PmdPath, mover.Index));
            }
        }

        if (!options.Exists(option => option.Value == moverNum)) {
            options.Insert(0, ($"(missing) mover {moverNum}", moverNum));
        }

        return options.ToArray();
    }

    /// <summary>Distance type dropdown (original: Default/Near/Medium/Far = <c>Origin.distance</c> 0..3).</summary>
    static (string Text, int Value)[] BuildDistanceOptions(byte distance) {
        var options = new List<(string Text, int Value)> {
            ("Default", 0),
            ("Near", 1),
            ("Medium", 2),
            ("Far", 3),
        };
        if (distance > 3) {
            // Out-of-range historical records stay selectable so opening + OK never rewrites silently.
            options.Insert(0, ($"(record) {distance}", distance));
        }

        return options.ToArray();
    }

    static MoverDefLoader? MoverTable() {
        if (_moverTable != null || _moverTableFailed) {
            return _moverTable;
        }

        try {
            _moverTable = MoverDefLoader.Load();
        } catch (Exception e) {
            _moverTableFailed = true;
            GD.PushWarning($"mover.def unavailable: {e.Message}");
        }

        return _moverTable;
    }

    // ------------------------------------------------------------------ edit building

    bool TryBuildEdit(out MoverEdit edit, out string error) {
        edit = new MoverEdit();
        error = "";

        if (_snapshot == null) {
            error = "mover: not a readable Mover origin";
            return false;
        }

        int moverNum = _moverCombo?.GetSelectedId() ?? -1;
        if (moverNum < 0 || moverNum > ushort.MaxValue) {
            error = $"mover: no mover model selected (value {moverNum})";
            return false;
        }

        if (!TryParseNumber(_speedEdit, "Speed", out float speed, out error) ||
            !TryParseNumber(_delayEdit, "Delay at end", out float delay, out error)) {
            return false;
        }

        int distance = _distanceCombo?.GetSelectedId() ?? _snapshot.Distance;
        if (distance is < 0 or > 3) {
            error = $"mover: Distance type value {distance} is out of range (0..3)";
            return false;
        }

        byte flag = _snapshot.Flag;
        foreach ((byte bit, CheckBox box) in _flagChecks) {
            flag = box.ButtonPressed ? (byte)(flag | bit) : (byte)(flag & ~bit);
        }

        edit = new MoverEdit {
            MoverNum = (ushort)moverNum,
            Speed = PreserveFloat(_speedEdit, _snapshot.Speed, 5, speed),
            Delay = PreserveFloat(_delayEdit, _snapshot.Delay, 5, delay),
            Flag = flag,
            Distance = (byte)distance,
            Tangents = (float[])_snapshot.Tangents.Clone(),
            NodeIndexes = (uint[])_snapshot.NodeIndexes.Clone(),
        };
        return true;
    }

    // ------------------------------------------------------------------ route editing

    /// <summary>"Append node": E2-lite has no node-creation API yet, so it reports and changes nothing.</summary>
    public bool AppendNode(out string message) {
        message = "mover: Append node needs node creation (E2-lite), not available yet";
        SetStatus(message);
        _controller.SetStatus(message, false);
        return false;
    }

    /// <summary>
    /// "Remove last node": drops the last route node and applies immediately (original mover keeps at
    /// least two nodes). The window stays open so the route count refreshes in place.
    /// </summary>
    public bool RemoveLastNode(out string message) {
        if (!IsOpen || _snapshot == null || _document == null) {
            message = "properties: Remove last node is only available for a readable Mover origin";
            SetStatus(message);
            return false;
        }

        if (_snapshot.NodeCount <= 2) {
            message = $"mover: route already has the minimum of 2 nodes (origin {_originIndex})";
            SetStatus(message);
            _controller.SetStatus(message, false);
            return false;
        }

        if (!TryBuildEdit(out MoverEdit baseEdit, out string error)) {
            message = error;
            SetStatus(error);
            _controller.SetStatus(error, false);
            return false;
        }

        uint[] nodes = new uint[baseEdit.NodeIndexes.Length - 1];
        Array.Copy(baseEdit.NodeIndexes, nodes, nodes.Length);
        var edit = new MoverEdit {
            MoverNum = baseEdit.MoverNum,
            Speed = baseEdit.Speed,
            Delay = baseEdit.Delay,
            Flag = baseEdit.Flag,
            Distance = baseEdit.Distance,
            Tangents = baseEdit.Tangents,
            NodeIndexes = nodes,
        };

        try {
            _document.ApplyMoverEdit(_originIndex, edit);
        } catch (Exception e) {
            message = $"mover: remove node failed: {e.Message}";
            SetStatus(message);
            _controller.SetStatus(message, false);
            return false;
        }

        BuildRows();
        message = $"mover: removed last route node (origin {_originIndex}, {nodes.Length} node(s) left)";
        SetStatus(message);
        _controller.SetStatus(message, true);
        return true;
    }

    // ------------------------------------------------------------------ actions

    /// <summary>Applies the edited fields through <see cref="IMapEditorDocument.ApplyMoverEdit"/> and closes the dialog.</summary>
    public bool Apply(out string message) {
        if (!IsOpen) {
            message = "properties: window is not open";
            return false;
        }

        if (_snapshot == null || _document == null) {
            message = "properties: not a readable Mover origin";
            SetStatus(message);
            return false;
        }

        if (!TryBuildEdit(out MoverEdit edit, out string error)) {
            message = error;
            SetStatus(error);
            _controller.SetStatus(error, false);
            return false;
        }

        bool applied;
        try {
            applied = _document.ApplyMoverEdit(_originIndex, edit);
        } catch (Exception e) {
            message = $"mover: apply failed: {e.Message}";
            SetStatus(message);
            _controller.SetStatus(message, false);
            return false;
        }

        if (!applied) {
            message = "mover: no changes to apply";
            SetStatus(message);
            _window?.CloseSilently();
            return true;
        }

        message = $"mover: applied origin {_originIndex} (mover {edit.MoverNum}, speed {edit.Speed:F3}, " +
                  $"delay {edit.Delay:F3}, flags 0x{edit.Flag:X2}, distance {edit.Distance})";
        LastStatus = message;
        _controller.SetStatus(message, true);
        _window?.CloseSilently();
        return true;
    }

    /// <summary>Stores the current fields as this session's Mover defaults (no dialog button by spec).</summary>
    public bool UseAsDefault(out string message) {
        if (!IsOpen || _snapshot == null) {
            message = "properties: Use as defaults is only available for a readable Mover origin";
            SetStatus(message);
            return false;
        }

        if (!TryBuildEdit(out MoverEdit edit, out string error)) {
            message = error;
            SetStatus(error);
            return false;
        }

        SessionDefault = new MoverSnapshot(
            _snapshot.OriginIndex,
            _snapshot.NodeIndex,
            edit.MoverNum,
            edit.Speed,
            edit.Delay,
            edit.Flag,
            edit.Distance,
            edit.Tangents.Length,
            edit.Tangents,
            edit.NodeIndexes.Length,
            edit.NodeIndexes);
        message = "mover defaults stored";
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

    /// <summary>Self-test: fills the editable rows (mover slot, speed, delay, five flags, distance).</summary>
    public void SetFieldsForTest(ushort moverNum, float speed, float delay,
        bool activeDay, bool activeNight, bool bounceAtEnd, bool followDir, bool useCurve, int distance) {
        SelectComboValue(_moverCombo, moverNum);
        if (_speedEdit != null) {
            _speedEdit.Text = speed.ToString("F5", CultureInfo.InvariantCulture);
        }

        if (_delayEdit != null) {
            _delayEdit.Text = delay.ToString("F5", CultureInfo.InvariantCulture);
        }

        SetFlagCheckForTest(0x02, activeDay);
        SetFlagCheckForTest(0x04, activeNight);
        SetFlagCheckForTest(0x08, bounceAtEnd);
        SetFlagCheckForTest(0x10, followDir);
        SetFlagCheckForTest(0x01, useCurve);
        SelectComboValue(_distanceCombo, distance);
    }

    /// <summary>Self-test: sets one flag checkbox by flag bit (false when the bit has no checkbox).</summary>
    public bool SetFlagCheckForTest(byte bit, bool pressed) {
        foreach ((byte flagBit, CheckBox box) in _flagChecks) {
            if (flagBit == bit) {
                box.ButtonPressed = pressed;
                return true;
            }
        }

        return false;
    }

    /// <summary>Self-test: true when the checkbox for a flag bit is checked (false when absent).</summary>
    public bool IsFlagChecked(byte bit) {
        foreach ((byte flagBit, CheckBox box) in _flagChecks) {
            if (flagBit == bit) {
                return box.ButtonPressed;
            }
        }

        return false;
    }

    /// <summary>Self-test: replaces the Speed text with raw input (invalid-number coverage).</summary>
    public void SetSpeedTextForTest(string text) {
        if (_speedEdit != null) {
            _speedEdit.Text = text;
        }
    }

    /// <summary>Self-test: replaces the Delay text with raw input (invalid-number coverage).</summary>
    public void SetDelayTextForTest(string text) {
        if (_delayEdit != null) {
            _delayEdit.Text = text;
        }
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

    static bool TryParseNumber(LineEdit? edit, string field, out float value, out string error) {
        value = 0f;
        error = "";
        string text = edit?.Text.Trim() ?? "";
        if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) {
            error = $"mover: {field} is not a number ('{text}')";
            return false;
        }

        if (!float.IsFinite(value)) {
            error = $"mover: {field} is not finite ('{text}')";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Keeps the record's original value when the user did not change the text, so a deeply rounded
    /// display (e.g. 12.34567 shown as 12.34567) never rewrites the stored float on OK.
    /// </summary>
    static float PreserveFloat(LineEdit? edit, float original, int decimals, float parsed) {
        string expected = original.ToString("F" + decimals, CultureInfo.InvariantCulture);
        return edit != null && edit.Text.Trim() == expected ? original : parsed;
    }
}
