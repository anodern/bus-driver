using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using BusDriver.Core;
using BusDriver.Core.Editor;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.Editor;

/// <summary>
/// "Misc Item Properties" — the original bus stop dialog (template id 118, 258×162). Row layout is
/// faithful to the template: "Model type" dropdown (bus_stop.def models), read-only "Unique ID" (u32
/// stopID) and read-only "Name" (localized <c>ui_bus_stop&lt;stopID&gt;</c> from
/// <c>/script/&lt;lang&gt;/local_bus_stop.def</c>, "Noname" when untranslated), plus the read-only
/// "Used in:" list of missions whose stops reference this unique id.
///
/// <para>Recon (recon/map-editor-notes/property-dialogs-extra-2026-11-04.md §6): both edits carry
/// <c>WS_DISABLED</c> in the original template, and <b>apply writes only the u16 stopNum</b>. OK applies
/// immediately through <see cref="IMapEditorDocument.ApplyBusStopEdit"/> (Undo is a normal document undo
/// step); Cancel never writes. The original dialog has only OK/Cancel, so no "Use as Default" button.</para>
/// </summary>
public sealed class BusStopPropertyEditor : IOriginPropertyPage {
    /// <summary>Dialog title from the original template table (118 — "Misc Item Properties").</summary>
    public const string Title = "Misc Item Properties";

    /// <summary>Row labels, top to bottom (UI self-test schema).</summary>
    public const string ModelRow = "Model type";
    public const string NameRow = "Name";
    public const string UniqueIdRow = "Unique ID";
    public const string UsedInRow = "Used in:";

    /// <summary>Original fallback when the localized bus stop name is missing.</summary>
    public const string NoName = "Noname";

    /// <summary>Placeholder shown when no shipped mission references the stop's unique id.</summary>
    public const string NoMissionData = "(no mission data)";

    /// <summary>Hard cap while enumerating bus_stop.def slots (def files are small; guards bad data).</summary>
    const int MaxModelSlots = 2048;

    static Dictionary<ulong, string>? _localizedNames;

    readonly MapEditorController _controller;
    readonly List<string> _usedInLines = [];
    readonly List<ushort> _modelValues = [];
    readonly List<(string Text, int Value)> _modelOptions = [];

    PropertyWindow? _window;
    IMapEditorDocument? _document;
    uint _originIndex;
    BusStopSnapshot? _snapshot;
    OptionButton? _modelCombo;
    Label? _nameLabel;
    Label? _uniqueIdLabel;
    ItemList? _usedInList;

    public BusStopPropertyEditor(MapEditorController controller) {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
    }

    public bool IsOpen => _window?.IsOpen == true;

    public PropertyWindow? Window => _window;

    public uint OriginIndex => _originIndex;

    public string LastStatus { get; private set; } = "";

    /// <summary>Snapshot the window was built from (null when the origin is not readable).</summary>
    public BusStopSnapshot? Snapshot => _snapshot;

    // ---------------------------------------------------------------- self-test accessors
    public int ModelOptionCount => _modelCombo?.ItemCount ?? 0;

    public int SelectedModelIndexForTest => _modelCombo?.Selected ?? -1;

    public IReadOnlyList<ushort> ModelValuesForTest => _modelValues;

    /// <summary>Read-only "Name" text exactly as shown in the dialog.</summary>
    public string NameTextForTest => _nameLabel?.Text ?? "";

    /// <summary>Read-only "Unique ID" text exactly as shown in the dialog.</summary>
    public string UniqueIdTextForTest => _uniqueIdLabel?.Text ?? "";

    public int UsedInCountForTest => _usedInList?.ItemCount ?? 0;

    public IReadOnlyList<string> UsedInLinesForTest => _usedInLines;

    public bool SelectModelIndexForTest(int optionIndex) {
        if (_modelCombo == null || optionIndex < 0 || optionIndex >= _modelCombo.ItemCount) {
            return false;
        }

        _modelCombo.Select(optionIndex);
        return true;
    }

    /// <summary>Localized bus stop name used by the read-only "Name" row ("Noname" when untranslated).</summary>
    public static string LocalizedStopName(uint stopId) {
        EnsureLocalizedNamesLoaded();
        return _localizedNames!.TryGetValue(stopId, out string? name) ? name : NoName;
    }

