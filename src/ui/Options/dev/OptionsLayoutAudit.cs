using System;
using System.Collections.Generic;
using Godot;

namespace BusDriver.UI.Options.Dev;

/// <summary>
/// Dev-only layout audit for the options screen (M5 pseudo-localisation × resolution matrix).
///
/// <para>The capture matrix renders the options page at 1920×1080 / 1280×720 / 1024×768 /
/// 2560×1080 with both the <c>zh_cn</c> catalogue and the pseudo-localised catalogue. Screenshots
/// alone make text clipping easy to miss on a small image, so this walker asserts the invariants
/// that cause it <em>inside</em> the running scene:</para>
/// <list type="bullet">
/// <item>a control whose given size is smaller than its combined minimum size (container squeezed),</item>
/// <item>a single-line label / button whose rendered text is wider than the control (text clipped),</item>
/// <item>a child control escaping its parent's rect (overlap / overhang),</item>
/// <item>a horizontal scroll area whose content is wider than the viewport with horizontal scrolling
/// disabled (page-wide horizontal clipping).</item>
/// </list>
///
/// <para>It is compiled into the game assembly but only invoked by
/// <c>src/ui/Options/dev/UiOptionsPreviewScene.cs</c> when <c>BUSDRIVER_UI_OPTIONS_AUDIT=1</c> is set;
/// it never runs during normal gameplay.</para>
/// </summary>
internal static class OptionsLayoutAudit {
    /// <summary>Environment switch consumed by the options preview scene.</summary>
    public const string AuditEnv = "BUSDRIVER_UI_OPTIONS_AUDIT";

    /// <summary>One detected layout problem.</summary>
    internal readonly struct Finding {
        internal Finding(string kind, string path, string detail) {
            Kind = kind;
            Path = path;
            Detail = detail;
        }

        internal string Kind { get; }

        internal string Path { get; }

        internal string Detail { get; }
    }

    /// <summary>Walks <paramref name="root"/> and returns every detected overflow, de-duplicated.</summary>
    internal static List<Finding> Run(Control root) {
        var findings = new List<Finding>();
        if (root == null || !root.IsInsideTree()) {
            return findings;
        }

        Vector2 viewport = root.GetViewport().GetVisibleRect().Size;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        Walk(root, root, viewport, findings, seen);
        return findings;
    }

    static void Walk(Node node, Control root, Vector2 viewport, List<Finding> findings, HashSet<string> seen) {
        foreach (Node child in node.GetChildren()) {
            if (child is not Control control || child.IsQueuedForDeletion()) {
                continue;
            }

            if (control.IsVisibleInTree() && control.Size.X > 0f && control.Size.Y > 0f) {
                string path = SafePath(root, control);
                Audit(control, node as Control, path, root, viewport, findings, seen);
            }
            Walk(control, root, viewport, findings, seen);
        }
    }

    static void Audit(Control control, Control? parent, string path, Control root, Vector2 viewport,
                      List<Finding> findings, HashSet<string> seen) {
        Vector2 size = control.Size;

        // 1) Squeezed below the combined minimum size (typical when a row is wider than the page).
        Vector2 minimum = control.GetCombinedMinimumSize();
        if (minimum.X > size.X + 0.5f) {
            Add("size<min-x", $"{minimum.X:0.#} > {size.X:0.#}", path, findings, seen);
        }
        if (minimum.Y > size.Y + 0.5f) {
            Add("size<min-y", $"{minimum.Y:0.#} > {size.Y:0.#}", path, findings, seen);
        }

        // 2) Single-line text wider than the control (Label autowrap is the intended escape hatch).
        if (control is Label label) {
            if (label.AutowrapMode == TextServer.AutowrapMode.Off && !string.IsNullOrEmpty(label.Text)) {
                float measured = Measure(label, label.Text);
                if (measured > size.X + 0.5f) {
                    Add("label-clipped", $"text {measured:0.#} > {size.X:0.#}", path, findings, seen);
                }
            }
        } else if (control is Button button) {
            string text = button is OptionButton option && option.Selected >= 0
                ? option.GetItemText(option.Selected)
                : button.Text;
            if (!string.IsNullOrEmpty(text) && !text.Contains('\n')) {
                float measured = Measure(button, text);
                if (measured > size.X + 0.5f) {
                    Add("button-clipped", $"text {measured:0.#} > {size.X:0.#}", path, findings, seen);
                }
            }
        }

        // 3) Child escaping the parent rect (a ScrollContainer legitimately hosts taller content).
        if (parent != null && parent is not ScrollContainer) {
            Vector2 position = control.Position;
            if (position.X + size.X > parent.Size.X + 0.5f) {
                Add("overhang-x", $"right {position.X + size.X:0.#} > parent {parent.Size.X:0.#}", path,
                    findings, seen);
            }
            if (position.Y + size.Y > parent.Size.Y + 0.5f) {
                Add("overhang-y", $"bottom {position.Y + size.Y:0.#} > parent {parent.Size.Y:0.#}", path,
                    findings, seen);
            }
        }

        // 4) Content wider than a horizontal-scrolling-disabled viewport.
        if (control is ScrollContainer scroll &&
            scroll.HorizontalScrollMode == ScrollContainer.ScrollMode.Disabled) {
            Control? content = null;
            foreach (Node child in scroll.GetChildren()) {
                if (child is Control candidate && !candidate.IsQueuedForDeletion()) {
                    content = candidate;
                    break;
                }
            }
            if (content != null) {
                float contentWidth = content.GetCombinedMinimumSize().X;
                if (contentWidth > scroll.Size.X + 0.5f) {
                    Add("h-clip", $"content {contentWidth:0.#} > scroll {scroll.Size.X:0.#}", path,
                        findings, seen);
                }
            }
        }

        // 5) Control painted outside the viewport (e.g. footer pushed off-screen). Content inside a
        // ScrollContainer is expected to extend past the viewport and scrolls into view, so it is skipped.
        if (!HasScrollAncestor(control, root)) {
            Rect2 global = control.GetGlobalRect();
            if (global.End.X > viewport.X + 1f || global.End.Y > viewport.Y + 1f) {
                Add("offscreen", $"end {global.End.X:0.#}x{global.End.Y:0.#} > viewport " +
                                 $"{viewport.X:0.#}x{viewport.Y:0.#}", path, findings, seen);
            }
        }
    }

    static bool HasScrollAncestor(Control control, Control root) {
        for (Node? node = control.GetParent(); node != null && node != root; node = node.GetParent()) {
            if (node is ScrollContainer) {
                return true;
            }
        }
        return false;
    }

    static float Measure(Control control, string text) {
        Font? font = control.GetThemeFont("font");
        if (font == null) {
            return 0f;
        }
        int fontSize = control.GetThemeFontSize("font_size");
        if (fontSize <= 0) {
            fontSize = 16;
        }
        return font.GetStringSize(text, HorizontalAlignment.Left, -1f, fontSize).X;
    }

    static void Add(string kind, string detail, string path, List<Finding> findings, HashSet<string> seen) {
        if (!seen.Add(kind + "|" + path + "|" + detail)) {
            return;
        }
        findings.Add(new Finding(kind, path, detail));
    }

    static string SafePath(Control root, Control target) {
        try {
            return root.GetPathTo(target).ToString();
        } catch (Exception) {
            return target.Name;
        }
    }
}
