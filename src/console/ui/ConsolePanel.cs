using System;
using BusDriver.Core.Terminal;
using Godot;

namespace BusDriver.ConsoleUI;

/// <summary>
/// The full console panel (original <c>console.sii</c> / window <c>console:system_02</c>).
///
/// <para>Layout derived from the 1152×864 <c>.sii</c> coordinates onto the 1024×768 design screen
/// (recon §6.1/§6.4): panel height = viewportHeight·331/768, input row height =
/// viewportHeight·17.8/768, version column width = viewportWidth·161/1152, log area fills the
/// remainder. Anchored to the top edge and the full width, recomputed on viewport resize.</para>
///
/// <para>Built entirely in code (no <c>.tscn</c> resources), matching the other debug HUDs. Hidden
/// until <see cref="SetOpen"/>; the input row keeps focus while open.</para>
/// </summary>
public partial class ConsolePanel : Control {
    public const int DesignWidth = 1024;
    public const int DesignHeight = 768;
    public const float PanelHeightRatio = 331f / 768f;
    public const float InputHeightRatio = 17.8f / 768f;
    public const float VersionWidthRatio = 161f / 1152f;

    ConsoleBackground _background = null!;
    ConsoleLogView _logView = null!;
    ConsoleInputLine _inputLine = null!;
    Label _versionLabel = null!;
    bool _built;

    /// <summary>Session providing the log/cvars/history; assigned before the node enters the tree.</summary>
    public ConsoleSession? Session;

    /// <summary>Autoload that owns this panel; assigned before the node enters the tree.</summary>
    public DebugConsole? Console;

    public ConsoleLogView LogView => _logView;
    public ConsoleInputLine InputLine => _inputLine;
    public bool InputHasFocus => _inputLine != null && _inputLine.InputHasFocus();

    public override void _Ready() {
        Visible = false;
        MouseFilter = MouseFilterEnum.Stop;
        ClipContents = true;
        AnchorLeft = 0f;
        AnchorRight = 1f;
        AnchorTop = 0f;
        AnchorBottom = 0f;

        _background = new ConsoleBackground { Name = "ConsoleBackground" };
        AddChild(_background);

        _logView = new ConsoleLogView { Name = "ConsoleLogView", Session = Session };
        AddChild(_logView);

        _inputLine = new ConsoleInputLine { Name = "ConsoleInputLine", Session = Session };
        _inputLine.Submitted += OnSubmitted;
        _inputLine.CloseRequested += OnCloseRequested;
        _inputLine.ScrollRequested += OnScrollRequested;
        AddChild(_inputLine);

        _versionLabel = new Label {
            Name = "ConsoleVersion",
            Text = VersionText(),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
            ClipText = true,
        };
        _versionLabel.AddThemeColorOverride("font_color", new Color(0.78f, 0.78f, 0.78f));
        AddChild(_versionLabel);

        Viewport? viewportNode = GetViewport();
        if (viewportNode != null) {
            viewportNode.SizeChanged += Relayout;
        }
        _built = true;
        // During autoload _Ready the window/viewport may still be 0-sized; the SizeChanged signal
        // would then be connected too late. Relayout again on the next idle frame once the real
        // viewport is known.
        CallDeferred(nameof(Relayout));
    }

    public override void _ExitTree() {
        Viewport? viewport = GetViewport();
        if (viewport != null) {
            viewport.SizeChanged -= Relayout;
        }
    }

    string VersionText() => "ver. " + (Session?.Host.VersionString ?? "");

    void OnSubmitted(string line) {
        if (Session == null) {
            return;
        }
        _logView.ResetScroll();
        Session.Execute(line, ConsoleSource.Console);
        _logView.QueueRedraw();
    }

    void OnCloseRequested() => Console?.Close();

    void OnScrollRequested(int direction, int rows) {
        _logView.ScrollPage(direction, rows);
    }

