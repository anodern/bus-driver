using System;
using System.Linq;
using BusDriver.Core.Editor;
using BusDriver.Core.fs;

namespace BusDriver.Editor;

/// <summary>
/// Self-check for the "Road Edge Properties" window (E6). Invoked by <see cref="MapEditorTestScene"/>-style
/// scenes: the caller supplies a <see cref="MapEditorController"/> and a <c>check(ok, name)</c> sink, so this
/// helper stays free of scene/HTTP state and never throws (a failure is reported through <c>check(false, …)</c>).
///
/// <para>Covered assertions: Road origin discovery + selection, window title/buttons/primary accent, every
/// field row (road type / shaders / distance / flag radios+checkboxes / Left+Right groups), window fields
/// equal to <see cref="IMapEditorDocument.TryReadRoad"/>, the inverted "Show in ui map" checkbox (checked =
/// flag bit cleared), Right-column Quad Count / Profile coef disabled unless Road type = Terrain and the
/// right Quad Count clamping to 64 while the left column is uncapped, OK applies a changed Road type +
/// flag checkbox (dirty + document updated + unrelated fields untouched), Undo restores all Road fields,
/// Cancel leaves the document untouched, "Use as defaults" stores
/// <see cref="RoadPropertyEditor.SessionDefault"/> without writing, "Reset Stamps" reports its known TODO
/// without writing, and "Edit Signs" is wired to the Signs editor and opens it for the same Road origin.</para>
/// </summary>
public static class RoadPropertyEditorChecks {
    /// <summary>Global flag bits in the same order as the editor's checkbox grid.</summary>
    static readonly uint[] GlobalCheckBits = RoadPropertyEditor.GlobalCheckboxBits;

    /// <summary>Runs the Road Edge Properties checks; never throws (exceptions become a failed check).</summary>
    public static void Run(MapEditorController controller, Action<bool, string> check) {
        try {
            RunCore(controller, check);
        } catch (Exception e) {
            check(false, $"road: Road Edge Properties checks threw {e.GetType().Name}: {e.Message}");
        }
    }

