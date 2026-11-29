using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using BusDriver.Core;
using BusDriver.Core.Game;
using Godot;

namespace BusDriver.UI.MissionSelect;

/// <summary>
/// Transit Cockpit master-detail route dispatch screen: 3×4 compact route cards on the left (12 per
/// page) paired with a live route briefing pane on the right displaying the mission thumbnail artwork,
/// full description, route specs and the primary Drive button.
///
/// <para><b>Selection &amp; launch semantics.</b> Focusing or clicking an unselected card previews it
/// in the detail pane; clicking the already-selected card (card 0 starts selected on each page) or
/// pressing the Drive button launches the route once per visit — preserving single-click launch on
/// <see cref="FirstCard"/> for automated smoke tests while giving players a rich preview flow.</para>
/// </summary>
public partial class MissionSelectScreen : UiScreen {
    /// <summary>Stable router id (also used by <c>ui mission_select</c>).</summary>
    public const string ScreenKey = "mission_select";

    /// <summary>Translation key of the screen banner (also used by the dev self-test).</summary>
    public const string TitleKey = "ui_mission_select";

    /// <summary>Cards shown per page (3 columns × 4 rows).</summary>
    public const int CardsPerPage = 12;

    /// <summary>Columns of the card grid inside the left master pane.</summary>
    public const int Columns = 3;

    const int DesignMarginX = 44;
    const int DesignMarginY = 28;
    const int CardHeightDesign = 148;
    const int IconDesign = 20;
    const int SmallButtonHeightDesign = 42;

    const string IconMaterialDir = "/material/ui/icon/";
    const string MissionArtworkDir = "/material/ui/mission/";

    const string KeyTitle = TitleKey;
    const string FallbackTitle = "MISSION SELECT";
    const string KeyNote = "ui_mission_select_note";
    const string FallbackNote = "SELECT A MISSION";
    const string KeyHint = "ui_mission_select_hint";
    const string FallbackHint = "Choose a route to drive.";
    const string KeyPageOf = "ui_page_of";
    const string FallbackPageOf = "Page {0} of {1}";
    const string KeyPrevPage = "ui_prev_page";
    const string FallbackPrevPage = "Previous";
    const string KeyNextPage = "ui_next_page";
    const string FallbackNextPage = "Next";
    const string KeyTier = "ui_route_tier";
    const string FallbackTier = "Tier";
    const string KeyRank = "ui_route_rank";
    const string FallbackRank = "Rank";
    const string KeyLimit = "ui_route_limit";
    const string FallbackLimit = "Time limit";
    const string KeyVehicle = "ui_route_vehicle";
    const string FallbackVehicle = "Vehicle";
    const string KeyMap = "ui_route_map";
    const string FallbackMap = "Map";
    const string KeyUnsupported = "ui_mission_unsupported";
    const string FallbackUnsupported = "Not available in this build";
    const string KeyBack = "ui_back";
    const string FallbackBack = "BACK";
    const string KeySelectRoute = "ui_select_route";
    const string FallbackSelectRoute = "Drive";

    static readonly Regex LeadingRouteNumber = new(@"^(\d+\s*路|\d+[A-Za-z]?)\b", RegexOptions.Compiled);

    sealed class CardView {
        public MissionCatalogEntry Entry = new();
        public Button Button = null!;
        public Label BadgeLabel = null!;
        public Label Title = null!;
        public Label Meta = null!;
        public Label Unsupported = null!;
        public readonly List<TextureRect> Icons = new();
    }

    readonly List<CardView> _cards = new();
    readonly HashSet<string> _reportedIconNames = new(StringComparer.OrdinalIgnoreCase);

    IReadOnlyList<MissionCatalogEntry> _entries = Array.Empty<MissionCatalogEntry>();
    GridContainer? _grid;
    Control? _emptyState;
    Label? _emptyLabel;
    Label? _bannerLabel;
    Label? _noteLabel;
    Label? _pageLabel;
    Label? _statusLabel;
    Label? _footerHint;
    Label? _footerBack;
    Button? _prevButton;
    Button? _nextButton;
    Button? _backButton;

    // Right detail briefing widgets.
    TextureRect? _detailArtwork;
    Label? _detailArtworkFallback;
    Label? _detailBadge;
    Label? _detailTitle;
    Label? _detailBody;
    Label? _detailTierKey;
    Label? _detailTierVal;
    Label? _detailRankKey;
    Label? _detailRankVal;
    Label? _detailLimitKey;
    Label? _detailLimitVal;
    Label? _detailVehicleKey;
    Label? _detailVehicleVal;
    Label? _detailMapKey;
    Label? _detailMapVal;
    Label? _detailUnsupported;
    Button? _driveButton;
    CardView? _previewedCard;

    int _page;
    bool _choiceRaised;
    string _loadError = string.Empty;

    /// <summary>Raised when the player picked a supported route (at most once per screen visit).</summary>
    public event Action<MissionCatalogEntry>? MissionChosen;

    /// <inheritdoc />
    public override string ScreenName => ScreenKey;

