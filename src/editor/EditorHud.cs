using System;
using System.Collections.Generic;
using System.Linq;
using Godot;

namespace BusDriver.Editor;

/// <summary>
/// Bottom editor HUD (E4a), laid out from the original 1024×768
/// <c>base/ui/editor/editorhud.esc</c> toolbar:
///
/// <code>
/// ┌──────────────────────────────────────────────────────────────────────────────┐
/// │ Save Map    Run Map    Settings        [ x , z ]     Grid          [ .. ]     │
/// │ Load Map    Build Map  Help            status line   Current Item  [ .. ]     │
/// │ New Map     Set Def.   Quit                          Current Mode  [ .. ]     │
/// └──────────────────────────────────────────────────────────────────────────────┘
/// </code>
///
/// <para>English labels are taken verbatim from <c>editorhud.esc</c>
/// (<c>New Map/Load Map/Save Map</c>, <c>Set Defaults/Build Map/Run Map</c>,
/// <c>Quit/Help/Settings</c>, <c>Grid</c>, <c>Current Item Type</c>, <c>Current Edit Mode</c>);
/// the Chinese localisation of <c>editorhud.sii</c> is intentionally not used (E5).</para>
///
/// <para>The bar is anchored to the bottom edge, 84 px tall at the 1024×768 baseline, and positions
/// are scaled from the original pixel coordinates. Background is a dark-blue translucent colour.
/// Save/Quit/Help/Set Defaults are wired; the other buttons print a placeholder line for E5.</para>
/// </summary>
public partial class EditorHud : Control {
    public const float BaselineWidth = 1024f;
    public const float BaselineHeight = 768f;
    public const float BarHeight = 84f;

    /// <summary>Button rectangles in the original 1024×768 toolbar space (x0, y0, x1, y1).</summary>
    static readonly (string Label, int Id, float X0, float Y0, float X1, float Y1)[] ButtonLayout = [
        ("Save Map", 30, 7f, 0f, 135f, 28f),
        ("Load Map", 20, 7f, 28f, 135f, 56f),
        ("New Map", 10, 7f, 56f, 135f, 84f),
        ("Run Map", 40, 145f, 0f, 273f, 28f),
        ("Build Map", 35, 145f, 28f, 273f, 56f),
        ("Set Defaults", 40, 145f, 56f, 273f, 84f),
        ("Settings", 80, 283f, 0f, 411f, 28f),
        ("Help", 60, 283f, 28f, 411f, 56f),
        ("Quit", 70, 283f, 56f, 411f, 84f),
    ];

    readonly Dictionary<string, Button> _buttons = [];
    ColorRect? _background;
    Label? _coordinateLabel;
    Label? _statusLabel;
    Label? _gridValue;
    Label? _itemTypeValue;
    Label? _editModeValue;
    PanelContainer? _helpPanel;
    Label? _helpLabel;

    /// <summary>Controller used by the wired buttons (set right after construction).</summary>
    public MapEditorController? Controller { get; set; }

    public bool HelpVisible => _helpPanel?.Visible == true;

    public bool HasControls => _buttons.Count == ButtonLayout.Length
        && _coordinateLabel != null
        && _gridValue != null
        && _itemTypeValue != null
        && _editModeValue != null;

    public int ButtonCount => _buttons.Count;

    public IReadOnlyList<string> ButtonLabels => _buttons.Keys.ToArray();

    public string CoordinateText => _coordinateLabel?.Text ?? "";

    public string StatusText => _statusLabel?.Text ?? "";

    public string GridText => _gridValue?.Text ?? "";

    public string ItemTypeText => _itemTypeValue?.Text ?? "";

    public string EditModeText => _editModeValue?.Text ?? "";

    public override void _Ready() {
        MouseFilter = MouseFilterEnum.Ignore;
        SetAnchorsPreset(LayoutPreset.BottomWide);
        BuildControls();
        Relayout();
        GetViewport().SizeChanged += Relayout;
    }

    public override void _ExitTree() {
        Viewport? viewport = GetViewport();
        if (viewport != null) {
            viewport.SizeChanged -= Relayout;
        }
    }

