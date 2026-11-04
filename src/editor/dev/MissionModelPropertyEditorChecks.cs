using System;
using System.Collections.Generic;
using System.Globalization;
using BusDriver.Core;
using BusDriver.Core.Editor;
using BusDriver.Core.fs;

namespace BusDriver.Editor;

/// <summary>
/// Headless self-test for the "Mission Model Item Properties" dialog
/// (<see cref="MissionModelPropertyEditor"/>).
///
/// <para>Called by the map-editor scene self-test after the Mover section. It picks the first
/// <see cref="MbdFile.MissionModel"/> origin, opens the dialog the same way the controller does and
/// asserts: window title/rows/buttons, the values shown for the record (model/variant/distance,
/// rotation/scale, anchor position, mission list), the mission add/remove list, OK →
/// <c>ApplyMissionModelEdit</c> (+ <c>MoveNode</c> for Position) and the new values through
/// <c>TryReadMissionModel</c>, Undo restoring both mutation steps, an empty mission list applying,
/// invalid triples refused, Use as defaults storing <see cref="MissionModelPropertyEditor.SessionDefault"/>
/// and Cancel leaving the document untouched. Every assertion is reported through the <c>check</c>
/// callback; nothing is thrown.</para>
/// </summary>
public static class MissionModelPropertyEditorChecks {
    const string UseAsDefaultsLabel = "Use as defaults";
    const string MissionsRowLabel = "Valid for these missions";

    static readonly string[] RequiredRows = [
        "Position",
        "Rotation",
        "Scale",
        "Model",
        "Variant",
        "Distance type",
        "Available missions",
        MissionsRowLabel,
    ];

    /// <summary>Runs every MissionModel property-window assertion against the loaded editor document.</summary>
    public static void Run(MapEditorController controller, Action<bool, string> check) {
        if (controller == null) {
            check(false, "mission model: controller is null");
            return;
        }

        try {
            RunCore(controller, check);
        } catch (Exception e) {
            check(false, $"mission model: checks threw {e.GetType().Name}: {e.Message}");
        }
    }

