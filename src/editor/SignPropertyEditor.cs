using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using BusDriver.Core;
using BusDriver.Core.Editor;
using BusDriver.Core.fs;
using BusDriver.Core.world;
using Godot;

namespace BusDriver.Editor;

/// <summary>
/// Signs Properties dialog (original editor): per-road sign list with Add/Remove and the per-sign
/// model/offset/rotation plus the three "additional board" rows (board, direction, text, road, arrow).
/// Only a Close button: edits are applied when the dialog closes / OK-equivalent.
///
/// <para><b>Original layout.</b> The original editor (see <c>recon/si-sign-report.md</c> §9) fills the
/// sign list with <c>"Sign #%02d"</c>, the model dropdown with the <c>sign_model_t</c> resource names, and
/// a new sign defaults to <c>posCoef = 0.5</c>, every other field 0. This dialog mirrors that: the row
/// order is list → model → placement values → the three "additional board information" rows, and the
/// only button is <c>Close</c> (primary), which applies the whole list.</para>
///
/// <para><b>Board data.</b> Each sign carries three sub-records (<c>data1..data3</c>) that feed the
/// navigation-plate overlays of the sign model; the sign flag packs one 2-bit arrow code and one 4-bit
/// compass code per board (<c>sign.def</c> first column <c>BoardKind</c> says how many are used:
/// −1 = single common text board, 0 = none, 1..3 = that many navigation boards).</para>
///
/// <para><b>Token dropdowns.</b> Text #1/Text #2 list the <c>city.pmd</c> look tokens and Road lists the
/// <c>road.pmd</c> look tokens (the same plates <c>SignOverlay</c> resolves at runtime); token 0 is
/// "None". Tokens that are not part of the shipped look list (modded/unknown) are appended on demand so
/// round-tripping never loses them.</para>
/// </summary>
public sealed class SignPropertyEditor : IOriginPropertyPage {
    public const string Title = "Signs Properties";

    /// <summary>Flag bit marking "align the sign with the road direction".</summary>
    public const uint FollowRoadFlag = 0x01000000;

    /// <summary>Lower 6 flag bits: arrow code (2 bits) for boards 0..2.</summary>
    public const uint MaskArrows = 0x0000003F;

    /// <summary>Flag bits 8..19: compass direction code (4 bits) for boards 0..2.</summary>
    public const uint MaskDirections = 0x000FFF00;

    const int BoardCount = 3;

    static readonly (string Text, int Value)[] DirectionOptions = [
        ("None", 0), ("North", 1), ("East", 2), ("South", 3), ("West", 4),
    ];

    static readonly (string Text, int Value)[] ArrowOptions = [
        ("None", 0), ("Left", 1), ("Right", 2), ("Straight", 3),
    ];

    static readonly (string Text, int Value)[] BoardOptions = [
        ("Board #1", 0), ("Board #2", 1), ("Board #3", 2),
    ];

    static readonly (string, int)[] NoOptions = [];

    readonly MapEditorController _controller;
    PropertyWindow? _window;
    IMapEditorDocument? _document;
    uint _originIndex;

    readonly List<SignDraft> _drafts = [];
    int _selected = -1;
    int _boardIndex;
    bool _suppressSignals;

    ItemList? _list;
    OptionButton? _modelCombo;
    LineEdit? _posCoefEdit;
    LineEdit? _heightEdit;
    LineEdit? _offsetEdit;
    LineEdit? _rotationEdit;
    CheckBox? _followRoadCheck;
    CheckBox[] _boardRadios = [];
    CheckBox[] _directionRadios = [];
    CheckBox[] _arrowRadios = [];
    TokenCombo? _text1Combo;
    TokenCombo? _text2Combo;
    TokenCombo? _roadCombo;

    List<ulong> _cityTokens = [];
    List<ulong> _roadTokens = [];
    bool _tokensLoaded;

    public SignPropertyEditor(MapEditorController controller) {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
    }

    public bool IsOpen => _window?.IsOpen == true;

    public PropertyWindow? Window => _window;

    public uint OriginIndex => _originIndex;

