namespace BusDriver.Core.Vfs;

public sealed class MountResult {
    public required IVirtualFileSystem Vfs { get; init; }
    public required string PhysicalBasePath { get; init; }
    public required IReadOnlyList<string> LayerDescriptions { get; init; }

    /// <summary>
    /// Physical project/tool configuration directory mounted as the lowest-priority layer, or null
    /// when no configuration overlay exists. It never replaces base game resources.
    /// </summary>
    public string? ConfigDirectory { get; init; }

    /// <summary>Mods mounted into this VFS, highest priority first (empty when no mods were found).</summary>
    public IReadOnlyList<ModLocation> Mods { get; init; } = Array.Empty<ModLocation>();

    /// <summary>
    /// Non-fatal mount problems (for example an unreadable <c>mods/*.scs</c> or <c>base.scs</c>);
    /// the remaining layers are still mounted.
    /// </summary>
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}
