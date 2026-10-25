using BusDriver.Core.Terminal;
using Godot;

namespace BusDriver.ConsoleUI;

/// <summary>
/// The top-of-screen log strip (original <c>minicon.sii</c> / window <c>minicon:system_03</c>).
///
/// <para>Original geometry: the window occupies the top 100 px of the 864-high virtual screen with a
/// 46 px log area, i.e. ≈89 px / ≈41 px on the 1024×768 design screen; roughly 5 rows of the 8×9
/// font are visible. It is only created/shown by the console controller when <c>g_console != 0</c>,
/// i.e. when the full console window object exists, and it is hidden while the full console is open.
/// It has no background of its own in the original and shows the same log ring as the panel.</para>
/// </summary>
public partial class ConsoleMiniBar : Control {
    public const float HeightRatio = 88.9f / 768f;
    public const float TextHeightRatio = 40.9f / 768f;
    public const int VisibleLines = 5;

    ConsoleLogView _logView = null!;
    bool _built;

    /// <summary>Session providing the log; assigned before the node enters the tree.</summary>
    public ConsoleSession? Session;

    public ConsoleLogView LogView => _logView;

    public override void _Ready() {
        Visible = false;
        MouseFilter = MouseFilterEnum.Ignore;
        ClipContents = true;
        AnchorLeft = 0f;
        AnchorRight = 1f;
        AnchorTop = 0f;
        AnchorBottom = 0f;

        _logView = new ConsoleLogView {
            Name = "ConsoleMiniLogView",
            Session = Session,
            MaxVisibleLines = VisibleLines,
        };
        AddChild(_logView);

        GetViewport().SizeChanged += Relayout;
        Relayout();
        _built = true;
    }

    public override void _ExitTree() {
        Viewport? viewport = GetViewport();
        if (viewport != null) {
            viewport.SizeChanged -= Relayout;
        }
    }

    /// <summary>Recomputes the strip/text-area heights from the viewport size.</summary>
    public void Relayout() {
        if (!IsInsideTree()) {
            return;
        }
        Vector2 viewport = GetViewportRect().Size;
        if (viewport.X <= 0f || viewport.Y <= 0f) {
            return;
        }
        float height = Mathf.Max(1f, Mathf.Round(viewport.Y * HeightRatio));
        float textHeight = Mathf.Max(6f, Mathf.Round(viewport.Y * TextHeightRatio));

        OffsetLeft = 0f;
        OffsetRight = 0f;
        OffsetTop = 0f;
        OffsetBottom = height;

        _logView.AnchorLeft = 0f;
        _logView.AnchorRight = 1f;
        _logView.AnchorTop = 0f;
        _logView.AnchorBottom = 0f;
        _logView.OffsetLeft = 0f;
        _logView.OffsetRight = 0f;
        _logView.OffsetTop = 0f;
        _logView.OffsetBottom = textHeight;

        _logView.SetLineHeight(ConsoleBitmapFont.LineHeightPixels(viewport.Y));
        _logView.QueueRedraw();
    }

    /// <summary>Reloads font resources after <c>g_ui_recache</c>.</summary>
    public void Rebuild() {
        if (!_built) {
            return;
        }
        _logView.ReloadFont();
        Relayout();
    }
}
