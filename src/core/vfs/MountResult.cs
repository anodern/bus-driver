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
}