    // ---------------------------------------------------------------- window lifecycle
    public void EnsureWindow(Node parent) {
        if (_window != null) {
            return;
        }

        _window = new PropertyWindow { Name = "BusStopPropertyWindow" };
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

        if (document.GetOrigin(index) is not MbdFile.BusStop) {
            message = "properties: select a BusStop origin first";
            return false;
        }

        _document = document;
        _originIndex = index;
        BuildRows();
        _window!.Open();

        message = _snapshot != null
            ? $"misc: BusStop origin {index} (model {_snapshot.StopNum}, stop id {_snapshot.StopId})"
            : $"misc: BusStop origin {index} is not readable";
        SetStatus(message);
        return true;
    }

    public void RefreshForSelection(IMapEditorDocument? document, uint? originIndex) {
        if (!IsOpen) {
            return;
        }

        if (document == null || originIndex is not uint index
            || document.GetOrigin(index) is not MbdFile.BusStop) {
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
            message = "properties: not a readable BusStop origin";
            SetStatus(message);
            return false;
        }

        if (!TryBuildEdit(out BusStopEdit edit, out string error)) {
            message = error;
            SetStatus(error);
            _controller.SetStatus(error, false);
            return false;
        }

        bool applied;
        try {
            applied = _document.ApplyBusStopEdit(_originIndex, edit);
        } catch (Exception e) {
            message = $"misc: apply failed: {e.Message}";
            SetStatus(message);
            _controller.SetStatus(message, false);
            return false;
        }

        if (!applied) {
            message = "misc: no changes to apply";
            SetStatus(message);
            _window?.CloseSilently();
            return true;
        }

        // Original apply 0x51E330 writes only the model type (u16 stopNum).
        message = $"misc: applied BusStop origin {_originIndex} (model {edit.StopNum})";
        LastStatus = message;
        _controller.SetStatus(message, true);
        _window?.CloseSilently();
        return true;
    }

    /// <summary>The original Misc Item dialog has no "Use as defaults" action.</summary>
    public bool UseAsDefault(out string message) {
        message = "misc: Use as Default is not available for the BusStop dialog (OK/Cancel only)";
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
        _modelCombo = null;
        _nameLabel = null;
        _uniqueIdLabel = null;
        _usedInList = null;
        _snapshot = null;
        _modelOptions.Clear();
        _modelValues.Clear();
        _usedInLines.Clear();

        if (_window == null) {
            return;
        }

        _window.ResetRows(Title);

        if (_document == null || !_document.TryReadBusStop(_originIndex, out BusStopSnapshot snapshot)) {
            _window.AddTextRow("Bus stop", "BusStop origin is not readable (node index invalid).");
            SetStatus($"misc: origin {_originIndex} is not a readable BusStop");
            return;
        }

        _snapshot = snapshot;
        BuildModelOptions(snapshot);
        _modelCombo = _window.AddComboRow(ModelRow, _modelOptions, snapshot.StopNum);

        // Original template order: Model type → Name → Unique ID → Used in. Both edits are
        // WS_DISABLED — display only, never written back.
        _nameLabel = _window.AddTextRow(NameRow, LocalizedStopName(snapshot.StopId));
        _uniqueIdLabel = _window.AddTextRow(UniqueIdRow,
            snapshot.StopId.ToString(CultureInfo.InvariantCulture));

        int missionCount = BuildUsedInLines(snapshot.StopId);
        _usedInList = _window.AddReadOnlyListRow(UsedInRow, _usedInLines);

        SetStatus(missionCount > 0
            ? $"misc: stop {snapshot.StopId} is used by {missionCount} mission(s)"
            : $"misc: no mission references stop {snapshot.StopId}");
    }

    void BuildModelOptions(BusStopSnapshot snapshot) {
        for (int i = 0; i < MaxModelSlots; i++) {
            BusStopDefEntry? entry = BusStopDefLoader.GetModel((ushort)i);
            if (entry == null) {
                break;
            }

            _modelValues.Add((ushort)i);
            _modelOptions.Add((DescribeModel((ushort)i, entry), i));
        }

        // The map may reference a stopNum outside the shipped bus_stop.def (mods/old maps): keep it
        // selectable instead of silently moving the field to a different model.
        if (!_modelValues.Contains(snapshot.StopNum)) {
            _modelValues.Add(snapshot.StopNum);
            _modelOptions.Add((DescribeModel(snapshot.StopNum, null), snapshot.StopNum));
        }
    }