    public string LastStatus { get; private set; } = "";

    // ------------------------------------------------------------------ diagnostics (self-test)

    public ItemList? SignList => _list;

    public OptionButton? ModelCombo => _modelCombo;

    public LineEdit? PositionCoefEdit => _posCoefEdit;

    public LineEdit? HeightEdit => _heightEdit;

    public LineEdit? OffsetEdit => _offsetEdit;

    public LineEdit? RotationEdit => _rotationEdit;

    public CheckBox? FollowRoadCheck => _followRoadCheck;

    public IReadOnlyList<CheckBox> BoardRadios => _boardRadios;

    public IReadOnlyList<CheckBox> DirectionRadios => _directionRadios;

    public IReadOnlyList<CheckBox> ArrowRadios => _arrowRadios;

    public OptionButton? Text1Combo => _text1Combo?.Combo;

    public OptionButton? Text2Combo => _text2Combo?.Combo;

    public OptionButton? RoadCombo => _roadCombo?.Combo;

    public int SignCount => _drafts.Count;

    public int SelectedSignIndex => _selected;

    public int SelectedBoardIndex => _boardIndex;

    /// <summary>Number of navigation boards the currently selected model actually uses (0..3).</summary>
    public int EnabledBoardCount => EnabledBoardCountFor(CurrentDraft?.SignNum ?? 0);

    public bool IsBoardEnabled(int board) => BoardEnabled(CurrentDraft?.SignNum ?? 0, board);

    // ------------------------------------------------------------------ sign layout helpers

    /// <summary>Arrow code of one board (0 none, 1 left, 2 right, 3 straight).</summary>
    public static int ArrowCode(uint flag, int board) =>
        board is < 0 or >= BoardCount ? 0 : (int)((flag >> (board * 2)) & 0x3u);

    /// <summary>Compass code of one board (0 none, 1 north, 2 east, 3 south, 4 west).</summary>
    public static int DirectionCode(uint flag, int board) =>
        board is < 0 or >= BoardCount ? 0 : (int)((flag >> (8 + (board * 4))) & 0xFu);

    /// <summary>Number of navigation boards sign.def uses for this model (see <c>BoardKind</c>).</summary>
    public static int EnabledBoardCountFor(uint signNum) {
        SignDefEntry? def = SignDefLoader.GetSign(signNum);
        if (def == null) {
            return 0;
        }

        // -1 = "common text" sign: one plate shared by the model, edited through board #1.
        return def.BoardKind < 0 ? 1 : Math.Min(def.BoardKind, BoardCount);
    }

    public static bool BoardEnabled(uint signNum, int board) =>
        board >= 0 && board < BoardCount && board < EnabledBoardCountFor(signNum);

    static uint WriteBoardFlag(uint flag, int board, int arrow, int direction) {
        int arrowShift = board * 2;
        int directionShift = 8 + (board * 4);
        uint cleared = flag & ~(0x3u << arrowShift) & ~(0xFu << directionShift);
        return cleared
               | ((uint)(arrow & 0x3) << arrowShift)
               | ((uint)(direction & 0xF) << directionShift);
    }

    // ------------------------------------------------------------------ opening / lifecycle

    public void EnsureWindow(Node parent) {
        if (_window != null) {
            return;
        }

        _window = new PropertyWindow { Name = "SignPropertyWindow" };
        parent.AddChild(_window);
        // The original Signs dialog has a single primary button: Close applies the whole list.
        _window.SetButtons(("Close", () => ApplyAndClose(), true));
        _window.Cancelled += () => Cancel();
    }

    public bool OpenForSelection(IMapEditorDocument? document, uint? originIndex, out string message) {
        EnsureWindow(_controller);
        if (document == null || originIndex is not uint index || document.GetOrigin(index) is not MbdFile.Road) {
            message = "signs: select a Road origin first";
            return false;
        }

        _document = document;
        _originIndex = index;
        if (!TryLoadDrafts(out message)) {
            return false;
        }

        BuildRows();
        _window!.Open();
        message = _drafts.Count == 0
            ? $"signs: Road origin {index} has no signs yet (Add creates the first one)"
            : $"signs: editing {_drafts.Count} sign(s) of Road origin {index}";
        SetStatus(message);
        return true;
    }

