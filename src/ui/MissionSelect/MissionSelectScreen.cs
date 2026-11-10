using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.Game;
using Godot;

namespace BusDriver.UI.MissionSelect;

/// <summary>
/// M2 mission/route selection screen (docs/ui-development-plan.md §5 M2).
///
/// <para><b>Data.</b> The screen is a pure view over <see cref="MissionCatalog.MenuEntries"/>; the
/// catalog is read on <see cref="UiScreen.BuildUi"/> (never cached statically, so it sees whatever VFS
/// layer <c>GameBootstrap</c> mounted by then) and failures degrade to the empty-state hint instead of
/// throwing. Cards show the original route-list fields: title/short description from
/// <c>short_desc</c> inline tokens, long description, tier/rank, time limit, vehicle and map, plus the
/// four icon slots (<c>/material/ui/icon/*.mat</c>) and the mission artwork
/// (<c>/material/ui/mission/&lt;id&gt;.mat</c>).</para>
///
/// <para><b>Paging.</b> The original list had 13 fixed slots (ids 3000…3012) while the catalog has
/// ~39 listed routes, so the port pages 12 cards per page (4 columns × 3 rows). Page state is exposed
/// for the router/console and the dev self-test; <see cref="MissionChosen"/> fires at most once per
/// screen visit so a double press cannot launch two routes.</para>
///
/// <para><b>Wiring.</b> Owned by the Lead's <c>UiScreenRegistry</c>: <see cref="RegisterInto"/> writes a
/// lazy factory, <see cref="ShowMissionSelect"/> opens it by name if registered. The main menu's PLAY
/// button already calls <c>router.ShowByName("mission_select")</c>.</para>
/// </summary>
public partial class MissionSelectScreen : UiScreen {
    /// <summary>Stable router id (also used by <c>ui mission_select</c>).</summary>
    public const string ScreenKey = "mission_select";

    /// <summary>Translation key of the screen banner (also used by the dev self-test).</summary>
    public const string TitleKey = "ui_mission_select";

    /// <summary>Cards shown per page (original list had 13 fixed slots; 12 keeps a clean 4×3 grid).</summary>
    public const int CardsPerPage = 12;

    /// <summary>Columns of the card grid.</summary>
    public const int Columns = 4;

    // Design-pixel layout constants (scaled through UiMetrics.Px).
    const int DesignMargin = 48;
    const int CardHeightDesign = 208;
    const int IconDesign = 26;
    const int SmallButtonHeightDesign = 56;

    // Original artwork roots (VFS-relative).
    const string IconMaterialDir = "/material/ui/icon/";

    // Translation keys (English fallback; missing keys stay readable instead of showing raw ids).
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

    /// <summary>One card's widgets; plain C# holder so the screen can refresh text without rebuilding.</summary>
    sealed class CardView {
        public MissionCatalogEntry Entry = new();
        public Button Button = null!;
        public Label Title = null!;
        public Label Description = null!;
        public Label MetaA = null!;
        public Label MetaB = null!;
        public Label Unsupported = null!;
        public readonly List<TextureRect> Icons = new();
    }

    readonly List<CardView> _cards = new();
    readonly HashSet<string> _reportedIconNames = new(StringComparer.OrdinalIgnoreCase);

    IReadOnlyList<MissionCatalogEntry> _entries = Array.Empty<MissionCatalogEntry>();
    GridContainer? _grid;
    Control? _emptyState;
    Label? _emptyLabel;
    PanelContainer? _banner;
    Label? _bannerLabel;
    Label? _noteLabel;
    Label? _pageLabel;
    Label? _statusLabel;
    Label? _footerHint;
    Label? _footerBack;
    Button? _prevButton;
    Button? _nextButton;
    Button? _backButton;

    int _page;
    bool _choiceRaised;
    string _loadError = string.Empty;

    /// <summary>Raised when the player picked a supported route (at most once per screen visit).</summary>
    public event Action<MissionCatalogEntry>? MissionChosen;

    /// <inheritdoc />
    public override string ScreenName => ScreenKey;

    /// <summary>Routes listed by the catalog (empty when the VFS is missing or the catalog failed).</summary>
    public IReadOnlyList<MissionCatalogEntry> Entries => _entries;

    /// <summary>Number of pages; 0 while the catalog is empty.</summary>
    public int PageCount => _entries.Count == 0 ? 0 : (_entries.Count + CardsPerPage - 1) / CardsPerPage;

    /// <summary>Zero-based current page index.</summary>
    public int CurrentPage => _page;

    /// <summary>Cards currently built for the active page.</summary>
    public int CardCount => _cards.Count;