    int BuildUsedInLines(uint stopId) {
        // Original init 0x51E3A0 scans /def/mission/*.sii and lists the files whose stops reference
        // this unique id; MissionRefIndex reproduces that scan (bus_line_data.node_index == stopId).
        IReadOnlyList<string> missions = MissionRefIndex.MissionsUsingNode(stopId);
        if (missions.Count == 0) {
            _usedInLines.Add(NoMissionData);
            return 0;
        }

        foreach (string mission in missions) {
            _usedInLines.Add($"{mission}.sii");
        }

        return missions.Count;
    }

    static string DescribeModel(ushort stopNum, BusStopDefEntry? entry) {
        if (entry == null) {
            return $"model {stopNum} (not in bus_stop.def)";
        }

        if (!string.IsNullOrWhiteSpace(entry.Name)) {
            return entry.Name;
        }

        if (!string.IsNullOrWhiteSpace(entry.ModelPmdPath)) {
            return entry.ModelPmdPath;
        }

        return $"model {stopNum} (empty)";
    }

    // ---------------------------------------------------------------- edit building
    bool TryBuildEdit(out BusStopEdit edit, out string error) {
        edit = null!;

        if (_snapshot == null) {
            error = "properties: not a readable BusStop origin";
            return false;
        }

        if (_modelCombo == null || _modelCombo.ItemCount == 0) {
            error = "misc: Model type is not available";
            return false;
        }

        int optionIndex = _modelCombo.Selected;
        if (optionIndex < 0 || optionIndex >= _modelValues.Count) {
            error = "misc: select a Model type";
            return false;
        }

        edit = new BusStopEdit {
            StopNum = _modelValues[optionIndex],
            // stopID/Name are read-only in the original dialog: never write them back.
            StopId = _snapshot.StopId,
        };
        error = "";
        return true;
    }

    // ---------------------------------------------------------------- localized names
    static void EnsureLocalizedNamesLoaded() {
        if (_localizedNames != null) {
            return;
        }

        _localizedNames = LoadLocalizedNames();
    }

    static Dictionary<ulong, string> LoadLocalizedNames() {
        var names = new Dictionary<ulong, string>();
        try {
            var candidates = new List<string>();
            foreach (string path in GamePaths.Vfs.EnumerateFiles("/script", "local_bus_stop.def")) {
                candidates.Add(GamePaths.NormalizeRelativePath(path));
            }

            if (candidates.Count == 0) {
                return names;
            }

            candidates.Sort(StringComparer.OrdinalIgnoreCase);
            string chosen = candidates.Find(path => path.Contains("/en_us/", StringComparison.OrdinalIgnoreCase))
                            ?? candidates[0];

            using Stream stream = GamePaths.Vfs.OpenRead(chosen);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            ParseLocalizedNames(reader.ReadToEnd(), names);
        } catch (Exception e) {
            CoreLog.Warn($"bus stop localization read failed: {e.Message}");
        }

        return names;
    }

    static void ParseLocalizedNames(string text, Dictionary<ulong, string> names) {
        const string marker = "ui_bus_stop";
        int search = 0;
        while (true) {
            int index = text.IndexOf(marker, search, StringComparison.OrdinalIgnoreCase);
            if (index < 0) {
                return;
            }

            search = index + marker.Length;
            int cursor = search;
            ulong id = 0;
            int digits = 0;
            while (cursor < text.Length && char.IsDigit(text[cursor]) && digits < 19) {
                id = id * 10 + (ulong)(text[cursor] - '0');
                cursor++;
                digits++;
            }

            if (digits == 0) {
                continue;
            }

            while (cursor < text.Length && text[cursor] == '@') {
                cursor++;
            }

            if (cursor >= text.Length || text[cursor] != ':') {
                continue;
            }

            int quote = text.IndexOf('"', cursor + 1);
            if (quote < 0) {
                continue;
            }

            int close = text.IndexOf('"', quote + 1);
            if (close < 0) {
                continue;
            }

            string name = text[(quote + 1)..close].Trim();
            if (name.Length > 0) {
                names[id] = name;
            }
        }
    }
}
