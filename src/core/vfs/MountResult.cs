namespace BusDriver.Core.Vfs;

public sealed class MountResult {
    public required IVirtualFileSystem Vfs { get; init; }
    public required string PhysicalBasePath { get; init; }
    public required IReadOnlyList<string> LayerDescriptions { get; init; }
}
