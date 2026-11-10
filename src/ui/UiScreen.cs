using System;
using Godot;

namespace BusDriver.UI;

/// <summary>
/// Base class for a full-screen UI page (docs/ui-development-plan.md §5). A screen is a
/// <see cref="Control"/> that fills the <see cref="UiRoot"/> screen layer; it builds its own widget
/// tree in <see cref="BuildUi"/> using the theme/metrics the router hands it, and reacts to display
/// notifications through <see cref="OnShow"/>/<see cref="OnHide"/>.
///
/// <para>Screens never touch <c>project.godot</c> GUI settings and never create a global theme: the
/// theme lives on <see cref="UiRoot"/> and is inherited down the tree. All player-visible strings go
/// through <see cref="UiL10n.Tr"/> with an English fallback.</para>
/// </summary>
public abstract partial class UiScreen : Control {
    bool _built;

    /// <summary>Unique, stable screen id used by the router, the console and the smoke test.</summary>
    public abstract string ScreenName { get; }

    /// <summary>Metrics owned by <see cref="UiRoot"/> (set before the node enters the tree).</summary>
    protected UiMetrics Metrics { get; private set; } = new();

    /// <summary>Router that owns this screen (may be <c>null</c> before it is mounted).</summary>
    protected UiRouter? Router { get; private set; }

    /// <summary>Nine-slice / skin cache owned by <see cref="UiRoot"/>.</summary>
    protected UiTextureCache? Textures { get; private set; }

    /// <summary>True once <see cref="BuildUi"/> ran successfully.</summary>
    public bool IsBuilt => _built;

    /// <summary>Injects the router context before the screen is shown (called by <see cref="UiRoot"/>).</summary>
    internal void Attach(UiMetrics metrics, UiRouter router, UiTextureCache textures) {
        Metrics = metrics;
        Router = router;
        Textures = textures;
    }

    /// <summary>
    /// Builds the widget tree once. Subclasses must not call <c>base.BuildUi()</c>; the base
    /// implementation only applies the full-rect layout and marks the screen built.
    /// </summary>
    public virtual void BuildUi() {
        if (_built) {
            return;
        }
        _built = true;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Stop;
        Visible = false;
    }

    /// <summary>Called by the router after the screen became visible and is in the tree.</summary>
    public virtual void OnShow() { }

    /// <summary>Called by the router before the screen is hidden or removed.</summary>
    public virtual void OnHide() { }

    /// <summary>Called by <see cref="UiRoot"/> after the theme was rebuilt (fonts/metrics changed).</summary>
    public virtual void OnThemeChanged(Theme theme) { }

    /// <summary>Called when the active locale changed; re-localise cached texts here.</summary>
    public virtual void OnLocaleChanged() { }

    /// <summary>Ensures <see cref="BuildUi"/> ran; used by the router so a screen can be mounted lazily.</summary>
    internal void EnsureBuilt() {
        if (!_built) {
            BuildUi();
        }
    }

    /// <summary>Convenience: a themed label with the inherited font size.</summary>
    protected static Label MakeLabel(string text, string? variation = null, HorizontalAlignment alignment =
        HorizontalAlignment.Left) {
        var label = new Label {
            Text = text,
            HorizontalAlignment = alignment,
            VerticalAlignment = VerticalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.Word,
        };
        if (!string.IsNullOrEmpty(variation)) {
            label.ThemeTypeVariation = variation;
        }
        return label;
    }

    /// <summary>Convenience: a themed button with a translated caption.</summary>
    protected Button MakeButton(string translationKey, Action? onPressed = null, string? fallback = null) {
        var button = new Button {
            Text = UiL10n.Tr(translationKey, fallback ?? translationKey),
            FocusMode = FocusModeEnum.All,
        };
        if (onPressed != null) {
            button.Pressed += onPressed;
        }
        return button;
    }
}
