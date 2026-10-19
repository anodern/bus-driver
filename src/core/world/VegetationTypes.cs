using BusDriver.Core;

namespace BusDriver.Core.world;

/// <summary>One vegetation model entry from <c>vegetation.def</c> (<c>model%u</c>).</summary>
public sealed class VegetationModelDef {
    /// <summary>PMD path as written in the def, e.g. <c>/model/vegetation/trees_green/oak1.pmd</c>.</summary>
    public string Path = "";
}

/// <summary>
/// One <c>vegetation.def</c> scheme. Field order matches the 9 pipe-separated attributes:
/// <c>name | models | road_off_min | road_off_max | wrap_size | variation | shadows | collide | sort</c>.
/// </summary>
public sealed class VegetationScheme {
    public string Name = "";

    /// <summary>Indices into <see cref="VegetationDef.Models"/>; the list may repeat entries.</summary>
    public int[] ModelIndices = [];

    /// <summary>Inner lateral bound of the vegetation band, metres from the terrain-strip inner edge.</summary>
    public float RoadOffMin;

    /// <summary>Outer lateral bound (metres).</summary>
    public float RoadOffMax;

    /// <summary>Pattern repeat period in metres (world-anchored, both X and Z).</summary>
    public float WrapSize = 450f;

    public bool Variation;
    public bool Shadows;
    public bool Collide;
    public bool Sort;
}

/// <summary>Parsed <c>def/world/vegetation.def</c> contents (47 models / 31 schemes in the shipped data).</summary>
public sealed class VegetationDef {
    public VegetationModelDef[] Models = [];
    public VegetationScheme[] Schemes = [];
}

/// <summary>One generated vegetation billboard instance in world space.</summary>
public struct VegetationInstance {
    public Vec3 Position;

    /// <summary>Normalised average terrain normal of the band quad (ground fit / lighting).</summary>
    public Vec3 Normal;

    /// <summary>Index into <see cref="VegetationDef.Models"/>.</summary>
    public int ModelIndex;

    /// <summary>Grey tint 0..255 (original packs it as <c>0xAARRGGBB</c> with R=G=B).</summary>
    public byte Tint;
}

/// <summary>A terrain band quad that received vegetation and must be darkened by the fake shadow pass.</summary>
public struct VegetationShadowQuad {
    public Vec3 P0;
    public Vec3 P1;
    public Vec3 P2;
    public Vec3 P3;
}
