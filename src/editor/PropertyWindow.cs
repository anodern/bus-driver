using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Godot;

namespace BusDriver.Editor;

/// <summary>
/// Generic floating property-dialog shell for the map editor (E5).
///
/// <para><b>Why a floating (embedded) <see cref="Window"/> and not a side panel:</b> the original
/// editor edits items in a modal "item properties" dialog; the 3D viewport plus the bottom
/// <c>editorhud.esc</c> toolbar already fill the screen; and the 13 origin types have very different
/// fields. One window frame + per-type schema rows keeps every type's UI visually identical (same
/// title bar, label/control rows, and OK / Use as Default / Cancel buttons); new types only add a row
/// builder, not a new UI framework. A dockable side panel can be offered later as a Settings option.</para>
///
/// <para>The window is intentionally schema-agnostic: <see cref="AddTripleRow"/>,
/// <see cref="AddComboRow"/> and <see cref="AddTextRow"/> build the rows;
/// <see cref="ModelPropertyEditor"/> (and future type editors) fill and read them.</para>
/// </summary>
public partial class PropertyWindow : Window {
    public const string OkLabel = "OK";
    public const string UseAsDefaultLabel = "Use as Default";
    public const string CancelLabel = "Cancel";

    readonly Dictionary<string, Button> _buttons = new(StringComparer.Ordinal);
    readonly HashSet<string> _primaryButtons = new(StringComparer.Ordinal);
    readonly List<string> _rowLabels = [];

    /// <summary>Accent colour of the primary (OK) button, visibly distinct from the flat secondary buttons.</summary>
    public static readonly Color PrimaryAccentColor = new(0.14f, 0.45f, 0.85f);

    VBoxContainer? _rows;
    Label? _status;
    HBoxContainer? _buttonBar;

    /// <summary>Raised by the OK button.</summary>
    public event Action? OkPressed;

    /// <summary>Raised by the "Use as Default" button.</summary>
    public event Action? UseAsDefaultPressed;

    /// <summary>Raised by Cancel, Esc, or the window close button.</summary>
    public event Action? Cancelled;

    public bool IsOpen => Visible;

    public int RowCount => _rows?.GetChildCount() ?? 0;

    public IReadOnlyList<string> RowLabels => _rowLabels;

    public IReadOnlyList<string> ButtonLabels => _buttons.Keys.ToArray();

    /// <summary>True when the button is rendered as the primary action (filled accent background).</summary>
    public bool IsPrimaryButton(string label) => _primaryButtons.Contains(label);

    /// <summary>The button node for a label (diagnostics/self-test); null when not built yet.</summary>
    public Button? GetButton(string label) => _buttons.TryGetValue(label, out Button? button) ? button : null;

    public string StatusText => _status?.Text ?? "";

