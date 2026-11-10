using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;

namespace BusDriver.UI.Options;

/// <summary>
/// Row builders for the M1 options screen (<c>docs/ui-development-plan.md</c> §5).
///
/// <para>The original game renders every option as <c>Left arrow / label / Right arrow</c> rows
/// (<c>base/ui/options/*.sii</c>); this helper keeps that information structure — one label column plus
/// one interactive value column per row — while using native Godot <see cref="Control"/> widgets and the
/// existing <see cref="UiThemeFactory"/> theme (button styles, fonts, palette). No textures or
/// <c>.tscn</c> layout authoring are required: the row widgets build and skin themselves.</para>
///
/// <para>All visible text arrives as a translation key plus an English fallback and is resolved through
/// <see cref="UiL10n.Tr"/> at build time; the owning screen rebuilds its content on
/// <see cref="UiScreen.OnLocaleChanged"/>.</para>
/// </summary>
internal static class OptionsRow {
    /// <summary>Design width of the label column (scaled by <see cref="UiMetrics"/>).</summary>
    internal const float NameColumnDesign = 600f;

    /// <summary>Design width of the interactive value column.</summary>
    internal const float ValueColumnDesign = 460f;

    /// <summary>Design width of the slider track.</summary>
    internal const float SliderWidthDesign = 300f;

    /// <summary>Design width of the slider numeric readout.</summary>
    internal const float SliderReadoutDesign = 110f;

    static readonly Dictionary<int, Texture2D> s_grabberCache = new();

    // ------------------------------------------------------------------ rows

