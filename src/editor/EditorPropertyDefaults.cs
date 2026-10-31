using BusDriver.Core.Editor;

namespace BusDriver.Editor;

/// <summary>
/// Session-scoped "Use as Default" values for the property dialogs (E5). Not persisted to disk in this
/// phase: it only feeds the next property window / future "New Item" defaults. Stored per origin type
/// so later type editors can reuse the same mechanism.
/// </summary>
public static class EditorPropertyDefaults {
    /// <summary>Last "Use as Default" Model field set (null when the user never pressed it).</summary>
    public static ModelSnapshot? Model { get; set; }
}