    static void RunCore(MapEditorController controller, Action<bool, string> check) {
        IMapEditorDocument? document = controller.Document;
        check(document != null, "mission model: editor document is loaded");
        if (document == null) {
            return;
        }

        int originIndex = FindFirstMissionModelOrigin(document);
        check(originIndex >= 0, "mission model: map contains at least one MissionModel origin");
        if (originIndex < 0) {
            return;
        }

        if (!document.TryReadMissionModel((uint)originIndex, out MissionModelSnapshot before)) {
            check(false, $"mission model: TryReadMissionModel(origin {originIndex}) succeeds");
            return;
        }

        check(before.OriginIndex == (uint)originIndex,
            "mission model: snapshot reports the selected origin index");
        Vec3 beforePosition = ReadNodePosition(document, before.NodeIndex);

        var editor = new MissionModelPropertyEditor(controller);
        editor.EnsureWindow(controller);
        check(editor.OpenForSelection(document, (uint)originIndex, out _),
            $"mission model: opening origin {originIndex} succeeds");

        PropertyWindow? window = editor.Window;
        check(window != null && window.IsOpen, "mission model: property window is open");
        if (window == null || !window.IsOpen) {
            return;
        }

        check(window.Title == MissionModelPropertyEditor.Title &&
              window.Title == "Mission Model Item Properties",
            $"mission model: window title is 'Mission Model Item Properties' (was '{window.Title}')");
        foreach (string row in RequiredRows) {
            check(ContainsLabel(window.RowLabels, row), $"mission model: row '{row}' is present");
        }

        check(ContainsLabel(window.ButtonLabels, PropertyWindow.OkLabel),
            "mission model: 'OK' button is present");
        check(ContainsLabel(window.ButtonLabels, UseAsDefaultsLabel),
            "mission model: 'Use as defaults' button is present");
        check(ContainsLabel(window.ButtonLabels, PropertyWindow.CancelLabel),
            "mission model: 'Cancel' button is present");
        check(window.IsPrimaryButton(PropertyWindow.OkLabel), "mission model: 'OK' is the primary button");
        check(!window.IsPrimaryButton(UseAsDefaultsLabel) && !window.IsPrimaryButton(PropertyWindow.CancelLabel),
            "mission model: 'Use as defaults'/'Cancel' are not primary");

        // -- values read from the record -------------------------------------------------------
        check(editor.SelectedModelNum == (int)before.ModelNum,
            $"mission model: Model combo shows the record value ({before.ModelNum})");
        check(editor.SelectedMatNum == (int)before.MatNum,
            $"mission model: Variant combo shows the record value ({before.MatNum})");
        check(editor.SelectedDistance == before.Distance,
            "mission model: Distance type combo shows the record value");
        check(editor.MissionCount == before.MissionNames.Length,
            $"mission model: mission list shows all {before.MissionNames.Length} record entries");
        check(NearlyEqual(ReadNodePosition(document, before.NodeIndex), beforePosition),
            "mission model: Position row reflects the anchor node position");

        // -- mission list add/remove -----------------------------------------------------------
        MissionRefIndex.EnsureLoaded();
        if (MissionRefIndex.MissionIds.Count > 0) {
            string candidate = MissionRefIndex.MissionIds[0];
            check(editor.SelectMissionCandidateForTest(candidate),
                $"mission model: mission candidate '{candidate}' is selectable");
            int missionsBeforeAdd = editor.MissionCount;
            bool added = editor.AddSelectedMission();
            if (missionsBeforeAdd > 0 && RecordContains(before.MissionNames, candidate)) {
                check(!added, "mission model: adding an already-listed mission is refused");
                check(editor.MissionCount == missionsBeforeAdd,
                    "mission model: refused Add leaves the mission list unchanged");
            } else {
                check(added, "mission model: adding the selected mission appends it to the list");
                check(editor.MissionCount == missionsBeforeAdd + 1,
                    "mission model: mission count increased by one after Add");
                int missionsBeforeRemove = editor.MissionCount;
                check(editor.RemoveSelectedMission(), "mission model: removing the selected mission works");
                check(editor.MissionCount == missionsBeforeRemove - 1,
                    "mission model: mission count decreased by one after Remove");
                check(editor.MissionCount == missionsBeforeAdd,
                    "mission model: mission list restored after the add/remove probe");
            }
        } else {
            check(false, "mission model: MissionRefIndex exposes mission ids");
        }

        // -- edit + OK (position, rotation, scale, distance, missions) -------------------------
        Vec3 newPosition = new(beforePosition.x + 1.25f, beforePosition.y + 0.5f, beforePosition.z - 2.75f);
        Vec3 newRotation = new(before.Rotation.x + 0.12345f, before.Rotation.y - 0.54321f, before.Rotation.z + 1.23456f);
        Vec3 newScale = new(before.Scale.x * 1.5f, before.Scale.y * 1.5f, before.Scale.z * 1.5f);
        int newDistance = before.Distance >= 3 ? 0 : before.Distance + 1;

        editor.SetFieldsForTest(newPosition, newRotation, newScale,
            (int)before.ModelNum, (int)before.MatNum, newDistance);
        check(window.PressButton(PropertyWindow.OkLabel), "mission model: pressing 'OK' runs the apply path");
        check(!window.IsOpen, "mission model: 'OK' closes the dialog after a successful apply");
        check(document.TryReadMissionModel((uint)originIndex, out MissionModelSnapshot edited),
            "mission model: TryReadMissionModel succeeds after 'OK'");
        check(NearlyEqual(edited.Rotation, newRotation),
            $"mission model: Rotation was applied ({Format(edited.Rotation)} vs {Format(newRotation)})");
        check(NearlyEqual(edited.Scale, newScale),
            $"mission model: Scale was applied ({Format(edited.Scale)} vs {Format(newScale)})");
        check(edited.Distance == newDistance,
            $"mission model: Distance type was applied ({edited.Distance} vs {newDistance})");
        check(edited.MissionNames.Length == before.MissionNames.Length,
            "mission model: mission list length is preserved by the OK apply");
        check(NearlyEqual(ReadNodePosition(document, before.NodeIndex), newPosition),
            "mission model: Position moved the anchor node");

        // -- undo (record edit + node move are two steps) --------------------------------------
        check(controller.Undo(out _), "mission model: first Undo after 'OK' succeeds");
        check(controller.Undo(out _), "mission model: second Undo (node move) succeeds");
        check(document.TryReadMissionModel((uint)originIndex, out MissionModelSnapshot undone) &&
              NearlyEqual(undone.Rotation, before.Rotation) && NearlyEqual(undone.Scale, before.Scale) &&
              undone.Distance == before.Distance,
            "mission model: Undo restores rotation/scale/distance");
        check(NearlyEqual(ReadNodePosition(document, before.NodeIndex), beforePosition),
            "mission model: Undo restores the anchor node position");

        // -- empty mission list applies ---------------------------------------------------------
        check(editor.OpenForSelection(document, (uint)originIndex, out _),
            "mission model: reopening for the empty-list check succeeds");
        editor.ClearMissionsForTest();
        check(window.PressButton(PropertyWindow.OkLabel), "mission model: 'OK' applies an empty mission list");
        check(document.TryReadMissionModel((uint)originIndex, out MissionModelSnapshot emptyMissions) &&
              emptyMissions.MissionNames.Length == 0,
            "mission model: empty mission list was written (missionCount 0)");
        check(controller.Undo(out _), "mission model: undo after the empty-list apply succeeds");
        check(document.TryReadMissionModel((uint)originIndex, out MissionModelSnapshot restoreMissions) &&
              restoreMissions.MissionNames.Length == before.MissionNames.Length,
            "mission model: undo restores the original mission list");

        // -- invalid triple is refused -----------------------------------------------------------
        check(editor.OpenForSelection(document, (uint)originIndex, out _),
            "mission model: reopening for the invalid-number check succeeds");
        editor.SetRotationTextForTest("not-a-number");
        check(!editor.Apply(out _), "mission model: invalid Rotation text is refused");
        check(document.TryReadMissionModel((uint)originIndex, out MissionModelSnapshot refused) &&
              NearlyEqual(refused.Rotation, before.Rotation),
            "mission model: refused apply leaves the record unchanged");
        editor.Cancel();

        // -- Cancel never writes ------------------------------------------------------------------
        check(editor.OpenForSelection(document, (uint)originIndex, out _),
            "mission model: reopening for the Cancel check succeeds");
        editor.SetFieldsForTest(newPosition, newRotation, newScale,
            (int)before.ModelNum, (int)before.MatNum, newDistance);
        check(window.PressButton(PropertyWindow.CancelLabel), "mission model: pressing 'Cancel' runs the cancel path");
        check(!window.IsOpen, "mission model: 'Cancel' closes the dialog");
        check(document.TryReadMissionModel((uint)originIndex, out MissionModelSnapshot afterCancel) &&
              NearlyEqual(afterCancel.Rotation, before.Rotation) && NearlyEqual(afterCancel.Scale, before.Scale) &&
              afterCancel.Distance == before.Distance,
            "mission model: 'Cancel' leaves the record untouched");
        check(NearlyEqual(ReadNodePosition(document, before.NodeIndex), beforePosition),
            "mission model: 'Cancel' leaves the anchor node position untouched");

        // -- Use as defaults ----------------------------------------------------------------------
        MissionModelPropertyEditor.SessionDefault = null;
        check(editor.OpenForSelection(document, (uint)originIndex, out _),
            "mission model: reopening for the defaults check succeeds");
        editor.SetFieldsForTest(beforePosition, before.Rotation, before.Scale,
            (int)before.ModelNum, (int)before.MatNum, before.Distance);
        check(window.PressButton(UseAsDefaultsLabel), "mission model: 'Use as defaults' runs the defaults path");
        check(MissionModelPropertyEditor.SessionDefault != null &&
              MissionModelPropertyEditor.SessionDefault.OriginIndex == (uint)originIndex &&
              MissionModelPropertyEditor.SessionDefault.MissionNames.Length == before.MissionNames.Length,
            "mission model: SessionDefault stores the record values");
        editor.Cancel();
    }

