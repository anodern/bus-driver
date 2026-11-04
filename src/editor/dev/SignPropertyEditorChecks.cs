using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BusDriver.Core.Editor;
using BusDriver.Core.fs;
using BusDriver.Core.world;
using Godot;

namespace BusDriver.Editor;

/// <summary>
/// Self-test for the Signs Properties dialog (Road → Edit Signs).
///
/// <para>Runs against the map that is already open in the editor (the streaming self-test runs with
/// <c>bus1</c>, which has signs; <c>test-default</c> has no origins). Every check is reported through
/// the caller's <c>check</c> callback and nothing here throws — a missing prerequisite (no document, no
/// Road with signs) is reported as a failed check instead of an exception.</para>
///
/// <para>Covered: dialog title/rows/buttons, list length vs sign count, per-sign field values, Add →
/// dirty + signCount+1, Remove → count restored, board enable/disable rules, Y rotation / Follow Road
/// Dir / arrow write-back through Apply (Close), Undo restoring the previous sign data, and Cancel
/// leaving the document untouched.</para>
/// </summary>
public static class SignPropertyEditorChecks {
    public static void Run(MapEditorController controller, Action<bool, string> check) {
        if (check == null) {
            return;
        }

        try {
            RunCore(controller, check);
        } catch (Exception ex) {
            check(false, $"signs: checks threw {ex.GetType().Name}: {ex.Message}");
        }
    }