    public override void _Ready() {
        Title = "Properties";
        Size = new Vector2I(560, 430);
        MinSize = new Vector2I(480, 320);
        Unresizable = false;
        Visible = false;

        var margin = new MarginContainer { Name = "margin" };
        margin.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        foreach (string side in new[] { "margin_left", "margin_top", "margin_right", "margin_bottom" }) {
            margin.AddThemeConstantOverride(side, 12);
        }

        AddChild(margin);

        var column = new VBoxContainer { Name = "column" };
        column.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        column.AddThemeConstantOverride("separation", 8);
        margin.AddChild(column);

        var schema = new ScrollContainer {
            Name = "schema",
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
        };
        _rows = new VBoxContainer { Name = "rows", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _rows.AddThemeConstantOverride("separation", 6);
        schema.AddChild(_rows);
        column.AddChild(schema);

        _status = new Label {
            Name = "status",
            Text = "",
            AutowrapMode = TextServer.AutowrapMode.Off,
            ClipText = true,
            CustomMinimumSize = new Vector2(0f, 20f),
        };
        _status.AddThemeFontSizeOverride("font_size", 12);
        _status.AddThemeColorOverride("font_color", new Color(0.85f, 0.9f, 1f, 0.9f));
        column.AddChild(_status);

        _buttonBar = new HBoxContainer {
            Name = "buttons",
            Alignment = BoxContainer.AlignmentMode.End,
        };
        _buttonBar.AddThemeConstantOverride("separation", 8);
        column.AddChild(_buttonBar);

        AddButton(OkLabel, () => OkPressed?.Invoke(), primary: true);
        AddButton(UseAsDefaultLabel, () => UseAsDefaultPressed?.Invoke());
        AddButton(CancelLabel, () => Cancelled?.Invoke());

        CloseRequested += () => Cancelled?.Invoke();
    }

    /// <summary>
    /// Esc inside the focused (embedded) dialog cancels it: the main viewport's editor controller does
    /// not receive keys while the subwindow owns focus, so the dialog closes itself.
    /// </summary>
    public override void _Input(InputEvent @event) {
        if (!Visible || @event is not InputEventKey key || !key.Pressed || key.Echo) {
            return;
        }

        if (key.Keycode == Key.Escape) {
            GetViewport().SetInputAsHandled();
            Cancelled?.Invoke();
        }
    }

    void AddButton(string label, Action action, bool primary = false) {
        if (_buttonBar == null) {
            return;
        }

        var button = new Button {
            Name = $"btn_{label.Replace(' ', '_').ToLowerInvariant()}",
            Text = label,
            CustomMinimumSize = new Vector2(primary ? 104f : 128f, primary ? 32f : 30f),
        };
        if (primary) {
            _primaryButtons.Add(label);
            ApplyPrimaryStyle(button);
        }

        button.Pressed += action;
        _buttonBar.AddChild(button);
        _buttons[label] = button;
    }

    /// <summary>
    /// Replaces the whole button bar with a per-type action set (the original dialogs differ:
    /// Road has OK / Use as defaults / Reset Stamps / Edit Signs / Cancel, Signs only Close).
    /// </summary>
    public void SetButtons(params (string Label, Action Action, bool Primary)[] buttons) {
        if (_buttonBar == null) {
            return;
        }

        foreach (Node child in _buttonBar.GetChildren()) {
            _buttonBar.RemoveChild(child);
            child.QueueFree();
        }

        _buttons.Clear();
        _primaryButtons.Clear();
        foreach ((string label, Action action, bool primary) in buttons) {
            AddButton(label, action, primary);
        }
    }

    /// <summary>Restores the default OK / Use as Default / Cancel bar.</summary>
    public void UseDefaultButtons() => SetButtons(
        (OkLabel, () => OkPressed?.Invoke(), true),
        (UseAsDefaultLabel, () => UseAsDefaultPressed?.Invoke(), false),
        (CancelLabel, () => Cancelled?.Invoke(), false));

    /// <summary>Adds one flat extra action button (Reset Stamps / Edit Signs / Close) to the bar.</summary>
    public Button? AddActionButton(string label, Action action, bool primary = false) {
        AddButton(label, action, primary);
        return GetButton(label);
    }

    /// <summary>
    /// Gives the primary action (OK) a filled accent background and white/larger text, so it reads as
    /// the confirm action instead of looking identical to "Use as Default" / "Cancel".
    /// </summary>
    static void ApplyPrimaryStyle(Button button) {
        button.AddThemeStyleboxOverride("normal", PrimaryStyleBox(PrimaryAccentColor));
        button.AddThemeStyleboxOverride("hover", PrimaryStyleBox(PrimaryAccentColor.Lightened(0.12f)));
        button.AddThemeStyleboxOverride("pressed", PrimaryStyleBox(PrimaryAccentColor.Darkened(0.18f)));
        button.AddThemeStyleboxOverride("disabled", PrimaryStyleBox(PrimaryAccentColor.Darkened(0.4f)));
        button.AddThemeStyleboxOverride("focus", PrimaryStyleBox(PrimaryAccentColor.Lightened(0.22f)));
        foreach (string state in new[] { "font_color", "font_hover_color", "font_pressed_color", "font_focus_color" }) {
            button.AddThemeColorOverride(state, Colors.White);
        }

        button.AddThemeFontSizeOverride("font_size", 15);
    }

    static StyleBoxFlat PrimaryStyleBox(Color color) => new() {
        BgColor = color,
        CornerRadiusTopLeft = 5,
        CornerRadiusTopRight = 5,
        CornerRadiusBottomLeft = 5,
        CornerRadiusBottomRight = 5,
        ContentMarginLeft = 18f,
        ContentMarginRight = 18f,
        ContentMarginTop = 5f,
        ContentMarginBottom = 5f,
    };

    // ------------------------------------------------------------------ open/close

    /// <summary>Clears the row list (keeps the status line and buttons).</summary>
    public void ResetRows(string title) {
        SetTitle(title);
        SetStatus("");
        _rowLabels.Clear();
        if (_rows == null) {
            return;
        }

        foreach (Node child in _rows.GetChildren()) {
            _rows.RemoveChild(child);
            child.QueueFree();
        }
    }

    /// <summary>Sets the title bar text.</summary>
    public void SetTitle(string title) => Title = title;

    /// <summary>Shows (and centres) the dialog, sizing it to the current schema rows.</summary>
    public void Open() {
        Visible = true;
        FitToContent();
        CallDeferred(nameof(FitToContent));
    }

    /// <summary>
    /// Sizes the window from the actual schema content (the scroll container does not propagate its
    /// children's minimum size, so the rows/status/button minimums are combined explicitly). Clamped to
    /// the viewport so the embedded dialog always stays inside the game window.
    /// </summary>
    void FitToContent() {
        if (!Visible) {
            return;
        }

        Vector2 rowsMinimum = _rows?.GetCombinedMinimumSize() ?? Vector2.Zero;
        Vector2 buttonsMinimum = _buttonBar?.GetCombinedMinimumSize() ?? Vector2.Zero;
        Vector2 statusMinimum = _status?.GetCombinedMinimumSize() ?? Vector2.Zero;
        float contentWidth = Mathf.Max(rowsMinimum.X, Mathf.Max(buttonsMinimum.X, statusMinimum.X));
        // column separation (2 × 8) + margins (2 × 12), with a little slack for the scrollbar/gutter.
        float contentHeight = rowsMinimum.Y + statusMinimum.Y + buttonsMinimum.Y + 40f;

        Vector2I viewport = GetTree()?.Root?.Size ?? new Vector2I(1280, 720);
        if (viewport.X <= 0 || viewport.Y <= 0) {
            viewport = new Vector2I(1280, 720);
        }

        int maxWidth = Mathf.Max(560, Mathf.FloorToInt(viewport.X * 0.92f));
        int maxHeight = Mathf.Max(380, Mathf.FloorToInt(viewport.Y * 0.92f));
        int width = Mathf.Clamp(Mathf.CeilToInt(contentWidth) + 56, 560, Mathf.Min(1680, maxWidth));
        int height = Mathf.Clamp(Mathf.CeilToInt(contentHeight), 380, Mathf.Min(1000, maxHeight));
        var size = new Vector2I(width, height);
        if (Size != size) {
            Size = size;
            MinSize = new Vector2I(520, 360);
        }

        PopupCentered(size);
    }

    /// <summary>Hides the dialog without emitting <see cref="Cancelled"/>.</summary>
    public void CloseSilently() => Hide();

    /// <summary>Hides the dialog as if the user pressed Cancel (the caller usually handles the event).</summary>
    public void CloseAsCancel() => Cancelled?.Invoke();

    public void SetStatus(string text) {
        if (_status != null) {
            _status.Text = text;
        }
    }

    // ------------------------------------------------------------------ row builders

    /// <summary>Adds a row with three editable float boxes (Position/Rotation/Scale style, 5 decimals).</summary>
    public LineEdit[] AddTripleRow(string label, IReadOnlyList<float> values, int decimals = 5) =>
        AddTripleRow(_rows!, label, values, decimals);

    public LineEdit[] AddTripleRow(VBoxContainer parent, string label, IReadOnlyList<float> values, int decimals = 5) {
        HBoxContainer row = NewRow(parent, label);
        var edits = new LineEdit[3];
        for (int i = 0; i < 3; i++) {
            var edit = new LineEdit {
                Name = $"{label.Replace(' ', '_').ToLowerInvariant()}_{i}",
                Text = (i < values.Count ? values[i] : 0f).ToString("F" + decimals, CultureInfo.InvariantCulture),
                CustomMinimumSize = new Vector2(86f, 26f),
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            };
            row.AddChild(edit);
            edits[i] = edit;
        }

        return edits;
    }

    /// <summary>Adds a dropdown row; <paramref name="options"/> are (display text, value) pairs.</summary>
    public OptionButton AddComboRow(string label, IReadOnlyList<(string Text, int Value)> options, int selectedValue) =>
        AddComboRow(_rows!, label, options, selectedValue);

    public OptionButton AddComboRow(VBoxContainer parent, string label, IReadOnlyList<(string Text, int Value)> options,
        int selectedValue) {
        HBoxContainer row = NewRow(parent, label);
        var combo = new OptionButton {
            Name = label.Replace(' ', '_').ToLowerInvariant(),
            CustomMinimumSize = new Vector2(320f, 28f),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        for (int i = 0; i < options.Count; i++) {
            combo.AddItem(options[i].Text, options[i].Value);
            if (options[i].Value == selectedValue) {
                combo.Select(i);
            }
        }

        row.AddChild(combo);
        return combo;
    }

    /// <summary>Adds a read-only text row (placeholders / "not implemented" messages).</summary>
    public Label AddTextRow(string label, string text) => AddTextRow(_rows!, label, text);

    /// <summary>Adds a read-only text row into a column/group (see <see cref="AddColumns"/>).</summary>
    public Label AddTextRow(VBoxContainer parent, string label, string text) {
        HBoxContainer row = NewRow(parent, label);
        var value = new Label {
            Name = label.Replace(' ', '_').ToLowerInvariant(),
            Text = text,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        };
        value.AddThemeFontSizeOverride("font_size", 13);
        value.AddThemeColorOverride("font_color", new Color(1f, 0.85f, 0.5f));
        row.AddChild(value);
        return value;
    }

    /// <summary>Adds an editable single-line text row (Misc Item Name, Unique ID, …).</summary>
    public LineEdit AddTextFieldRow(string label, string text) => AddTextFieldRow(_rows!, label, text);

    /// <summary>Adds an editable single-line text row into a column/group.</summary>
    public LineEdit AddTextFieldRow(VBoxContainer parent, string label, string text) {
        HBoxContainer row = NewRow(parent, label);
        var edit = new LineEdit {
            Name = label.Replace(' ', '_').ToLowerInvariant(),
            Text = text,
            CustomMinimumSize = new Vector2(240f, 26f),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        row.AddChild(edit);
        return edit;
    }

    /// <summary>
    /// Adds a read-only list row (the BusStop dialog's "Used in:" mission list). No Add/Remove
    /// buttons and no selection-driven behaviour — callers only display the lines.
    /// </summary>
    public ItemList AddReadOnlyListRow(string label, IReadOnlyList<string> lines, float height = 120f) {
        HBoxContainer row = NewRow(_rows!, label, 60f);
        var list = new ItemList {
            Name = label.Replace(' ', '_').ToLowerInvariant(),
            CustomMinimumSize = new Vector2(360f, height),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        foreach (string line in lines) {
            list.AddItem(line);
        }

        row.AddChild(list);
        return list;
    }

    /// <summary>
    /// Adds a titled sub-group (the Buildings dialog's "First Building" box) and returns the
    /// container that subsequent <c>(parent, …)</c> row overloads should be added to.
    /// </summary>
    public VBoxContainer AddGroupRow(string title) {
        var group = new VBoxContainer { Name = $"group_{_rowLabels.Count}" };
        group.AddThemeConstantOverride("separation", 6);
        if (!string.IsNullOrEmpty(title)) {
            var header = new Label { Text = title };
            header.AddThemeFontSizeOverride("font_size", 14);
            header.AddThemeColorOverride("font_color", new Color(0.85f, 0.9f, 1f));
            group.AddChild(header);
        }

        _rows!.AddChild(group);
        _rowLabels.Add("group:" + title);
        return group;
    }

    // ------------------------------------------------------------------ extended row builders (Road/Prefab/Signs)

    /// <summary>Adds a labelled checkbox row.</summary>
    public CheckBox AddCheckRow(string label, bool value) => AddCheckRow(_rows!, label, value);

    public CheckBox AddCheckRow(VBoxContainer parent, string label, bool value) {
        HBoxContainer row = NewRow(parent, label);
        var check = new CheckBox {
            Name = label.Replace(' ', '_').ToLowerInvariant(),
            ButtonPressed = value,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        row.AddChild(check);
        return check;
    }

    /// <summary>
    /// Adds a border-less grid of checkboxes (the original dialogs place 3–4 flags per row without
    /// individual labels). The caller maps checkbox order → flag bits.
    /// </summary>
    public CheckBox[] AddCheckGrid(IReadOnlyList<(string Text, uint Value)> options, uint flags, int columns = 3) {
        var checks = new CheckBox[options.Count];
        int index = 0;
        while (index < options.Count) {
            var row = new HBoxContainer { Name = $"checkgrid_{_rowLabels.Count}" };
            row.AddThemeConstantOverride("separation", 12);
            for (int i = 0; i < columns && index < options.Count; i++, index++) {
                var check = new CheckBox {
                    Name = $"check_{index}",
                    Text = options[index].Text,
                    ButtonPressed = (flags & options[index].Value) != 0,
                    SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                };
                row.AddChild(check);
                checks[index] = check;
            }

            _rows!.AddChild(row);
        }

        _rowLabels.Add("checkgrid");
        return checks;
    }

    /// <summary>
    /// Adds one radio group (exclusive checkboxes bound by a <see cref="ButtonGroup"/>).
    /// Returns the boxes in option order; the caller maps index → value.
    /// </summary>
    public CheckBox[] AddRadioRow(string label, IReadOnlyList<(string Text, int Value)> options, int selectedValue) =>
        AddRadioRow(_rows!, label, options, selectedValue);

    public CheckBox[] AddRadioRow(VBoxContainer parent, string label, IReadOnlyList<(string Text, int Value)> options,
        int selectedValue, bool vertical = false) {
        HBoxContainer row = NewRow(parent, label);
        row.AddThemeConstantOverride("separation", 10);
        var group = new ButtonGroup();
        var boxes = new CheckBox[options.Count];
        for (int i = 0; i < options.Count; i++) {
            var check = new CheckBox {
                Name = $"{label.Replace(' ', '_').ToLowerInvariant()}_{i}",
                Text = options[i].Text,
                ButtonGroup = group,
                ButtonPressed = options[i].Value == selectedValue,
                SizeFlagsHorizontal = vertical ? Control.SizeFlags.Fill : Control.SizeFlags.ExpandFill,
            };
            row.AddChild(check);
            boxes[i] = check;
        }

        return boxes;
    }

    /// <summary>Adds a single editable number row (float; <paramref name="decimals"/> controls display).</summary>
    public LineEdit AddNumberRow(string label, float value, int decimals = 3) =>
        AddNumberRow(_rows!, label, value, decimals);

    public LineEdit AddNumberRow(VBoxContainer parent, string label, float value, int decimals = 3) {
        HBoxContainer row = NewRow(parent, label);
        var edit = new LineEdit {
            Name = label.Replace(' ', '_').ToLowerInvariant(),
            Text = value.ToString("F" + decimals, CultureInfo.InvariantCulture),
            CustomMinimumSize = new Vector2(110f, 26f),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        row.AddChild(edit);
        return edit;
    }

    /// <summary>
    /// Splits the remaining rows into labelled side-by-side columns (the Road dialog's Left/Right
    /// groups). Rows are added to the returned containers with the container overloads.
    /// </summary>
    public VBoxContainer[] AddColumns(params string[] titles) {
        var host = new HBoxContainer { Name = $"columns_{_rowLabels.Count}" };
        host.AddThemeConstantOverride("separation", 16);
        host.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _rows!.AddChild(host);
        _rowLabels.Add("columns:" + string.Join("/", titles));

        var columns = new VBoxContainer[titles.Length];
        for (int i = 0; i < titles.Length; i++) {
            var column = new VBoxContainer {
                Name = $"column_{i}",
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            };
            column.AddThemeConstantOverride("separation", 6);
            if (!string.IsNullOrEmpty(titles[i])) {
                var header = new Label { Text = titles[i] };
                header.AddThemeFontSizeOverride("font_size", 14);
                header.AddThemeColorOverride("font_color", new Color(0.85f, 0.9f, 1f));
                column.AddChild(header);
            }

            host.AddChild(column);
            columns[i] = column;
        }

        return columns;
    }

    /// <summary>
    /// Adds a list pane (Signs dialog): label + <see cref="ItemList"/> + Add/Remove buttons.
    /// The caller owns list selection and the button callbacks.
    /// </summary>
    public ItemList AddListPane(string label, IReadOnlyList<string> items, Action? onAdd, Action? onRemove) {
        HBoxContainer row = NewRow(_rows!, label, 60f);
        var list = new ItemList {
            Name = label.Replace(' ', '_').ToLowerInvariant(),
            CustomMinimumSize = new Vector2(180f, 180f),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
        };
        foreach (string item in items) {
            list.AddItem(item);
        }

        row.AddChild(list);

        var side = new VBoxContainer { Name = "list_actions" };
        side.AddThemeConstantOverride("separation", 6);
        var add = new Button { Name = "btn_add", Text = "Add", CustomMinimumSize = new Vector2(92f, 28f) };
        var remove = new Button { Name = "btn_remove", Text = "Remove", CustomMinimumSize = new Vector2(92f, 28f) };
        if (onAdd != null) {
            add.Pressed += onAdd;
        }

        if (onRemove != null) {
            remove.Pressed += onRemove;
        }

        _buttons["Add"] = add;
        _buttons["Remove"] = remove;
        side.AddChild(add);
        side.AddChild(remove);
        row.AddChild(side);
        return list;
    }

    HBoxContainer NewRow(string label) => NewRow(_rows!, label);

    HBoxContainer NewRow(VBoxContainer parent, string label, float labelWidth = 120f) {
        var row = new HBoxContainer { Name = $"row_{_rowLabels.Count}" };
        row.AddThemeConstantOverride("separation", 8);

        var name = new Label {
            Text = label,
            CustomMinimumSize = new Vector2(labelWidth, 0f),
            VerticalAlignment = VerticalAlignment.Center,
        };
        row.AddChild(name);
        parent.AddChild(row);
        _rowLabels.Add(label);
        return row;
    }

    /// <summary>Presses a button by its English label (self-test/diagnostics).</summary>
    public bool PressButton(string label) {
        if (!_buttons.TryGetValue(label, out Button? button)) {
            return false;
        }

        button.EmitSignal(BaseButton.SignalName.Pressed);
        return true;
    }
}
