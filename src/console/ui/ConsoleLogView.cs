using System;
using System.Collections.Generic;
using BusDriver.Core.Terminal;
using Godot;

namespace BusDriver.ConsoleUI;

/// <summary>
/// Log area of the debug console: renders the session log ring with the newest line at the bottom
/// and older lines above it, clipped to the panel area.
///
/// <para>Original behaviour (<c>ui::logview</c>): the 256-line engine log ring is drawn newest-first
/// from the bottom, the <c>.sii</c> log area is 352 px ≈ 39 lines of the 8×9 bitmap font, and the
/// view rebuilds at most every 0.05 s (20 Hz, recon §6.5). When the view is scrolled back the first
/// visible row shows <c>**** more ****</c>. PageUp/PageDown scrolls the view (2 rows/default, 5 with
/// Shift, a full page with Ctrl/Alt).</para>
///
/// <para>Drawing uses <see cref="ConsoleBitmapFont"/> glyphs directly when the game-data font is
/// available and falls back to <see cref="ThemeDB.FallbackFont"/> otherwise, so the console works
/// headless and without <c>base/</c>.</para>
/// </summary>
public partial class ConsoleLogView : Control {
    const double RedrawInterval = 0.05;

    static readonly Color NormalColor = new(0.87f, 0.87f, 0.87f);
    static readonly Color EchoColor = new(1f, 1f, 1f);
    static readonly Color ErrorColor = new(1f, 0.47f, 0.42f);
    static readonly Color MoreColor = new(0.82f, 0.82f, 0.55f);

    readonly List<ConsoleLine> _snapshot = new();

    float _scrollCurrent;
    float _scrollTarget;
    double _sinceRedraw;
    int _lastRevision = -1;
    bool _fontChecked;

    /// <summary>Session whose log is rendered; assigned before the node enters the tree.</summary>
    public ConsoleSession? Session;

    /// <summary>0 = fill the control height, otherwise cap the number of rows (minicon uses 5).</summary>
    public int MaxVisibleLines;

    /// <summary>Row height in pixels (set from the viewport scale by the owning panel).</summary>
    public int LineHeight = 9;

    /// <summary>Rows scrolled back from the newest line (rounded, for tests/scroll commands).</summary>
    public int ScrollRowsOffset => Mathf.RoundToInt(_scrollCurrent);

    /// <summary>Number of rows that currently fit into the control.</summary>
    public int VisibleLineCount {
        get {
            int height = Mathf.Max(1, LineHeight);
            int fit = Mathf.Max(1, Mathf.FloorToInt(Size.Y / height));
            return MaxVisibleLines > 0 ? Mathf.Min(MaxVisibleLines, fit) : fit;
        }
    }

    public override void _Ready() {
        MouseFilter = MouseFilterEnum.Ignore;
        ClipContents = true;
        TextureFilter = TextureFilterEnum.Nearest;
        TextureRepeat = TextureRepeatEnum.Disabled;
        ConsoleBitmapFont.EnsureLoaded();
        _fontChecked = true;
    }

    public override void _Process(double delta) {
        if (Session == null) {
            return;
        }
        _sinceRedraw += delta;

        bool animating = Mathf.Abs(_scrollCurrent - _scrollTarget) > 0.001f;
        if (animating) {
            // Original scrolls a few rows per displayed frame; animate the whole step over ~0.05 s
            // so a PageUp/PageDown press reads as a smooth move instead of a jump.
            float distance = Mathf.Abs(_scrollTarget - _scrollCurrent);
            float step = Mathf.Max(0.25f, distance * Mathf.Min(1f, (float)(delta / 0.05)));
            _scrollCurrent = Mathf.MoveToward(_scrollCurrent, _scrollTarget, step);
        }

        if (_sinceRedraw < RedrawInterval) {
            return;
        }

        int revision = Session.Log.Revision;
        if (revision == _lastRevision && !animating) {
            return;
        }
        _lastRevision = revision;
        _sinceRedraw = 0;
        QueueRedraw();
    }

    /// <summary>Sets the font row height and requests a redraw (called on viewport resize).</summary>
    public void SetLineHeight(int lineHeightPixels) {
        int clamped = Mathf.Max(6, lineHeightPixels);
        if (clamped == LineHeight) {
            return;
        }
        LineHeight = clamped;
        QueueRedraw();
    }