    public void RefreshForSelection(IMapEditorDocument? document, uint? originIndex) {
        if (!IsOpen) {
            return;
        }

        if (document == null || originIndex is not uint index || document.GetOrigin(index) is not MbdFile.Road) {
            Cancel();
            return;
        }

        // A different origin (or a history change) re-reads the list; unsaved row edits are discarded,
        // exactly like the original modal dialogs which re-open on the new selection.
        _document = document;
        _originIndex = index;
        if (!TryLoadDrafts(out string message)) {
            SetStatus(message);
            Cancel();
            return;
        }

        BuildRows();
    }

    // ------------------------------------------------------------------ draft model

    bool TryLoadDrafts(out string message) {
        message = "";
        if (_document == null) {
            message = "signs: no document";
            return false;
        }

        if (!_document.TryReadSigns(_originIndex, out IReadOnlyList<SignSnapshot> signs)) {
            message = $"signs: origin {_originIndex} is not a Road";
            return false;
        }

        _drafts.Clear();
        foreach (SignSnapshot snapshot in signs) {
            _drafts.Add(SignDraft.FromSnapshot(snapshot));
        }

        _selected = _drafts.Count > 0 ? 0 : -1;
        _boardIndex = 0;
        return true;
    }

    SignDraft? CurrentDraft => _selected >= 0 && _selected < _drafts.Count ? _drafts[_selected] : null;

    // ------------------------------------------------------------------ row building

    void BuildRows() {
        if (_window == null) {
            return;
        }

        EnsureTokenLists();
        _suppressSignals = true;
        try {
            _window.ResetRows(Title);

            _list = _window.AddListPane("Signs", BuildListItems(), OnAdd, OnRemove);
            _list.ItemSelected += OnListSelected;

            SignDraft? current = CurrentDraft;
            uint signNum = current?.SignNum ?? 0;
            _modelCombo = _window.AddComboRow("Model", BuildModelOptions(signNum), SelectableModelValue(signNum));
            _modelCombo.ItemSelected += OnModelSelected;

            _posCoefEdit = _window.AddNumberRow("Position coef", current?.PosCoef ?? 0.5f, 5);
            _heightEdit = _window.AddNumberRow("Height", current?.Height ?? 0f, 3);
            _offsetEdit = _window.AddNumberRow("Side Offset", current?.Offset ?? 0f, 3);
            _rotationEdit = _window.AddNumberRow("Y rotation", current?.Rotation ?? 0f, 3);
            _followRoadCheck = _window.AddCheckRow("Follow Road Dir",
                current != null && (current.Flag & FollowRoadFlag) != 0);

            _window.AddTextRow("Additional board information", "");

            _boardRadios = _window.AddRadioRow("Board", BoardOptions, _boardIndex);
            for (int i = 0; i < _boardRadios.Length; i++) {
                int board = i;
                _boardRadios[i].Toggled += pressed => OnBoardSelected(board, pressed);
            }

            _directionRadios = _window.AddRadioRow("Direction", DirectionOptions, 0);
            _arrowRadios = _window.AddRadioRow("Arrow", ArrowOptions, 0);

            _text1Combo = new TokenCombo(_window.AddComboRow("Text #1", NoOptions, 0));
            _text2Combo = new TokenCombo(_window.AddComboRow("Text #2", NoOptions, 0));
            _roadCombo = new TokenCombo(_window.AddComboRow("Road", NoOptions, 0));
            _text1Combo.Build(_cityTokens);
            _text2Combo.Build(_cityTokens);
            _roadCombo.Build(_roadTokens);
        } finally {
            _suppressSignals = false;
        }

        LoadSignFields();
        SetStatus(LastStatus);
    }

    List<string> BuildListItems() {
        var items = new List<string>(_drafts.Count);
        for (int i = 0; i < _drafts.Count; i++) {
            items.Add(FormatListItem(i, _drafts[i]));
        }

        return items;
    }

