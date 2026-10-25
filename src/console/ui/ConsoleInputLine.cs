using System;
using BusDriver.Core.Terminal;
using Godot;

namespace BusDriver.ConsoleUI;

/// <summary>
/// The console input row (original <c>ui::historyline</c>, <c>console.sii</c> id 1).
///
/// <para>Keyboard contract (recon §6.6): Enter submits (echo is written by the core executor),
/// Up/Down recall the 25-entry history with boundary clamping, Tab completes command names
/// (unique match replaces, multiple matches extend to the common prefix and print the candidates to
/// the log), Escape closes the console, PageUp/PageDown scroll the log instead of the history, and
/// the base <see cref="LineEdit"/> keeps text/caret/Ctrl+C/Ctrl+V/Home/End/Delete/Insert handling.</para>
///
/// <para>The line edit itself is transparent (no focus border); the original has no placeholder
/// text. When the bitmap font is unavailable the theme font is used so the input is always legible.</para>
/// </summary>
public partial class ConsoleInputLine : LineEdit {
    /// <summary>Session executing submitted lines; assigned before the node enters the tree.</summary>
    public ConsoleSession? Session;

    /// <summary>Raised after the player submits a non-empty line (the panel executes it).</summary>
    public event Action<string>? Submitted;

    /// <summary>Raised when the player presses Escape.</summary>
    public event Action? CloseRequested;

    /// <summary>Raised for PageUp/PageDown: (direction, rows; 0 = full page).</summary>
    public event Action<int, int>? ScrollRequested;

    public override void _Ready() {
        MouseFilter = MouseFilterEnum.Stop;
        CaretBlink = true;
        CaretBlinkInterval = 0.5f;
        PlaceholderText = "";
        // No frame/border: the input row is part of the console background in the original.
        AddThemeStyleboxOverride("normal", new StyleBoxEmpty());
        AddThemeStyleboxOverride("focus", new StyleBoxEmpty());
        AddThemeStyleboxOverride("read_only", new StyleBoxEmpty());
        AddThemeColorOverride("font_color", new Color(0.93f, 0.93f, 0.93f));
        AddThemeColorOverride("font_uneditable_color", new Color(0.6f, 0.6f, 0.6f));
        AddThemeColorOverride("font_selected_color", new Color(0f, 0f, 0f));
        AddThemeColorOverride("selection_color", new Color(0.35f, 0.55f, 0.85f, 0.7f));
        AddThemeColorOverride("caret_color", new Color(0.95f, 0.95f, 0.95f));
    }

    public override void _GuiInput(InputEvent @event) {
        if (@event is InputEventKey key && key.Pressed && !key.Echo) {
            switch (key.Keycode) {
                case Key.Up:
                    RecallHistory(previous: true);
                    AcceptEvent();
                    return;
                case Key.Down:
                    RecallHistory(previous: false);
                    AcceptEvent();
                    return;
                case Key.Tab:
                    Complete();
                    AcceptEvent();
                    return;
                case Key.Escape:
                    CloseRequested?.Invoke();
                    AcceptEvent();
                    return;
                case Key.Pageup:
                    ScrollRequested?.Invoke(-1, PageRows(key));
                    AcceptEvent();
                    return;
                case Key.Pagedown:
                    ScrollRequested?.Invoke(1, PageRows(key));
                    AcceptEvent();
                    return;
                case Key.Enter:
                case Key.KpEnter:
                    Submit();
                    AcceptEvent();
                    return;
            }
        }
        base._GuiInput(@event);
    }

    static int PageRows(InputEventKey key) =>
        key.CtrlPressed || key.AltPressed ? 0 : key.ShiftPressed ? 5 : 2;

    /// <summary>Recalls the previous/next history entry (no clearing past the newest entry).</summary>
    public void RecallHistory(bool previous) {
        if (Session == null) {
            return;
        }
        string? line = null;
        if (previous) {
            if (Session.History.TryPrevious(out string older)) {
                line = older;
            }
        } else if (Session.History.TryNext(out string newer)) {
            line = newer;
        }
        if (line == null) {
            return;
        }
        Text = line;
        CaretColumn = Text.Length;
    }

    /// <summary>Executes the current line through <see cref="Submitted"/> and clears the input.</summary>
    public void Submit() {
        string line = Text;
        if (string.IsNullOrWhiteSpace(line)) {
            Text = "";
            CaretColumn = 0;
            return;
        }
        Session?.RecordHistory(line);
        Submitted?.Invoke(line);
        Text = "";
        CaretColumn = 0;
        GrabFocus();
    }

    /// <summary>Tab completion of command names (original historyline completion).</summary>
    public void Complete() {
        if (Session == null) {
            return;
        }
        ConsoleCompletionResult result = ConsoleCompletion.Complete(Text, Session.Commands.Names());
        if (result.Candidates.Count == 0) {
            return;
        }
        if (result.Candidates.Count == 1) {
            Text = result.Replacement;
            CaretColumn = Text.Length;
            return;
        }
        // Multiple candidates: extend to the common prefix and print the candidates to the log.
        if (result.Replacement.Length > Text.Length) {
            Text = result.Replacement;
            CaretColumn = Text.Length;
        }
        Session.Log.Add(string.Join("   ", result.Candidates));
    }

    /// <summary>Applies the bitmap font when available and the row pixel height from the layout.</summary>
    public void ApplyFont(Font? font, int lineHeightPixels) {
        if (font != null) {
            AddThemeFontOverride("font", font);
        } else {
            RemoveThemeFontOverride("font");
        }
        AddThemeFontSizeOverride("font_size", Mathf.Max(6, lineHeightPixels));
    }

    /// <summary>True when the line edit owns keyboard focus.</summary>
    public bool InputHasFocus() => HasFocus();
}
