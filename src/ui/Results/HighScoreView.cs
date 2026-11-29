using System;
using System.Collections.Generic;
using BusDriver.Core.Game;
using BusDriver.Game;
using Godot;

namespace BusDriver.UI.Results;

/// <summary>
/// High-score board content (M4, docs/ui-development-plan.md §5): the read side of the original
/// <c>highscore</c> menu, rebuilt as a reusable <see cref="Control"/> for the result overlay and the
/// menu high-score screen.
///
/// <para>The view never writes saves. It re-reads <see cref="MissionResultStore.ResolveSaveDirectory"/>
/// (so <c>BUSDRIVER_SAVE_DIR</c> keeps working), lists the missions that already have a score file
/// through <see cref="HighScoreBoard.SavedMissionIds"/>/<see cref="HighScoreBoard.Summaries"/> and shows
/// the selected mission's six-row table via <see cref="HighScoreBoard.FormatRows"/>. The row that should
/// be pointed out (for example the one just saved by the result screen) is prefixed with <c>&gt;</c> and
/// drawn on a gold plate.</para>
///
/// <para>Own layout: the view carries its own <see cref="UiMetrics"/> and a local
/// <see cref="UiThemeFactory"/> theme, so it can be mounted by an overlay that lives outside
/// <c>UiRoot</c>. All visible text goes through <see cref="UiL10n.Tr"/>;
/// <see cref="RefreshLocale"/> re-resolves the static labels when the language changes.</para>
/// </summary>
public partial class HighScoreView : Control {
    public const string TitleKey = "ui_highscore_title";
    public const string TitleFallback = "HIGH SCORES";
    public const string MissionsKey = "ui_highscore_missions";
    public const string MissionsFallback = "SAVED MISSIONS";
    public const string EmptyKey = "ui_highscore_empty";
    public const string EmptyFallback = "No saved mission scores yet.";
    public const string BackKey = "ui_highscore_back";
    public const string BackFallback = "BACK";
    public const string HintKey = "ui_highscore_hint";
    public const string HintFallback = "ESC: back";

    // Layout in 1920×1080 design pixels (§3.1): scaled through UiMetrics.Px.
    const float PanelWidthDesign = 1040f;
    const float PanelHeightDesign = 680f;
    const float MissionColumnWidthDesign = 380f;
    const float MissionRowHeightDesign = 46f;
    const float TableRowHeightDesign = 48f;
    const float BackButtonWidthDesign = 160f;
    const float BackButtonHeightDesign = 46f;

    static readonly int TableCapacity = HighScoreTable.Capacity;

    readonly UiMetrics _metrics = new();
    readonly List<MissionHighScoreSummary> _summaries = new();
    readonly List<Button> _missionButtons = new();
    readonly List<PanelContainer> _tableRows = new();
    readonly List<Label> _tableLabels = new();

    ButtonGroup _missionGroup = new();
    Panel? _panel;
    ScrollContainer? _missionScroll;
    VBoxContainer? _missionList;
    Label? _titleLabel;
    Label? _missionsHeader;
    Label? _selectedHeader;
    Label? _emptyLabel;
    Label? _hintLabel;
    Button? _backButton;
    HighScoreTable? _table;
    string? _selectedMissionId;
    int _highlightRow = -1;
    bool _built;
    bool _rebuilding;

    /// <summary>Raised when the user presses Esc or the Back button; the owner hides the overlay.</summary>
    public event Action? BackRequested;

    /// <summary>Last error while reading the save directory (the view falls back to an empty board).</summary>
    public string? LastError { get; private set; }

    /// <summary>Mission id currently shown, or <c>null</c> when no save file exists.</summary>
    public string? SelectedMissionId => _selectedMissionId;

    /// <summary>Number of missions with a score file.</summary>
    public int RowCount => _summaries.Count;

    /// <summary>Number of table lines (always <see cref="HighScoreTable.Capacity"/> once built).</summary>
    public int TableLineCount => _tableLabels.Count;

    /// <summary>Highlighted row index (the just-saved result), or -1.</summary>
    public int HighlightRow => _highlightRow;

    /// <summary>True when no mission has a save file.</summary>
    public bool IsEmpty => _summaries.Count == 0;

    /// <summary>Current table lines, formatted by <see cref="HighScoreBoard.FormatRows"/>.</summary>
    public IReadOnlyList<string> TableLines {
        get {
            var lines = new string[_tableLabels.Count];
            for (int i = 0; i < _tableLabels.Count; i++) {
                lines[i] = _tableLabels[i].Text;
            }

            return lines;
        }
    }

