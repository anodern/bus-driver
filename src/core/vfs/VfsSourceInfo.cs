namespace BusDriver.Core.Vfs;

/// <summary>
/// Where one game-relative path is actually served from: the mounted layer that wins the normal
/// <c>OpenRead</c> lookup, its human-readable label, and the container family.
///
/// <para>Source tracking is diagnostic only. It never changes <c>Exists</c>, <c>OpenRead</c>,
/// enumeration de-duplication or mod priority: <see cref="VfsSourceInfo"/> is produced by looking at
/// exactly the same layer order the read path uses.</para>
/// </summary>
public sealed class VfsSourceInfo {
    /// <summary>Normalised game-relative path (<c>vehicle/driveable/remark1.sii</c>).</summary>
    public string GamePath { get; init; } = "";

    /// <summary>Readable layer label from the mount record (never invented from the path).</summary>
    public string LayerLabel { get; init; } = "";

    /// <summary>
    /// Container family: <c>dir</c>, <c>zip</c>, <c>hashfs1</c>, <c>hashfs2</c> or <c>unknown</c>.
    /// </summary>
    public string Container { get; init; } = "unknown";

    /// <summary>Layer category as classified by the mount record: <c>base</c>, <c>ets2</c>, <c>config</c>, <c>mod</c> or <c>unknown</c>.</summary>
    public string Category { get; init; } = "unknown";

    /// <summary>Physical directory or archive path when the layer exposes one.</summary>
    public string? PhysicalPath { get; init; }

    /// <summary>Mod name/root when the layer is a mod (empty otherwise).</summary>
    public string ModName { get; init; } = "";

    /// <summary>True when a mounted layer really served the path.</summary>
    public bool Tracked { get; init; }

    /// <summary>Layer is the project <c>config/</c> overlay (lowest priority, additive data).</summary>
    public bool IsProjectConfig => string.Equals(Category, "config", StringComparison.OrdinalIgnoreCase);

    /// <summary>Layer comes from the ETS2/ATS archive stack.</summary>
    public bool IsEts2 => string.Equals(Category, "ets2", StringComparison.OrdinalIgnoreCase);

    /// <summary>Layer is a mod (directory or archive).</summary>
    public bool IsMod => string.Equals(Category, "mod", StringComparison.OrdinalIgnoreCase);

    /// <summary>Path inside the winning layer in VFS spelling (same as <see cref="GamePath"/>).</summary>
    public string DisplayPath => "/" + GamePath.TrimStart('/');
}
