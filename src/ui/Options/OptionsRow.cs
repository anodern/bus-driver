using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;

namespace BusDriver.UI.Options;

/// <summary>
/// Transit Cockpit row builders shared by <see cref="OptionsScreen"/> and
/// <see cref="BusDriver.UI.Pause.PauseMenuOverlay"/>.
///
/// <para>Every row sits inside a subtle dark surface card (<see cref="UiPalette.SurfaceCard"/>) with
/// clean horizontal alignment, compact toggle switches, tabular numeric readouts and smooth
/// supersampled circular slider grabbers. Sizing stays well within the 1024×768 / pseudo-localized
/// layout audit budget.</para>
/// </summary>
internal static class OptionsRow {
    internal const float NameColumnDesign = 420f;
    internal const float ValueColumnDesign = 360f;
    internal const float SliderWidthDesign = 240f;
    internal const float SliderReadoutDesign = 84f;

    static readonly Dictionary<int, Texture2D> s_grabberCache = new();

    // ------------------------------------------------------------------ rows

    internal static Label Section(UiMetrics metrics, string key, string fallback) {
        var label = new Label {
            Text = Tr(key, fallback),
            ThemeTypeVariation = "MenuSubtitle",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        };
        label.AddThemeColorOverride("font_color", UiPalette.Accent);
        label.AddThemeFontSizeOverride("font_size", metrics.SmallFontSize);
        return label;
    }