    public IReadOnlyList<MissionCatalogEntry> Entries => _entries;
    public int PageCount => _entries.Count == 0 ? 0 : (_entries.Count + CardsPerPage - 1) / CardsPerPage;
    public int CurrentPage => _page;
    public int CardCount => _cards.Count;
    public int MaxCardsPerPage => CardsPerPage;
    public MissionCatalogEntry? SelectedEntry { get; private set; }
    public string SelectedMissionId => SelectedEntry?.MissionId ?? string.Empty;
    public int ArtworkCount { get; private set; }
    public Control? FirstCard => _cards.Count > 0 ? _cards[0].Button : null;
    public string PageLabelText => _pageLabel?.Text ?? string.Empty;
    public string TitleText => _bannerLabel?.Text ?? string.Empty;

    public IReadOnlyList<MissionCatalogEntry> CurrentPageEntries {
        get {
            var entries = new List<MissionCatalogEntry>(_cards.Count);
            foreach (CardView view in _cards) {
                entries.Add(view.Entry);
            }
            return entries;
        }
    }

    public int UnsupportedCardCount {
        get {
            int count = 0;
            foreach (CardView view in _cards) {
                if (!view.Entry.IsSupported) {
                    count++;
                }
            }
            return count;
        }
    }

    public int DisabledCardCount {
        get {
            int count = 0;
            foreach (CardView view in _cards) {
                if (view.Button.Disabled) {
                    count++;
                }
            }
            return count;
        }
    }

    /// <summary>Chooses the first supported card of the active page (used by the dev self-test).</summary>
    public bool ChooseFirstSupported() {
        foreach (CardView view in _cards) {
            if (view.Entry.IsSupported && !view.Button.Disabled) {
                PreviewCard(view);
                RaiseChosen(view.Entry);
                return true;
            }
        }
        return false;
    }

    public string LoadError => _loadError;
    public bool HasEntries => _entries.Count > 0;

    // ---------------------------------------------------------------- registration / opening

    public static void RegisterInto(UiRouter router) {
        router?.Register(ScreenKey, static () => new MissionSelectScreen());
    }

    public static bool ShowMissionSelect(UiRouter? router) {
        return router != null && router.ShowByName(ScreenKey);
    }

    // ---------------------------------------------------------------- build