    static void RunCore(MapEditorController controller, Action<bool, string> check) {
        IMapEditorDocument? document = controller.Document;
        check(document != null, "road: document open");
        if (document == null) {
            return;
        }

        uint roadIndex = uint.MaxValue;
        uint firstRoadIndex = uint.MaxValue;
        for (uint i = 0; i < (uint)document.OriginCount; i++) {
            if (document.GetOrigin(i) is not MbdFile.Road) {
                continue;
            }

            if (firstRoadIndex == uint.MaxValue) {
                firstRoadIndex = i;
            }

            // Prefer the first Road whose geometry is readable (start/end node present), so the window
            // gets the real schema instead of the "not readable" placeholder.
            if (document.TryReadRoad(i, out _)) {
                roadIndex = i;
                break;
            }
        }

        check(firstRoadIndex != uint.MaxValue, "road: map contains a Road origin");
        if (firstRoadIndex == uint.MaxValue) {
            return;
        }

        check(roadIndex != uint.MaxValue, $"road: found a readable Road origin (first Road is {firstRoadIndex})");
        if (roadIndex == uint.MaxValue) {
            return;
        }

        bool readable = document.TryReadRoad(roadIndex, out RoadSnapshot original);
        check(readable, $"road: TryReadRoad origin {roadIndex}");
        check(controller.SelectOrigin(roadIndex, out string selectMessage),
            $"road: select Road origin {roadIndex} ({selectMessage})");

        RoadPropertyEditor? editor = controller.RoadEditor;
        check(editor != null, "road: RoadPropertyEditor exists");
        if (editor == null) {
            return;
        }

        if (editor.IsOpen) {
            editor.Cancel();
        }

        check(controller.OpenPropertyEditor(out string openMessage),
            $"road: open property window ({openMessage})");
        check(editor.IsOpen, "road: window is open after opening the property page");

        PropertyWindow? window = editor.Window;
        check(window != null, "road: PropertyWindow node exists");
        if (window == null) {
            editor.Cancel();
            return;
        }

        check(window.Title == RoadPropertyEditor.Title, $"road: window title is '{RoadPropertyEditor.Title}' ({window.Title})");
        foreach (string label in new[] {
                     PropertyWindow.OkLabel, "Use as defaults", "Reset Stamps", "Edit Signs",
                     PropertyWindow.CancelLabel,
                 }) {
            check(window.ButtonLabels.Contains(label), $"road: button '{label}'");
        }

        check(window.IsPrimaryButton(PropertyWindow.OkLabel)
              && !window.IsPrimaryButton("Use as defaults")
              && !window.IsPrimaryButton("Reset Stamps")
              && !window.IsPrimaryButton("Edit Signs")
              && !window.IsPrimaryButton(PropertyWindow.CancelLabel),
            "road: only OK is the primary button");

        foreach (string label in ExpectedRowLabels) {
            check(window.RowLabels.Contains(label), $"road: row '{label}'");
        }

        check(window.RowCount >= 7, $"road: schema rows built ({window.RowCount})");
        check(!string.IsNullOrEmpty(window.StatusText), "road: window status shown");

        if (!readable) {
            editor.Cancel();
            return;
        }

        check(editor.Snapshot is RoadSnapshot shown && SameRoad(shown, original),
            "road: window fields equal TryReadRoad");
        check(editor.SelectedRoadNum == original.RoadNum,
            $"road: Road type dropdown selects road {original.RoadNum} ({editor.SelectedRoadNum})");

        // "Show in ui map" is inverted in the original dialog: checked = flag bit cleared.
        foreach (uint bit in GlobalCheckBits) {
            bool expectedPressed = bit == RoadPropertyEditor.ShowInUiMapBit
                ? (original.Flag & bit) == 0
                : (original.Flag & bit) != 0;
            check(editor.GlobalCheckboxPressedForTest(bit) == expectedPressed,
                $"road: flag checkbox 0x{bit:X8} reflects the document");
        }

        // ---- right column Quad Count / Profile coef: Terrain gating + 64 clamp ----------------------
        // Original 0x51AAF0 enables the right-column Quad/Profile controls only for RoadType = Terrain,
        // and the 1002 handler clamps the right Quad Count to 64 (the left column is not clamped).
        check(editor.SetRoadTypeForTest(0), "road: select non-Terrain road type for gating");
        check(!editor.RightQuadEditable && !editor.RightProfileCoefEditable,
            "road: right Quad/coef disabled for non-Terrain road type");
        check(editor.SetSideQuadCountForTest(false, 7), "road: type into the disabled right Quad Count");
        check(editor.TryBuildEdit(out RoadEdit gatedEdit, out string gatedError)
              && gatedEdit.Right.TerrQuad == original.Right.TerrQuad
              && NearFloat(gatedEdit.Right.TerrCoef, original.Right.TerrCoef),
            $"road: right Quad/coef preserved for non-Terrain road type ({gatedError})");
        check(editor.SetRoadTypeForTest(2), "road: select Terrain road type");
        check(editor.RightQuadEditable && editor.RightProfileCoefEditable,
            "road: right Quad/coef enabled for Terrain road type");
        check(editor.SetSideQuadCountForTest(false, 100), "road: set right Quad Count 100");
        check(editor.SetSideQuadCountForTest(true, 100), "road: set left Quad Count 100");
        check(editor.TryBuildEdit(out RoadEdit clampedEdit, out string clampError)
              && clampedEdit.Right.TerrQuad == 64 && clampedEdit.Left.TerrQuad == 100,
            $"road: right Quad Count clamps to 64, left is uncapped ({clampError})");
        check(editor.Cancel(), "road: close after right-column gating checks");
        check(controller.OpenPropertyEditor(out _) && editor.IsOpen, "road: reopen for the apply checks");

        // ---- apply: change Road type + one clear global flag checkbox -------------------------------
        RoadDefLoader.EnsureLoaded();
        int lookCount = RoadDefLoader.GetLookCount();
        int targetRoadNum = original.RoadNum;
        if (lookCount > 1) {
            long normalized = ((long)original.RoadNum % lookCount + lookCount) % lookCount;
            targetRoadNum = (int)((normalized + 1) % lookCount);
        }

        bool comboEdited = targetRoadNum != original.RoadNum;
        if (comboEdited) {
            check(editor.SetRoadNumForTest(targetRoadNum), $"road: select Road type {targetRoadNum}");
        }

        uint flagBit = 0;
        foreach (uint bit in GlobalCheckBits) {
            // The pressable state of "Show in ui map" is inverted, so for that bit a set flag means the
            // checkbox starts unchecked and can be pressed; normal bits need to start clear.
            bool bitSet = (original.Flag & bit) != 0;
            bool needsPress = bit == RoadPropertyEditor.ShowInUiMapBit ? bitSet : !bitSet;
            if (needsPress) {
                flagBit = bit;
                break;
            }
        }

        // Pressing a normal checkbox sets its bit; pressing the inverted one clears it.
        bool flagBitTargetSet = flagBit != RoadPropertyEditor.ShowInUiMapBit;

        bool flagEdited = flagBit != 0 && editor.SetFlagCheckForTest(flagBit, true);
        check(flagEdited, $"road: toggle flag checkbox 0x{flagBit:X8}");
        check(editor.TryBuildEdit(out RoadEdit built, out string buildError),
            $"road: build RoadEdit from widgets ({buildError})");
        check(!comboEdited || built.RoadNum == targetRoadNum, "road: built edit uses the selected Road type");

        // Press the real OK button (exercises the PropertyWindow button action, like the user).
        check(window.PressButton(PropertyWindow.OkLabel), "road: OK button pressed through the window");
        check(!editor.IsOpen, "road: window closes on OK");
        check(editor.LastStatus.Contains("applied") || editor.LastStatus.Contains("no changes"),
            $"road: OK reports the apply result ({editor.LastStatus})");
        check(document.IsDirty, "road: document dirty after apply");

        bool afterReadable = document.TryReadRoad(roadIndex, out RoadSnapshot after);
        check(afterReadable, "road: read applied Road");
        if (afterReadable) {
            if (comboEdited) {
                check(after.RoadNum == targetRoadNum,
                    $"road: document RoadNum applied ({after.RoadNum})");
            }

            bool afterBitSet = (after.Flag & flagBit) != 0;
            check(afterBitSet == flagBitTargetSet,
                flagBitTargetSet
                    ? $"road: document flag 0x{flagBit:X8} set ({after.Flag:X8})"
                    : $"road: document flag 0x{flagBit:X8} cleared ({after.Flag:X8})");
            // Only the two edited fields may move: everything else must survive the widget round-trip.
            check(after.Left.Height == original.Left.Height,
                $"road: left height unchanged ({after.Left.Height} vs {original.Left.Height})");
            check(after.Left.ModelDistance == original.Left.ModelDistance,
                $"road: left model distance unchanged ({after.Left.ModelDistance} vs {original.Left.ModelDistance})");
            check(after.Left.ModelOffset == original.Left.ModelOffset,
                $"road: left model offset unchanged ({after.Left.ModelOffset} vs {original.Left.ModelOffset})");
            // Float rows (Profile coef) can be normalised by a decimal text round-trip (e.g. 2.0000002
            // rendered with 5 decimals and parsed back as 2.0), so untouched-value assertions use a
            // relative tolerance instead of exact float equality; int/enum fields stay exact.
            check(NearFloat(after.Left.TerrCoef, original.Left.TerrCoef),
                $"road: left profile coef unchanged ({after.Left.TerrCoef} vs {original.Left.TerrCoef})");
            check(after.Right.ModelOffset == original.Right.ModelOffset,
                $"road: right model offset unchanged ({after.Right.ModelOffset} vs {original.Right.ModelOffset})");
            check(after.Right.TerrQuad == original.Right.TerrQuad,
                $"road: right quad count unchanged ({after.Right.TerrQuad} vs {original.Right.TerrQuad})");
            check(after.CenterNum == original.CenterNum,
                $"road: center shader unchanged ({after.CenterNum} vs {original.CenterNum})");
            check(after.Distance == original.Distance,
                $"road: distance type unchanged ({after.Distance} vs {original.Distance})");
        }

        // ---- undo restores everything --------------------------------------------------------------
        check(controller.Undo(out string undoMessage), $"road: undo the road edit ({undoMessage})");
        check(document.TryReadRoad(roadIndex, out RoadSnapshot undone) && SameRoad(undone, original),
            "road: undo restores all Road fields");

        // ---- "Show in ui map" is inverted (original bit17: checked = flag bit cleared) --------------
        // Both directions are asserted: unchecking sets the bit, checking clears it. The sequence first
        // makes sure the document bit is set (so the checked→cleared apply really changes the record),
        // then checks the box and asserts the cleared bit, then undoes every applied edit.
        bool showBitSet = (original.Flag & RoadPropertyEditor.ShowInUiMapBit) != 0;
        int showUndoCount = 0;
        check(controller.OpenPropertyEditor(out _) && editor.IsOpen, "road: reopen for Show in ui map inversion");
        check(editor.GlobalCheckboxPressedForTest(RoadPropertyEditor.ShowInUiMapBit) == !showBitSet,
            $"road: Show in ui map starts {(showBitSet ? "unchecked" : "checked")} while the flag bit is {(showBitSet ? "set" : "clear")}");
        if (!showBitSet) {
            check(editor.SetFlagCheckForTest(RoadPropertyEditor.ShowInUiMapBit, false),
                "road: uncheck Show in ui map");
            check(editor.TryBuildEdit(out RoadEdit uncheckedEdit, out string uncheckedError)
                  && (uncheckedEdit.Flag & RoadPropertyEditor.ShowInUiMapBit) != 0,
                $"road: unchecking Show in ui map sets the flag bit ({uncheckedError})");
            check(window.PressButton(PropertyWindow.OkLabel), "road: apply unchecked Show in ui map");
            check(document.TryReadRoad(roadIndex, out RoadSnapshot afterUnchecked)
                  && (afterUnchecked.Flag & RoadPropertyEditor.ShowInUiMapBit) != 0,
                "road: document Show in ui map bit set by unchecking the box");
            showUndoCount++;
        } else {
            check(editor.Cancel(), "road: close after checking the initial Show in ui map state");
        }

        check(controller.OpenPropertyEditor(out _) && editor.IsOpen, "road: reopen for checked Show in ui map");
        check(!editor.GlobalCheckboxPressedForTest(RoadPropertyEditor.ShowInUiMapBit),
            "road: Show in ui map checkbox is unchecked while the document flag bit is set");
        check(editor.SetFlagCheckForTest(RoadPropertyEditor.ShowInUiMapBit, true),
            "road: check Show in ui map");
        check(editor.TryBuildEdit(out RoadEdit checkedEdit, out string checkedError)
              && (checkedEdit.Flag & RoadPropertyEditor.ShowInUiMapBit) == 0,
            $"road: checking Show in ui map clears the flag bit ({checkedError})");
        check(window.PressButton(PropertyWindow.OkLabel), "road: apply checked Show in ui map");
        check(!editor.IsOpen, "road: window closes on OK after Show in ui map");
        check(document.TryReadRoad(roadIndex, out RoadSnapshot afterChecked)
              && (afterChecked.Flag & RoadPropertyEditor.ShowInUiMapBit) == 0,
            "road: document Show in ui map bit cleared by checking the box");
        showUndoCount++;

        for (int i = 0; i < showUndoCount; i++) {
            check(controller.Undo(out string showUndoMessage),
                $"road: undo Show in ui map edit {i + 1} ({showUndoMessage})");
        }

        check(document.TryReadRoad(roadIndex, out RoadSnapshot showUndone) && SameRoad(showUndone, original),
            "road: undo restores the Show in ui map flag state");

        // ---- Cancel: editing must not touch the document -------------------------------------------
        check(controller.OpenPropertyEditor(out _) && editor.IsOpen, "road: reopen after undo");
        if (comboEdited) {
            editor.SetRoadNumForTest(targetRoadNum);
        }

        editor.SetFlagCheckForTest(flagBit, true);
        check(editor.Cancel(), "road: Cancel closes the window");
        check(document.TryReadRoad(roadIndex, out RoadSnapshot afterCancel) && SameRoad(afterCancel, original),
            "road: Cancel does not modify the document");

        // ---- Use as defaults stores the session snapshot without writing ---------------------------
        check(controller.OpenPropertyEditor(out _) && editor.IsOpen, "road: reopen for Use as defaults");
        if (comboEdited) {
            editor.SetRoadNumForTest(targetRoadNum);
        }

        editor.SetFlagCheckForTest(flagBit, true);
        check(editor.UseAsDefault(out string defaultMessage),
            $"road: Use as defaults succeeds ({defaultMessage})");
        check(RoadPropertyEditor.SessionDefault is RoadSnapshot stored
              && stored.RoadNum == targetRoadNum
              && ((stored.Flag & flagBit) != 0) == flagBitTargetSet
              && stored.OriginIndex == original.OriginIndex,
            $"road: SessionDefault stores the edited values ({RoadPropertyEditor.SessionDefault?.RoadNum})");
        check(document.TryReadRoad(roadIndex, out RoadSnapshot afterDefault) && SameRoad(afterDefault, original),
            "road: Use as defaults does not modify the document");
        check(editor.Cancel(), "road: close after Use as defaults");

        // ---- Reset Stamps: known TODO must not write and must report why ----------------------------
        check(controller.OpenPropertyEditor(out _) && editor.IsOpen, "road: reopen for Reset Stamps");
        bool resetOk = editor.ResetStamps(out string resetMessage);
        check(!resetOk && resetMessage.Contains("Reset Stamps"),
            $"road: Reset Stamps reports the known TODO ({resetMessage})");
        check(document.TryReadRoad(roadIndex, out RoadSnapshot afterReset) && SameRoad(afterReset, original),
            "road: Reset Stamps does not modify the document");
        check(editor.Cancel(), "road: close after Reset Stamps");

        // ---- Edit Signs wiring ---------------------------------------------------------------------
        check(controller.SignEditor != null && ReferenceEquals(editor.Signs, controller.SignEditor),
            "road: Edit Signs is wired to the Signs editor");
        if (controller.SignEditor != null) {
            bool signsOpened = editor.OpenSigns(out string signsMessage);
            check(signsOpened, $"road: Edit Signs opens the Signs dialog ({signsMessage})");
            if (signsOpened) {
                controller.SignEditor.Cancel();
            }
        }

        if (editor.IsOpen) {
            editor.Cancel();
        }
    }