    internal static Label Hint(UiMetrics metrics, string key, string fallback) {
        var label = new Label {
            Text = Tr(key, fallback),
            ThemeTypeVariation = "SmallLabel",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        label.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        return label;
    }

    internal static Control Value(UiMetrics metrics, string labelKey, string labelFallback, string value,
                                  string? noteKey = null, string? noteFallback = null, bool keycap = false) {
        PanelContainer card = WrapRow(metrics, out HBoxContainer row);
        row.AddChild(NameColumn(metrics, labelKey, labelFallback, noteKey, noteFallback));
        HBoxContainer column = ValueColumn(metrics);

        if (keycap && !string.IsNullOrWhiteSpace(value)) {
            PanelContainer pill = UiChrome.MakeBadge(metrics, value, UiPalette.TextSecondary, filled: false);
            if (pill.GetChildCount() > 0 && pill.GetChild(0) is Label lbl) {
                lbl.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
                lbl.AddThemeFontSizeOverride("font_size", metrics.SmallFontSize);
            }
            column.AddChild(pill);
        } else {
            var valLabel = new Label {
                Text = value,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                AutowrapMode = TextServer.AutowrapMode.WordSmart,
            };
            valLabel.AddThemeFontOverride("font", UiThemeFactory.BoldTabularFont);
            valLabel.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
            column.AddChild(valLabel);
        }

        row.AddChild(column);
        return card;
    }

    internal static Control Choice(UiMetrics metrics, string labelKey, string labelFallback,
                                   IReadOnlyList<string> options, int selected, Action<int> onChanged,
                                   string? noteKey = null, string? noteFallback = null) {
        if (options.Count == 0) {
            return Value(metrics, labelKey, labelFallback, string.Empty, noteKey, noteFallback);
        }
        int index = Math.Clamp(selected, 0, options.Count - 1);

        PanelContainer card = WrapRow(metrics, out HBoxContainer row);
        row.AddChild(NameColumn(metrics, labelKey, labelFallback, noteKey, noteFallback));

        HBoxContainer column = ValueColumn(metrics);
        var display = new Label {
            Text = options[index],
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            CustomMinimumSize = new Vector2(metrics.PxFloat(140f), 0f),
        };
        display.AddThemeFontOverride("font", UiThemeFactory.BoldTabularFont);
        display.AddThemeColorOverride("font_color", UiPalette.TextPrimary);

        Button previous = Arrow(metrics, "‹");
        Button next = Arrow(metrics, "›");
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
        return card;
    }

    internal static Control Toggle(UiMetrics metrics, string labelKey, string labelFallback, bool value,
                                   Action<bool> onChanged,
                                   string? noteKey = null, string? noteFallback = null) {
        PanelContainer card = WrapRow(metrics, out HBoxContainer row);
        row.AddChild(NameColumn(metrics, labelKey, labelFallback, noteKey, noteFallback));

        HBoxContainer column = ValueColumn(metrics);
        var button = new Button {
            Text = value ? Tr("ui_on", "ON") : Tr("ui_off", "OFF"),
            ToggleMode = true,
            ButtonPressed = value,
            Alignment = HorizontalAlignment.Center,
            SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            CustomMinimumSize = new Vector2(metrics.PxFloat(132f), metrics.PxFloat(38f)),
            MouseDefaultCursorShape = Control.CursorShape.PointingHand,
        };
        button.AddThemeFontOverride("font", UiThemeFactory.BoldFont);
        button.Toggled += pressed => {
            button.Text = pressed ? Tr("ui_on", "ON") : Tr("ui_off", "OFF");
            onChanged(pressed);
        };
        column.AddChild(button);
        row.AddChild(column);
        return card;
    }

    internal static Control Slider(UiMetrics metrics, string labelKey, string labelFallback,
                                   double min, double max, double step, double value,
                                   Action<double> onChanged, Func<double, string>? format = null,
                                   Action<double>? onCommitted = null,
                                   string? noteKey = null, string? noteFallback = null) {
        PanelContainer card = WrapRow(metrics, out HBoxContainer row);
        row.AddChild(NameColumn(metrics, labelKey, labelFallback, noteKey, noteFallback));

        HBoxContainer column = ValueColumn(metrics);
        var slider = new HSlider {
            MinValue = min,
            MaxValue = max,
            Step = step > 0d ? step : 0.01d,
            Value = Math.Clamp(value, min, max),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            CustomMinimumSize = new Vector2(metrics.PxFloat(SliderWidthDesign), metrics.PxFloat(34f)),
        };
        StyleSlider(metrics, slider);

        var readout = new Label {
            Text = Format(value, format),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            CustomMinimumSize = new Vector2(metrics.PxFloat(SliderReadoutDesign), 0f),
        };
        readout.AddThemeFontOverride("font", UiThemeFactory.BoldTabularFont);
        readout.AddThemeColorOverride("font_color", UiPalette.Accent);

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
        return card;
    }

    internal static Control Dropdown(UiMetrics metrics, string labelKey, string labelFallback,
                                     IReadOnlyList<string> options, int selected, Action<int> onChanged,
                                     string? noteKey = null, string? noteFallback = null) {
        if (options.Count == 0) {
            return Value(metrics, labelKey, labelFallback, string.Empty, noteKey, noteFallback);
        }
        PanelContainer card = WrapRow(metrics, out HBoxContainer row);
        row.AddChild(NameColumn(metrics, labelKey, labelFallback, noteKey, noteFallback));

        HBoxContainer column = ValueColumn(metrics);
        var dropdown = new OptionButton {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(metrics.PxFloat(260f), metrics.PxFloat(40f)),
            FitToLongestItem = false,
            FocusMode = Control.FocusModeEnum.All,
            MouseDefaultCursorShape = Control.CursorShape.PointingHand,
        };
        for (int i = 0; i < options.Count; i++) {
            dropdown.AddItem(options[i], i);
        }
        dropdown.Selected = Math.Clamp(selected, 0, options.Count - 1);
        dropdown.ItemSelected += item => onChanged((int)item);
        column.AddChild(dropdown);
        row.AddChild(column);
        return card;
    }

    // ------------------------------------------------------------------ skinning

    /// <summary>
    /// <see cref="UiThemeFactory"/> now skins <see cref="OptionButton"/> and <see cref="PopupMenu"/>
    /// directly in the theme; kept as a light font-consistency hook for callers.
    /// </summary>
    internal static void SkinDropdowns(Node root) {
        _ = root;
    }

    static void StyleSlider(UiMetrics metrics, HSlider slider) {
        var background = new StyleBoxFlat {
            BgColor = UiPalette.Track,
            ContentMarginTop = metrics.PxFloat(3f),
            ContentMarginBottom = metrics.PxFloat(3f),
        };
        background.SetCornerRadiusAll(metrics.Px(3f));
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
        int size = Math.Max(14, metrics.Px(20f));
        if (s_grabberCache.TryGetValue(size, out Texture2D? cached)) {
            return cached;
        }

        Image image = Image.CreateEmpty(size, size, false, Image.Format.Rgba8);
        image.Fill(Colors.Transparent);
        Color fill = UiPalette.Accent;
        Color ring = UiPalette.TextPrimary;
        float center = (size - 1) * 0.5f;
        float outer = size * 0.5f - 0.75f;
        float ringWidth = Math.Max(1.5f, size * 0.11f);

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

    static PanelContainer WrapRow(UiMetrics metrics, out HBoxContainer row) {
        var card = new PanelContainer {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Pass,
        };
        var box = new StyleBoxFlat {
            BgColor = UiPalette.WithAlpha(UiPalette.SurfaceCard, 0.72f),
            BorderColor = UiPalette.BorderDivider,
            ContentMarginLeft = metrics.Px(16),
            ContentMarginRight = metrics.Px(16),
            ContentMarginTop = metrics.Px(10),
            ContentMarginBottom = metrics.Px(10),
        };
        box.SetBorderWidthAll(Mathf.Max(1, metrics.Px(1)));
        box.SetCornerRadiusAll(metrics.Px(6));
        card.AddThemeStyleboxOverride("panel", box);

        row = new HBoxContainer {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0f, metrics.PxFloat(38f)),
        };
        row.AddThemeConstantOverride("separation", metrics.Px(14));
        card.AddChild(row);
        return card;
    }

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
            var note = new Label {
                Text = Tr(noteKey ?? string.Empty, noteFallback),
                ThemeTypeVariation = "MicroLabel",
                AutowrapMode = TextServer.AutowrapMode.WordSmart,
            };
            note.AddThemeColorOverride("font_color", UiPalette.Warning);
            column.AddChild(note);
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
        CustomMinimumSize = new Vector2(metrics.PxFloat(44f), metrics.PxFloat(38f)),
        SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        FocusMode = Control.FocusModeEnum.All,
        MouseDefaultCursorShape = Control.CursorShape.PointingHand,
    };

    static string Tr(string key, string? fallback) =>
        string.IsNullOrEmpty(key) ? fallback ?? string.Empty : UiL10n.Tr(key, fallback);

    static string Format(double value, Func<double, string>? format) =>
        format != null ? format(value) : value.ToString("0.00", CultureInfo.InvariantCulture);
}
