using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BusDriver.Core.Editor;
using BusDriver.Core.fs;

namespace BusDriver.Editor;

/// <summary>
/// Self-check for the "Misc Item Properties" (BusStop) window. Invoked by the map-editor self-test:
/// the caller supplies a <see cref="MapEditorController"/> and a <c>check(ok, name)</c> sink, so this
/// helper never throws (failures are reported through <c>check(false, …)</c>).
///
/// <para>Covered assertions: BusStop origin discovery + selection, window title/rows/buttons (OK primary,
/// no "Use as defaults"), window fields equal <see cref="IMapEditorDocument.TryReadBusStop"/>, the
/// read-only "Unique ID" text and localized "Name" derivation ("Noname" fallback), "Used in:" contents,
/// changing Model type and pressing OK writes only <c>stopNum</c> (stopID/NodeIndex untouched) and closes
/// the window, Undo restores every field, OK with no change reports "no changes" without writing, and
/// Cancel never writes.</para>
/// </summary>
public static class BusStopPropertyEditorChecks {
    public static void Run(MapEditorController controller, Action<bool, string> check) {
        try {
            RunCore(controller, check);
        } catch (Exception e) {
            check(false, $"misc: Misc Item Properties checks threw {e.GetType().Name}: {e.Message}");
        }
    }

