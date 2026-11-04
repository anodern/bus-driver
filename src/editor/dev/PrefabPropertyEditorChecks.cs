using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.Editor;
using BusDriver.Core.fs;

namespace BusDriver.Editor;

/// <summary>
/// Headless self-test for the Prefab Edge Properties dialog (<see cref="PrefabPropertyEditor"/>).
///
/// <para>Called by the map-editor scene self-test after the Model property-window section. It picks the
/// first <see cref="MbdFile.Prefab"/> origin, opens the dialog through the same controller path the user
/// uses, and asserts: window title/rows/buttons, OK → <c>ApplyPrefabEdit</c> + dirty document, the new
/// values through <c>TryReadPrefab</c>, Undo restoring the record, Cancel leaving the document untouched
/// and "Use as defaults" storing <see cref="PrefabPropertyEditor.SessionDefault"/>. Every assertion is
/// reported through the <c>check</c> callback; nothing is thrown.</para>
/// </summary>
public static class PrefabPropertyEditorChecks {
    static readonly string[] RequiredRows = [
        "Prefab model",
        "Prefab look",
        "Navigation",
        "Y rotation",
        "Z rotation",
        "No Boundary",
        "Show in ui map",
        "Use traffic light",
        "State Border",
        "Node #",
        "Origin",
        "Terrain shader",
        "Quad Count",
        "Profile coef",
        "Terrain profile",
        "Vegetation",
        "Distance type",
    ];

    /// <summary>Runs every Prefab property-window assertion against the loaded editor document.</summary>
    public static void Run(MapEditorController controller, Action<bool, string> check) {
        if (controller == null) {
            check(false, "prefab: controller is null");
            return;
        }

        try {
            RunCore(controller, check);
        } catch (Exception e) {
            check(false, $"prefab: checks threw {e.GetType().Name}: {e.Message}");
        }
    }