    static string FormatListItem(int ordinal, SignDraft draft) {
        SignDefEntry? def = SignDefLoader.GetSign(draft.SignNum);
        string model = def == null || string.IsNullOrEmpty(def.ModelPath)
            ? $"sign {draft.SignNum}"
            : Path.GetFileNameWithoutExtension(def.ModelPath);
        return $"Sign #{ordinal:D2}  {model} (sign {draft.SignNum})";
    }

    List<(string Text, int Value)> BuildModelOptions(uint focusSignNum) {
        int count = SignDefLoader.Count;
        var options = new List<(string Text, int Value)>(count + 1);
        for (int i = 0; i < count; i++) {
            SignDefEntry? def = SignDefLoader.GetSign((uint)i);
            string modelPath = def?.ModelPath ?? "";
            options.Add(($"sign {i:D2}  {modelPath}", i));
        }

        if (focusSignNum >= (uint)count) {
            // modded sign number not present in sign.def: keep it selectable so Apply round-trips it.
            int value = (int)Math.Min(focusSignNum, (uint)int.MaxValue);
            options.Add(($"sign {value:D2}  (not in sign.def)", value));
        }

        return options;
    }

    static int SelectableModelValue(uint signNum) => (int)Math.Min(signNum, (uint)int.MaxValue);

    void EnsureTokenLists() {
        if (_tokensLoaded) {
            return;
        }

        _tokensLoaded = true;
        _cityTokens = TryLoadTokens(SignOverlay.CityPmd);
        _roadTokens = TryLoadTokens(SignOverlay.RoadPmd);
        if (_cityTokens.Count == 0 || _roadTokens.Count == 0) {
            CoreLog.Warn("signs: overlay look tokens unavailable; dropdowns only list tokens already used by the road");
        }
    }

    static List<ulong> TryLoadTokens(string pmdPath) {
        var tokens = new List<ulong>();
        try {
            PmdFile pmd = Cache.LoadPmd(pmdPath);
            if (pmd.looks == null) {
                return tokens;
            }

            foreach (Token look in pmd.looks) {
                if (look.Value != 0 && !tokens.Contains(look.Value)) {
                    tokens.Add(look.Value);
                }
            }
        } catch (Exception ex) {
            CoreLog.Warn($"signs: cannot load overlay tokens {pmdPath}: {ex.Message}");
        }

        return tokens;
    }

    // ------------------------------------------------------------------ field sync

    void LoadSignFields() {
        SignDraft? draft = CurrentDraft;
        _suppressSignals = true;
        try {
            _boardIndex = 0;
            if (_posCoefEdit != null) {
                _posCoefEdit.Text = FormatNumber(draft?.PosCoef ?? 0.5f, 5);
                _posCoefEdit.Editable = draft != null;
            }

            if (_heightEdit != null) {
                _heightEdit.Text = FormatNumber(draft?.Height ?? 0f, 3);
                _heightEdit.Editable = draft != null;
            }

            if (_offsetEdit != null) {
                _offsetEdit.Text = FormatNumber(draft?.Offset ?? 0f, 3);
                _offsetEdit.Editable = draft != null;
            }

            if (_rotationEdit != null) {
                _rotationEdit.Text = FormatNumber(draft?.Rotation ?? 0f, 3);
                _rotationEdit.Editable = draft != null;
            }

            if (_followRoadCheck != null) {
                _followRoadCheck.ButtonPressed = draft != null && (draft.Flag & FollowRoadFlag) != 0;
                _followRoadCheck.Disabled = draft == null;
            }

            if (_modelCombo != null) {
                _modelCombo.Disabled = draft == null;
                if (draft != null) {
                    int index = FindItemIndex(_modelCombo, SelectableModelValue(draft.SignNum));
                    if (index >= 0) {
                        _modelCombo.Select(index);
                    }
                }
            }

            if (_list != null) {
                if (_selected >= 0 && _selected < _list.ItemCount) {
                    _list.Select(_selected);
                } else {
                    _list.DeselectAll();
                }
            }

            if (draft != null) {
                SyncBoardRadios(draft.SignNum);
                LoadBoardFields();
            }
        } finally {
            _suppressSignals = false;
        }

        UpdateBoardAvailability();
    }