    public string TitleText => _titleLabel?.Text ?? string.Empty;
    public string MissionsHeaderText => _missionsHeader?.Text ?? string.Empty;
    public string SelectedHeaderText => _selectedHeader?.Text ?? string.Empty;
    public string HintText => _hintLabel?.Text ?? string.Empty;
    public string EmptyStateText => _emptyLabel?.Text ?? string.Empty;
    public bool EmptyStateVisible => _emptyLabel?.Visible == true;
    public int MissionButtonCount => _missionButtons.Count;
    public Button? BackButton => _backButton;
    public int RowVisibleCount {
        get {
            int visible = 0;
            foreach (PanelContainer row in _tableRows) {
                if (row.Visible) {
                    visible++;
                }
            }

            return visible;
        }
    }

    public float LayoutScale => _metrics.Scale;
    public Vector2 MetricsViewportSize => _metrics.ViewportSize;
    public Vector2 PanelSize => _panel?.Size ?? Vector2.Zero;

    public override void _Ready() {
        EnsureBuilt();
        Resized += OnResized;
        _metrics.Changed += OnMetricsChanged;
        UpdateViewportMetrics();
    }

    /// <summary>
    /// Shows the board for one mission. <paramref name="missionId"/> is selected when it still has a save
    /// file, otherwise the first saved mission is shown; <paramref name="highlightRow"/> marks the row
    /// that should be pointed out (the result the player just saved, or -1 for none).
    /// </summary>
    public void ShowBoard(string? missionId = null, int highlightRow = -1) {
        EnsureBuilt();
        _selectedMissionId = string.IsNullOrWhiteSpace(missionId) ? null : missionId.Trim();
        _highlightRow = highlightRow >= 0 ? highlightRow : -1;
        Refresh();
        Visible = true;
    }

    /// <summary>Re-reads the save directory and rebuilds the mission list/table, keeping the selection.</summary>
    public void Refresh() {
        EnsureBuilt();
        string? previousSelection = _selectedMissionId;
        _summaries.Clear();
        _table = null;
        LastError = null;
        try {
            var board = new HighScoreBoard(new MissionSaveStore(MissionResultStore.ResolveSaveDirectory()));
            foreach (MissionHighScoreSummary summary in board.Summaries()) {
                _summaries.Add(summary);
            }
        } catch (Exception e) {
            LastError = e.Message;
            _summaries.Clear();
        }

        if (_summaries.Count == 0) {
            _selectedMissionId = null;
            _highlightRow = -1;
            _table = HighScoreTable.CreateEmpty();
        } else {
            int index = IndexOfMission(previousSelection);
            if (index < 0) {
                index = 0;
                if (!string.IsNullOrEmpty(previousSelection)) {
                    // The requested mission is not on this machine: fall back and drop the stale highlight.
                    _highlightRow = -1;
                }
            }

            _selectedMissionId = _summaries[index].MissionId;
            LoadTable();
        }

        RebuildMissionList();
        UpdateTable();
        UpdateSelectionUi();
        RefreshLocale();
    }

    /// <summary>Selects a mission by index (used by the mouse list and keyboard navigation).</summary>
    public bool SelectMissionAt(int index) {
        if (index < 0 || index >= _summaries.Count) {
            return false;
        }

        string missionId = _summaries[index].MissionId;
        if (string.Equals(missionId, _selectedMissionId, StringComparison.Ordinal)) {
            return true;
        }

        _selectedMissionId = missionId;
        _highlightRow = -1;
        LoadTable();
        UpdateTable();
        UpdateSelectionUi();
        return true;
    }

    /// <summary>Moves the selection by <paramref name="delta"/> rows (wrapping), returning false when empty.</summary>
    public bool MoveSelection(int delta) {
        if (_summaries.Count == 0) {
            return false;
        }

        int current = Math.Max(0, IndexOfMission(_selectedMissionId));
        int next = Mathf.PosMod(current + delta, _summaries.Count);
        return SelectMissionAt(next);
    }

    /// <summary>Drives the responsive layout from a viewport size (also used by the preview self-test).</summary>
    public void ApplyViewportSize(Vector2 viewportSize) {
        EnsureBuilt();
        _metrics.Update(viewportSize);
    }

    /// <summary>Re-resolves all statically localized labels after a language change.</summary>
    public void RefreshLocale() {
        if (!_built) {
            return;
        }

        if (_titleLabel != null) {
            _titleLabel.Text = Tr(TitleKey, TitleFallback);
        }

        if (_missionsHeader != null) {
            _missionsHeader.Text = Tr(MissionsKey, MissionsFallback);
        }

        if (_emptyLabel != null) {
            _emptyLabel.Text = Tr(EmptyKey, EmptyFallback);
        }

        if (_hintLabel != null) {
            _hintLabel.Text = Tr(HintKey, HintFallback);
        }

        if (_backButton != null) {
            _backButton.Text = Tr(BackKey, BackFallback);
        }
    }