    /// <summary>Scrolls by <paramref name="rows"/> rows (positive = back into history).</summary>
    public void ScrollRows(int rows) {
        if (rows == 0) {
            return;
        }
        int max = MaxScrollRows();
        _scrollTarget = Mathf.Clamp(_scrollTarget + rows, 0f, max);
        QueueRedraw();
    }

    /// <summary>Number of rows the log can be scrolled back from the newest line.</summary>
    public int MaxScrollRows() {
        if (Session == null) {
            return 0;
        }
        return Mathf.Max(0, Session.Log.Count - 1);
    }

    /// <summary>Original PageUp/PageDown defaults: 2 rows (Shift 5, Ctrl/Alt page).</summary>
    public void ScrollPage(int direction) => ScrollPage(direction, 2);

    /// <summary>Scrolls a page with an explicit row count (0 or negative = full page).</summary>
    public void ScrollPage(int direction, int rows) {
        int step = rows > 0 ? rows : Mathf.Max(1, VisibleLineCount);
        ScrollRows(Math.Sign(direction) * step);
    }

    /// <summary>Returns the view to the newest line.</summary>
    public void ResetScroll() {
        _scrollTarget = 0f;
        _scrollCurrent = 0f;
        QueueRedraw();
    }

    public override void _Draw() {
        if (Session == null) {
            return;
        }
        int lineHeight = Mathf.Max(1, LineHeight);
        int visible = VisibleLineCount;
        if (visible <= 0 || Size.X <= 0f) {
            return;
        }

        _snapshot.Clear();
        _snapshot.AddRange(Session.Log.Snapshot());
        int count = _snapshot.Count;
        if (count == 0) {
            return;
        }

        int offsetRows = Mathf.Clamp(Mathf.RoundToInt(_scrollCurrent), 0, MaxScrollRows());
        bool showMore = offsetRows > 0;
        int bodyRows = Mathf.Max(0, visible - (showMore ? 1 : 0));
        int bottomExclusive = Mathf.Max(0, count - offsetRows);
        int bodyCount = Mathf.Min(bodyRows, bottomExclusive);
        int startIndex = bottomExclusive - bodyCount;

        float bodyTop = Mathf.Max(0f, Size.Y - bodyCount * lineHeight);
        if (showMore) {
            // The original replaces the top-most visible row with the "more" marker.
            DrawTextLine(0f, 0f, "**** more ****", MoreColor, lineHeight);
        }
        float y = bodyTop;
        for (int i = startIndex; i < bottomExclusive; i++) {
            if (y + lineHeight > Size.Y + 0.5f) {
                break;
            }
            ConsoleLine line = _snapshot[i];
            DrawTextLine(0f, y, line.Text, ColorFor(line.Type), lineHeight);
            y += lineHeight;
        }
    }

    static Color ColorFor(ConsoleLineType type) => type switch {
        ConsoleLineType.Echo => EchoColor,
        ConsoleLineType.Error => ErrorColor,
        _ => NormalColor,
    };

    void DrawTextLine(float x, float y, string text, Color color, int lineHeight) {
        if (string.IsNullOrEmpty(text) || !_fontChecked) {
            return;
        }
        if (ConsoleBitmapFont.Available) {
            ConsoleBitmapFont.DrawText(this, new Vector2(x, y), text, color, lineHeight);
            return;
        }
        // Fallback: the engine theme font. Keep it inside the same row height; the baseline is put
        // near the bottom of the row so mixed bitmap/fallback consoles still look like a log.
        Font font = ThemeDB.FallbackFont;
        int fontSize = Mathf.Max(6, Mathf.RoundToInt(lineHeight * 1.15f));
        DrawString(font, new Vector2(x, y + lineHeight - Mathf.Max(1f, lineHeight * 0.18f)), text,
            HorizontalAlignment.Left, -1, fontSize, color);
    }

    /// <summary>Reloads font resources after <c>g_ui_recache</c>; called by the owning panel.</summary>
    public void ReloadFont() {
        ConsoleBitmapFont.Reload();
        ConsoleBitmapFont.EnsureLoaded();
        _lastRevision = -1;
        QueueRedraw();
    }
}