    /// <summary>Top-level row labels of the Road dialog (column rows are registered too).</summary>
    static readonly string[] ExpectedRowLabels = [
        "Road type", "Road shader", "Center shader", "Distance type",
        "Type", "checkgrid", "columns:Left/Right",
        "Road height offset", "Shift models", "Model dist", "Model offset", "Model", "Invert railing",
        "Railing offset", "Railing", "Terrain shader", "Quad Count", "Profile coef", "Terrain profile",
        "Vegetation", "Sidewalk", "Noise power", "Transition", "Sidewalk size",
    ];

    /// <summary>Compares every editable Road record field (used by window-fields/undo/Cancel assertions).</summary>
    static bool SameRoad(RoadSnapshot a, RoadSnapshot b) =>
        a.RoadNum == b.RoadNum
        && a.MatNum == b.MatNum
        && a.CenterNum == b.CenterNum
        && a.Flag == b.Flag
        && a.Distance == b.Distance
        && a.StartIndex == b.StartIndex
        && a.EndIndex == b.EndIndex
        && SameVec(a.Tangent, b.Tangent)
        && a.Unknown == b.Unknown
        && SameSide(a.Left, b.Left)
        && SameSide(a.Right, b.Right);

    static bool SameSide(RoadSideSnapshot a, RoadSideSnapshot b) =>
        a.RailNum == b.RailNum
        && a.RailOffset == b.RailOffset
        && a.ModelNum == b.ModelNum
        && a.ModelOffset == b.ModelOffset
        && a.ModelDistance == b.ModelDistance
        && a.TerrMatNum == b.TerrMatNum
        && a.TerrQuad == b.TerrQuad
        && a.TerrType == b.TerrType
        && a.TerrCoef.Equals(b.TerrCoef)
        && a.Tree == b.Tree
        && a.Sidewalk == b.Sidewalk
        && a.Height == b.Height;

    static bool SameVec(BusDriver.Core.Vec3 a, BusDriver.Core.Vec3 b) =>
        a.x.Equals(b.x) && a.y.Equals(b.y) && a.z.Equals(b.z);

    /// <summary>Float field comparison for widget round-trips (5-decimal text can normalise float noise).</summary>
    static bool NearFloat(float a, float b) {
        float scale = MathF.Max(1f, MathF.Max(MathF.Abs(a), MathF.Abs(b)));
        return MathF.Abs(a - b) <= 1e-4f * scale;
    }
}
