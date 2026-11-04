using System;
using System.Globalization;
using System.Linq;
using BusDriver.Core.Editor;
using BusDriver.Core.fs;

namespace BusDriver.Editor;

/// <summary>
/// Self-check for the "City Item Properties" window. Invoked by the map-editor self-test: the caller
/// supplies a <see cref="MapEditorController"/> and a <c>check(ok, name)</c> sink, so this helper never
/// throws (failures are reported through <c>check(false, …)</c>).
///
/// <para>Covered assertions: City origin discovery + selection, window title/rows/buttons (OK primary,
/// no "Use as defaults"), window fields equal <see cref="IMapEditorDocument.TryReadCity"/>, Width/Height
/// 5-decimal text round-trip, changing a size and pressing OK writes the document and closes the window,
/// changing the city dropdown writes the token, Undo restores every field exactly, invalid input
/// (empty / non-numeric / non-finite text and the overflow that parses as infinity) is rejected without
/// touching the document, and Cancel never writes.</para>
/// </summary>
public static class CityPropertyEditorChecks {
    public static void Run(MapEditorController controller, Action<bool, string> check) {
        try {
            RunCore(controller, check);
        } catch (Exception e) {
            check(false, $"city: City Item Properties checks threw {e.GetType().Name}: {e.Message}");
        }
    }

