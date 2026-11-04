using System;
using System.Collections.Generic;
using System.Globalization;
using BusDriver.Core.Editor;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.Editor;

/// <summary>
/// "City Item Properties" — the original city dialog (template id 115, 258×127). Rows: city name
/// dropdown (def/city display names), Width and Height (5 decimals, exact text round-trip preserved).
///
/// <para>OK applies immediately through <see cref="IMapEditorDocument.ApplyCityEdit"/> (Undo is a normal
/// document undo step); Cancel never writes. The original dialog exposes only OK/Cancel, so the generic
/// "Use as Default" button is removed.</para>
/// </summary>
public sealed class CityPropertyEditor : IOriginPropertyPage {
    /// <summary>Dialog title from the original template table (115 — "City Item Properties").</summary>
    public const string Title = "City Item Properties";

    /// <summary>Row labels, top to bottom (UI self-test schema).</summary>
    public const string CityRow = "City";
    public const string WidthRow = "Width";
    public const string HeightRow = "Height";

    /// <summary>Decimals used by the original dialog for Width/Height text.</summary>
    public const int SizeDecimals = 5;

    readonly MapEditorController _controller;
    readonly List<ulong> _cityTokens = [];
    readonly List<string> _cityNames = [];

    PropertyWindow? _window;
    IMapEditorDocument? _document;
    uint _originIndex;
    CitySnapshot? _snapshot;
    OptionButton? _cityCombo;
    LineEdit? _widthEdit;
    LineEdit? _heightEdit;

    public CityPropertyEditor(MapEditorController controller) {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
    }

    public bool IsOpen => _window?.IsOpen == true;

    public PropertyWindow? Window => _window;

    public uint OriginIndex => _originIndex;

    public string LastStatus { get; private set; } = "";

    /// <summary>Snapshot the window was built from (null when the origin is not readable).</summary>
    public CitySnapshot? Snapshot => _snapshot;

    // ---------------------------------------------------------------- self-test accessors
    public int CityOptionCount => _cityCombo?.ItemCount ?? 0;

    public int SelectedCityIndexForTest => _cityCombo?.Selected ?? -1;

    public IReadOnlyList<ulong> CityTokensForTest => _cityTokens;

    public IReadOnlyList<string> CityNamesForTest => _cityNames;

    public ulong SelectedCityTokenForTest =>
        _cityCombo != null && _cityCombo.Selected >= 0 && _cityCombo.Selected < _cityTokens.Count
            ? _cityTokens[_cityCombo.Selected]
            : 0;

    public string WidthTextForTest => _widthEdit?.Text ?? "";

    public string HeightTextForTest => _heightEdit?.Text ?? "";

    public bool SelectCityIndexForTest(int optionIndex) {
        if (_cityCombo == null || optionIndex < 0 || optionIndex >= _cityCombo.ItemCount) {
            return false;
        }

        _cityCombo.Select(optionIndex);
        return true;
    }

    public bool SetWidthTextForTest(string text) {
        if (_widthEdit == null) {
            return false;
        }

        _widthEdit.Text = text;
        return true;
    }

    public bool SetHeightTextForTest(string text) {
        if (_heightEdit == null) {
            return false;
        }

        _heightEdit.Text = text;
        return true;
    }

    // ---------------------------------------------------------------- window lifecycle
    public void EnsureWindow(Node parent) {
        if (_window != null) {
            return;
        }

        _window = new PropertyWindow { Name = "CityPropertyWindow" };
        parent.AddChild(_window);
        _window.SetButtons(
            (PropertyWindow.OkLabel, () => Apply(out _), true),
            (PropertyWindow.CancelLabel, () => Cancel(), false));
        _window.Cancelled += () => Cancel();
    }

    public bool OpenForSelection(IMapEditorDocument? document, uint? originIndex, out string message) {
        EnsureWindow(_controller);

        if (document == null) {
            message = "properties: no map open";
            return false;
        }

        if (originIndex is not uint index) {
            message = "properties: select an origin first";
            return false;
        }

        if (document.GetOrigin(index) is not MbdFile.City) {
            message = "properties: select a City origin first";
            return false;
        }

        _document = document;
        _originIndex = index;
        BuildRows();
        _window!.Open();

        message = _snapshot != null
            ? $"city: City origin {index} (city {DescribeToken(_snapshot.CityName)}, "
              + $"{FormatNumber(_snapshot.Width, SizeDecimals)}×{FormatNumber(_snapshot.Height, SizeDecimals)})"
            : $"city: City origin {index} is not readable";
        SetStatus(message);
        return true;
    }

    public void RefreshForSelection(IMapEditorDocument? document, uint? originIndex) {
        if (!IsOpen) {
            return;
        }

        if (document == null || originIndex is not uint index
            || document.GetOrigin(index) is not MbdFile.City) {
            Cancel();
            return;
        }

        _document = document;
        _originIndex = index;
        BuildRows();
    }

    public bool Apply(out string message) {
        if (!IsOpen) {
            message = "properties: window is not open";
            return false;
        }

        if (_snapshot == null || _document == null) {
            message = "properties: not a readable City origin";
            SetStatus(message);
            return false;
        }

        if (!TryBuildEdit(out CityEdit edit, out string error)) {
            message = error;
            SetStatus(error);
            _controller.SetStatus(error, false);
            return false;
        }

        bool applied;
        try {
            applied = _document.ApplyCityEdit(_originIndex, edit);
        } catch (Exception e) {
            message = $"city: apply failed: {e.Message}";
            SetStatus(message);
            _controller.SetStatus(message, false);
            return false;
        }

        if (!applied) {
            message = "city: no changes to apply";
            SetStatus(message);
            _window?.CloseSilently();
            return true;
        }

        message = $"city: applied City origin {_originIndex} "
                  + $"(city {DescribeToken(edit.CityName)}, "
                  + $"{FormatNumber(edit.Width, SizeDecimals)}×{FormatNumber(edit.Height, SizeDecimals)})";
        LastStatus = message;
        _controller.SetStatus(message, true);
        _window?.CloseSilently();
        return true;
    }

