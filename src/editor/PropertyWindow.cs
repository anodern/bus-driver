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
    /// Sizes the window from the actual theme minimums of the schema rows (long model paths / three
    /// float boxes per row can exceed the nominal dialog width). Deferred so containers have laid out.
    /// </summary>
    void FitToContent() {
        if (!Visible) {
            return;
        }

        Vector2 minimum = GetContentsMinimumSize();
        int width = Mathf.Clamp(Mathf.CeilToInt(minimum.X) + 36, 560, 1040);
        int height = Mathf.Clamp(Mathf.CeilToInt(minimum.Y) + 36, 380, 960);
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
    public LineEdit[] AddTripleRow(string label, IReadOnlyList<float> values, int decimals = 5) {
        HBoxContainer row = NewRow(label);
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
    public OptionButton AddComboRow(string label, IReadOnlyList<(string Text, int Value)> options, int selectedValue) {
        HBoxContainer row = NewRow(label);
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
    public Label AddTextRow(string label, string text) {
        HBoxContainer row = NewRow(label);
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

    HBoxContainer NewRow(string label) {
        var row = new HBoxContainer { Name = $"row_{_rowLabels.Count}" };
        row.AddThemeConstantOverride("separation", 8);

        var name = new Label {
            Text = label,
            CustomMinimumSize = new Vector2(120f, 0f),
            VerticalAlignment = VerticalAlignment.Center,
        };
        row.AddChild(name);
        _rows!.AddChild(row);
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