    void LoadBoardFields() {
        SignDraft? draft = CurrentDraft;
        bool wasSuppressed = _suppressSignals;
        _suppressSignals = true;
        try {
            if (draft != null) {
                BoardDraft board = draft.Boards[_boardIndex];
                SetRadio(_directionRadios, board.Direction);
                SetRadio(_arrowRadios, board.Arrow);
                _text1Combo?.SelectToken(board.Text1);
                _text2Combo?.SelectToken(board.Text2);
                _roadCombo?.SelectToken(board.Road);
            }
        } finally {
            _suppressSignals = wasSuppressed;
        }
    }

    void SyncBoardRadios(uint signNum) {
        int enabled = EnabledBoardCountFor(signNum);
        for (int i = 0; i < _boardRadios.Length; i++) {
            _boardRadios[i].ButtonPressed = i == _boardIndex;
            _boardRadios[i].Disabled = i >= enabled;
        }
    }

    void UpdateBoardAvailability() {
        int enabled = EnabledBoardCount;
        bool boardOn = CurrentDraft != null && _boardIndex < enabled;

        for (int i = 0; i < _boardRadios.Length; i++) {
            _boardRadios[i].Disabled = i >= enabled;
        }

        foreach (CheckBox box in _directionRadios) {
            box.Disabled = !boardOn;
        }

        foreach (CheckBox box in _arrowRadios) {
            box.Disabled = !boardOn;
        }

        if (_text1Combo != null) {
            _text1Combo.Combo.Disabled = !boardOn;
        }

        if (_text2Combo != null) {
            _text2Combo.Combo.Disabled = !boardOn;
        }

        if (_roadCombo != null) {
            _roadCombo.Combo.Disabled = !boardOn;
        }
    }

    void CaptureFields() {
        SignDraft? draft = CurrentDraft;
        if (draft == null) {
            return;
        }

        if (_posCoefEdit != null && TryParseFloat(_posCoefEdit.Text, out float posCoef)) {
            draft.PosCoef = posCoef;
        }

        if (_heightEdit != null && TryParseFloat(_heightEdit.Text, out float height)) {
            draft.Height = height;
        }

        if (_offsetEdit != null && TryParseFloat(_offsetEdit.Text, out float offset)) {
            draft.Offset = offset;
        }

        if (_rotationEdit != null && TryParseFloat(_rotationEdit.Text, out float rotation)) {
            draft.Rotation = rotation;
        }

        if (_followRoadCheck != null) {
            draft.Flag = _followRoadCheck.ButtonPressed
                ? draft.Flag | FollowRoadFlag
                : draft.Flag & ~FollowRoadFlag;
        }

        if (!BoardEnabled(draft.SignNum, _boardIndex)) {
            return;
        }

        BoardDraft board = draft.Boards[_boardIndex];
        if (_text1Combo != null) {
            board.Text1 = _text1Combo.SelectedToken;
        }

        if (_text2Combo != null) {
            board.Text2 = _text2Combo.SelectedToken;
        }

        if (_roadCombo != null) {
            board.Road = _roadCombo.SelectedToken;
        }

        int direction = PressedIndex(_directionRadios);
        if (direction >= 0) {
            board.Direction = direction;
        }

        int arrow = PressedIndex(_arrowRadios);
        if (arrow >= 0) {
            board.Arrow = arrow;
        }
    }

    bool TryCaptureStrict(out string message) {
        message = "";
        if (CurrentDraft == null) {
            return true; // empty list is a valid (all signs removed) edit
        }

        if (!TryValidateNumber(_posCoefEdit, "Position coef", out message)
            || !TryValidateNumber(_heightEdit, "Height", out message)
            || !TryValidateNumber(_offsetEdit, "Side Offset", out message)
            || !TryValidateNumber(_rotationEdit, "Y rotation", out message)) {
            return false;
        }

        CaptureFields();
        return true;
    }