    static int FindFirstMissionModelOrigin(IMapEditorDocument document) {
        for (int i = 0; i < document.OriginCount; i++) {
            if (document.GetOrigin((uint)i) is MbdFile.MissionModel) {
                return i;
            }
        }

        return -1;
    }

    static bool RecordContains(IReadOnlyList<ulong> tokens, string mission) {
        ulong token;
        try {
            token = Token.StringToToken(mission);
        } catch (ArgumentException) {
            return false;
        }

        foreach (ulong candidate in tokens) {
            if (candidate == token) {
                return true;
            }
        }

        return false;
    }

    static Vec3 ReadNodePosition(IMapEditorDocument document, int nodeIndex) {
        if (nodeIndex < 0) {
            return Vec3.Zero;
        }

        try {
            return document.GetNodePosition((uint)nodeIndex);
        } catch (Exception) {
            return Vec3.Zero;
        }
    }

    static bool NearlyEqual(Vec3 a, Vec3 b) =>
        Math.Abs(a.x - b.x) <= 1e-3f && Math.Abs(a.y - b.y) <= 1e-3f && Math.Abs(a.z - b.z) <= 1e-3f;

    static string Format(Vec3 value) =>
        string.Create(CultureInfo.InvariantCulture, $"({value.x:F5}, {value.y:F5}, {value.z:F5})");

    static bool ContainsLabel(IReadOnlyList<string> labels, string label) {
        foreach (string candidate in labels) {
            if (string.Equals(candidate, label, StringComparison.Ordinal)) {
                return true;
            }
        }

        return false;
    }
}