    void BuildControls() {
        _background = new ColorRect {
            Name = "hud_background",
            Color = new Color(0.05f, 0.09f, 0.3f, 0.78f),
            MouseFilter = MouseFilterEnum.Stop,
        };
        AddChild(_background);

        foreach ((string label, int id, float x0, float y0, float x1, float y1) in ButtonLayout) {
            var button = new Button {
                Name = $"btn_{label.Replace(' ', '_').ToLowerInvariant()}",
                Text = label,
                FocusMode = FocusModeEnum.None,
            };
            button.Pressed += () => OnButtonPressed(label, id);
            AddChild(button);
            _buttons[label] = button;
            _ = (x0, y0, x1, y1);
        }

        _coordinateLabel = MakeLabel("[ 0 , 0 ]", 20, new Color(1f, 1f, 1f));
        _coordinateLabel.Name = "hud_coordinates";
        _statusLabel = MakeLabel("", 12, new Color(0.85f, 0.9f, 1f, 0.85f));
        _statusLabel.Name = "hud_status";

        _gridValue = MakeLabel("100 cm", 13, new Color(1f, 1f, 0.6f));
        _gridValue.Name = "hud_grid_value";
        _itemTypeValue = MakeLabel("None", 13, Colors.White);
        _itemTypeValue.Name = "hud_item_type_value";
        _editModeValue = MakeLabel("None", 13, Colors.White);
        _editModeValue.Name = "hud_edit_mode_value";

        _gridTitle = MakeLabel("Grid", 13, new Color(0.19f, 1f, 1f));
        _itemTypeTitle = MakeLabel("Current Item Type", 13, new Color(0.19f, 1f, 1f));
        _editModeTitle = MakeLabel("Current Edit Mode", 13, new Color(0.19f, 1f, 1f));
        _gridTitle.Name = "hud_grid_title";
        _itemTypeTitle.Name = "hud_item_type_title";
        _editModeTitle.Name = "hud_edit_mode_title";

        _helpPanel = new PanelContainer {
            Name = "hud_help_panel",
            Visible = false,
        };
        _helpLabel = new Label {
            Name = "hud_help_label",
            Text = "Editor Help (placeholder)\n\nLMB select pin · RMB drag pan · wheel / PgUp / PgDn zoom (V7)\n" +
                   "Arrows nudge · S start · C camera · V goto-camera · Ctrl+S save · Ctrl+Z/Y undo/redo · R reload",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _helpLabel.AddThemeFontSizeOverride("font_size", 14);
        _helpPanel.AddChild(_helpLabel);
        AddChild(_helpPanel);
    }

    Label MakeLabel(string text, int fontSize, Color color) {
        var label = new Label {
            Text = text,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        label.AddThemeFontSizeOverride("font_size", fontSize);
        label.AddThemeColorOverride("font_color", color);
        label.AddThemeColorOverride("font_outline_color", new Color(0f, 0f, 0f, 0.85f));
        label.AddThemeConstantOverride("outline_size", 4);
        AddChild(label);
        return label;
    }

    /// <summary>Recomputes pixel positions from the original 1024×768 toolbar geometry.</summary>
    public void Relayout() {
        Vector2 viewport = GetViewport().GetVisibleRect().Size;
        if (viewport.X <= 0f || viewport.Y <= 0f) {
            return;
        }

        float scaleX = viewport.X / BaselineWidth;
        float scaleY = Mathf.Clamp(BarHeight * (viewport.Y / BaselineHeight) / BarHeight, 1f, 2.2f);
        float barHeight = BarHeight * scaleY;
        Position = new Vector2(0f, viewport.Y - barHeight);
        Size = new Vector2(viewport.X, barHeight);

        if (_background != null) {
            _background.Position = Vector2.Zero;
            _background.Size = Size;
        }

        int font = Mathf.Max(9, Mathf.RoundToInt(13f * scaleY));
        foreach ((string label, int _, float x0, float y0, float x1, float y1) in ButtonLayout) {
            if (!_buttons.TryGetValue(label, out Button? button)) {
                continue;
            }

            button.Position = new Vector2(x0 * scaleX, y0 * scaleY);
            button.Size = new Vector2((x1 - x0) * scaleX, (y1 - y0) * scaleY);
            button.AddThemeFontSizeOverride("font_size", font);
        }

        // Coordinate + status (centre of the bar) and the three right-hand label/value rows, using
        // the original editorhud.esc pixel coordinates.
        Place(_coordinateLabel, 431f, 0f, 713f, 28f, scaleX, scaleY);
        Place(_statusLabel, 427f, 28f, 715f, 56f, scaleX, scaleY);
        Place(_gridTitle, 739f, 0f, 889f, 24f, scaleX, scaleY);
        Place(_itemTypeTitle, 739f, 26f, 889f, 50f, scaleX, scaleY);
        Place(_editModeTitle, 739f, 52f, 889f, 76f, scaleX, scaleY);
        Place(_gridValue, 891f, 0f, 1011f, 24f, scaleX, scaleY);
        Place(_itemTypeValue, 891f, 26f, 1011f, 50f, scaleX, scaleY);
        Place(_editModeValue, 891f, 52f, 1011f, 76f, scaleX, scaleY);

        if (_helpPanel != null) {
            float helpWidth = 520f * scaleX;
            float helpHeight = 150f * scaleY;
            _helpPanel.Position = new Vector2((viewport.X - helpWidth) * 0.5f, viewport.Y - barHeight - helpHeight - 8f);
            _helpPanel.Size = new Vector2(helpWidth, helpHeight);
        }
    }

    Label? _gridTitle;
    Label? _itemTypeTitle;
    Label? _editModeTitle;

    static void Place(Label? label, float x0, float y0, float x1, float y1, float scaleX, float scaleY) {
        if (label == null) {
            return;
        }

        label.Position = new Vector2(x0 * scaleX, y0 * scaleY);
        label.Size = new Vector2((x1 - x0) * scaleX, (y1 - y0) * scaleY);
    }

    // ------------------------------------------------------------------ state

    /// <summary>Refreshes coordinate/status/type/grid values (called from the controller each frame).</summary>
    public void Refresh(Vector3 coordinate, string status, string editMode, string itemType, float gridStepMetres) {
        if (_coordinateLabel != null) {
            _coordinateLabel.Text = $"[ {coordinate.X:0.0} , {coordinate.Z:0.0} ]";
        }

        if (_statusLabel != null) {
            _statusLabel.Text = status;
        }

        if (_editModeValue != null) {
            _editModeValue.Text = editMode;
        }

        if (_itemTypeValue != null) {
            _itemTypeValue.Text = itemType;
        }

        if (_gridValue != null) {
            _gridValue.Text = $"{gridStepMetres * 100f:0} cm";
        }
    }

    public void SetStatus(string text) {
        if (_statusLabel != null) {
            _statusLabel.Text = text;
        }
    }

    void OnButtonPressed(string label, int id) {
        GD.Print($"[map-editor] HUD button '{label}' (id={id})");
        switch (label) {
            case "Save Map":
                if (Controller != null && Controller.SaveMap(out string saveMessage)) {
                    SetStatus(saveMessage);
                } else if (Controller != null) {
                    SetStatus(Controller.LastMessage);
                }

                break;
            case "Quit":
                GetTree().Quit();
                break;
            case "Help":
                ToggleHelp();
                break;
            case "Set Defaults":
                Controller?.SetStatus("[hud] Set Defaults: placeholder (E5)", true);
                break;
            default:
                Controller?.SetStatus($"[hud] {label}: placeholder (E5)", true);
                break;
        }
    }

    /// <summary>Shows/hides the help placeholder (Help button).</summary>
    public bool ToggleHelp() {
        if (_helpPanel == null) {
            return false;
        }

        _helpPanel.Visible = !_helpPanel.Visible;
        return _helpPanel.Visible;
    }

    /// <summary>Selects a button by its English label (self-test/diagnostics).</summary>
    public bool PressButton(string label) {
        if (!_buttons.TryGetValue(label, out Button? button)) {
            return false;
        }

        button.EmitSignal(BaseButton.SignalName.Pressed);
        return true;
    }
}