    static bool TryValidateNumber(LineEdit? edit, string label, out string message) {
        message = "";
        if (edit == null) {
            return true;
        }

        if (!TryParseFloat(edit.Text, out _)) {
            message = $"signs: {label} is not a number ('{edit.Text}')";
            return false;
        }

        return true;
    }

    // ------------------------------------------------------------------ list / board handlers

    void OnListSelected(long index) {
        if (_suppressSignals) {
            return;
        }

        CaptureFields();
        _selected = index >= 0 && index < _drafts.Count ? (int)index : -1;
        LoadSignFields();
        SetStatus($"signs: editing sign #{Math.Max(_selected, 0):D2}");
    }

    void OnModelSelected(long index) {
        if (_suppressSignals || _modelCombo == null) {
            return;
        }

        SignDraft? draft = CurrentDraft;
        if (draft == null) {
            return;
        }

        int value = _modelCombo.GetItemId((int)index);
        if (value < 0) {
            return;
        }

        CaptureFields();
        draft.SignNum = (uint)value;
        RefreshListItems();
        LoadSignFields();
        SetStatus($"signs: sign #{_selected:D2} model = sign {value}");
    }

    void OnBoardSelected(int board, bool pressed) {
        if (_suppressSignals || !pressed) {
            return;
        }

        CaptureFields();
        _boardIndex = Math.Clamp(board, 0, BoardCount - 1);
        LoadBoardSelection();
    }

    /// <summary>Re-syncs the board radio + the per-board rows after <see cref="_boardIndex"/> changed.</summary>
    void LoadBoardSelection() {
        bool wasSuppressed = _suppressSignals;
        _suppressSignals = true;
        try {
            SignDraft? draft = CurrentDraft;
            if (draft != null) {
                SyncBoardRadios(draft.SignNum);
                LoadBoardFields();
            }
        } finally {
            _suppressSignals = wasSuppressed;
        }

        UpdateBoardAvailability();
    }

    void OnAdd() {
        CaptureFields();
        SignDraft draft = CurrentDraft?.Clone() ?? SignDraft.CreateDefault(FirstFreeSignNum());
        _drafts.Add(draft);
        _selected = _drafts.Count - 1;
        _boardIndex = 0;
        RefreshListItems();
        LoadSignFields();
        SetStatus($"signs: added sign #{_selected:D2} (sign {draft.SignNum}); Close applies");
    }

    void OnRemove() {
        if (_selected < 0 || _selected >= _drafts.Count) {
            return;
        }

        int removed = _selected;
        _drafts.RemoveAt(removed);
        _selected = _drafts.Count == 0 ? -1 : Math.Min(removed, _drafts.Count - 1);
        _boardIndex = 0;
        RefreshListItems();
        LoadSignFields();
        SetStatus($"signs: removed sign #{removed:D2}; Close applies");
    }

    uint FirstFreeSignNum() {
        int count = Math.Max(SignDefLoader.Count, 1);
        for (int candidate = 0; candidate < count; candidate++) {
            bool used = false;
            foreach (SignDraft draft in _drafts) {
                if (draft.SignNum == (uint)candidate) {
                    used = true;
                    break;
                }
            }

            if (!used) {
                return (uint)candidate;
            }
        }

        return 0;
    }

    void RefreshListItems() {
        if (_list == null) {
            return;
        }

        bool wasSuppressed = _suppressSignals;
        _suppressSignals = true;
        try {
            _list.Clear();
            foreach (string item in BuildListItems()) {
                _list.AddItem(item);
            }

            if (_selected >= 0 && _selected < _list.ItemCount) {
                _list.Select(_selected);
            }
        } finally {
            _suppressSignals = wasSuppressed;
        }
    }

    // ------------------------------------------------------------------ public test hooks

    /// <summary>Selects one list entry (self-test/diagnostics); no-op when out of range.</summary>
    public void SelectSign(int index) {
        if (index < 0 || index >= _drafts.Count) {
            return;
        }

        CaptureFields();
        _selected = index;
        LoadSignFields();
    }