    static void RunCore(MapEditorController? controller, Action<bool, string> check) {
        if (controller == null) {
            check(false, "signs: controller is null");
            return;
        }

        IMapEditorDocument? document = controller.Document;
        SignPropertyEditor? editor = controller.SignEditor;
        if (document == null) {
            check(false, "signs: no map document is open");
            return;
        }

        if (editor == null) {
            check(false, "signs: controller.SignEditor is not wired");
            return;
        }

        if (!FindRoadWithSigns(document, out uint road, out int signCount, out int boardSignIndex)) {
            check(false, "signs: the open map has no Road origin with signs (dialog checks need bus1)");
            return;
        }

        check(true, $"signs: Road origin {road} has {signCount} sign(s)");

        // The dialog is opened through the same path the Road dialog's "Edit Signs" button uses.
        if (!controller.SelectOrigin(road, out string selectMessage)) {
            check(false, $"signs: SelectOrigin({road}) failed: {selectMessage}");
            return;
        }

        check(controller.SelectedOrigin == road, $"signs: SelectOrigin selects Road origin {road}");

        if (!editor.OpenForSelection(document, road, out string openMessage)) {
            check(false, $"signs: OpenForSelection failed: {openMessage}");
            return;
        }

        check(editor.IsOpen, "signs: the dialog opens for a Road origin");
        PropertyWindow? window = editor.Window;
        check(window != null, "signs: the dialog window was created");
        if (window == null) {
            return;
        }

        check(window.Title == SignPropertyEditor.Title,
            $"signs: dialog title is '{SignPropertyEditor.Title}' (got '{window.Title}')");
        check(editor.SignCount == signCount,
            $"signs: list item count matches the road sign count ({editor.SignCount}/{signCount})");
        check(window.RowLabels.Contains("Signs") && window.RowLabels.Contains("Model"),
            "signs: list / model rows are present");
        check(window.RowLabels.Contains("Position coef") && window.RowLabels.Contains("Y rotation"),
            "signs: placement rows are present");
        check(window.RowLabels.Contains("Board") && window.RowLabels.Contains("Direction")
              && window.RowLabels.Contains("Text #1") && window.RowLabels.Contains("Road")
              && window.RowLabels.Contains("Arrow"),
            "signs: additional board information rows are present");
        check(window.GetButton("Close") != null && window.IsPrimaryButton("Close"),
            "signs: Close is present and is the primary button");
        check(!window.ButtonLabels.Contains("OK") && !window.ButtonLabels.Contains("Cancel"),
            "signs: the dialog has no OK/Cancel buttons (Close applies)");

        List<SignSnapshot> before = ReadSigns(document, road);
        if (before.Count != signCount) {
            check(false, $"signs: sign snapshots changed during open ({before.Count}/{signCount})");
            editor.Cancel();
            return;
        }

        // ---- selected sign 0 shows the authored values --------------------------------------
        editor.SelectSign(0);
        SignSnapshot first = before[0];
        check(editor.SelectedSignIndex == 0, "signs: selecting the first list item");
        check(ModelValue(editor.ModelCombo) == (int)first.SignNum,
            $"signs: Model shows the authored signNum ({ModelValue(editor.ModelCombo)}/{first.SignNum})");
        check(Near(EditValue(editor.PositionCoefEdit), first.PosCoef, 1e-4f),
            $"signs: Position coef shows {first.PosCoef}");
        check(Near(EditValue(editor.HeightEdit), first.Height, 1e-3f),
            $"signs: Height shows {first.Height}");
        check(Near(EditValue(editor.OffsetEdit), first.Offset, 1e-3f),
            $"signs: Side Offset shows {first.Offset}");
        check(Near(EditValue(editor.RotationEdit), first.Rotation, 1e-3f),
            $"signs: Y rotation shows {first.Rotation}");
        check(editor.FollowRoadCheck != null
              && editor.FollowRoadCheck.ButtonPressed == ((first.Flag & SignPropertyEditor.FollowRoadFlag) != 0),
            "signs: Follow Road Dir shows the authored flag bit");
        check(editor.IsBoardEnabled(0) == SignPropertyEditor.BoardEnabled(first.SignNum, 0),
            "signs: board #1 enable state follows sign.def BoardKind");
        check(editor.Text1Combo != null && editor.Text2Combo != null && editor.RoadCombo != null,
            "signs: Text #1/Text #2/Road dropdowns exist");
        check(editor.Text1Combo!.ItemCount >= 1 && editor.RoadCombo!.ItemCount >= 1,
            "signs: token dropdowns are populated");

        // ---- a non-navigation sign disables the board rows ----------------------------------
        int plainSign = FindSignWithNoBoards(before);
        if (plainSign >= 0) {
            editor.SelectSign(plainSign);
            check(!editor.IsBoardEnabled(0), "signs: a non-navigation sign disables board #1");
            check(editor.ArrowRadios.All(box => box.Disabled) && editor.DirectionRadios.All(box => box.Disabled),
                "signs: disabled board rows grey out the direction/arrow controls");
            editor.SelectSign(0);
        }

        // ---- Add: list +1, applying through Close marks dirty and stores count+1 -------------
        int countBeforeAdd = before.Count;
        check(window.PressButton("Add"), "signs: Add button exists");
        check(editor.SignCount == countBeforeAdd + 1,
            $"signs: Add appends one sign to the list ({editor.SignCount}/{countBeforeAdd + 1})");
        check(window.PressButton("Close"), "signs: Close button exists");
        check(!editor.IsOpen, "signs: Close hides the dialog");
        check(document.IsDirty, "signs: applying the added sign marks the document dirty");
        check(TryReadSigns(document, road, out IReadOnlyList<SignSnapshot> afterAdd)
              && afterAdd.Count == countBeforeAdd + 1,
            "signs: Add writes signCount+1 through ApplySignListEdit");

        // ---- Remove: list back to the authored count ----------------------------------------
        if (editor.OpenForSelection(document, road, out string reopenAddMessage)) {
            window = editor.Window!;
            check(editor.SignCount == countBeforeAdd + 1,
                "signs: reopening shows the applied list length");
            editor.SelectSign(editor.SignCount - 1);
            check(window.PressButton("Remove"), "signs: Remove button exists");
            check(editor.SignCount == countBeforeAdd,
                $"signs: Remove drops the selected sign ({editor.SignCount}/{countBeforeAdd})");
            window.PressButton("Close");
            check(TryReadSigns(document, road, out IReadOnlyList<SignSnapshot> afterRemove)
                  && afterRemove.Count == countBeforeAdd,
                "signs: Remove restores the sign count");
        } else {
            check(false, $"signs: reopening after Add failed: {reopenAddMessage}");
        }

        // ---- edit + Apply (Close) writes back; Undo restores --------------------------------
        if (editor.OpenForSelection(document, road, out string reopenEditMessage)) {
            window = editor.Window!;
            int index = boardSignIndex >= 0 ? boardSignIndex : 0;
            index = Math.Clamp(index, 0, editor.SignCount - 1);
            editor.SelectSign(index);
            List<SignSnapshot> current = ReadSigns(document, road);
            SignSnapshot target = current[index];
            bool followBefore = (target.Flag & SignPropertyEditor.FollowRoadFlag) != 0;
            int arrowBefore = SignPropertyEditor.ArrowCode(target.Flag, 0);
            float rotationBefore = target.Rotation;

            int boardModel = FirstBoardModel();
            uint expectedSignNum = target.SignNum;
            if (!SignPropertyEditor.BoardEnabled(target.SignNum, 0) && boardModel >= 0) {
                editor.SelectModel((uint)boardModel);
                expectedSignNum = (uint)boardModel;
            }

            check(editor.IsBoardEnabled(0), "signs: a navigation model enables board #1");
            editor.SelectBoard(0);
            check(editor.SelectedBoardIndex == 0, "signs: selecting board #1");
            check(editor.ArrowRadios.Count >= 4, "signs: arrow radio group has None/Left/Right/Straight");

            int enabledBoards = SignPropertyEditor.EnabledBoardCountFor(target.SignNum);
            if (enabledBoards >= 2) {
                editor.SelectBoard(1);
                check(editor.SelectedBoardIndex == 1, "signs: selecting board #2 keeps the board index");
                check(editor.IsBoardEnabled(1), "signs: board #2 is enabled for a multi-board model");
                check(editor.ArrowRadios.All(box => !box.Disabled)
                      && editor.DirectionRadios.All(box => !box.Disabled),
                    "signs: board #2 keeps the direction/arrow controls enabled");
                editor.SelectBoard(0);
            }

            if (editor.RotationEdit != null) {
                editor.RotationEdit.Text = "7.5";
            }

            if (editor.FollowRoadCheck != null) {
                editor.FollowRoadCheck.ButtonPressed = !followBefore;
            }

            editor.ArrowRadios[1].ButtonPressed = true; // Left
            window.PressButton("Close");

            if (TryReadSigns(document, road, out IReadOnlyList<SignSnapshot> edited)
                && edited.Count > index) {
                SignSnapshot after = edited[index];
                check(after.SignNum == expectedSignNum,
                    $"signs: model edit writes signNum {expectedSignNum} (got {after.SignNum})");
                check(Near(after.Rotation, 7.5f, 1e-3f),
                    $"signs: Y rotation write-back (got {after.Rotation})");
                check(((after.Flag & SignPropertyEditor.FollowRoadFlag) != 0) != followBefore,
                    "signs: Follow Road Dir write-back");
                check(SignPropertyEditor.ArrowCode(after.Flag, 0) == 1,
                    "signs: board #1 Arrow Left write-back");
                check(arrowBefore != 1 || SignPropertyEditor.ArrowCode(after.Flag, 0) == 1,
                    "signs: arrow edit is observable in the sign flag");
            } else {
                check(false, "signs: reading the edited sign list failed");
            }

            if (controller.Undo(out string undoMessage)) {
                List<SignSnapshot> restored = ReadSigns(document, road);
                if (restored.Count > index) {
                    SignSnapshot back = restored[index];
                    check(back.SignNum == target.SignNum,
                        $"signs: Undo restores the model ({back.SignNum}/{target.SignNum})");
                    check(Near(back.Rotation, rotationBefore, 1e-3f),
                        $"signs: Undo restores Y rotation ({back.Rotation}/{rotationBefore})");
                    check(((back.Flag & SignPropertyEditor.FollowRoadFlag) != 0) == followBefore,
                        "signs: Undo restores Follow Road Dir");
                    check(SignPropertyEditor.ArrowCode(back.Flag, 0) == arrowBefore,
                        "signs: Undo restores the arrow code");
                } else {
                    check(false, "signs: sign list shorter after Undo");
                }
            } else {
                check(false, $"signs: Undo after applying the sign edit failed: {undoMessage}");
            }
        } else {
            check(false, $"signs: reopening for the edit check failed: {reopenEditMessage}");
        }

        // ---- Cancel: dialog closes, document unchanged --------------------------------------
        if (editor.OpenForSelection(document, road, out string reopenCancelMessage)) {
            window = editor.Window!;
            int index = Math.Clamp(boardSignIndex >= 0 ? boardSignIndex : 0, 0, editor.SignCount - 1);
            editor.SelectSign(index);
            float rotationBeforeCancel = ReadSigns(document, road)[index].Rotation;
            if (editor.RotationEdit != null) {
                editor.RotationEdit.Text = "123.25";
            }

            window.CloseAsCancel();
            check(!editor.IsOpen, "signs: Esc/Cancel closes the dialog");
            check(Near(ReadSigns(document, road)[index].Rotation, rotationBeforeCancel, 1e-3f),
                "signs: Cancel leaves the document unchanged");
        } else {
            check(false, $"signs: reopening for the cancel check failed: {reopenCancelMessage}");
        }

        editor.Cancel();
        check(!editor.IsOpen, "signs: the dialog is closed after the checks");

        // ---- a non-navigation sign (sign.def BoardKind 0) disables the board rows ----------
        if (FindRoadWithPlainSign(document, road, out uint plainRoad, out int plainIndex, out uint plainSignNum)) {
            string plainSelectMessage = "";
            string plainOpenMessage = "";
            if (controller.SelectOrigin(plainRoad, out plainSelectMessage)
                && editor.OpenForSelection(document, plainRoad, out plainOpenMessage)) {
                window = editor.Window!;
                editor.SelectSign(plainIndex);
                check(!SignPropertyEditor.BoardEnabled(plainSignNum, 0)
                      && !editor.IsBoardEnabled(0),
                    $"signs: sign {plainSignNum} has no navigation board (board #1 disabled)");
                check(editor.BoardRadios.Count > 1 && editor.BoardRadios[1].Disabled,
                    "signs: boards #2/#3 are disabled for a non-navigation sign");
                check(editor.ArrowRadios.All(box => box.Disabled)
                      && editor.DirectionRadios.All(box => box.Disabled),
                    "signs: the disabled board greys out the direction/arrow controls");
                check(editor.Text1Combo is { Disabled: true } && editor.Text2Combo is { Disabled: true }
                      && editor.RoadCombo is { Disabled: true },
                    "signs: the disabled board greys out the text/road dropdowns");
                window.CloseAsCancel();
                check(!editor.IsOpen, "signs: closing the non-navigation road dialog");
                controller.SelectOrigin(road, out _);
            } else {
                check(false, $"signs: opening Road origin {plainRoad} with a plain sign failed: " +
                             $"{plainSelectMessage} {plainOpenMessage}");
            }
        } else {
            check(true, "signs: no non-navigation sign on this map (board-disabled checks skipped)");
        }

        editor.Cancel();
        check(!editor.IsOpen, "signs: the dialog is closed at the end");
    }

