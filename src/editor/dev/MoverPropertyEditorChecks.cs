using System;
using System.Collections.Generic;
using System.Globalization;
using BusDriver.Core;
using BusDriver.Core.Editor;
using BusDriver.Core.fs;

namespace BusDriver.Editor;

/// <summary>
/// Headless self-test for the Mover Properties dialog (<see cref="MoverPropertyEditor"/>).
///
/// <para>Called by the map-editor scene self-test after the Prefab section. It picks the first
/// <see cref="MbdFile.Mover"/> origin, opens the dialog the same way the controller does and asserts:
/// window title/rows/buttons, the values shown for the record, the five flag checkboxes, the E2-lite
/// "Append node" placeholder, "Remove last node" boundaries, OK → <c>ApplyMoverEdit</c> + the new
/// values through <c>TryReadMover</c>, Undo restoring the record, invalid numbers refusing to apply
/// and Cancel leaving the document untouched. Every assertion is reported through the <c>check</c>
/// callback; nothing is thrown.</para>
/// </summary>
public static class MoverPropertyEditorChecks {
    static readonly string[] RequiredRows = [
        "Mover model",
        "Speed",
        "Delay at end",
        "Active during day",
        "Active during night",
        "Bounce at end",
        "Follow dir",
        "Use curved path",
        "Distance type",
    ];

    /// <summary>Runs every Mover property-window assertion against the loaded editor document.</summary>
    public static void Run(MapEditorController controller, Action<bool, string> check) {
        if (controller == null) {
            check(false, "mover: controller is null");
            return;
        }

        try {
            RunCore(controller, check);
        } catch (Exception e) {
            check(false, $"mover: checks threw {e.GetType().Name}: {e.Message}");
        }
    }