    /// <summary>Section header inside a tab (label column only, e.g. "DISPLAY").</summary>
    internal static Label Section(UiMetrics metrics, string key, string fallback) {
        _ = metrics;
        return new Label {
            Text = Tr(key, fallback),
            ThemeTypeVariation = "MenuSubtitle",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
    }

    /// <summary>Wrapped explanatory paragraph (small, muted).</summary>
    internal static Label Hint(UiMetrics metrics, string key, string fallback) {
        _ = metrics;
        return new Label {
            Text = Tr(key, fallback),
            ThemeTypeVariation = "SmallLabel",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
    }

    /// <summary>Static label/value row (read-only display).</summary>
    internal static Control Value(UiMetrics metrics, string labelKey, string labelFallback, string value,
                                  string? noteKey = null, string? noteFallback = null) {
        HBoxContainer row = Row(metrics);
        row.AddChild(NameColumn(metrics, labelKey, labelFallback, noteKey, noteFallback));
        HBoxContainer column = ValueColumn(metrics);
        column.AddChild(new Label {
            Text = value,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        });
        row.AddChild(column);
        return row;
    }

    /// <summary>Cycle row: label plus <c>&lt; value &gt;</c> arrows (original options menu layout).</summary>
    internal static Control Choice(UiMetrics metrics, string labelKey, string labelFallback,
                                   IReadOnlyList<string> options, int selected, Action<int> onChanged,
                                   string? noteKey = null, string? noteFallback = null) {
        if (options.Count == 0) {
            return Value(metrics, labelKey, labelFallback, string.Empty, noteKey, noteFallback);
        }
        int index = Math.Clamp(selected, 0, options.Count - 1);

        HBoxContainer row = Row(metrics);
        row.AddChild(NameColumn(metrics, labelKey, labelFallback, noteKey, noteFallback));

        HBoxContainer column = ValueColumn(metrics);
        var display = new Label {
            Text = options[index],
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(metrics.PxFloat(200f), 0f),
        };
        Button previous = Arrow(metrics, "<");
        Button next = Arrow(metrics, ">");
        column.AddChild(previous);
        column.AddChild(display);
        column.AddChild(next);
        row.AddChild(column);

        void Step(int delta) {
            int updated = Mathf.PosMod(index + delta, options.Count);
            if (updated == index) {
                return;
            }
            index = updated;
            display.Text = options[index];
            onChanged(index);
        }

        previous.Pressed += () => Step(-1);
        next.Pressed += () => Step(1);
        return row;
    }

    /// <summary>On/Off row; the button itself shows the current state (original <c>@@ui_on@@</c>/<c>@@ui_off@@</c>).</summary>
    internal static Control Toggle(UiMetrics metrics, string labelKey, string labelFallback, bool value,
                                   Action<bool> onChanged,
                                   string? noteKey = null, string? noteFallback = null) {
        HBoxContainer row = Row(metrics);
        row.AddChild(NameColumn(metrics, labelKey, labelFallback, noteKey, noteFallback));

        HBoxContainer column = ValueColumn(metrics);
        var button = new Button {
            Text = value ? Tr("ui_on", "ON") : Tr("ui_off", "OFF"),
            ToggleMode = true,
            ButtonPressed = value,
            Alignment = HorizontalAlignment.Center,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(metrics.PxFloat(160f), 0f),
        };
        button.Toggled += pressed => {
            button.Text = pressed ? Tr("ui_on", "ON") : Tr("ui_off", "OFF");
            onChanged(pressed);
        };
        column.AddChild(button);
        row.AddChild(column);
        return row;
    }

    /// <summary>
    /// Slider row. <paramref name="onChanged"/> fires continuously while dragging; <paramref name="onCommitted"/>
    /// fires once the drag finishes so the caller can persist the value (avoids a config write per pixel).
    /// </summary>
    internal static Control Slider(UiMetrics metrics, string labelKey, string labelFallback,
                                   double min, double max, double step, double value,
                                   Action<double> onChanged, Func<double, string>? format = null,
                                   Action<double>? onCommitted = null,
                                   string? noteKey = null, string? noteFallback = null) {
        HBoxContainer row = Row(metrics);
        row.AddChild(NameColumn(metrics, labelKey, labelFallback, noteKey, noteFallback));

        HBoxContainer column = ValueColumn(metrics);
        var slider = new HSlider {
            MinValue = min,
            MaxValue = max,
            Step = step > 0d ? step : 0.01d,
            Value = Math.Clamp(value, min, max),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            CustomMinimumSize = new Vector2(metrics.PxFloat(SliderWidthDesign), metrics.PxFloat(40f)),
        };
        StyleSlider(metrics, slider);
        var readout = new Label {
            Text = Format(value, format),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            CustomMinimumSize = new Vector2(metrics.PxFloat(SliderReadoutDesign), 0f),
        };
        slider.ValueChanged += changed => {
            readout.Text = Format(changed, format);
            onChanged(changed);
        };
        if (onCommitted != null) {
            slider.DragEnded += changed => {
                if (changed) {
                    onCommitted(slider.Value);
                }
            };
        }
        column.AddChild(slider);
        column.AddChild(readout);
        row.AddChild(column);
        return row;
    }

    /// <summary>
    /// Dropdown row (<see cref="OptionButton"/>), used for the resolution list. The button skin is copied
    /// from the theme's Button type by <see cref="SkinDropdowns"/> once the row is inside the tree.
    /// </summary>
    internal static Control Dropdown(UiMetrics metrics, string labelKey, string labelFallback,
                                     IReadOnlyList<string> options, int selected, Action<int> onChanged,
                                     string? noteKey = null, string? noteFallback = null) {
        if (options.Count == 0) {
            return Value(metrics, labelKey, labelFallback, string.Empty, noteKey, noteFallback);
        }
        HBoxContainer row = Row(metrics);
        row.AddChild(NameColumn(metrics, labelKey, labelFallback, noteKey, noteFallback));

        HBoxContainer column = ValueColumn(metrics);
        var dropdown = new OptionButton {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(metrics.PxFloat(ValueColumnDesign), 0f),
            FitToLongestItem = false,
            FocusMode = Control.FocusModeEnum.All,
        };
        for (int i = 0; i < options.Count; i++) {
            dropdown.AddItem(options[i], i);
        }
        dropdown.Selected = Math.Clamp(selected, 0, options.Count - 1);
        dropdown.ItemSelected += item => onChanged((int)item);
        column.AddChild(dropdown);
        row.AddChild(column);
        return row;
    }

    // ------------------------------------------------------------------ skinning

    /// <summary>
    /// The project theme (<see cref="UiThemeFactory"/>) skins <see cref="Button"/> but not
    /// <see cref="OptionButton"/>, which would otherwise render with the engine default look. Copy the Button
    /// styleboxes/font settings onto every dropdown below <paramref name="root"/>. Must be called while the
    /// rows are inside the tree so <see cref="Control.GetThemeStylebox"/> resolves the inherited theme.
    /// </summary>
    internal static void SkinDropdowns(Node root) {
        foreach (Node child in root.GetChildren()) {
            if (child is OptionButton dropdown) {
                CopyButtonSkin(dropdown);
            }
            SkinDropdowns(child);
        }
    }

    static void CopyButtonSkin(OptionButton dropdown) {
        CopyStyleBox(dropdown, "normal", "normal");
        CopyStyleBox(dropdown, "hover", "hover");
        CopyStyleBox(dropdown, "pressed", "pressed");
        CopyStyleBox(dropdown, "focus", "focus");
        CopyStyleBox(dropdown, "disabled", "disabled");
        CopyColor(dropdown, "font_color");
        CopyColor(dropdown, "font_hover_color");
        CopyColor(dropdown, "font_pressed_color");
        CopyColor(dropdown, "font_focus_color");
        CopyColor(dropdown, "font_disabled_color");
        CopyConstant(dropdown, "h_separation");
        CopyConstant(dropdown, "icon_max_width");

        Font? font = dropdown.GetThemeFont("font", "Button");
        if (font != null) {
            dropdown.AddThemeFontOverride("font", font);
        }
        int fontSize = dropdown.GetThemeFontSize("font_size", "Button");
        if (fontSize > 0) {
            dropdown.AddThemeFontSizeOverride("font_size", fontSize);
        }
    }

    static void CopyStyleBox(OptionButton dropdown, string item, string fromTypeItem = "normal") {
        StyleBox? style = dropdown.GetThemeStylebox(fromTypeItem, "Button");
        if (style != null) {
            dropdown.AddThemeStyleboxOverride(item, style);
        }
    }

    static void CopyColor(OptionButton dropdown, string item) {
        // GetThemeColor resolves through the theme chain even when the type has no explicit entry.
        dropdown.AddThemeColorOverride(item, dropdown.GetThemeColor(item, "Button"));
    }

    static void CopyConstant(OptionButton dropdown, string item) {
        int constant = dropdown.GetThemeConstant(item, "Button");
        if (constant >= 0) {
            dropdown.AddThemeConstantOverride(item, constant);
        }
    }

    static void StyleSlider(UiMetrics metrics, HSlider slider) {
        Color track = UiPalette.PanelBorder;
        track.A = 0.45f;
        var background = new StyleBoxFlat {
            BgColor = track,
            ContentMarginTop = metrics.PxFloat(4f),
            ContentMarginBottom = metrics.PxFloat(4f),
        };
        int radius = metrics.Px(4f);
        background.CornerRadiusTopLeft = radius;
        background.CornerRadiusTopRight = radius;
        background.CornerRadiusBottomRight = radius;
        background.CornerRadiusBottomLeft = radius;
        slider.AddThemeStyleboxOverride("slider", background);

        var filled = (StyleBoxFlat)background.Duplicate();
        filled.BgColor = UiPalette.Accent;
        slider.AddThemeStyleboxOverride("grabber_area", filled);

        var filledHighlight = (StyleBoxFlat)background.Duplicate();
        filledHighlight.BgColor = UiPalette.AccentStrong;
        slider.AddThemeStyleboxOverride("grabber_area_highlight", filledHighlight);

        Texture2D grabber = GrabberTexture(metrics);
        slider.AddThemeIconOverride("grabber", grabber);
        slider.AddThemeIconOverride("grabber_highlight", grabber);
        slider.AddThemeIconOverride("grabber_disabled", grabber);
    }

    static Texture2D GrabberTexture(UiMetrics metrics) {
        int size = Math.Max(14, metrics.Px(24f));
        if (s_grabberCache.TryGetValue(size, out Texture2D? cached)) {
            return cached;
        }

        Image image = Image.CreateEmpty(size, size, false, Image.Format.Rgba8);
        image.Fill(Colors.Transparent);
        Color fill = UiPalette.Accent;
        Color ring = UiPalette.TextPrimary;
        float center = (size - 1) * 0.5f;
        float outer = size * 0.5f - 0.75f;
        float ringWidth = Math.Max(1.5f, size * 0.09f);

        // 2x2 supersampled circle so the grabber stays smooth at the 0.75x..2x UI scales.
        for (int y = 0; y < size; y++) {
            for (int x = 0; x < size; x++) {
                float coverage = 0f;
                float innerCoverage = 0f;
                for (int sy = 0; sy < 2; sy++) {
                    for (int sx = 0; sx < 2; sx++) {
                        float px = x + 0.25f + sx * 0.5f;
                        float py = y + 0.25f + sy * 0.5f;
                        float distance = new Vector2(px - center, py - center).Length();
                        if (distance <= outer) {
                            coverage += 0.25f;
                            if (distance <= outer - ringWidth) {
                                innerCoverage += 0.25f;
                            }
                        }
                    }
                }
                if (coverage <= 0f) {
                    continue;
                }
                Color color = innerCoverage > 0f
                    ? fill.Lerp(ring, Math.Clamp(1f - innerCoverage / coverage, 0f, 1f))
                    : ring;
                color.A = coverage;
                image.SetPixel(x, y, color);
            }
        }

        var texture = ImageTexture.CreateFromImage(image);
        s_grabberCache[size] = texture;
        return texture;
    }

    // ------------------------------------------------------------------ layout primitives

    static HBoxContainer Row(UiMetrics metrics) => new() {
        SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        CustomMinimumSize = new Vector2(0f, metrics.PxFloat(56f)),
    };

    static VBoxContainer NameColumn(UiMetrics metrics, string labelKey, string labelFallback,
                                    string? noteKey, string? noteFallback) {
        var column = new VBoxContainer {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            CustomMinimumSize = new Vector2(metrics.PxFloat(NameColumnDesign), 0f),
        };
        column.AddThemeConstantOverride("separation", metrics.Px(2f));
        column.AddChild(new Label {
            Text = Tr(labelKey, labelFallback),
            VerticalAlignment = VerticalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        });
        if (noteFallback != null) {
            column.AddChild(new Label {
                Text = Tr(noteKey ?? string.Empty, noteFallback),
                ThemeTypeVariation = "SmallLabel",
                AutowrapMode = TextServer.AutowrapMode.WordSmart,
            });
        }
        return column;
    }

    static HBoxContainer ValueColumn(UiMetrics metrics) => new() {
        SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        Alignment = BoxContainer.AlignmentMode.End,
        CustomMinimumSize = new Vector2(metrics.PxFloat(ValueColumnDesign), 0f),
    };

    static Button Arrow(UiMetrics metrics, string glyph) => new() {
        Text = glyph,
        CustomMinimumSize = new Vector2(metrics.PxFloat(56f), 0f),
        SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        FocusMode = Control.FocusModeEnum.All,
    };

    // ------------------------------------------------------------------ helpers

    static string Tr(string key, string? fallback) =>
        string.IsNullOrEmpty(key) ? fallback ?? string.Empty : UiL10n.Tr(key, fallback);

    static string Format(double value, Func<double, string>? format) =>
        format != null ? format(value) : value.ToString("0.00", CultureInfo.InvariantCulture);
}