    public override void _UnhandledInput(InputEvent @event) {
        if (!IsVisibleInTree()) {
            return;
        }

        if (@event.IsActionPressed("ui_cancel")) {
            OnBackPressed();
            GetViewport()?.SetInputAsHandled();
            return;
        }

        if (_summaries.Count == 0) {
            return;
        }

        if (@event.IsActionPressed("ui_down")) {
            MoveSelection(1);
            GetViewport()?.SetInputAsHandled();
        } else if (@event.IsActionPressed("ui_up")) {
            MoveSelection(-1);
            GetViewport()?.SetInputAsHandled();
        }
    }

    // ---------------------------------------------------------------- build

    void EnsureBuilt() {
        if (_built) {
            return;
        }

        BuildChrome();
        _built = true;
    }

    void BuildChrome() {
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Stop;
        Theme = UiThemeFactory.Build(_metrics);
        UiTextureCache? textures = UiRoot.Instance?.Textures;

        var backdrop = new ColorRect {
            Name = "HighScoreBackdrop",
            Color = UiPalette.Scrim,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        backdrop.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(backdrop);

        var center = new CenterContainer { Name = "HighScoreCenter" };
        center.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(center);

        _panel = UiChrome.MakePanel(textures, _metrics, UiChromeFlavor.Dialog, accentTop: true);
        _panel.Name = "HighScorePanel";
        _panel.CustomMinimumSize = _metrics.PxSize(PanelWidthDesign, PanelHeightDesign);
        center.AddChild(_panel);

        VBoxContainer body = UiChrome.MakePanelBody(_metrics, 28, 16);
        body.Name = "HighScoreBody";
        _panel.AddChild(body);

        PanelContainer banner = UiChrome.MakeBanner(_metrics, Tr(TitleKey, TitleFallback),
            HorizontalAlignment.Left, primary: true);
        banner.Name = "HighScoreTitleBanner";
        body.AddChild(banner);
        _titleLabel = banner.GetChild(0) as Label;

        var content = new HBoxContainer {
            Name = "HighScoreContent",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        content.AddThemeConstantOverride("separation", _metrics.Px(18));
        body.AddChild(content);

        // Left: missions that already have a score file.
        PanelContainer leftCard = UiChrome.MakeCard(_metrics, 16, 14, inset: true);
        leftCard.Name = "MissionColumnCard";
        leftCard.SizeFlagsVertical = SizeFlags.ExpandFill;
        leftCard.CustomMinimumSize = _metrics.PxSize(MissionColumnWidthDesign, 0f);
        content.AddChild(leftCard);

        var left = new VBoxContainer {
            Name = "MissionColumn",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        left.AddThemeConstantOverride("separation", _metrics.Px(10));
        leftCard.AddChild(left);

        _missionsHeader = MakeSectionLabel("MissionsHeader", Tr(MissionsKey, MissionsFallback));
        left.AddChild(_missionsHeader);

        _missionScroll = new ScrollContainer {
            Name = "MissionScroll",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
        };
        left.AddChild(_missionScroll);

        _missionList = new VBoxContainer {
            Name = "MissionList",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _missionList.AddThemeConstantOverride("separation", _metrics.Px(6));
        _missionScroll.AddChild(_missionList);

        // Right: the selected mission's six-row table.
        PanelContainer rightCard = UiChrome.MakeCard(_metrics, 20, 14, inset: true);
        rightCard.Name = "TableColumnCard";
        rightCard.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        rightCard.SizeFlagsVertical = SizeFlags.ExpandFill;
        content.AddChild(rightCard);

        var right = new VBoxContainer {
            Name = "TableColumn",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        right.AddThemeConstantOverride("separation", _metrics.Px(10));
        rightCard.AddChild(right);

        _selectedHeader = MakeSectionLabel("SelectedMissionHeader", string.Empty);
        right.AddChild(_selectedHeader);

        right.AddChild(new HSeparator { Name = "TableRule" });

        var table = new VBoxContainer {
            Name = "TableLines",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        table.AddThemeConstantOverride("separation", _metrics.Px(6));
        right.AddChild(table);

        for (int i = 0; i < TableCapacity; i++) {
            var row = new PanelContainer {
                Name = $"TableLineRow{i}",
                CustomMinimumSize = new Vector2(0f, _metrics.Px(TableRowHeightDesign)),
                MouseFilter = MouseFilterEnum.Ignore,
            };
            row.AddThemeStyleboxOverride("panel", MakeRowStyle(highlighted: false, alternate: i % 2 == 1));

            var label = new Label {
                Name = $"TableLine{i}",
                Text = string.Empty,
                VerticalAlignment = VerticalAlignment.Center,
                AutowrapMode = TextServer.AutowrapMode.Off,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            label.AddThemeFontOverride("font", UiThemeFactory.TabularFont);
            label.AddThemeFontSizeOverride("font_size", _metrics.BodyFontSize);
            label.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
            row.AddChild(label);

            table.AddChild(row);
            _tableRows.Add(row);
            _tableLabels.Add(label);
        }

        _emptyLabel = new Label {
            Name = "EmptyState",
            Text = Tr(EmptyKey, EmptyFallback),
            Visible = false,
            AutowrapMode = TextServer.AutowrapMode.Word,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _emptyLabel.AddThemeFontSizeOverride("font_size", _metrics.BodyFontSize);
        _emptyLabel.AddThemeColorOverride("font_color", UiPalette.TextMuted);
        right.AddChild(_emptyLabel);

        var footer = new HBoxContainer {
            Name = "HighScoreFooter",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        footer.AddThemeConstantOverride("separation", _metrics.Px(14));
        body.AddChild(footer);

        _hintLabel = new Label {
            Name = "HighScoreHint",
            Text = Tr(HintKey, HintFallback),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            AutowrapMode = TextServer.AutowrapMode.Word,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _hintLabel.AddThemeFontSizeOverride("font_size", _metrics.SmallFontSize);
        _hintLabel.AddThemeColorOverride("font_color", UiPalette.TextMuted);
        footer.AddChild(_hintLabel);

        _backButton = UiChrome.MakeGhostButton(_metrics, Tr(BackKey, BackFallback));
        _backButton.Name = "BackButton";
        _backButton.CustomMinimumSize = _metrics.PxSize(BackButtonWidthDesign, BackButtonHeightDesign);
        _backButton.Pressed += OnBackPressed;
        footer.AddChild(_backButton);
    }

    Label MakeSectionLabel(string name, string text) {
        var label = new Label {
            Name = name,
            Text = text,
            AutowrapMode = TextServer.AutowrapMode.Word,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        label.AddThemeFontOverride("font", UiThemeFactory.BoldFont);
        label.AddThemeFontSizeOverride("font_size", _metrics.SmallFontSize);
        label.AddThemeColorOverride("font_color", UiPalette.Accent);
        return label;
    }

    StyleBoxFlat MakeRowStyle(bool highlighted, bool alternate = false) {
        int b1 = Mathf.Max(1, _metrics.Px(1));
        var box = new StyleBoxFlat {
            BgColor = highlighted
                ? UiPalette.AccentWash
                : alternate ? UiPalette.SurfaceCard : UiPalette.WithAlpha(UiPalette.SurfaceCard, 0.45f),
            BorderColor = highlighted ? UiPalette.Accent : UiPalette.BorderDivider,
            BorderWidthLeft = highlighted ? Mathf.Max(3, _metrics.Px(3)) : b1,
            BorderWidthTop = b1,
            BorderWidthRight = b1,
            BorderWidthBottom = b1,
        };
        box.SetCornerRadiusAll(_metrics.Px(6));
        box.ContentMarginLeft = _metrics.Px(14);
        box.ContentMarginRight = _metrics.Px(14);
        box.ContentMarginTop = _metrics.Px(6);
        box.ContentMarginBottom = _metrics.Px(6);
        return box;
    }

    // ---------------------------------------------------------------- data / state

    int IndexOfMission(string? missionId) {
        if (string.IsNullOrEmpty(missionId)) {
            return -1;
        }

        for (int i = 0; i < _summaries.Count; i++) {
            if (string.Equals(_summaries[i].MissionId, missionId, StringComparison.Ordinal)) {
                return i;
            }
        }

        return -1;
    }

    void LoadTable() {
        _table = null;
        if (string.IsNullOrEmpty(_selectedMissionId)) {
            _table = HighScoreTable.CreateEmpty();
            _highlightRow = -1;
            return;
        }

        try {
            var board = new HighScoreBoard(new MissionSaveStore(MissionResultStore.ResolveSaveDirectory()));
            _table = board.Load(_selectedMissionId);
        } catch (Exception e) {
            LastError = e.Message;
            _table = HighScoreTable.CreateEmpty();
        }

        if (_highlightRow >= _table.Count) {
            _highlightRow = -1;
        }
    }

    void RebuildMissionList() {
        _missionGroup = new ButtonGroup();
        if (_missionList == null) {
            return;
        }

        foreach (Node child in _missionList.GetChildren()) {
            _missionList.RemoveChild(child);
            child.QueueFree();
        }

        _missionButtons.Clear();
        if (_summaries.Count == 0) {
            return;
        }

        UiTextureCache? textures = UiRoot.Instance?.Textures;
        for (int i = 0; i < _summaries.Count; i++) {
            MissionHighScoreSummary summary = _summaries[i];
            string text = HighScoreBoard.FormatSummary(summary);
            Button button = UiChrome.MakeButton(textures, _metrics, text);
            button.Name = $"MissionRow{i}";
            button.ToggleMode = true;
            button.ButtonGroup = _missionGroup;
            button.CustomMinimumSize = new Vector2(0f, _metrics.Px(MissionRowHeightDesign));
            button.Alignment = HorizontalAlignment.Left;
            button.ClipText = true;
            button.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            button.TooltipText = text;
            button.AddThemeFontSizeOverride("font_size", _metrics.SmallFontSize);
            int captured = i;
            button.Pressed += () => SelectMissionAt(captured);
            button.SetPressedNoSignal(string.Equals(summary.MissionId, _selectedMissionId, StringComparison.Ordinal));
            _missionList.AddChild(button);
            _missionButtons.Add(button);
        }
    }

    void UpdateTable() {
        HighScoreTable table = _table ?? HighScoreTable.CreateEmpty();
        string[] lines = HighScoreBoard.FormatRows(table, _highlightRow);
        bool empty = IsEmpty;
        for (int i = 0; i < _tableRows.Count; i++) {
            bool hasLine = i < lines.Length;
            string line = hasLine ? lines[i] : string.Empty;
            bool isHighlighted = hasLine && i == _highlightRow;
            bool isEmptySlot = line.Contains(HighScoreBoard.EmptyPlayerName, StringComparison.Ordinal);

            _tableLabels[i].Text = line;
            _tableLabels[i].AddThemeFontOverride("font",
                isHighlighted ? UiThemeFactory.BoldTabularFont : UiThemeFactory.TabularFont);
            _tableLabels[i].AddThemeColorOverride("font_color",
                isHighlighted
                    ? UiPalette.AccentStrong
                    : isEmptySlot ? UiPalette.TextMuted : UiPalette.TextPrimary);
            _tableRows[i].Visible = !empty;
            _tableRows[i].AddThemeStyleboxOverride("panel", MakeRowStyle(isHighlighted, alternate: i % 2 == 1));
        }

        if (_emptyLabel != null) {
            _emptyLabel.Visible = empty;
        }
    }

    void UpdateSelectionUi() {
        for (int i = 0; i < _missionButtons.Count && i < _summaries.Count; i++) {
            bool selected = string.Equals(_summaries[i].MissionId, _selectedMissionId, StringComparison.Ordinal);
            _missionButtons[i].SetPressedNoSignal(selected);
        }

        if (_selectedHeader != null) {
            _selectedHeader.Text = _selectedMissionId ?? string.Empty;
        }
    }

    void UpdateViewportMetrics() {
        Vector2 viewportSize = GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920f, 1080f);
        if (viewportSize.X <= 0f || viewportSize.Y <= 0f) {
            viewportSize = new Vector2(1920f, 1080f);
        }

        _metrics.Update(viewportSize);
    }

    void OnResized() {
        if (IsInsideTree()) {
            UpdateViewportMetrics();
        }
    }

    void OnMetricsChanged() {
        if (!IsInsideTree() || _rebuilding) {
            return;
        }

        RebuildForMetrics();
    }

    void RebuildForMetrics() {
        _rebuilding = true;
        try {
            foreach (Node child in GetChildren()) {
                RemoveChild(child);
                child.QueueFree();
            }

            _panel = null;
            _missionScroll = null;
            _missionList = null;
            _titleLabel = null;
            _missionsHeader = null;
            _selectedHeader = null;
            _emptyLabel = null;
            _hintLabel = null;
            _backButton = null;
            _missionButtons.Clear();
            _tableRows.Clear();
            _tableLabels.Clear();
            _table = null;
            BuildChrome();
            Refresh();
        } finally {
            _rebuilding = false;
        }
    }

    void OnBackPressed() {
        BackRequested?.Invoke();
    }

    static string Tr(string key, string fallback) => UiL10n.Tr(key, fallback);
}