    static void RunCore(MapEditorController controller, Action<bool, string> check) {
        IMapEditorDocument? document = controller.Document;
        check(document != null, "prefab: editor document is loaded");
        PrefabPropertyEditor? editor = controller.PrefabEditor;
        check(editor != null, "prefab: controller exposes a Prefab property editor");
        if (document == null || editor == null) {
            return;
        }

        int originIndex = FindFirstPrefabOrigin(document);
        check(originIndex >= 0, "prefab: map contains at least one Prefab origin");
        if (originIndex < 0) {
            return;
        }

        check(controller.SelectOrigin((uint)originIndex, out _),
            $"prefab: selecting Prefab origin {originIndex} succeeds");
        check(controller.OpenPropertyEditor(out _), "prefab: controller opens the Prefab property window");

        PropertyWindow? window = editor.Window;
        check(window != null && window.IsOpen, "prefab: Prefab property window is open");
        if (window == null || !window.IsOpen) {
            return;
        }

        check(window.Title == PrefabPropertyEditor.Title && window.Title == "Prefab Edge Properties",
            $"prefab: window title is 'Prefab Edge Properties' (was '{window.Title}')");
        foreach (string row in RequiredRows) {
            check(ContainsLabel(window.RowLabels, row), $"prefab: row '{row}' is present");
        }

        check(ContainsLabel(window.RowLabels, "Node 0"), "prefab: per-PDD-node terrain row 'Node 0' is present");
        check(editor.NodeOverrideRowCount >= 1, "prefab: at least one per-node terrain row is built");

        check(ContainsLabel(window.ButtonLabels, PropertyWindow.OkLabel), "prefab: 'OK' button is present");
        check(ContainsLabel(window.ButtonLabels, "Use as defaults"), "prefab: 'Use as defaults' button is present");
        check(ContainsLabel(window.ButtonLabels, PropertyWindow.CancelLabel), "prefab: 'Cancel' button is present");
        check(window.IsPrimaryButton(PropertyWindow.OkLabel), "prefab: 'OK' is the primary button");
        check(!window.IsPrimaryButton("Use as defaults") && !window.IsPrimaryButton(PropertyWindow.CancelLabel),
            "prefab: 'Use as defaults'/'Cancel' are not primary");

        if (!document.TryReadPrefab((uint)originIndex, out PrefabSnapshot before)) {
            check(false, $"prefab: TryReadPrefab(origin {originIndex}) succeeds");
            editor.Cancel();
            return;
        }

        check(before.OriginIndex == (uint)originIndex, "prefab: snapshot reports the selected origin index");
        check(before.RotY == currentPrefabRotY(document, originIndex), "prefab: snapshot Y rotation matches the record");
        check(editor.SelectedDistance == before.Distance, "prefab: Distance type combo shows the record value");
        check(editor.SelectedPrefabNum == before.PrefabNum, "prefab: Prefab model combo shows the record value");

        // Flag boxes: the four verified Origin.flag bits (recon 2026-11-04 §4.2/§4.4).
        const uint noBoundaryMask = 0x0001_0000u; // bit16
        const uint showInUiMapMask = 0x0002_0000u; // bit17, inverted in the dialog
        const uint trafficLightMask = 0x0008_0000u; // bit19
        const uint stateBorderMask = 0x0004_0000u; // bit18
        check(PrefabPropertyEditor.FlagMasks[0] == ("No Boundary", noBoundaryMask, false),
            "prefab: 'No Boundary' maps to flag bit16");
        check(PrefabPropertyEditor.FlagMasks[1] == ("Show in ui map", showInUiMapMask, true),
            "prefab: 'Show in ui map' maps to flag bit17 inverted");
        check(PrefabPropertyEditor.FlagMasks[2] == ("Use traffic light", trafficLightMask, false),
            "prefab: 'Use traffic light' maps to flag bit19");
        check(PrefabPropertyEditor.FlagMasks[3] == ("State Border", stateBorderMask, false),
            "prefab: 'State Border' maps to flag bit18");
        check(PrefabPropertyEditor.FlagCheckboxMask == 0x000F_0000u,
            "prefab: the four checkbox bits are the low nibble of flag byte 2 (0x000F0000)");

        bool noBoundary = HasBit(before.Flag, noBoundaryMask);
        bool showInUiMapBit = HasBit(before.Flag, showInUiMapMask);
        bool trafficLight = HasBit(before.Flag, trafficLightMask);
        bool stateBorder = HasBit(before.Flag, stateBorderMask);
        check(editor.NoBoundaryChecked == noBoundary,
            "prefab: 'No Boundary' checkbox mirrors flag bit16");
        check(editor.ShowInUiMapChecked == !showInUiMapBit,
            "prefab: 'Show in ui map' checkbox is inverted (checked while bit17 is clear)");
        check(editor.TrafficLightChecked == trafficLight,
            "prefab: 'Use traffic light' checkbox mirrors flag bit19");
        check(editor.StateBorderChecked == stateBorder,
            "prefab: 'State Border' checkbox mirrors flag bit18");

        // Toggle two of the four boxes and leave the other two alone; every other flag bit must survive.
        bool nextNoBoundary = !noBoundary;
        bool nextShowInUiMap = !editor.ShowInUiMapChecked;
        uint expectedFlag = before.Flag & ~PrefabPropertyEditor.FlagCheckboxMask;
        expectedFlag |= nextNoBoundary ? noBoundaryMask : 0u;
        expectedFlag |= nextShowInUiMap ? 0u : showInUiMapMask;
        expectedFlag |= trafficLight ? trafficLightMask : 0u;
        expectedFlag |= stateBorder ? stateBorderMask : 0u;

        short changedRotZ = (short)(5 + (before.RotZ % 90));
        byte changedDistance = before.Distance >= 3 ? (byte)0 : (byte)(before.Distance + 1);
        int displayedRotY = Math.Clamp(-before.RotY, short.MinValue + 1, short.MaxValue);
        check(editor.SetFieldsForTest((short)displayedRotY, changedRotZ, distance: changedDistance,
                noBoundary: nextNoBoundary, showInUiMap: nextShowInUiMap),
            "prefab: self-test hook sets rotation/distance/flag fields");
        check(editor.RotZText == changedRotZ.ToString(), "prefab: Z rotation field accepts the new value");

        bool pressedOk = window.PressButton(PropertyWindow.OkLabel);
        check(pressedOk, "prefab: pressing 'OK' succeeds");
        check(!window.IsOpen, "prefab: 'OK' closes the dialog");
        check(document.IsDirty, "prefab: 'OK' marks the document dirty");

        document.TryReadPrefab((uint)originIndex, out PrefabSnapshot after);
        check(after.RotZ == changedRotZ, $"prefab: Z rotation written back ({after.RotZ} == {changedRotZ})");
        check(after.RotY == before.RotY, "prefab: Y rotation is unchanged when only Z was edited");
        check(after.Distance == changedDistance,
            $"prefab: Distance type written back ({after.Distance} == {changedDistance})");
        check(HasBit(after.Flag, noBoundaryMask) == nextNoBoundary,
            "prefab: 'No Boundary' writes flag bit16");
        check(!HasBit(after.Flag, showInUiMapMask) == nextShowInUiMap,
            "prefab: 'Show in ui map' writes flag bit17 inverted (checked clears the bit)");
        check(HasBit(after.Flag, trafficLightMask) == trafficLight,
            "prefab: untouched 'Use traffic light' keeps flag bit19");
        check(HasBit(after.Flag, stateBorderMask) == stateBorder,
            "prefab: untouched 'State Border' keeps flag bit18");
        check(after.Flag == expectedFlag,
            $"prefab: OK writes exactly the four checkbox bits (flag 0x{after.Flag:X8} == 0x{expectedFlag:X8})");
        check((after.Flag & ~PrefabPropertyEditor.FlagCheckboxMask) ==
              (before.Flag & ~PrefabPropertyEditor.FlagCheckboxMask),
            "prefab: flag bits outside 0x000F0000 are preserved by OK");
        check(after.Terrain.Count == before.Terrain.Count, "prefab: terrain node count preserved by apply");

        check(controller.Undo(out _), "prefab: Undo after 'OK' succeeds");
        document.TryReadPrefab((uint)originIndex, out PrefabSnapshot undone);
        check(undone.RotZ == before.RotZ, "prefab: Undo restores the Z rotation");
        check(undone.Distance == before.Distance, "prefab: Undo restores the Distance type");
        check(undone.Flag == before.Flag, "prefab: Undo restores the four checkbox flag bits");

        // Cancel path: reopen, edit, cancel — the document must keep the (undone) values.
        check(controller.OpenPropertyEditor(out _), "prefab: window reopens for the cancel check");
        window = editor.Window;
        check(window != null && window.IsOpen, "prefab: reopened window is open");
        if (window != null && window.IsOpen) {
            short cancelRotZ = (short)((undone.RotZ + 21) % 32767);
            editor.SetFieldsForTest((short)(-undone.RotY), cancelRotZ, distance: 0);
            check(window.PressButton(PropertyWindow.CancelLabel), "prefab: pressing 'Cancel' succeeds");
            check(!window.IsOpen, "prefab: 'Cancel' closes the dialog");
            document.TryReadPrefab((uint)originIndex, out PrefabSnapshot afterCancel);
            check(afterCancel.RotZ == undone.RotZ, "prefab: 'Cancel' does not write the Z rotation");
            check(afterCancel.Distance == undone.Distance, "prefab: 'Cancel' does not write the Distance type");
        }

        // Use as defaults path: stores the session snapshot and does not touch the document.
        check(controller.OpenPropertyEditor(out _), "prefab: window reopens for the defaults check");
        window = editor.Window;
        if (window != null && window.IsOpen) {
            PrefabPropertyEditor.SessionDefault = null;
            editor.SetFieldsForTest((short)(-undone.RotY), (short)((undone.RotZ + 3) % 32767),
                distance: changedDistance);
            check(window.PressButton("Use as defaults"), "prefab: pressing 'Use as defaults' succeeds");
            PrefabSnapshot? stored = PrefabPropertyEditor.SessionDefault;
            check(stored != null, "prefab: 'Use as defaults' stores PrefabPropertyEditor.SessionDefault");
            if (stored != null) {
                check(stored.Distance == changedDistance, "prefab: stored defaults keep the edited Distance type");
                check(stored.OriginIndex == (uint)originIndex, "prefab: stored defaults keep the origin index");
                check(stored.Flag == undone.Flag, "prefab: stored defaults keep the four checkbox flag bits");
                check(stored.Terrain.Count == before.Terrain.Count,
                    "prefab: stored defaults keep the per-PDD-node terrain rows");
            }

            document.TryReadPrefab((uint)originIndex, out PrefabSnapshot afterDefaults);
            check(afterDefaults.RotZ == undone.RotZ, "prefab: 'Use as defaults' does not write the Z rotation");
            window.PressButton(PropertyWindow.CancelLabel);
        }
    }

    static int FindFirstPrefabOrigin(IMapEditorDocument document) {
        for (int i = 0; i < document.OriginCount; i++) {
            if (document.GetOrigin((uint)i) is MbdFile.Prefab) {
                return i;
            }
        }

        return -1;
    }

    static short currentPrefabRotY(IMapEditorDocument document, int originIndex) =>
        document.GetOrigin((uint)originIndex) is MbdFile.Prefab prefab ? prefab.rotY : short.MinValue;

    static bool HasBit(uint flag, uint mask) => (flag & mask) != 0;

    static bool ContainsLabel(IReadOnlyList<string> labels, string label) {
        foreach (string candidate in labels) {
            if (string.Equals(candidate, label, StringComparison.Ordinal)) {
                return true;
            }
        }

        return false;
    }
}
