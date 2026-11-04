namespace BusDriver.Editor;

/// <summary>
/// One per-type item-properties page hosted in a floating <see cref="PropertyWindow"/>.
/// The map editor dispatches by MBD origin type (Road / Prefab / Model / …); every page keeps the
/// same lifecycle so <see cref="MapEditorController"/> can open, refresh and cancel it uniformly.
/// </summary>
public interface IOriginPropertyPage {
    /// <summary>True while the page's window is visible.</summary>
    bool IsOpen { get; }

    /// <summary>The shared dialog shell (null before <c>EnsureWindow</c>).</summary>
    PropertyWindow? Window { get; }

    /// <summary>Origin currently being edited.</summary>
    uint OriginIndex { get; }

    /// <summary>Builds the schema rows for the selected origin and shows the window.</summary>
    bool OpenForSelection(IMapEditorDocument? document, uint? originIndex, out string message);

    /// <summary>Rebuilds rows after the selection changed while the window stays open.</summary>
    void RefreshForSelection(IMapEditorDocument? document, uint? originIndex);

    /// <summary>Hides the window without applying pending edits.</summary>
    bool Cancel();

    /// <summary>Applies the current widget values through the document (OK / Close).</summary>
    bool Apply(out string message);

    /// <summary>Stores the current values as this session's defaults (Use as defaults).</summary>
    bool UseAsDefault(out string message);
}