    /// <summary>Selects one board tab (self-test/diagnostics); out-of-range is clamped.</summary>
    public void SelectBoard(int board) {
        if (_drafts.Count == 0) {
            return;
        }

        CaptureFields();
        _boardIndex = Math.Clamp(board, 0, BoardCount - 1);
        LoadBoardSelection();
    }

    /// <summary>Chooses a model (sign.def index) for the selected sign (self-test/diagnostics).</summary>
    public void SelectModel(uint signNum) {
        SignDraft? draft = CurrentDraft;
        if (draft == null || _modelCombo == null) {
            return;
        }

        CaptureFields();
        draft.SignNum = signNum;
        int index = FindItemIndex(_modelCombo, SelectableModelValue(signNum));
        if (index < 0) {
            _modelCombo.AddItem($"sign {signNum:D2}  (not in sign.def)", SelectableModelValue(signNum));
            index = _modelCombo.ItemCount - 1;
        }

        _modelCombo.Select(index);
        RefreshListItems();
        LoadSignFields();
    }

    // ------------------------------------------------------------------ apply / cancel

    public bool Apply(out string message) {
        if (_document == null) {
            message = "signs: no document";
            SetStatus(message);
            return false;
        }

        if (!TryCaptureStrict(out message)) {
            SetStatus(message);
            return false;
        }

        var edits = new List<SignEdit>(_drafts.Count);
        foreach (SignDraft draft in _drafts) {
            edits.Add(draft.ToEdit());
        }

        try {
            bool changed = _document.ApplySignListEdit(_originIndex, edits);
            if (!changed) {
                message = "signs: no changes";
                SetStatus(message);
                return true;
            }
        } catch (Exception ex) {
            message = $"signs: apply failed: {ex.Message}";
            SetStatus(message);
            return false;
        }

        // Re-read so the dialog shows the committed values (and any core-side normalisation).
        if (TryLoadDrafts(out string reloadMessage)) {
            RefreshListItems();
            LoadSignFields();
        } else {
            SetStatus(reloadMessage);
        }

        message = $"signs: applied {edits.Count} sign(s) to Road origin {_originIndex}";
        SetStatus(message);
        return true;
    }

    void ApplyAndClose() {
        if (Apply(out _)) {
            _window?.CloseSilently();
        }
    }

    public bool UseAsDefault(out string message) {
        message = "signs: Use as defaults is not supported by the original dialog";
        SetStatus(message);
        return false;
    }

    public bool Cancel() {
        bool wasOpen = _window?.IsOpen == true;
        _window?.CloseSilently();
        if (wasOpen) {
            SetStatus("signs: cancelled (no changes written)");
        }

        return wasOpen;
    }

    void SetStatus(string text) {
        LastStatus = text;
        _window?.SetStatus(text);
    }

    // ------------------------------------------------------------------ small helpers

