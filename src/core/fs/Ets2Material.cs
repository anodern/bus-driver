using System;
using System.Collections.Generic;
using BusDriver.Core.Vfs;

namespace BusDriver.Core.fs;

/// <summary>
/// One texture reference of a resolved automat material: the shader slot, the <c>.tobj</c> source
/// path and whether that source exists in the mounted VFS.
/// </summary>
public sealed class Ets2MaterialTexture {
    public string Slot = "";
    /// <summary>Source path as stored in the automat (usually with a leading slash).</summary>
    public string Source = "";
    /// <summary>Source path converted to a mounted-VFS path (no leading slash).</summary>
    public string VfsPath = "";
    /// <summary>True when the <c>.tobj</c> exists in the mounted VFS.</summary>
    public bool Exists;
    /// <summary>True when the source ends with <c>.tobj</c> (the only texture container ETS2 models use).</summary>
    public bool IsTobj;

    public override string ToString() => $"{Slot} -> {Source}{(Exists ? "" : " (missing)")}";
}

/// <summary>
/// One material slot of a PMD: the (look, material) pair, the automat it points at, the parsed
/// automat and its resolved textures.
/// </summary>
public sealed class Ets2MaterialSlot {
    public int Look;
    public int Material;
    /// <summary>Material path exactly as stored in the PMD (usually <c>/automat/xx/hash.mat</c>).</summary>
    public string AutomatPath = "";
    /// <summary>Automat path converted to a mounted-VFS path (no leading slash).</summary>
    public string AutomatVfsPath = "";
    /// <summary>True when the automat file exists in the mounted VFS.</summary>
    public bool AutomatExists;
    public Ets2Automat? Automat;
    public string? Error;
    public List<Ets2MaterialTexture> Textures { get; } = new();

    public bool Resolved => Automat != null;
    public string Effect => Automat?.Effect ?? "";

    public override string ToString() =>
        $"[{Look},{Material}] -> {AutomatPath}{(Resolved ? $" ({Effect})" : $" ({Error})")}";
}

/// <summary>
/// Fully resolved material chain of one PMD: every (look, material) slot of the PMD mapped through
/// its <c>/automat/xx/hash.mat</c> file to the shader effect and <c>.tobj</c> textures, with every
/// path checked against the mounted VFS.
///
/// <para>Resolution is purely data-level: nothing is decoded into GPU resources here, so the same
/// object is usable from the engine-free layer and from the Godot loader.</para>
/// </summary>
public sealed class Ets2MaterialSet {
    public string PmdPath = "";
    public Ets2Pmd Pmd = null!;
    public List<Ets2MaterialSlot> Slots { get; } = new();
    public List<string> MissingAutomats { get; } = new();
    public List<string> MissingTextures { get; } = new();
    /// <summary>Distinct shader effects used by the model, sorted.</summary>
    public List<string> Effects { get; } = new();

    public int SlotCount => Slots.Count;

    public int ResolvedSlotCount {
        get {
            int count = 0;
            foreach (Ets2MaterialSlot slot in Slots) {
                if (slot.Resolved) {
                    count++;
                }
            }
            return count;
        }
    }

    public int TextureCount {
        get {
            int count = 0;
            foreach (Ets2MaterialSlot slot in Slots) {
                count += slot.Textures.Count;
            }
            return count;
        }
    }

    /// <summary>Number of distinct <c>.tobj</c> sources referenced across all slots.</summary>
    public int DistinctTextureCount {
        get {
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Ets2MaterialSlot slot in Slots) {
                foreach (Ets2MaterialTexture texture in slot.Textures) {
                    paths.Add(texture.VfsPath);
                }
            }
            return paths.Count;
        }
    }

    public bool AllAutomatsResolved => MissingAutomats.Count == 0 && Slots.Count > 0;
    public bool AllTexturesResolved => MissingTextures.Count == 0;

    public Ets2MaterialSlot? Get(int look, int material) {
        int index = look * Pmd.MaterialCount + material;
        return index >= 0 && index < Slots.Count ? Slots[index] : null;
    }

    /// <summary>
    /// Resolves the material chain of a PMD. Reads the PMD itself when <paramref name="pmd"/> is null,
    /// then loads every referenced automat (cached per distinct path) and checks every texture source
    /// against the VFS. Never throws for missing files: the failure is recorded on the slot and in
    /// <see cref="MissingAutomats"/> / <see cref="MissingTextures"/>.
    /// </summary>
    public static Ets2MaterialSet Resolve(IVirtualFileSystem vfs, string pmdPath, Ets2Pmd? pmd = null) {
        var set = new Ets2MaterialSet { PmdPath = pmdPath };
        set.Pmd = pmd ?? Ets2Pmd.Load(vfs, pmdPath);

        var automatCache = new Dictionary<string, Ets2Automat?>(StringComparer.OrdinalIgnoreCase);
        var effects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int look = 0; look < set.Pmd.LookCount; look++) {
            for (int material = 0; material < set.Pmd.MaterialCount; material++) {
                var slot = new Ets2MaterialSlot {
                    Look = look,
                    Material = material,
                    AutomatPath = set.Pmd.GetMaterialPath(look, material),
                };
                slot.AutomatVfsPath = Ets2ModelIo.Normalize(slot.AutomatPath);
                set.Slots.Add(slot);

                if (slot.AutomatVfsPath.Length == 0) {
                    slot.Error = "PMD material slot has an empty path";
                    continue;
                }
                slot.AutomatExists = vfs.Exists(slot.AutomatVfsPath);
                if (!slot.AutomatExists) {
                    slot.Error = "automat not found in VFS";
                    set.MissingAutomats.Add(slot.AutomatVfsPath);
                    continue;
                }
                if (!automatCache.TryGetValue(slot.AutomatVfsPath, out Ets2Automat? automat)) {
                    if (Ets2Automat.TryLoad(vfs, slot.AutomatVfsPath, out Ets2Automat? loaded, out string readError)) {
                        automat = loaded;
                    } else {
                        automat = null;
                        slot.Error = readError;
                    }
                    automatCache[slot.AutomatVfsPath] = automat;
                }
                slot.Automat = automat;
                if (automat == null) {
                    slot.Error ??= "automat could not be parsed";
                    continue;
                }
                effects.Add(automat.Effect);

                foreach (Ets2AutomatTexture source in automat.Textures) {
                    var texture = new Ets2MaterialTexture {
                        Slot = source.Slot,
                        Source = source.Source,
                        VfsPath = source.VfsPath,
                        IsTobj = source.VfsPath.EndsWith(".tobj", StringComparison.OrdinalIgnoreCase),
                    };
                    texture.Exists = texture.VfsPath.Length > 0 && vfs.Exists(texture.VfsPath);
                    if (!texture.Exists) {
                        set.MissingTextures.Add(texture.VfsPath);
                    }
                    slot.Textures.Add(texture);
                }
            }
        }

        set.Effects.AddRange(effects);
        set.Effects.Sort(StringComparer.OrdinalIgnoreCase);
        return set;
    }

    /// <summary>Resolves the material chain of an already decoded PMD.</summary>
    public static Ets2MaterialSet Resolve(IVirtualFileSystem vfs, Ets2Pmd pmd) =>
        Resolve(vfs, pmd.Name, pmd);

    public override string ToString() =>
        $"{PmdPath}: slots={SlotCount} resolved={ResolvedSlotCount} textures={TextureCount} effects={Effects.Count}";
}