    static void RunCore(MapEditorController controller, Action<bool, string> check) {
        IMapEditorDocument? document = controller.Document;
        check(document != null, "misc: document open");
        if (document == null) {
            return;
        }

        uint firstIndex = uint.MaxValue;
        uint busStopIndex = uint.MaxValue;
        for (uint i = 0; i < (uint)document.OriginCount; i++) {
            if (document.GetOrigin(i) is not MbdFile.BusStop) {
                continue;
            }

            if (firstIndex == uint.MaxValue) {
                firstIndex = i;
            }

            // Prefer a BusStop whose node reference is readable so the real schema is built.
            if (document.TryReadBusStop(i, out _)) {
                busStopIndex = i;
                break;
            }
        }

        check(firstIndex != uint.MaxValue, "misc: map contains a BusStop origin");
        if (firstIndex == uint.MaxValue) {
            return;
        }

        check(busStopIndex != uint.MaxValue, $"misc: found a readable BusStop origin (first is {firstIndex})");
        if (busStopIndex == uint.MaxValue) {
            return;
        }

        check(document.TryReadBusStop(busStopIndex, out BusStopSnapshot original),
            $"misc: TryReadBusStop origin {busStopIndex}");
        check(controller.SelectOrigin(busStopIndex, out string selectMessage),
            $"misc: select BusStop origin {busStopIndex} ({selectMessage})");

        BusStopPropertyEditor? editor = controller.BusStopEditor;
        check(editor != null, "misc: BusStopPropertyEditor exists");
        if (editor == null) {
            return;
        }

        if (editor.IsOpen) {
            editor.Cancel();
        }

        check(controller.OpenPropertyEditor(out string openMessage),
            $"misc: open property window ({openMessage})");
        check(editor.IsOpen, "misc: window is open after opening the property page");

        PropertyWindow? window = editor.Window;
        check(window != null, "misc: PropertyWindow node exists");
        if (window == null) {
            editor.Cancel();
            return;
        }

        check(window.Title == BusStopPropertyEditor.Title,
            $"misc: window title is '{BusStopPropertyEditor.Title}' ({window.Title})");
        check(window.ButtonLabels.Contains(PropertyWindow.OkLabel), "misc: OK button");
        check(window.ButtonLabels.Contains(PropertyWindow.CancelLabel), "misc: Cancel button");
        check(!window.ButtonLabels.Contains(PropertyWindow.UseAsDefaultLabel),
            "misc: no 'Use as Default' button on the Misc Item dialog");
        check(window.IsPrimaryButton(PropertyWindow.OkLabel)
              && !window.IsPrimaryButton(PropertyWindow.CancelLabel),
            "misc: only OK is the primary button");

        foreach (string label in ExpectedRowLabels) {
            check(window.RowLabels.Contains(label), $"misc: row '{label}'");
        }

        check(window.RowCount >= 4, $"misc: schema rows built ({window.RowCount})");
        check(!string.IsNullOrEmpty(window.StatusText), "misc: window status shown");

        check(editor.Snapshot is BusStopSnapshot shown && SameBusStop(shown, original),
            "misc: window fields equal TryReadBusStop");
        check(editor.ModelOptionCount >= 1, $"misc: Model type dropdown populated ({editor.ModelOptionCount})");
        check(editor.SelectedModelIndexForTest >= 0
              && editor.SelectedModelIndexForTest < editor.ModelOptionCount,
            $"misc: Model type dropdown selects the current model ({editor.SelectedModelIndexForTest})");
        if (editor.SelectedModelIndexForTest >= 0
            && editor.SelectedModelIndexForTest < editor.ModelValuesForTest.Count) {
            check(editor.ModelValuesForTest[editor.SelectedModelIndexForTest] == original.StopNum,
                $"misc: selected model equals stopNum {original.StopNum}");
        }

        check(editor.UniqueIdTextForTest == original.StopId.ToString(CultureInfo.InvariantCulture),
            $"misc: Unique ID text is '{editor.UniqueIdTextForTest}' ({original.StopId})");
        check(editor.NameTextForTest == BusStopPropertyEditor.LocalizedStopName(original.StopId),
            $"misc: Name text is the localized stop name ('{editor.NameTextForTest}')");
        check(editor.NameTextForTest.Length > 0,
            "misc: Name text is never empty (Noname fallback)");
        check(editor.UsedInCountForTest >= 1,
            $"misc: 'Used in:' populated ({editor.UsedInCountForTest} line(s))");
        check(editor.UsedInLinesForTest.All(line => line.Length > 0),
            "misc: 'Used in:' lines are not empty");

        // Original init 0x51E3A0 lists the mission files whose stops reference this unique id.
        IReadOnlyList<string> expectedUsedIn = ExpectedUsedIn(original.StopId);
        check(SameLines(editor.UsedInLinesForTest, expectedUsedIn),
            $"misc: 'Used in:' contents match the mission scan ({editor.UsedInLinesForTest.Count} vs {expectedUsedIn.Count})");

        // ---- apply: change Model type (when another bus_stop.def slot exists) ---------------------
        int currentOption = editor.SelectedModelIndexForTest;
        int targetOption = -1;
        for (int i = 0; i < editor.ModelOptionCount; i++) {
            if (i != currentOption) {
                targetOption = i;
                break;
            }
        }

        ushort targetStopNum = original.StopNum;
        if (targetOption >= 0) {
            check(editor.SelectModelIndexForTest(targetOption),
                $"misc: select Model type option {targetOption}");
            targetStopNum = editor.ModelValuesForTest[targetOption];
        } else {
            check(true, "misc: skipped Model type change (only one bus_stop.def model available)");
        }

        check(window.PressButton(PropertyWindow.OkLabel), "misc: OK button pressed through the window");
        check(!editor.IsOpen, "misc: window closes on OK");
        check(editor.LastStatus.Contains("applied") || editor.LastStatus.Contains("no changes"),
            $"misc: OK reports the apply result ({editor.LastStatus})");
        check(targetOption < 0 || document.IsDirty, "misc: document dirty after apply");

        bool appliedOk = document.TryReadBusStop(busStopIndex, out BusStopSnapshot applied);
        check(appliedOk, "misc: read applied BusStop");
        if (appliedOk) {
            check(applied.StopNum == targetStopNum,
                $"misc: document StopNum applied ({applied.StopNum} vs {targetStopNum})");
            check(applied.StopId == original.StopId,
                $"misc: StopId is read-only and untouched ({applied.StopId} vs {original.StopId})");
            check(applied.OriginIndex == original.OriginIndex && applied.NodeIndex == original.NodeIndex,
                "misc: OriginIndex/NodeIndex untouched by the apply");
        }

        // ---- undo restores every field ------------------------------------------------------------
        if (targetOption >= 0) {
            check(controller.Undo(out string undoMessage), $"misc: undo the BusStop edit ({undoMessage})");
            bool undoneOk = document.TryReadBusStop(busStopIndex, out BusStopSnapshot undone);
            check(undoneOk && SameRead(undone, original), "misc: undo restores all BusStop fields");
        } else {
            check(true, "misc: skipped undo (no model change was applied)");
        }

        // ---- OK without a change reports "no changes" and does not write ---------------------------
        check(controller.OpenPropertyEditor(out _) && editor.IsOpen, "misc: reopen for the no-change apply");
        check(window.PressButton(PropertyWindow.OkLabel), "misc: OK with an unchanged model");
        check(!editor.IsOpen, "misc: window closes on the no-change OK");
        check(editor.LastStatus.Contains("no changes"),
            $"misc: no-change OK reports 'no changes' ({editor.LastStatus})");
        bool unchangedOk = document.TryReadBusStop(busStopIndex, out BusStopSnapshot afterNoOp);
        check(unchangedOk && SameBusStop(afterNoOp, original),
            "misc: no-change OK does not modify the document");

        // ---- Cancel never writes ------------------------------------------------------------------
        check(controller.OpenPropertyEditor(out _) && editor.IsOpen, "misc: reopen for Cancel");
        if (targetOption >= 0) {
            editor.SelectModelIndexForTest(targetOption);
        }

        check(editor.Cancel(), "misc: Cancel closes the window");
        check(!editor.IsOpen, "misc: window closed by Cancel");
        bool cancelOk = document.TryReadBusStop(busStopIndex, out BusStopSnapshot afterCancel);
        check(cancelOk && SameBusStop(afterCancel, original),
            "misc: Cancel does not modify the document");

        // ---- wrong origin type: the page refuses to open ------------------------------------------
        uint otherIndex = uint.MaxValue;
        for (uint i = 0; i < (uint)document.OriginCount; i++) {
            if (document.GetOrigin(i) is not MbdFile.BusStop) {
                otherIndex = i;
                break;
            }
        }

        if (otherIndex != uint.MaxValue) {
            check(!editor.OpenForSelection(document, otherIndex, out string wrongTypeMessage),
                "misc: refuses to open for a non-BusStop origin");
            check(wrongTypeMessage.Contains("BusStop"),
                $"misc: wrong-type rejection names BusStop ('{wrongTypeMessage}')");
        }

        check(!editor.OpenForSelection(null, busStopIndex, out _),
            "misc: refuses to open without a document");

        if (editor.IsOpen) {
            editor.Cancel();
        }
    }