    static void RunCore(MapEditorController controller, Action<bool, string> check) {
        IMapEditorDocument? document = controller.Document;
        check(document != null, "mover: editor document is loaded");
        if (document == null) {
            return;
        }

        int originIndex = FindFirstMoverOrigin(document);
        check(originIndex >= 0, "mover: map contains at least one Mover origin");
        if (originIndex < 0) {
            return;
        }

        if (!document.TryReadMover((uint)originIndex, out MoverSnapshot before)) {
            check(false, $"mover: TryReadMover(origin {originIndex}) succeeds");
            return;
        }

        check(before.OriginIndex == (uint)originIndex, "mover: snapshot reports the selected origin index");
        check(before.NodeCount >= 2, "mover: record has at least two route nodes");

        var editor = new MoverPropertyEditor(controller);
        editor.EnsureWindow(controller);
        check(editor.OpenForSelection(document, (uint)originIndex, out _),
            $"mover: opening origin {originIndex} succeeds");

        PropertyWindow? window = editor.Window;
        check(window != null && window.IsOpen, "mover: Mover property window is open");
        if (window == null || !window.IsOpen) {
            return;
        }

        check(window.Title == MoverPropertyEditor.Title && window.Title == "Mover Properties",
            $"mover: window title is 'Mover Properties' (was '{window.Title}')");
        foreach (string row in RequiredRows) {
            check(ContainsLabel(window.RowLabels, row), $"mover: row '{row}' is present");
        }

        check(ContainsLabel(window.ButtonLabels, PropertyWindow.OkLabel), "mover: 'OK' button is present");
        check(ContainsLabel(window.ButtonLabels, PropertyWindow.CancelLabel), "mover: 'Cancel' button is present");
        check(window.IsPrimaryButton(PropertyWindow.OkLabel), "mover: 'OK' is the primary button");
        check(!window.IsPrimaryButton(PropertyWindow.CancelLabel), "mover: 'Cancel' is not primary");

        // -- values read from the record -------------------------------------------------------
        check(editor.SelectedMoverNum == before.MoverNum,
            $"mover: Mover model combo shows the record slot ({before.MoverNum})");
        check(editor.SpeedText == Format(before.Speed),
            $"mover: Speed row shows the record value ({editor.SpeedText} vs {Format(before.Speed)})");
        check(editor.DelayText == Format(before.Delay),
            $"mover: Delay row shows the record value ({editor.DelayText} vs {Format(before.Delay)})");
        check(editor.SelectedDistance == before.Distance, "mover: Distance type combo shows the record value");
        check(editor.IsFlagChecked(0x02) == ((before.Flag & 0x02) != 0), "mover: 'Active during day' reflects flag bit 0x02");
        check(editor.IsFlagChecked(0x04) == ((before.Flag & 0x04) != 0), "mover: 'Active during night' reflects flag bit 0x04");
        check(editor.IsFlagChecked(0x08) == ((before.Flag & 0x08) != 0), "mover: 'Bounce at end' reflects flag bit 0x08");
        check(editor.IsFlagChecked(0x10) == ((before.Flag & 0x10) != 0), "mover: 'Follow dir' reflects flag bit 0x10");
        check(editor.IsFlagChecked(0x01) == ((before.Flag & 0x01) != 0), "mover: 'Use curved path' reflects flag bit 0x01");
        check(editor.AppendDisabled, "mover: 'Append node' is disabled (E2-lite has no node creation)");

        // -- E2-lite append placeholder must not touch the document ----------------------------
        bool appended = editor.AppendNode(out _);
        check(!appended, "mover: 'Append node' reports that node creation is unavailable");
        check(document.TryReadMover((uint)originIndex, out MoverSnapshot afterAppend) &&
              afterAppend.NodeCount == before.NodeCount,
            "mover: 'Append node' leaves the route unchanged");

        // -- remove last node boundaries -------------------------------------------------------
        check(editor.RemoveEnabled == (before.NodeCount > 2),
            "mover: 'Remove last node' is enabled only when the route keeps more than two nodes");
        if (before.NodeCount <= 2) {
            check(!editor.RemoveLastNode(out _) &&
                  document.TryReadMover((uint)originIndex, out MoverSnapshot afterRemoveRefused) &&
                  afterRemoveRefused.NodeCount == before.NodeCount,
                "mover: 'Remove last node' refuses to drop below two route nodes");
        } else {
            check(editor.RemoveLastNode(out _), "mover: 'Remove last node' applies on a 3+ node route");
            check(document.TryReadMover((uint)originIndex, out MoverSnapshot afterRemove) &&
                  afterRemove.NodeCount == before.NodeCount - 1,
                "mover: route node count decreased by one after 'Remove last node'");
            check(controller.Undo(out _), "mover: undo after 'Remove last node' succeeds");
            check(document.TryReadMover((uint)originIndex, out MoverSnapshot undoRemove) &&
                  undoRemove.NodeCount == before.NodeCount,
                "mover: undo restores the removed route node");
        }

        // Re-open so the page re-reads the (now restored) record before the edit assertions below;
        // the remove probe above left the page holding the shortened route.
        check(editor.OpenForSelection(document, (uint)originIndex, out _),
            "mover: reopening after the route probe succeeds");

        // -- edit + OK -------------------------------------------------------------------------
        float newSpeed = before.Speed + 0.10001f;
        float newDelay = before.Delay + 0.50001f;
        byte expectedFlag = before.Flag;
        expectedFlag = (expectedFlag & 0x02) != 0 ? (byte)(expectedFlag & ~0x02) : (byte)(expectedFlag | 0x02);
        expectedFlag = (expectedFlag & 0x01) != 0 ? (byte)(expectedFlag & ~0x01) : (byte)(expectedFlag | 0x01);
        int newDistance = before.Distance >= 3 ? 0 : before.Distance + 1;

        editor.SetFieldsForTest(before.MoverNum, newSpeed, newDelay,
            activeDay: (expectedFlag & 0x02) != 0,
            activeNight: (before.Flag & 0x04) != 0,
            bounceAtEnd: (before.Flag & 0x08) != 0,
            followDir: (before.Flag & 0x10) != 0,
            useCurve: (expectedFlag & 0x01) != 0,
            distance: newDistance);
        check(window.PressButton(PropertyWindow.OkLabel), "mover: pressing 'OK' runs the apply path");
        check(!window.IsOpen, "mover: 'OK' closes the dialog after a successful apply");
        check(document.TryReadMover((uint)originIndex, out MoverSnapshot edited),
            "mover: TryReadMover succeeds after 'OK'");
        check(NearlyEqual(edited.Speed, newSpeed),
            $"mover: Speed was applied ({edited.Speed} vs {newSpeed})");
        check(NearlyEqual(edited.Delay, newDelay),
            $"mover: Delay was applied ({edited.Delay} vs {newDelay})");
        check(edited.Flag == expectedFlag,
            $"mover: flag byte was applied (0x{edited.Flag:X2} vs 0x{expectedFlag:X2})");
        check((edited.Flag & ~0x1F) == (before.Flag & ~0x1F),
            "mover: flag bits outside the five known bits are preserved");
        check(edited.Distance == newDistance,
            $"mover: Distance type was applied ({edited.Distance} vs {newDistance})");

        // -- undo ------------------------------------------------------------------------------
        check(controller.Undo(out _), "mover: Undo after 'OK' succeeds");
        check(document.TryReadMover((uint)originIndex, out MoverSnapshot undone) &&
              undone.Speed == before.Speed && undone.Delay == before.Delay &&
              undone.Flag == before.Flag && undone.Distance == before.Distance,
            "mover: Undo restores speed/delay/flags/distance");

        // -- invalid number is refused ---------------------------------------------------------
        check(editor.OpenForSelection(document, (uint)originIndex, out _),
            "mover: reopening after Undo succeeds");
        editor.SetSpeedTextForTest("not-a-number");
        check(!editor.Apply(out _), "mover: invalid Speed text is refused");
        check(document.TryReadMover((uint)originIndex, out MoverSnapshot refused) && refused.Speed == before.Speed,
            "mover: refused apply leaves the record unchanged");
        editor.Cancel();

        // -- Cancel never writes ---------------------------------------------------------------
        check(editor.OpenForSelection(document, (uint)originIndex, out _),
            "mover: reopening for the Cancel check succeeds");
        editor.SetFieldsForTest(before.MoverNum, before.Speed + 1f, before.Delay + 1f,
            activeDay: true, activeNight: true, bounceAtEnd: true, followDir: true, useCurve: true,
            distance: 3);
        check(window.PressButton(PropertyWindow.CancelLabel), "mover: pressing 'Cancel' runs the cancel path");
        check(!window.IsOpen, "mover: 'Cancel' closes the dialog");
        check(document.TryReadMover((uint)originIndex, out MoverSnapshot afterCancel) &&
              afterCancel.Speed == before.Speed && afterCancel.Delay == before.Delay &&
              afterCancel.Flag == before.Flag && afterCancel.Distance == before.Distance,
            "mover: 'Cancel' leaves the record untouched");

        // -- Use as defaults (no dialog button per spec, API still stores the session default) --
        MoverPropertyEditor.SessionDefault = null;
        check(editor.OpenForSelection(document, (uint)originIndex, out _),
            "mover: reopening for the defaults check succeeds");
        check(editor.UseAsDefault(out _), "mover: UseAsDefault stores the session default");
        check(MoverPropertyEditor.SessionDefault != null &&
              MoverPropertyEditor.SessionDefault.Speed == before.Speed,
            "mover: SessionDefault carries the record values");
        editor.Cancel();
    }

    static int FindFirstMoverOrigin(IMapEditorDocument document) {
        for (int i = 0; i < document.OriginCount; i++) {
            if (document.GetOrigin((uint)i) is MbdFile.Mover) {
                return i;
            }
        }

        return -1;
    }

    static string Format(float value) => value.ToString("F5", CultureInfo.InvariantCulture);

    static bool NearlyEqual(float a, float b) => Math.Abs(a - b) <= 1e-4f;

    static bool ContainsLabel(IReadOnlyList<string> labels, string label) {
        foreach (string candidate in labels) {
            if (string.Equals(candidate, label, StringComparison.Ordinal)) {
                return true;
            }
        }

        return false;
    }
}