    // ------------------------------------------------------------------ helpers

    static bool TryReadSigns(IMapEditorDocument document, uint road, out IReadOnlyList<SignSnapshot> signs) {
        if (document.TryReadSigns(road, out signs) && signs != null) {
            return true;
        }

        signs = Array.Empty<SignSnapshot>();
        return false;
    }

    static List<SignSnapshot> ReadSigns(IMapEditorDocument document, uint road) =>
        TryReadSigns(document, road, out IReadOnlyList<SignSnapshot> signs)
            ? signs.ToList()
            : [];

    /// <summary>Picks a Road origin that has signs; prefers a road whose signs use navigation boards.</summary>
    static bool FindRoadWithSigns(IMapEditorDocument document, out uint roadIndex, out int signCount,
        out int boardSignIndex) {
        roadIndex = 0;
        signCount = 0;
        boardSignIndex = -1;
        bool found = false;
        int count = document.OriginCount;
        for (uint i = 0; i < (uint)count; i++) {
            if (document.GetOrigin(i) is not MbdFile.Road) {
                continue;
            }

            if (!TryReadSigns(document, i, out IReadOnlyList<SignSnapshot> signs) || signs.Count == 0) {
                continue;
            }

            int boardIndex = -1;
            for (int j = 0; j < signs.Count; j++) {
                if (SignPropertyEditor.BoardEnabled(signs[j].SignNum, 0)) {
                    boardIndex = j;
                    break;
                }
            }

            bool replaces = !found || (boardIndex >= 0 && boardSignIndex < 0);
            if (replaces) {
                roadIndex = i;
                signCount = signs.Count;
                boardSignIndex = boardIndex;
                found = true;
            }

            if (boardIndex >= 0) {
                break;
            }
        }

        return found;
    }