    static bool TryParseFloat(string? text, out float value) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) ||
        float.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value);

    static string FormatNumber(float value, int decimals) =>
        value.ToString("F" + decimals, CultureInfo.InvariantCulture);

    static int FindItemIndex(OptionButton combo, int id) {
        for (int i = 0; i < combo.ItemCount; i++) {
            if (combo.GetItemId(i) == id) {
                return i;
            }
        }

        return -1;
    }

    static int PressedIndex(IReadOnlyList<CheckBox> boxes) {
        for (int i = 0; i < boxes.Count; i++) {
            if (boxes[i].ButtonPressed) {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Syncs a radio row to <paramref name="value"/>. Callers must hold <see cref="_suppressSignals"/>
    /// so the toggled handlers stay quiet while the ButtonGroup untoggles the previous member.
    /// </summary>
    static void SetRadio(IReadOnlyList<CheckBox> boxes, int value) {
        for (int i = 0; i < boxes.Count; i++) {
            boxes[i].ButtonPressed = i == value;
        }
    }

    // ------------------------------------------------------------------ draft types

    sealed class BoardDraft {
        public ulong Road;
        public ulong Text1;
        public ulong Text2;
        public int Arrow;
        public int Direction;

        public BoardDraft Clone() => new() {
            Road = Road, Text1 = Text1, Text2 = Text2, Arrow = Arrow, Direction = Direction,
        };
    }

    sealed class SignDraft {
        public uint SignNum;
        public float Offset;
        public uint Flag;
        public float PosCoef;
        public float Height;
        public float Rotation;
        public BoardDraft[] Boards = [new BoardDraft(), new BoardDraft(), new BoardDraft()];

        public static SignDraft FromSnapshot(SignSnapshot snapshot) {
            var draft = new SignDraft {
                SignNum = snapshot.SignNum,
                Offset = snapshot.Offset,
                Flag = snapshot.Flag,
                PosCoef = snapshot.PosCoef,
                Height = snapshot.Height,
                Rotation = snapshot.Rotation,
            };
            draft.Boards[0] = FromBoard(snapshot.Board1);
            draft.Boards[1] = FromBoard(snapshot.Board2);
            draft.Boards[2] = FromBoard(snapshot.Board3);
            return draft;
        }

        static BoardDraft FromBoard(SignBoardSnapshot board) => new() {
            Road = board.Road, Text1 = board.Text1, Text2 = board.Text2,
        };

        public static SignDraft CreateDefault(uint signNum) => new() {
            SignNum = signNum,
            PosCoef = 0.5f,
        };

        public SignDraft Clone() {
            var clone = new SignDraft {
                SignNum = SignNum,
                Offset = Offset,
                Flag = Flag,
                PosCoef = PosCoef,
                Height = Height,
                Rotation = Rotation,
            };
            for (int i = 0; i < BoardCount; i++) {
                clone.Boards[i] = Boards[i].Clone();
                clone.Boards[i].Arrow = ArrowCode(Flag, i);
                clone.Boards[i].Direction = DirectionCode(Flag, i);
            }

            return clone;
        }

        public SignEdit ToEdit() {
            uint flag = Flag;
            for (int board = 0; board < BoardCount; board++) {
                if (!BoardEnabled(SignNum, board)) {
                    continue; // keep the authored bits of unused boards untouched
                }

                flag = WriteBoardFlag(flag, board, Boards[board].Arrow, Boards[board].Direction);
            }

            return new SignEdit {
                SignNum = SignNum,
                Offset = Offset,
                Flag = flag,
                PosCoef = PosCoef,
                Height = Height,
                Rotation = Rotation,
                Board1 = ToBoard(Boards[0]),
                Board2 = ToBoard(Boards[1]),
                Board3 = ToBoard(Boards[2]),
            };
        }

        static SignBoardSnapshot ToBoard(BoardDraft board) => new() {
            Road = board.Road, Text1 = board.Text1, Text2 = board.Text2,
        };
    }

    /// <summary>Combo backed by an (index → token) table so the display text can be the decoded look name.</summary>
    sealed class TokenCombo {
        public TokenCombo(OptionButton combo) {
            Combo = combo;
        }

        public OptionButton Combo { get; }

        readonly List<ulong> _tokens = [];

        public void Build(IReadOnlyList<ulong> tokens) {
            Combo.Clear();
            _tokens.Clear();
            AddToken(0);
            foreach (ulong token in tokens) {
                if (token != 0) {
                    AddToken(token);
                }
            }

            Combo.Select(0);
        }

        public ulong SelectedToken {
            get {
                int selected = Combo.Selected;
                return selected >= 0 && selected < _tokens.Count ? _tokens[selected] : 0;
            }
        }

        public void SelectToken(ulong token) {
            int index = _tokens.IndexOf(token);
            if (index < 0) {
                AddToken(token); // token from a mod / newer data: keep it representable
                index = _tokens.Count - 1;
            }

            Combo.Select(index);
        }

        void AddToken(ulong token) {
            int id = _tokens.Count;
            _tokens.Add(token);
            Combo.AddItem(DisplayToken(token), id);
        }

        static string DisplayToken(ulong token) {
            if (token == 0) {
                return "None";
            }

            try {
                string text = new Token(token).Text;
                return string.IsNullOrEmpty(text) ? $"0x{token:X16}" : text;
            } catch (Exception) {
                return $"0x{token:X16}";
            }
        }
    }
}