    public override void BuildUi() {
        base.BuildUi();
        Name = "MissionSelectScreen";

        LoadCatalog();
        UiChrome.AddBackdrop(this, Textures);

        var margin = new MarginContainer {
            Name = "PageMargin",
            MouseFilter = MouseFilterEnum.Pass,
        };
        margin.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        int padX = Metrics.Px(DesignMarginX);
        int padY = Metrics.Px(DesignMarginY);
        margin.AddThemeConstantOverride("margin_left", padX);
        margin.AddThemeConstantOverride("margin_right", padX);
        margin.AddThemeConstantOverride("margin_top", padY);
        margin.AddThemeConstantOverride("margin_bottom", padY);
        AddChild(margin);

        var page = new VBoxContainer { Name = "Page" };
        page.AddThemeConstantOverride("separation", Metrics.Px(16));
        margin.AddChild(page);

        page.AddChild(BuildHeader());

        var split = new HBoxContainer {
            Name = "DispatchSplit",
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        split.AddThemeConstantOverride("separation", Metrics.Px(18));
        page.AddChild(split);

        split.AddChild(BuildMasterPanel());
        split.AddChild(BuildDetailPanel());

        page.AddChild(BuildFooter());

        RefreshPage(0, focusFirst: false);
    }

    Control BuildHeader() {
        var header = new HBoxContainer { Name = "Header" };
        header.AddThemeConstantOverride("separation", Metrics.Px(16));

        _backButton = UiChrome.MakeGhostButton(Metrics, UiL10n.Tr(KeyBack, FallbackBack));
        _backButton.Name = "BackButton";
        _backButton.CustomMinimumSize = new Vector2(Metrics.Px(104), Metrics.Px(SmallButtonHeightDesign));
        _backButton.Pressed += GoBack;
        header.AddChild(_backButton);

        var divider = new VSeparator { Name = "HeaderRule" };
        header.AddChild(divider);

        var titles = new VBoxContainer {
            Name = "Titles",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        titles.AddThemeConstantOverride("separation", Metrics.Px(2));
        header.AddChild(titles);

        _bannerLabel = MakeLabel(UiL10n.Tr(KeyTitle, FallbackTitle), "MenuTitle", HorizontalAlignment.Left);
        _bannerLabel.Name = "TitleLabel";
        _bannerLabel.AutowrapMode = TextServer.AutowrapMode.Off;
        titles.AddChild(_bannerLabel);

        _noteLabel = UiChrome.MakeCaption(Metrics, UiL10n.Tr(KeyNote, FallbackNote));
        _noteLabel.Name = "Note";
        _noteLabel.AutowrapMode = TextServer.AutowrapMode.Off;
        titles.AddChild(_noteLabel);

        var nav = new HBoxContainer {
            Name = "PageNav",
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        nav.AddThemeConstantOverride("separation", Metrics.Px(8));
        header.AddChild(nav);

        _prevButton = MakeSmallButton(KeyPrevPage, FallbackPrevPage, () => PreviousPage());
        _prevButton.Name = "PreviousPage";
        nav.AddChild(_prevButton);

        _pageLabel = UiChrome.MakeCaption(Metrics, string.Empty, strong: true);
        _pageLabel.Name = "PageLabel";
        _pageLabel.AutowrapMode = TextServer.AutowrapMode.Off;
        _pageLabel.AddThemeFontOverride("font", UiThemeFactory.BoldTabularFont);
        _pageLabel.CustomMinimumSize = new Vector2(Metrics.Px(132), 0);
        _pageLabel.HorizontalAlignment = HorizontalAlignment.Center;
        _pageLabel.VerticalAlignment = VerticalAlignment.Center;
        nav.AddChild(_pageLabel);

        _nextButton = MakeSmallButton(KeyNextPage, FallbackNextPage, () => NextPage());
        _nextButton.Name = "NextPage";
        nav.AddChild(_nextButton);

        return header;
    }

    Control BuildMasterPanel() {
        Panel panel = UiChrome.MakePanel(Textures, Metrics, UiChromeFlavor.Menu, accentTop: false);
        panel.Name = "ContentPanel";
        panel.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        panel.SizeFlagsVertical = SizeFlags.ExpandFill;
        panel.SizeFlagsStretchRatio = 1.65f;

        VBoxContainer body = UiChrome.MakePanelBody(Metrics, 18, 12);
        body.Name = "Content";
        panel.AddChild(body);

        _grid = new GridContainer {
            Name = "Cards",
            Columns = Columns,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _grid.AddThemeConstantOverride("h_separation", Metrics.Px(12));
        _grid.AddThemeConstantOverride("v_separation", Metrics.Px(12));
        body.AddChild(_grid);

        _emptyState = BuildEmptyState();
        body.AddChild(_emptyState);

        _statusLabel = UiChrome.MakeCaption(Metrics, string.Empty);
        _statusLabel.Name = "Status";
        _statusLabel.CustomMinimumSize = new Vector2(0, Metrics.Px(22));
        _statusLabel.AutowrapMode = TextServer.AutowrapMode.Off;
        _statusLabel.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        body.AddChild(_statusLabel);
        return panel;
    }

    Control BuildDetailPanel() {
        Panel panel = UiChrome.MakePanel(Textures, Metrics, UiChromeFlavor.Dialog, accentTop: true);
        panel.Name = "DetailPanel";
        panel.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        panel.SizeFlagsVertical = SizeFlags.ExpandFill;
        panel.SizeFlagsStretchRatio = 1.0f;

        VBoxContainer body = UiChrome.MakePanelBody(Metrics, 22, 14);
        body.Name = "DetailBody";
        panel.AddChild(body);

        // Mission artwork frame (inset GPS route blueprint stage).
        PanelContainer artFrame = UiChrome.MakeCard(Metrics, 16, 12, inset: true);
        artFrame.Name = "ArtworkFrame";
        artFrame.CustomMinimumSize = new Vector2(0, Metrics.Px(200));
        artFrame.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        artFrame.ClipContents = true;
        body.AddChild(artFrame);

        var artStage = new Control {
            Name = "ArtworkStage",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        artFrame.AddChild(artStage);

        _detailArtwork = new TextureRect {
            Name = "ArtworkTexture",
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            Modulate = UiPalette.Accent,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _detailArtwork.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        artStage.AddChild(_detailArtwork);

        _detailArtworkFallback = new Label {
            Name = "ArtworkFallback",
            Text = "ROUTE BRIEFING",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _detailArtworkFallback.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _detailArtworkFallback.AddThemeFontOverride("font", UiThemeFactory.BoldFont);
        _detailArtworkFallback.AddThemeFontSizeOverride("font_size", Metrics.SmallFontSize);
        _detailArtworkFallback.AddThemeColorOverride("font_color", UiPalette.TextMuted);
        artStage.AddChild(_detailArtworkFallback);

        // Route badge + title row.
        var headingRow = new HBoxContainer { Name = "DetailHeading" };
        headingRow.AddThemeConstantOverride("separation", Metrics.Px(10));
        body.AddChild(headingRow);

        PanelContainer badge = UiChrome.MakeBadge(Metrics, "—", UiPalette.Accent, filled: true);
        badge.Name = "DetailBadge";
        _detailBadge = badge.GetChildCount() > 0 ? badge.GetChild<Label>(0) : null;
        headingRow.AddChild(badge);

        _detailTitle = new Label {
            Name = "DetailTitle",
            Text = string.Empty,
            AutowrapMode = TextServer.AutowrapMode.Word,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _detailTitle.AddThemeFontOverride("font", UiThemeFactory.BoldFont);
        _detailTitle.AddThemeFontSizeOverride("font_size", Metrics.TitleFontSize);
        _detailTitle.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        headingRow.AddChild(_detailTitle);

        // Full scrollable route description.
        var descScroll = new ScrollContainer {
            Name = "DetailDescScroll",
            SizeFlagsVertical = SizeFlags.ExpandFill,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
        };
        body.AddChild(descScroll);

        _detailBody = new Label {
            Name = "DetailDescription",
            Text = string.Empty,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _detailBody.AddThemeFontSizeOverride("font_size", Metrics.SmallFontSize);
        _detailBody.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        descScroll.AddChild(_detailBody);

        // Structured spec card.
        PanelContainer specCard = UiChrome.MakeCard(Metrics, 16, 12, inset: true);
        specCard.Name = "DetailSpecs";
        body.AddChild(specCard);

        var specs = new GridContainer {
            Name = "SpecGrid",
            Columns = 2,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        specs.AddThemeConstantOverride("h_separation", Metrics.Px(12));
        specs.AddThemeConstantOverride("v_separation", Metrics.Px(6));
        specCard.AddChild(specs);

        AddSpecRow(specs, out _detailVehicleKey, out _detailVehicleVal);
        AddSpecRow(specs, out _detailLimitKey, out _detailLimitVal);
        AddSpecRow(specs, out _detailTierKey, out _detailTierVal);
        AddSpecRow(specs, out _detailRankKey, out _detailRankVal);
        AddSpecRow(specs, out _detailMapKey, out _detailMapVal);

        _detailUnsupported = new Label {
            Name = "DetailUnsupported",
            Text = string.Empty,
            Visible = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _detailUnsupported.AddThemeFontSizeOverride("font_size", Metrics.SmallFontSize);
        _detailUnsupported.AddThemeColorOverride("font_color", UiPalette.Danger);
        body.AddChild(_detailUnsupported);

        _driveButton = UiChrome.MakeButton(Textures, Metrics, UiL10n.Tr(KeySelectRoute, FallbackSelectRoute), primary: true);
        _driveButton.Name = "DriveButton";
        _driveButton.CustomMinimumSize = new Vector2(0, Metrics.Px(54));
        _driveButton.Pressed += OnDrivePressed;
        body.AddChild(_driveButton);

        return panel;
    }

    void AddSpecRow(GridContainer grid, out Label keyLabel, out Label valueLabel) {
        keyLabel = new Label {
            Text = string.Empty,
            AutowrapMode = TextServer.AutowrapMode.Off,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        keyLabel.AddThemeFontSizeOverride("font_size", Metrics.SmallFontSize);
        keyLabel.AddThemeColorOverride("font_color", UiPalette.TextMuted);
        grid.AddChild(keyLabel);

        valueLabel = new Label {
            Text = string.Empty,
            HorizontalAlignment = HorizontalAlignment.Right,
            AutowrapMode = TextServer.AutowrapMode.Off,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        valueLabel.AddThemeFontOverride("font", UiThemeFactory.BoldTabularFont);
        valueLabel.AddThemeFontSizeOverride("font_size", Metrics.SmallFontSize);
        valueLabel.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        grid.AddChild(valueLabel);
    }

    Control BuildEmptyState() {
        var center = new CenterContainer {
            Name = "EmptyState",
            SizeFlagsVertical = SizeFlags.ExpandFill,
            Visible = false,
        };
        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", Metrics.Px(8));
        center.AddChild(box);
        _emptyLabel = UiChrome.MakeCaption(Metrics, UiL10n.Tr(KeyHint, FallbackHint));
        _emptyLabel.Name = "EmptyHint";
        _emptyLabel.AutowrapMode = TextServer.AutowrapMode.Word;
        _emptyLabel.HorizontalAlignment = HorizontalAlignment.Center;
        box.AddChild(_emptyLabel);
        return center;
    }

    Control BuildFooter() {
        var footer = new HBoxContainer { Name = "Footer" };
        footer.AddThemeConstantOverride("separation", Metrics.Px(16));

        _footerHint = UiChrome.MakeCaption(Metrics, UiL10n.Tr(KeyHint, FallbackHint));
        _footerHint.Name = "HelpHint";
        _footerHint.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _footerHint.AutowrapMode = TextServer.AutowrapMode.Off;
        _footerHint.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        footer.AddChild(_footerHint);

        HBoxContainer escHint = UiChrome.MakeKeycapHint(Metrics, "ESC", UiL10n.Tr(KeyBack, FallbackBack), out _footerBack);
        escHint.Name = "BackHintRow";
        _footerBack.Name = "BackHint";
        footer.AddChild(escHint);
        return footer;
    }

    Button MakeSmallButton(string key, string fallback, Action onPressed) {
        Button button = UiChrome.MakeButton(Textures, Metrics, UiL10n.Tr(key, fallback));
        button.CustomMinimumSize = new Vector2(Metrics.Px(96), Metrics.Px(SmallButtonHeightDesign));
        button.AddThemeFontSizeOverride("font_size", Metrics.SmallFontSize);
        button.Pressed += onPressed;
        return button;
    }

    // ---------------------------------------------------------------- data

    public void LoadCatalog() {
        _loadError = string.Empty;
        try {
            MissionCatalog catalog = MissionCatalogLoader.LoadCatalog();
            _entries = catalog.MenuEntries;
        } catch (Exception e) {
            _entries = Array.Empty<MissionCatalogEntry>();
            _loadError = e.Message;
            GD.Print($"[ui-missions] catalog unavailable: {e.Message}");
        }
        _page = 0;
        GD.Print($"[ui-missions] entries={_entries.Count} errors={(_loadError.Length == 0 ? 0 : 1)} " +
                 $"pages={PageCount}");
    }

    // ---------------------------------------------------------------- paging

    public bool NextPage() {
        if (_page >= PageCount - 1) {
            return false;
        }
        RefreshPage(_page + 1, focusFirst: true);
        return true;
    }

    public bool PreviousPage() {
        if (_page <= 0) {
            return false;
        }
        RefreshPage(_page - 1, focusFirst: true);
        return true;
    }

    public bool SelectPage(int pageIndex) {
        if (pageIndex < 0 || pageIndex >= PageCount) {
            return false;
        }
        RefreshPage(pageIndex, focusFirst: true);
        return true;
    }

    public bool FocusFirstCard() {
        Control? card = FirstCard;
        if (card == null) {
            return false;
        }
        card.GrabFocus();
        return true;
    }

    void RefreshPage(int page, bool focusFirst) {
        if (_grid == null) {
            return;
        }
        int pageCount = PageCount;
        _page = pageCount == 0 ? 0 : Math.Clamp(page, 0, pageCount - 1);

        foreach (Node child in _grid.GetChildren()) {
            _grid.RemoveChild(child);
            child.QueueFree();
        }
        _cards.Clear();
        _previewedCard = null;
        ArtworkCount = 0;

        int start = _page * CardsPerPage;
        int count = Math.Max(0, Math.Min(CardsPerPage, _entries.Count - start));
        for (int i = 0; i < count; i++) {
            CardView view = BuildCard(_entries[start + i], i);
            _cards.Add(view);
            _grid.AddChild(view.Button);
        }

        if (_emptyState != null) {
            _emptyState.Visible = count == 0;
        }
        _grid.Visible = count > 0;

        RefreshCardTexts();
        RefreshNavState();
        WireFocusNeighbours();

        if (_cards.Count > 0) {
            PreviewCard(_cards[0]);
            if (focusFirst) {
                FocusFirstCard();
            }
        } else {
            ClearDetailPane();
        }
    }

    void RefreshNavState() {
        int pages = Math.Max(1, PageCount);
        if (_pageLabel != null) {
            _pageLabel.Text = _entries.Count == 0
                ? string.Empty
                : string.Format(UiL10n.Tr(KeyPageOf, FallbackPageOf), _page + 1, pages);
        }
        if (_prevButton != null) {
            _prevButton.Disabled = _page <= 0;
        }
        if (_nextButton != null) {
            _nextButton.Disabled = PageCount == 0 || _page >= PageCount - 1;
        }
    }

    void WireFocusNeighbours() {
        if (!IsInsideTree()) {
            Callable.From(WireFocusNeighbours).CallDeferred();
            return;
        }
        int count = _cards.Count;
        for (int i = 0; i < count; i++) {
            Button card = _cards[i].Button;
            Button left = _cards[(i + count - 1) % count].Button;
            Button right = _cards[(i + 1) % count].Button;
            int up = i - Columns;
            int down = i + Columns;
            card.FocusNeighborLeft = card.GetPathTo(left);
            card.FocusNeighborRight = card.GetPathTo(right);
            card.FocusNeighborTop = card.GetPathTo(up >= 0 ? _cards[up].Button : card);
            card.FocusNeighborBottom = card.GetPathTo(down < count ? _cards[down].Button : card);
        }
    }

    // ---------------------------------------------------------------- cards

    CardView BuildCard(MissionCatalogEntry entry, int index) {
        bool supported = entry.IsSupported;
        var button = new Button {
            Name = "Card" + index,
            Text = string.Empty,
            FocusMode = FocusModeEnum.All,
            MouseDefaultCursorShape = CursorShape.PointingHand,
            CustomMinimumSize = new Vector2(0, Metrics.Px(CardHeightDesign)),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            Disabled = !supported,
        };
        ApplyCardSkin(button, supported, selected: false);

        var view = new CardView { Entry = entry, Button = button };

        var margin = new MarginContainer { Name = "CardMargin", MouseFilter = MouseFilterEnum.Ignore };
        margin.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        int padX = Metrics.Px(14);
        int padY = Metrics.Px(12);
        margin.AddThemeConstantOverride("margin_left", padX);
        margin.AddThemeConstantOverride("margin_right", padX);
        margin.AddThemeConstantOverride("margin_top", padY);
        margin.AddThemeConstantOverride("margin_bottom", padY);
        button.AddChild(margin);

        var texts = new VBoxContainer {
            Name = "CardText",
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        texts.AddThemeConstantOverride("separation", Metrics.Px(6));
        margin.AddChild(texts);

        // Top row: route number badge + icons.
        var top = new HBoxContainer { Name = "CardTop", MouseFilter = MouseFilterEnum.Ignore };
        top.AddThemeConstantOverride("separation", Metrics.Px(6));
        texts.AddChild(top);

        PanelContainer badge = UiChrome.MakeBadge(Metrics, ExtractRouteBadge(entry, index),
            supported ? UiPalette.Accent : UiPalette.TextDisabled, filled: false);
        badge.Name = "RouteBadge";
        view.BadgeLabel = badge.GetChildCount() > 0 ? badge.GetChild<Label>(0) : new Label();
        top.AddChild(badge);

        top.AddChild(new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore });
        AddIconSlots(view, top);

        // Route title (crisp bold, up to 2 lines).
        view.Title = MakeCardLabel(string.Empty, Metrics.BodyFontSize,
            supported ? UiPalette.TextPrimary : UiPalette.TextDisabled);
        view.Title.Name = "Title";
        view.Title.AddThemeFontOverride("font", UiThemeFactory.BoldFont);
        view.Title.AutowrapMode = TextServer.AutowrapMode.Word;
        view.Title.MaxLinesVisible = 2;
        view.Title.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        texts.AddChild(view.Title);

        texts.AddChild(new Control { SizeFlagsVertical = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore });

        // Compact metadata footer: time limit · vehicle.
        view.Meta = MakeCardLabel(string.Empty, Metrics.MicroFontSize, UiPalette.TextSecondary);
        view.Meta.Name = "Meta";
        view.Meta.AddThemeFontOverride("font", UiThemeFactory.TabularFont);
        view.Meta.AutowrapMode = TextServer.AutowrapMode.Off;
        view.Meta.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        texts.AddChild(view.Meta);

        view.Unsupported = MakeCardLabel(UiL10n.Tr(KeyUnsupported, FallbackUnsupported),
            Metrics.MicroFontSize, UiPalette.Danger);
        view.Unsupported.Name = "Unsupported";
        view.Unsupported.AutowrapMode = TextServer.AutowrapMode.Off;
        view.Unsupported.Visible = !supported;
        texts.AddChild(view.Unsupported);

        button.FocusEntered += () => PreviewCard(view);
        button.Pressed += () => OnCardPressed(view);
        return view;
    }

    Label MakeCardLabel(string text, int fontSize, Color color) {
        var label = new Label {
            Text = text,
            MouseFilter = MouseFilterEnum.Ignore,
            VerticalAlignment = VerticalAlignment.Center,
        };
        label.AddThemeFontSizeOverride("font_size", fontSize);
        label.AddThemeColorOverride("font_color", color);
        return label;
    }

    void ApplyCardSkin(Button button, bool supported, bool selected) {
        Color normalBg = selected
            ? UiPalette.SurfaceCardHover
            : supported ? UiPalette.SurfaceCard : UiPalette.ButtonDisabled;
        Color normalBorder = selected ? UiPalette.Accent : UiPalette.BorderSubtle;
        int leftBorder = selected ? Mathf.Max(4, Metrics.Px(4)) : Mathf.Max(1, Metrics.Px(1));

        StyleBoxFlat MakeBox(Color fill, Color borderColor, int leftW, int otherW) {
            var box = new StyleBoxFlat {
                BgColor = fill,
                BorderColor = borderColor,
                BorderWidthLeft = leftW,
                BorderWidthTop = otherW,
                BorderWidthRight = otherW,
                BorderWidthBottom = otherW,
                ContentMarginLeft = Metrics.Px(12),
                ContentMarginRight = Metrics.Px(12),
                ContentMarginTop = Metrics.Px(10),
                ContentMarginBottom = Metrics.Px(10),
            };
            box.SetCornerRadiusAll(Metrics.Px(8));
            return box;
        }

        int b1 = Mathf.Max(1, Metrics.Px(1));
        int b3 = Mathf.Max(3, Metrics.Px(3));

        button.AddThemeStyleboxOverride("normal", MakeBox(normalBg, normalBorder, leftBorder, b1));
        button.AddThemeStyleboxOverride("hover", MakeBox(
            supported ? UiPalette.SurfaceCardHover : UiPalette.ButtonDisabled,
            supported ? UiPalette.AccentBorder : UiPalette.BorderSubtle,
            supported ? b3 : b1, b1));
        button.AddThemeStyleboxOverride("pressed", MakeBox(UiPalette.SurfaceElevated, UiPalette.AccentStrong, b3, b1));
        button.AddThemeStyleboxOverride("disabled", MakeBox(UiPalette.ButtonDisabled, UiPalette.BorderSubtle, b1, b1));

        var focus = new StyleBoxFlat { BgColor = Colors.Transparent, DrawCenter = false };
        focus.SetBorderWidthAll(Mathf.Max(2, Metrics.Px(2)));
        focus.BorderColor = UiPalette.AccentStrong;
        focus.SetCornerRadiusAll(Metrics.Px(8));
        button.AddThemeStyleboxOverride("focus", focus);
    }

    void AddIconSlots(CardView view, Container parent) {
        if (Textures == null || view.Entry.Icons.Length == 0) {
            return;
        }
        var icons = new HBoxContainer { Name = "Icons", MouseFilter = MouseFilterEnum.Ignore };
        icons.AddThemeConstantOverride("separation", Metrics.Px(3));
        icons.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        parent.AddChild(icons);

        int size = Metrics.Px(IconDesign);
        foreach (string rawName in view.Entry.Icons) {
            string name = (rawName ?? string.Empty).Trim();
            if (name.Length == 0) {
                continue;
            }
            string iconPath = IconMaterialDir + name + ".mat";
            if (!GamePaths.Vfs.Exists(iconPath)) {
                if (_reportedIconNames.Add(name)) {
                    GD.Print($"[ui-missions] icon slot '{name}' has no material ({iconPath}); skipped.");
                }
                continue;
            }
            Texture2D? icon = Textures.LoadMaterialTexture(iconPath);
            if (icon == null) {
                if (_reportedIconNames.Add(name)) {
                    GD.Print($"[ui-missions] icon slot '{name}' has no decodable material; skipped.");
                }
                continue;
            }
            ArtworkCount++;
            var rect = new TextureRect {
                Name = "Icon_" + name,
                Texture = icon,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                CustomMinimumSize = new Vector2(size, size),
                MouseFilter = MouseFilterEnum.Ignore,
            };
            view.Icons.Add(rect);
            icons.AddChild(rect);
        }
    }

    // ---------------------------------------------------------------- detail briefing

    void PreviewCard(CardView view) {
        CardView? previous = _previewedCard;
        _previewedCard = view;
        if (previous != null && previous != view && IsInstanceValid(previous.Button)) {
            ApplyCardSkin(previous.Button, previous.Entry.IsSupported, selected: false);
        }
        if (IsInstanceValid(view.Button)) {
            ApplyCardSkin(view.Button, view.Entry.IsSupported, selected: true);
        }
        RefreshDetailPane();
    }

    void RefreshDetailPane() {
        if (_previewedCard == null) {
            ClearDetailPane();
            return;
        }
        MissionCatalogEntry entry = _previewedCard.Entry;
        bool supported = entry.IsSupported;

        // Try loading mission cover art from VFS.
        Texture2D? art = null;
        if (Textures != null && !string.IsNullOrEmpty(entry.MissionId)) {
            string matPath = MissionArtworkDir + entry.MissionId + ".mat";
            if (GamePaths.Vfs.Exists(matPath)) {
                art = Textures.LoadMaterialTexture(matPath);
            }
        }
        if (_detailArtwork != null) {
            _detailArtwork.Texture = art;
            _detailArtwork.Visible = art != null;
        }
        if (_detailArtworkFallback != null) {
            _detailArtworkFallback.Visible = art == null;
            _detailArtworkFallback.Text = entry.MissionId.ToUpperInvariant();
        }

        if (_detailBadge != null) {
            int idx = _cards.IndexOf(_previewedCard);
            _detailBadge.Text = ExtractRouteBadge(entry, idx >= 0 ? idx : 0);
        }
        if (_detailTitle != null) {
            _detailTitle.Text = MissionTitle(entry);
        }
        if (_detailBody != null) {
            string body = MissionBody(entry);
            _detailBody.Text = body.Length > 0 ? body : UiL10n.Tr(KeyHint, FallbackHint);
        }

        if (_detailVehicleKey != null) _detailVehicleKey.Text = UiL10n.Tr(KeyVehicle, FallbackVehicle);
        if (_detailVehicleVal != null) _detailVehicleVal.Text = ShortenUnitName(entry.VehicleUnitName);

        if (_detailLimitKey != null) _detailLimitKey.Text = UiL10n.Tr(KeyLimit, FallbackLimit);
        if (_detailLimitVal != null) _detailLimitVal.Text = FormatTime(entry.TimeLimit);

        if (_detailTierKey != null) _detailTierKey.Text = UiL10n.Tr(KeyTier, FallbackTier);
        if (_detailTierVal != null) _detailTierVal.Text = entry.Tier.ToString();

        if (_detailRankKey != null) _detailRankKey.Text = UiL10n.Tr(KeyRank, FallbackRank);
        if (_detailRankVal != null) _detailRankVal.Text = entry.Rank.ToString();

        if (_detailMapKey != null) _detailMapKey.Text = UiL10n.Tr(KeyMap, FallbackMap);
        if (_detailMapVal != null) _detailMapVal.Text = entry.MapName;

        if (_detailUnsupported != null) {
            _detailUnsupported.Text = UiL10n.Tr(KeyUnsupported, FallbackUnsupported);
            _detailUnsupported.Visible = !supported;
        }
        if (_driveButton != null) {
            _driveButton.Text = UiL10n.Tr(KeySelectRoute, FallbackSelectRoute);
            _driveButton.Disabled = !supported;
        }
    }

    void ClearDetailPane() {
        if (_detailArtwork != null) _detailArtwork.Visible = false;
        if (_detailArtworkFallback != null) _detailArtworkFallback.Visible = true;
        if (_detailBadge != null) _detailBadge.Text = "—";
        if (_detailTitle != null) _detailTitle.Text = string.Empty;
        if (_detailBody != null) _detailBody.Text = string.Empty;
        if (_driveButton != null) _driveButton.Disabled = true;
    }

    // ---------------------------------------------------------------- text / selection

    void RefreshCardTexts() {
        for (int i = 0; i < _cards.Count; i++) {
            CardView view = _cards[i];
            MissionCatalogEntry entry = view.Entry;
            bool supported = entry.IsSupported;

            string fullTitle = MissionTitle(entry);
            view.BadgeLabel.Text = ExtractRouteBadge(entry, i);
            view.Title.Text = fullTitle;
            view.Meta.Text = $"{FormatTime(entry.TimeLimit)}  ·  {ShortenUnitName(entry.VehicleUnitName)}  ·  T{entry.Tier}";
            view.Unsupported.Text = UiL10n.Tr(KeyUnsupported, FallbackUnsupported);
            view.Unsupported.Visible = !supported;
            view.Title.AddThemeColorOverride("font_color",
                supported ? UiPalette.TextPrimary : UiPalette.TextDisabled);
        }

        if (_statusLabel != null) {
            _statusLabel.Text = _loadError.Length > 0
                ? $"Mission catalog: {_loadError}"
                : string.Empty;
        }

        RefreshDetailPane();
    }

    static string ExtractRouteBadge(MissionCatalogEntry entry, int index) {
        string title = MissionTitle(entry);
        Match m = LeadingRouteNumber.Match(title);
        if (m.Success) {
            return m.Groups[1].Value.Replace(" ", "");
        }
        return $"#{index + 1:00}";
    }

    /// <summary>Card title: original <c>short_desc</c> inline tokens, falling back to the mission id.</summary>
    public static string MissionTitle(MissionCatalogEntry entry) {
        string raw = entry.ShortDesc;
        string text = string.IsNullOrWhiteSpace(raw)
            ? entry.MissionId
            : UiL10n.ResolveInlineTokens(raw).Trim();
        return string.IsNullOrWhiteSpace(text) ? entry.MissionId : text;
    }

    /// <summary>Card body: original <c>long_desc</c> inline tokens (empty when the data has none).</summary>
    public static string MissionBody(MissionCatalogEntry entry) {
        string raw = entry.LongDesc;
        if (string.IsNullOrWhiteSpace(raw)) {
            return string.Empty;
        }
        return UiL10n.ResolveInlineTokens(raw).Trim();
    }

    /// <summary>"vehicle.remark1" → "remark1".</summary>
    public static string ShortenUnitName(string unitName) {
        string name = (unitName ?? string.Empty).Trim();
        const string prefix = "vehicle.";
        return name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? name[prefix.Length..] : name;
    }

    /// <summary>Time limit in the mission list: <c>250</c> → <c>4:10</c>; 0/negative → em dash.</summary>
    public static string FormatTime(int seconds) {
        if (seconds <= 0) {
            return "—";
        }
        return $"{seconds / 60}:{seconds % 60:00}";
    }

    void OnCardPressed(CardView view) {
        if (view.Entry == null || !view.Entry.IsSupported) {
            return;
        }
        // If this card is already previewed (e.g. card 0 on open, or second click), launch immediately.
        if (_previewedCard == view) {
            RaiseChosen(view.Entry);
        } else {
            PreviewCard(view);
        }
    }

    void OnDrivePressed() {
        if (_previewedCard?.Entry is { IsSupported: true } entry) {
            RaiseChosen(entry);
        }
    }

    void RaiseChosen(MissionCatalogEntry entry) {
        if (_choiceRaised || entry == null) {
            return;
        }
        _choiceRaised = true;
        SelectedEntry = entry;
        if (_statusLabel != null) {
            _statusLabel.Text = UiL10n.Tr(KeySelectRoute, FallbackSelectRoute) + ": " + MissionTitle(entry);
        }
        GD.Print($"[ui-missions] chosen '{entry.MissionId}' ({entry.RoutePath})");
        MissionChosen?.Invoke(entry);
    }

    // ---------------------------------------------------------------- screen events

    public override void OnShow() {
        _choiceRaised = false;
        SelectedEntry = null;
        if (_statusLabel != null) {
            _statusLabel.Text = _loadError.Length > 0 ? $"Mission catalog: {_loadError}" : string.Empty;
        }
        WireFocusNeighbours();
        if (HasEntries) {
            if (_cards.Count > 0) {
                PreviewCard(_cards[0]);
            }
            FocusFirstCard();
        }
        UiChrome.AnimateFadeIn(this, 0.16f);
    }

    public override void OnLocaleChanged() {
        RefreshTexts();
        RefreshCardTexts();
    }

    public override void OnThemeChanged(Theme theme) {
        RefreshTexts();
        RefreshCardTexts();
    }

    void RefreshTexts() {
        if (_bannerLabel != null) {
            _bannerLabel.Text = UiL10n.Tr(KeyTitle, FallbackTitle);
        }
        if (_noteLabel != null) {
            _noteLabel.Text = UiL10n.Tr(KeyNote, FallbackNote);
        }
        if (_prevButton != null) {
            _prevButton.Text = UiL10n.Tr(KeyPrevPage, FallbackPrevPage);
        }
        if (_nextButton != null) {
            _nextButton.Text = UiL10n.Tr(KeyNextPage, FallbackNextPage);
        }
        if (_backButton != null) {
            _backButton.Text = UiL10n.Tr(KeyBack, FallbackBack);
        }
        if (_footerHint != null) {
            _footerHint.Text = UiL10n.Tr(KeyHint, FallbackHint);
        }
        if (_footerBack != null) {
            _footerBack.Text = UiL10n.Tr(KeyBack, FallbackBack);
        }
        if (_emptyLabel != null && _entries.Count == 0) {
            _emptyLabel.Text = UiL10n.Tr(KeyHint, FallbackHint);
        }
        RefreshNavState();
        RefreshDetailPane();
    }

    void GoBack() {
        Router?.Back();
    }

    public override void _UnhandledKeyInput(InputEvent @event) {
        if (@event is not InputEventKey key || !key.Pressed || key.Echo) {
            return;
        }
        switch (key.Keycode) {
            case Key.Escape:
                GoBack();
                GetViewport().SetInputAsHandled();
                break;
            case Key.Pageup:
                PreviousPage();
                GetViewport().SetInputAsHandled();
                break;
            case Key.Pagedown:
                NextPage();
                GetViewport().SetInputAsHandled();
                break;
        }
    }
}