    /// <summary>Cards that could be built at most for a full page.</summary>
    public int MaxCardsPerPage => CardsPerPage;

    /// <summary>Route chosen on this visit, or <c>null</c>.</summary>
    public MissionCatalogEntry? SelectedEntry { get; private set; }

    /// <summary>Id of <see cref="SelectedEntry"/> (empty when nothing was chosen).</summary>
    public string SelectedMissionId => SelectedEntry?.MissionId ?? string.Empty;

    /// <summary>Number of original artwork textures (mission thumbnail + icon slots) resolved through the VFS.</summary>
    public int ArtworkCount { get; private set; }

    /// <summary>First focusable card of the active page (used by OnShow and the self-test).</summary>
    public Control? FirstCard => _cards.Count > 0 ? _cards[0].Button : null;

    /// <summary>Current page caption ("Page 1 of 4"), useful for assertions/logging.</summary>
    public string PageLabelText => _pageLabel?.Text ?? string.Empty;

    /// <summary>Localized banner title, exposed for the self-test.</summary>
    public string TitleText => _bannerLabel?.Text ?? string.Empty;

    /// <summary>Entries of the active page (snapshot, in card order).</summary>
    public IReadOnlyList<MissionCatalogEntry> CurrentPageEntries {
        get {
            var entries = new List<MissionCatalogEntry>(_cards.Count);
            foreach (CardView view in _cards) {
                entries.Add(view.Entry);
            }
            return entries;
        }
    }

    /// <summary>Cards whose route is not implemented in this build (should be disabled).</summary>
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