    /// <summary>Recomputes all anchors/offsets and the font pixel height from the viewport size.</summary>
    public void Relayout() {
        if (!_built) {
            return;
        }
        Vector2 viewport = GetViewportRect().Size;
        if (viewport.X <= 0f || viewport.Y <= 0f) {
            return;
        }

        float panelHeight = Mathf.Max(1f, Mathf.Round(viewport.Y * PanelHeightRatio));
        float inputHeight = Mathf.Max(9f, Mathf.Round(viewport.Y * InputHeightRatio));
        float versionWidth = Mathf.Max(1f, Mathf.Round(viewport.X * VersionWidthRatio));
        float logHeight = Mathf.Max(1f, panelHeight - inputHeight);

        OffsetLeft = 0f;
        OffsetRight = 0f;
        OffsetTop = 0f;
        OffsetBottom = panelHeight;

        _background.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        _logView.AnchorLeft = 0f;
        _logView.AnchorRight = 1f;
        _logView.AnchorTop = 0f;
        _logView.AnchorBottom = 0f;
        _logView.OffsetLeft = 0f;
        _logView.OffsetRight = 0f;
        _logView.OffsetTop = 0f;
        _logView.OffsetBottom = logHeight;

        _inputLine.AnchorLeft = 0f;
        _inputLine.AnchorRight = 1f;
        _inputLine.AnchorTop = 0f;
        _inputLine.AnchorBottom = 0f;
        _inputLine.OffsetLeft = 0f;
        _inputLine.OffsetRight = -versionWidth;
        _inputLine.OffsetTop = logHeight;
        _inputLine.OffsetBottom = panelHeight;

        _versionLabel.AnchorLeft = 1f;
        _versionLabel.AnchorRight = 1f;
        _versionLabel.AnchorTop = 0f;
        _versionLabel.AnchorBottom = 0f;
        _versionLabel.OffsetLeft = -versionWidth;
        _versionLabel.OffsetRight = 0f;
        _versionLabel.OffsetTop = logHeight;
        _versionLabel.OffsetBottom = panelHeight;

        int lineHeight = ConsoleBitmapFont.LineHeightPixels(viewport.Y);
        _logView.SetLineHeight(lineHeight);
        // The hand-built runtime FontFile does not rasterise in Godot 4.8's TextServer (verified by
        // capture), so the input/version rows use the engine theme font for guaranteed legibility.
        // The bitmap glyph path stays in ConsoleBitmapFont for the log/minicon (manual drawing) and
        // can be re-enabled for these two widgets with BUSDRIVER_CONSOLE_BITMAP_UI_FONT=1 if a
        // future engine build starts rendering the manual font caches.
        Font? font = System.Environment.GetEnvironmentVariable("BUSDRIVER_CONSOLE_BITMAP_UI_FONT") == "1"
            ? ConsoleBitmapFont.GetFont(viewport.Y)
            : null;
        _inputLine.ApplyFont(font, lineHeight);
        if (font != null) {
            _versionLabel.AddThemeFontOverride("font", font);
        } else {
            _versionLabel.RemoveThemeFontOverride("font");
        }
        _versionLabel.AddThemeFontSizeOverride("font_size", lineHeight);

        _logView.QueueRedraw();
        _background.QueueRedraw();
  }

    /// <summary>Shows/hides the panel; when opening the input line takes focus (original input lock).</summary>
    public void SetOpen(bool open) {
        if (open) {
            // Robust against a zero-sized viewport during autoload initialisation: recompute the
            // layout before showing so the panel is never stuck at height 0.
            Relayout();
        }
        Visible = open;
        if (open) {
            _logView.ResetScroll();
            _versionLabel.Text = VersionText();
            _inputLine.GrabFocus();
            _inputLine.QueueRedraw();
        } else {
            _inputLine.ReleaseFocus();
        }
    }

    /// <summary>Rebuilds font/background resources and the version row (used by <c>g_ui_recache</c>).</summary>
    public void Rebuild() {
        if (!_built) {
            return;
        }
        _background.Reload();
        _logView.ReloadFont();
        _versionLabel.Text = VersionText();
        Relayout();
        QueueRedraw();
    }
}