    /// <summary>The original City Item dialog has no "Use as defaults" action.</summary>
    public bool UseAsDefault(out string message) {
        message = "city: Use as Default is not available for the City dialog (OK/Cancel only)";
        if (IsOpen) {
            SetStatus(message);
        }

        return false;
    }

    public bool Cancel() {
        if (!IsOpen) {
            return false;
        }

        _window?.CloseSilently();
        SetStatus("properties: cancelled");
        _controller.SetStatus("properties: cancelled", true);
        return true;
    }

    void SetStatus(string text) {
        LastStatus = text;
        _window?.SetStatus(text);
    }

    // ---------------------------------------------------------------- rows
    void BuildRows() {
        _cityCombo = null;
        _widthEdit = null;
        _heightEdit = null;
        _snapshot = null;
        _cityTokens.Clear();
        _cityNames.Clear();

        if (_window == null) {
            return;
        }

        _window.ResetRows(Title);

        if (_document == null || !_document.TryReadCity(_originIndex, out CitySnapshot snapshot)) {
            _window.AddTextRow("City", "City origin is not readable (node index invalid).");
            SetStatus($"city: origin {_originIndex} is not a readable City");
            return;
        }

        _snapshot = snapshot;
        int selectedIndex = BuildCityOptions(snapshot);
        _cityCombo = _window.AddComboRow(CityRow, ToOptions(), selectedIndex);
        _widthEdit = _window.AddNumberRow(WidthRow, snapshot.Width, SizeDecimals);
        _heightEdit = _window.AddNumberRow(HeightRow, snapshot.Height, SizeDecimals);

        SetStatus($"city: origin {_originIndex} — {DescribeToken(snapshot.CityName)}, "
                  + $"{FormatNumber(snapshot.Width, SizeDecimals)}×{FormatNumber(snapshot.Height, SizeDecimals)}");
    }

    readonly List<(string Text, int Value)> _options = [];

    List<(string Text, int Value)> ToOptions() => _options;

    /// <summary>Fills the city dropdown; returns the option index selected for the current token.</summary>
    int BuildCityOptions(CitySnapshot snapshot) {
        _options.Clear();

        foreach (CityDefEntry entry in CityDefLoader.Cities) {
            int index = _options.Count;
            _cityTokens.Add(entry.TokenValue);
            _cityNames.Add(entry.DisplayName);
            _options.Add((entry.DisplayName, index));
        }

        int selected = _cityTokens.IndexOf(snapshot.CityName);
        if (selected >= 0) {
            return selected;
        }

        // Map references a city outside def/city (mods/old maps): keep the raw token as an extra item.
        int extra = _options.Count;
        string label = DescribeToken(snapshot.CityName);
        _cityTokens.Add(snapshot.CityName);
        _cityNames.Add(label);
        _options.Add((label, extra));
        return extra;
    }

    static string DescribeToken(ulong token) {
        string text = Token.TokenToString(token);
        return text.Length > 0 ? text : "(unnamed city)";
    }

    // ---------------------------------------------------------------- edit building
    bool TryBuildEdit(out CityEdit edit, out string error) {
        edit = null!;

        if (_snapshot == null) {
            error = "properties: not a readable City origin";
            return false;
        }

        if (_cityCombo == null || _cityCombo.ItemCount == 0) {
            error = "city: City dropdown is not available";
            return false;
        }

        int optionIndex = _cityCombo.Selected;
        if (optionIndex < 0 || optionIndex >= _cityTokens.Count) {
            error = "city: select a City";
            return false;
        }

        if (!TryParseNumber(_widthEdit, WidthRow, out float width, out error)) {
            return false;
        }

        if (!TryParseNumber(_heightEdit, HeightRow, out float height, out error)) {
            return false;
        }

        edit = new CityEdit {
            CityName = _cityTokens[optionIndex],
            Width = PreserveFloat(_widthEdit, _snapshot.Width, SizeDecimals, width),
            Height = PreserveFloat(_heightEdit, _snapshot.Height, SizeDecimals, height),
        };
        error = "";
        return true;
    }

    static string FormatNumber(float value, int decimals) =>
        value.ToString("F" + decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    static bool IsUnchangedText(LineEdit? edit, float original, int decimals) =>
        edit != null
        && string.Equals(edit.Text.Trim(), FormatNumber(original, decimals), StringComparison.Ordinal);

    /// <summary>Keeps the exact original bits when the text was not edited (float text round-trip noise).</summary>
    static float PreserveFloat(LineEdit? edit, float original, int decimals, float parsed) =>
        IsUnchangedText(edit, original, decimals) ? original : parsed;

    static bool TryParseNumber(LineEdit? edit, string field, out float value, out string error) {
        string text = (edit?.Text ?? "").Trim();
        if (text.Length == 0) {
            value = 0f;
            error = $"city: {field} is required";
            return false;
        }

        if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) {
            error = $"city: {field} is not a number ('{text}')";
            return false;
        }

        if (!float.IsFinite(value)) {
            error = $"city: {field} is not finite ('{text}')";
            return false;
        }

        error = "";
        return true;
    }
}
