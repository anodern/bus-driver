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
    /// ETS2 (or ATS) install root whose archive stack is mounted into this VFS, or null when no such
    /// install took part in the mount.
    /// </summary>
    public string? Ets2InstallRoot { get; init; }

    /// <summary>
    /// True when the ETS2 stack was mounted <b>below</b> the Bus Driver base layers (additive mode), so
    /// a Bus Driver map still loads while ETS2 definitions/models are reachable. False means the ETS2
    /// stack replaced the Bus Driver base layers.
    /// </summary>
    public bool Ets2Additive { get; init; }

    /// <summary>
    /// Non-fatal mount problems (for example an unreadable <c>mods/*.scs</c> or <c>base.scs</c>);
    /// the remaining layers are still mounted.
    /// </summary>
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}