    /// <summary>Expected "Used in:" lines (same scan semantics as the page, incl. the placeholder).</summary>
    static IReadOnlyList<string> ExpectedUsedIn(uint stopId) {
        IReadOnlyList<string> missions = MissionRefIndex.MissionsUsingNode(stopId);
        if (missions.Count == 0) {
            return [BusStopPropertyEditor.NoMissionData];
        }

        var lines = new List<string>(missions.Count);
        foreach (string mission in missions) {
            lines.Add($"{mission}.sii");
        }

        return lines;
    }

    static bool SameLines(IReadOnlyList<string> actual, IReadOnlyList<string> expected) {
        if (actual.Count != expected.Count) {
            return false;
        }

        for (int i = 0; i < actual.Count; i++) {
            if (!string.Equals(actual[i], expected[i], StringComparison.Ordinal)) {
                return false;
            }
        }

        return true;
    }

    /// <summary>Compares every editable BusStop field (used by window/undo/Cancel assertions).</summary>
    static bool SameBusStop(BusStopSnapshot a, BusStopSnapshot b) =>
        a.OriginIndex == b.OriginIndex
        && a.NodeIndex == b.NodeIndex
        && a.StopNum == b.StopNum
        && a.StopId == b.StopId;

    /// <summary>Null-safe wrapper so a failed out-read cannot throw inside a check expression.</summary>
    static bool SameRead(BusStopSnapshot? read, BusStopSnapshot expected) =>
        read != null && SameBusStop(read, expected);

    /// <summary>Top-level row labels of the Misc Item dialog.</summary>
    static readonly string[] ExpectedRowLabels = [
        BusStopPropertyEditor.ModelRow, BusStopPropertyEditor.UniqueIdRow,
        BusStopPropertyEditor.NameRow, BusStopPropertyEditor.UsedInRow,
    ];
}