    /// <summary>Cards currently marked disabled (must match <see cref="UnsupportedCardCount"/>).</summary>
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
                OnCardPressed(view);
                return true;
            }
        }
        return false;
    }

    /// <summary>Non-empty when the catalog could not be loaded (diagnostics only).</summary>
    public string LoadError => _loadError;

    /// <summary>True when the catalog loaded at least one listed route.</summary>
    public bool HasEntries => _entries.Count > 0;

    // ---------------------------------------------------------------- registration / opening

    /// <summary>Registers this screen with <paramref name="router"/> (called by <c>UiScreenRegistry</c>).</summary>
    public static void RegisterInto(UiRouter router) {
        router?.Register(ScreenKey, static () => new MissionSelectScreen());
    }

    /// <summary>Opens the screen by name; returns false when no factory is registered.</summary>
    public static bool ShowMissionSelect(UiRouter? router) {
        return router != null && router.ShowByName(ScreenKey);
    }

    // ---------------------------------------------------------------- build

    /// <inheritdoc />
    public override void BuildUi() {
        base.BuildUi();
        Name = "MissionSelectScreen";

        LoadCatalog();
        BuildBackground();

        var margin = new MarginContainer {
            Name = "PageMargin",
            MouseFilter = MouseFilterEnum.Pass,
        };
        margin.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        int pad = Metrics.Px(DesignMargin);
        margin.AddThemeConstantOverride("margin_left", pad);
        margin.AddThemeConstantOverride("margin_right", pad);
        margin.AddThemeConstantOverride("margin_top", Metrics.Px(DesignMargin / 2));
        margin.AddThemeConstantOverride("margin_bottom", Metrics.Px(DesignMargin / 2));
        AddChild(margin);

        var page = new VBoxContainer { Name = "Page" };
        page.AddThemeConstantOverride("separation", Metrics.Px(24));
        margin.AddChild(page);

        page.AddChild(BuildHeader());

        Panel panel = UiChrome.MakePanel(Textures, Metrics, UiChromeFlavor.Menu);
        panel.Name = "ContentPanel";
        panel.SizeFlagsVertical = SizeFlags.ExpandFill;
        page.AddChild(panel);

        VBoxContainer body = UiChrome.MakePanelBody(Metrics, 22, 16);
        body.Name = "Content";
        panel.AddChild(body);

        _grid = new GridContainer {
            Name = "Cards",
            Columns = Columns,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        _grid.AddThemeConstantOverride("h_separation", Metrics.Px(16));
        _grid.AddThemeConstantOverride("v_separation", Metrics.Px(16));
        body.AddChild(_grid);

        _emptyState = BuildEmptyState();
        body.AddChild(_emptyState);

        _statusLabel = UiChrome.MakeCaption(Metrics, string.Empty);
        _statusLabel.Name = "Status";
        _statusLabel.CustomMinimumSize = new Vector2(0, Metrics.Px(44));
        _statusLabel.AutowrapMode = TextServer.AutowrapMode.Off;
        _statusLabel.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        body.AddChild(_statusLabel);

        page.AddChild(BuildFooter());

        RefreshPage(0, focusFirst: false);
    }

    void BuildBackground() {
        var backdrop = new ColorRect {
            Name = "Backdrop",
            Color = UiPalette.Backdrop,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        backdrop.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(backdrop);

        // Same warm vertical gradient as the main menu so screen transitions stay visually consistent.
        var gradient = new Gradient {
            Colors = [UiPalette.Backdrop, UiPalette.FromArgb(0xFF4A3626), UiPalette.FromArgb(0xFF2A1F18)],
            Offsets = [0f, 0.55f, 1f],
        };
        var backgroundImage = new TextureRect {
            Name = "Gradient",
            Texture = new GradientTexture2D {
                Gradient = gradient,
                Width = 16,
                Height = 256,
                FillFrom = new Vector2(0.5f, 0f),
                FillTo = new Vector2(0.5f, 1f),
            },
            StretchMode = TextureRect.StretchModeEnum.Scale,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        backgroundImage.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(backgroundImage);
    }

    Control BuildHeader() {
        var header = new HBoxContainer { Name = "Header" };
        header.AddThemeConstantOverride("separation", Metrics.Px(20));

        var titles = new VBoxContainer {
            Name = "Titles",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        titles.AddThemeConstantOverride("separation", Metrics.Px(2));
        header.AddChild(titles);

        _banner = UiChrome.MakeBanner(Metrics, UiL10n.Tr(KeyTitle, FallbackTitle), HorizontalAlignment.Left);
        _banner.Name = "TitleBanner";
        _bannerLabel = _banner.GetChildCount() > 0 ? _banner.GetChild(0) as Label : null;
        titles.AddChild(_banner);

        _noteLabel = UiChrome.MakeCaption(Metrics, UiL10n.Tr(KeyNote, FallbackNote), strong: true);
        _noteLabel.Name = "Note";
        _noteLabel.AutowrapMode = TextServer.AutowrapMode.Off;
        titles.AddChild(_noteLabel);

        var nav = new HBoxContainer {
            Name = "PageNav",
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        nav.AddThemeConstantOverride("separation", Metrics.Px(10));
        header.AddChild(nav);

        _prevButton = MakeSmallButton(KeyPrevPage, FallbackPrevPage, () => PreviousPage());
        _prevButton.Name = "PreviousPage";
        nav.AddChild(_prevButton);

        _pageLabel = UiChrome.MakeCaption(Metrics, string.Empty, strong: true);
        _pageLabel.Name = "PageLabel";
        _pageLabel.AutowrapMode = TextServer.AutowrapMode.Off;
        _pageLabel.CustomMinimumSize = new Vector2(Metrics.Px(220), 0);
        _pageLabel.HorizontalAlignment = HorizontalAlignment.Center;
        _pageLabel.VerticalAlignment = VerticalAlignment.Center;
        nav.AddChild(_pageLabel);

        _nextButton = MakeSmallButton(KeyNextPage, FallbackNextPage, () => NextPage());
        _nextButton.Name = "NextPage";
        nav.AddChild(_nextButton);

        _backButton = MakeSmallButton(KeyBack, FallbackBack, GoBack);
        _backButton.Name = "BackButton";
        nav.AddChild(_backButton);

        return header;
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

        _footerBack = UiChrome.MakeCaption(Metrics, "ESC  " + UiL10n.Tr(KeyBack, FallbackBack));
        _footerBack.Name = "BackHint";
        _footerBack.HorizontalAlignment = HorizontalAlignment.Right;
        _footerBack.SizeFlagsHorizontal = SizeFlags.ShrinkEnd;
        _footerBack.AutowrapMode = TextServer.AutowrapMode.Off;
        footer.AddChild(_footerBack);
        return footer;
    }

    Button MakeSmallButton(string key, string fallback, Action onPressed) {
        Button button = UiChrome.MakeButton(Textures, Metrics, UiL10n.Tr(key, fallback));
        button.CustomMinimumSize = new Vector2(0, Metrics.Px(SmallButtonHeightDesign));
        button.AddThemeFontSizeOverride("font_size", Metrics.SmallFontSize);
        button.Pressed += onPressed;
        return button;
    }

    // ---------------------------------------------------------------- data

    /// <summary>Loads (or reloads) the mission catalog from the mounted VFS; never throws.</summary>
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

    /// <summary>Advances one page; returns false at the last page.</summary>
    public bool NextPage() {
        if (_page >= PageCount - 1) {
            return false;
        }
        RefreshPage(_page + 1, focusFirst: true);
        return true;
    }

    /// <summary>Goes back one page; returns false at the first page.</summary>
    public bool PreviousPage() {
        if (_page <= 0) {
            return false;
        }
        RefreshPage(_page - 1, focusFirst: true);
        return true;
    }

    /// <summary>Jumps to a zero-based page; returns false when out of range.</summary>
    public bool SelectPage(int pageIndex) {
        if (pageIndex < 0 || pageIndex >= PageCount) {
            return false;
        }
        RefreshPage(pageIndex, focusFirst: true);
        return true;
    }

    /// <summary>Focuses the first card of the active page (returns false when the page is empty).</summary>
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
        ArtworkCount = 0;

        int start = _page * CardsPerPage;
        int count = Math.Max(0, Math.Min(CardsPerPage, _entries.Count - start));
        for (int i = 0; i < count; i++) {
            CardView view = BuildCard(_entries[start + i], i);
            _cards.Add(view);
            _grid.AddChild(view.Button);
        }

        WireFocusNeighbours();
        RefreshNavState();
        RefreshCardTexts();

        bool empty = _entries.Count == 0;
        _grid.Visible = !empty;
        if (_emptyState != null) {
            _emptyState.Visible = empty;
        }
        if (_emptyLabel != null) {
            _emptyLabel.Text = empty
                ? UiL10n.Tr(KeyHint, FallbackHint)
                : string.Empty;
        }

        if (focusFirst && !empty) {
            FocusFirstCard();
        }

        GD.Print($"[ui-missions] page={_page + 1}/{Math.Max(1, pageCount)} cards={_cards.Count} " +
                 $"art={ArtworkCount}");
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

    /// <summary>Explicit Left/Right/Up/Down neighbours inside the 4×3 grid (Tab order is the build order).</summary>
    void WireFocusNeighbours() {
        // GetPathTo() needs both nodes inside the tree; during BuildUi the screen has not been mounted
        // yet, so retry on the next idle frame (and again on every OnShow after the tree is live).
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
            Disabled = !supported,
        };
        ApplyCardSkin(button, supported);

        var view = new CardView { Entry = entry, Button = button };

        var margin = new MarginContainer { Name = "CardMargin", MouseFilter = MouseFilterEnum.Ignore };
        margin.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        int pad = Metrics.Px(12);
        margin.AddThemeConstantOverride("margin_left", pad);
        margin.AddThemeConstantOverride("margin_right", pad);
        margin.AddThemeConstantOverride("margin_top", pad);
        margin.AddThemeConstantOverride("margin_bottom", pad);
        button.AddChild(margin);

        var row = new HBoxContainer { Name = "CardRow", MouseFilter = MouseFilterEnum.Ignore };
        row.AddThemeConstantOverride("separation", Metrics.Px(14));
        margin.AddChild(row);

        var texts = new VBoxContainer {
            Name = "CardText",
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        texts.AddThemeConstantOverride("separation", Metrics.Px(5));
        row.AddChild(texts);

        var top = new HBoxContainer { Name = "CardTop", MouseFilter = MouseFilterEnum.Ignore };
        top.AddThemeConstantOverride("separation", Metrics.Px(8));
        texts.AddChild(top);

        view.Title = MakeCardLabel(string.Empty, Metrics.BodyFontSize, supported ? UiPalette.TextPrimary : UiPalette.TextDisabled);
        view.Title.Name = "Title";
        view.Title.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        view.Title.AutowrapMode = TextServer.AutowrapMode.Off;
        view.Title.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        top.AddChild(view.Title);

        AddIconSlots(view, top);

        view.Description = MakeCardLabel(string.Empty, Metrics.SmallFontSize, UiPalette.TextMuted);
        view.Description.Name = "Description";
        view.Description.AutowrapMode = TextServer.AutowrapMode.Word;
        view.Description.MaxLinesVisible = 2;
        view.Description.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        texts.AddChild(view.Description);

        view.MetaA = MakeCardLabel(string.Empty, Metrics.SmallFontSize, UiPalette.TextPrimary);
        view.MetaA.Name = "MetaA";
        view.MetaA.AutowrapMode = TextServer.AutowrapMode.Off;
        view.MetaA.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        texts.AddChild(view.MetaA);

        view.MetaB = MakeCardLabel(string.Empty, Metrics.SmallFontSize, UiPalette.TextMuted);
        view.MetaB.Name = "MetaB";
        view.MetaB.AutowrapMode = TextServer.AutowrapMode.Off;
        view.MetaB.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        texts.AddChild(view.MetaB);

        view.Unsupported = MakeCardLabel(UiL10n.Tr(KeyUnsupported, FallbackUnsupported),
            Metrics.SmallFontSize, UiPalette.Danger);
        view.Unsupported.Name = "Unsupported";
        view.Unsupported.AutowrapMode = TextServer.AutowrapMode.Off;
        view.Unsupported.Visible = !supported;
        texts.AddChild(view.Unsupported);

        texts.AddChild(new Control { SizeFlagsVertical = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore });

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

    void ApplyCardSkin(Button button, bool supported) {
        Color plate = supported ? UiPalette.MenuButtonNormal : UiPalette.ButtonDisabled;
        Color border = UiPalette.Menu;
        StyleBoxFlat MakeBox(Color fill, Color borderColor, int borderWidth) {
            var box = new StyleBoxFlat {
                BgColor = fill,
                BorderColor = borderColor,
                ContentMarginLeft = Metrics.Px(14),
                ContentMarginRight = Metrics.Px(14),
                ContentMarginTop = Metrics.Px(10),
                ContentMarginBottom = Metrics.Px(10),
            };
            box.SetBorderWidthAll(Metrics.Px(borderWidth));
            box.SetCornerRadiusAll(Metrics.Px(4));
            return box;
        }

        button.AddThemeStyleboxOverride("normal", MakeBox(plate, border, 2));
        button.AddThemeStyleboxOverride("hover", MakeBox(supported ? UiPalette.ButtonHover : plate, UiPalette.Menu, 2));
        button.AddThemeStyleboxOverride("pressed", MakeBox(UiPalette.ButtonPressed, UiPalette.Menu, 2));
        button.AddThemeStyleboxOverride("disabled", MakeBox(UiPalette.ButtonDisabled, UiPalette.TextDisabled, 2));

        var focus = new StyleBoxFlat { BgColor = Colors.Transparent, DrawCenter = false };
        focus.SetBorderWidthAll(Metrics.Px(3));
        focus.BorderColor = UiPalette.AccentStrong;
        focus.SetCornerRadiusAll(Metrics.Px(4));
        button.AddThemeStyleboxOverride("focus", focus);
    }

    void AddIconSlots(CardView view, Container parent) {
        if (Textures == null || view.Entry.Icons.Length == 0) {
            return;
        }
        var icons = new HBoxContainer { Name = "Icons", MouseFilter = MouseFilterEnum.Ignore };
        icons.AddThemeConstantOverride("separation", Metrics.Px(4));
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

    // ---------------------------------------------------------------- text / selection

    void RefreshCardTexts() {
        foreach (CardView view in _cards) {
            MissionCatalogEntry entry = view.Entry;
            bool supported = entry.IsSupported;

            view.Title.Text = MissionTitle(entry);
            view.Description.Text = MissionBody(entry);
            view.Description.Visible = view.Description.Text.Length > 0;

            view.MetaA.Text = string.Format("{0}: {1}    {2}: {3}    {4}: {5}",
                UiL10n.Tr(KeyTier, FallbackTier), entry.Tier,
                UiL10n.Tr(KeyRank, FallbackRank), entry.Rank,
                UiL10n.Tr(KeyLimit, FallbackLimit), FormatTime(entry.TimeLimit));

            view.MetaB.Text = string.Format("{0}: {1}    {2}: {3}",
                UiL10n.Tr(KeyVehicle, FallbackVehicle), ShortenUnitName(entry.VehicleUnitName),
                UiL10n.Tr(KeyMap, FallbackMap), entry.MapName);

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

    /// <summary>"vehicle.remark1" → "remark1" (routes list shows the short name).</summary>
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
        RaiseChosen(view.Entry);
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

    /// <inheritdoc />
    public override void OnShow() {
        _choiceRaised = false;
        SelectedEntry = null;
        if (_statusLabel != null) {
            _statusLabel.Text = _loadError.Length > 0 ? $"Mission catalog: {_loadError}" : string.Empty;
        }
        WireFocusNeighbours();
        if (HasEntries) {
            FocusFirstCard();
        }
    }

    /// <inheritdoc />
    public override void OnLocaleChanged() {
        RefreshTexts();
        RefreshCardTexts();
    }

    /// <inheritdoc />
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
            _footerBack.Text = "ESC  " + UiL10n.Tr(KeyBack, FallbackBack);
        }
        if (_emptyLabel != null && _entries.Count == 0) {
            _emptyLabel.Text = UiL10n.Tr(KeyHint, FallbackHint);
        }
        RefreshNavState();
    }

    void GoBack() {
        Router?.Back();
    }

    /// <inheritdoc />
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