    static int FindSignWithNoBoards(IReadOnlyList<SignSnapshot> signs) {
        for (int i = 0; i < signs.Count; i++) {
            if (!SignPropertyEditor.BoardEnabled(signs[i].SignNum, 0)) {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Finds a Road (other than <paramref name="exceptRoad"/>) holding a sign without boards.</summary>
    static bool FindRoadWithPlainSign(IMapEditorDocument document, uint exceptRoad, out uint roadIndex,
        out int signIndex, out uint signNum) {
        roadIndex = 0;
        signIndex = -1;
        signNum = 0;
        int count = document.OriginCount;
        for (uint i = 0; i < (uint)count; i++) {
            if (i == exceptRoad || document.GetOrigin(i) is not MbdFile.Road) {
                continue;
            }

            if (!TryReadSigns(document, i, out IReadOnlyList<SignSnapshot> signs) || signs.Count == 0) {
                continue;
            }

            int index = FindSignWithNoBoards(signs);
            if (index < 0) {
                continue;
            }

            roadIndex = i;
            signIndex = index;
            signNum = signs[index].SignNum;
            return true;
        }

        return false;
    }

    static int FirstBoardModel() {
        int count = SignDefLoader.Count;
        for (int i = 0; i < count; i++) {
            if (SignPropertyEditor.EnabledBoardCountFor((uint)i) >= 1) {
                return i;
            }
        }

        return -1;
    }

    static int ModelValue(OptionButton? combo) {
        if (combo == null || combo.Selected < 0) {
            return -2;
        }

        return combo.GetItemId(combo.Selected);
    }

    static float EditValue(LineEdit? edit) {
        if (edit == null) {
            return float.NaN;
        }

        return float.TryParse(edit.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value)
            ? value
            : float.NaN;
    }

    static bool Near(float a, float b, float tolerance) =>
        !float.IsNaN(a) && !float.IsNaN(b) && Math.Abs(a - b) <= tolerance;
}