    static void RunCore(MapEditorController controller, Action<bool, string> check) {
        IMapEditorDocument? document = controller.Document;
        check(document != null, "city: document open");
        if (document == null) {
            return;
        }

        uint firstIndex = uint.MaxValue;
        uint cityIndex = uint.MaxValue;
        for (uint i = 0; i < (uint)document.OriginCount; i++) {
            if (document.GetOrigin(i) is not MbdFile.City) {
                continue;
            }

            if (firstIndex == uint.MaxValue) {
                firstIndex = i;
            }

            if (document.TryReadCity(i, out _)) {
                cityIndex = i;
                break;
            }
        }

        check(firstIndex != uint.MaxValue, "city: map contains a City origin");
        if (firstIndex == uint.MaxValue) {
            return;
        }

        check(cityIndex != uint.MaxValue, $"city: found a readable City origin (first is {firstIndex})");
        if (cityIndex == uint.MaxValue) {
            return;
        }

        check(document.TryReadCity(cityIndex, out CitySnapshot original),
            $"city: TryReadCity origin {cityIndex}");
        check(controller.SelectOrigin(cityIndex, out string selectMessage),
            $"city: select City origin {cityIndex} ({selectMessage})");

        CityPropertyEditor? editor = controller.CityEditor;
        check(editor != null, "city: CityPropertyEditor exists");
        if (editor == null) {
            return;
        }

        if (editor.IsOpen) {
            editor.Cancel();
        }

        check(controller.OpenPropertyEditor(out string openMessage),
            $"city: open property window ({openMessage})");
        check(editor.IsOpen, "city: window is open after opening the property page");

        PropertyWindow? window = editor.Window;
        check(window != null, "city: PropertyWindow node exists");
        if (window == null) {
            editor.Cancel();
            return;
        }

        check(window.Title == CityPropertyEditor.Title,
            $"city: window title is '{CityPropertyEditor.Title}' ({window.Title})");
        check(window.ButtonLabels.Contains(PropertyWindow.OkLabel), "city: OK button");
        check(window.ButtonLabels.Contains(PropertyWindow.CancelLabel), "city: Cancel button");
        check(!window.ButtonLabels.Contains(PropertyWindow.UseAsDefaultLabel),
            "city: no 'Use as Default' button on the City dialog");
        check(window.IsPrimaryButton(PropertyWindow.OkLabel)
              && !window.IsPrimaryButton(PropertyWindow.CancelLabel),
            "city: only OK is the primary button");

        foreach (string label in ExpectedRowLabels) {
            check(window.RowLabels.Contains(label), $"city: row '{label}'");
        }

        check(window.RowCount >= 3, $"city: schema rows built ({window.RowCount})");
        check(!string.IsNullOrEmpty(window.StatusText), "city: window status shown");

        check(editor.Snapshot is CitySnapshot shown && SameCity(shown, original),
            "city: window fields equal TryReadCity");
        check(editor.WidthTextForTest == original.Width.ToString("F5", CultureInfo.InvariantCulture),
            $"city: Width text is 5-decimal exact ('{editor.WidthTextForTest}' vs {original.Width})");
        check(editor.HeightTextForTest == original.Height.ToString("F5", CultureInfo.InvariantCulture),
            $"city: Height text is 5-decimal exact ('{editor.HeightTextForTest}' vs {original.Height})");
        check(editor.CityOptionCount >= 1, $"city: City dropdown populated ({editor.CityOptionCount})");
        check(editor.SelectedCityTokenForTest == original.CityName,
            $"city: City dropdown selects token {original.CityName} ({editor.SelectedCityTokenForTest})");
        check(editor.SelectedCityIndexForTest >= 0
              && editor.SelectedCityIndexForTest < editor.CityTokensForTest.Count,
            $"city: selected City option is valid ({editor.SelectedCityIndexForTest})");

        // ---- apply: change Width + Height, press OK ----------------------------------------------
        check(editor.SetWidthTextForTest("123.45678"), "city: type Width 123.45678");
        check(editor.SetHeightTextForTest("45.67891"), "city: type Height 45.67891");
        check(window.PressButton(PropertyWindow.OkLabel), "city: OK button pressed through the window");
        check(!editor.IsOpen, "city: window closes on OK");
        check(editor.LastStatus.Contains("applied") || editor.LastStatus.Contains("no changes"),
            $"city: OK reports the apply result ({editor.LastStatus})");
        check(document.IsDirty, "city: document dirty after apply");

        bool appliedOk = document.TryReadCity(cityIndex, out CitySnapshot applied);
        check(appliedOk, "city: read applied City");
        if (appliedOk) {
            check(NearFloat(applied.Width, 123.45678f), $"city: document Width applied ({applied.Width})");
            check(NearFloat(applied.Height, 45.67891f), $"city: document Height applied ({applied.Height})");
            check(applied.CityName == original.CityName,
                $"city: city token untouched by the size edit ({applied.CityName} vs {original.CityName})");
            check(applied.OriginIndex == original.OriginIndex && applied.NodeIndex == original.NodeIndex,
                "city: OriginIndex/NodeIndex untouched by the apply");
        }

        // ---- undo restores every field exactly ----------------------------------------------------
        check(controller.Undo(out string undoMessage), $"city: undo the City edit ({undoMessage})");
        bool undoneOk = document.TryReadCity(cityIndex, out CitySnapshot undone);
        check(undoneOk && SameRead(undone, original), "city: undo restores all City fields exactly");

        // ---- invalid input: rejected, document untouched, window stays open -----------------------
        check(controller.OpenPropertyEditor(out _) && editor.IsOpen, "city: reopen for validation checks");
        foreach ((string field, string bad) in new[] {
                     (CityPropertyEditor.WidthRow, "NaN"),
                     (CityPropertyEditor.WidthRow, ""),
                     (CityPropertyEditor.WidthRow, "1e39"),
                     (CityPropertyEditor.HeightRow, "NaN"),
                     (CityPropertyEditor.HeightRow, ""),
                 }) {
            // Width is parsed first: keep it valid while exercising the Height field, otherwise the
            // rejection would (correctly) name Width instead of Height.
            if (field == CityPropertyEditor.HeightRow) {
                editor.SetWidthTextForTest(original.Width.ToString("F5", CultureInfo.InvariantCulture));
            }

            bool set = field == CityPropertyEditor.WidthRow
                ? editor.SetWidthTextForTest(bad)
                : editor.SetHeightTextForTest(bad);
            check(set, $"city: type invalid {field} '{bad}'");
            bool rejected = !editor.Apply(out string invalidMessage);
            check(rejected, $"city: invalid {field} '{bad}' is rejected");
            check(invalidMessage.Contains(field),
                $"city: rejection names the {field} field ('{invalidMessage}')");
            check(editor.IsOpen, $"city: window stays open after invalid {field} '{bad}'");
            bool unchangedOk = document.TryReadCity(cityIndex, out CitySnapshot afterInvalid);
            check(unchangedOk && SameCity(afterInvalid, original),
                $"city: invalid {field} '{bad}' does not modify the document");
        }

        check(editor.Cancel(), "city: cancel after invalid input");

        // ---- city dropdown writes the token -------------------------------------------------------
        check(controller.OpenPropertyEditor(out _) && editor.IsOpen, "city: reopen for the city dropdown");
        int currentCity = editor.SelectedCityIndexForTest;
        int targetCity = -1;
        for (int i = 0; i < editor.CityOptionCount; i++) {
            if (i != currentCity) {
                targetCity = i;
                break;
            }
        }

        if (targetCity >= 0) {
            ulong targetToken = editor.CityTokensForTest[targetCity];
            check(editor.SelectCityIndexForTest(targetCity),
                $"city: select City option {targetCity}");
            check(window.PressButton(PropertyWindow.OkLabel), "city: press OK for the City change");
            check(!editor.IsOpen, "city: window closes on OK after the City change");
            bool cityChangeOk = document.TryReadCity(cityIndex, out CitySnapshot cityChanged);
            check(cityChangeOk && cityChanged.CityName == targetToken,
                $"city: document city token applied ({cityChanged?.CityName} vs {targetToken})");
            check(cityChangeOk && NearFloat(cityChanged.Width, original.Width)
                                  && NearFloat(cityChanged.Height, original.Height),
                "city: city change leaves Width/Height untouched");
            check(controller.Undo(out _), "city: undo the city token change");
            bool cityUndoneOk = document.TryReadCity(cityIndex, out CitySnapshot cityUndone);
            check(cityUndoneOk && SameRead(cityUndone, original),
                "city: undo restores the city token and sizes");
        } else {
            check(true, "city: skipped city dropdown change (only one city available)");
            check(editor.Cancel(), "city: close after the skipped City change");
        }

        // ---- Cancel never writes ------------------------------------------------------------------
        if (editor.IsOpen) {
            editor.Cancel();
        }

        check(controller.OpenPropertyEditor(out _) && editor.IsOpen, "city: reopen after undo");
        check(editor.SetWidthTextForTest("1000.5"), "city: type an unapplied Width");
        check(editor.Cancel(), "city: Cancel closes the window");
        check(!editor.IsOpen, "city: window closed by Cancel");
        bool cancelOk = document.TryReadCity(cityIndex, out CitySnapshot afterCancel);
        check(cancelOk && SameCity(afterCancel, original),
            "city: Cancel does not modify the document");

        // ---- wrong origin type: the page refuses to open ------------------------------------------
        uint otherIndex = uint.MaxValue;
        for (uint i = 0; i < (uint)document.OriginCount; i++) {
            if (document.GetOrigin(i) is not MbdFile.City) {
                otherIndex = i;
                break;
            }
        }

        if (otherIndex != uint.MaxValue) {
            check(!editor.OpenForSelection(document, otherIndex, out string wrongTypeMessage),
                "city: refuses to open for a non-City origin");
            check(wrongTypeMessage.Contains("City"),
                $"city: wrong-type rejection names City ('{wrongTypeMessage}')");
        }

        check(!editor.OpenForSelection(null, cityIndex, out _),
            "city: refuses to open without a document");

        if (editor.IsOpen) {
            editor.Cancel();
        }
    }

    /// <summary>Compares every editable City field (used by window/undo/Cancel assertions).</summary>
    static bool SameCity(CitySnapshot a, CitySnapshot b) =>
        a.OriginIndex == b.OriginIndex
        && a.NodeIndex == b.NodeIndex
        && a.CityName == b.CityName
        && a.Width.Equals(b.Width)
        && a.Height.Equals(b.Height);

    /// <summary>Null-safe wrapper so a failed out-read cannot throw inside a check expression.</summary>
    static bool SameRead(CitySnapshot? read, CitySnapshot expected) =>
        read != null && SameCity(read, expected);

    /// <summary>Float comparison for 5-decimal text round-trips (float32 printing can move the last bit).</summary>
    static bool NearFloat(float a, float b) {
        float scale = MathF.Max(1f, MathF.Max(MathF.Abs(a), MathF.Abs(b)));
        return MathF.Abs(a - b) <= 1e-4f * scale;
    }

    /// <summary>Top-level row labels of the City dialog.</summary>
    static readonly string[] ExpectedRowLabels = [
        CityPropertyEditor.CityRow, CityPropertyEditor.WidthRow, CityPropertyEditor.HeightRow,
    ];
}
