using System;
using System.Collections.Generic;
using System.Linq;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.Vfs;
using Godot;

namespace BusDriver;

using Ets2BusBuildContext = Ets2BusMeshBuilder.Ets2BusBuildContext;
using Ets2ModelBuild = Ets2BusMeshBuilder.Ets2ModelBuild;
using Ets2ModelRequest = Ets2BusMeshBuilder.Ets2ModelRequest;

/// <summary>Which accessory of the coach a built part came from.</summary>
public enum Ets2BusPartKind {
    Chassis,
    Cabin,
    Interior,
    Doors,
    Wiper,
    Wheel,
    Addon,
    Window,
}

/// <summary>One accessory model mounted under the coach root.</summary>
public sealed class Ets2BusPart {
    public Ets2BusPartKind Kind;
    public string Slot = "";
    public string DefPath = "";
    public string ModelPath = "";
    public string Look = "";
    public string Variant = "";
    public Ets2ModelBuild? Build;
    public int Instances;
}

/// <summary>One wheel/rim model placed at one wheel locator.</summary>
public sealed class Ets2WheelInstance {
    public string Slot = "";
    public string Locator = "";
    public string ModelPath = "";
    public string Side = "";
    public int Offset;
    public Transform3D Transform;

    /// <summary>
    /// Instance node created under the visual root (null for template-only records). Callers that animate
    /// the wheel assembly (e.g. <c>Ets2CoachWheelVisuals</c>) rotate this node around its locator origin;
    /// <see cref="Transform"/> is the untouched locator placement to animate from.
    /// </summary>
    public Node3D? Node;
}

/// <summary>
/// One PMA clip attached to a bone rig of this coach. <see cref="Player"/> is the rig that owns the
/// clip; the scene/caller drives playback (the loader can already freeze it at
/// <see cref="Ets2BusLoadOptions.AnimationPhase"/>).
/// </summary>
public sealed class Ets2BusAnimationClip {
    /// <summary>Semantic name: <c>wiper</c>, <c>doors</c> or <c>shade</c>.</summary>
    public string Name = "";
    public string AnimPath = "";
    public Ets2Pma? Clip;
    public Ets2PmaPlayer? Player;
    public Ets2PmaPlaybackMode Mode;
    public int FrameCount;
    public int ChannelCount;
}

/// <summary>Options for <see cref="Ets2BusVehicleLoader"/>.</summary>
public sealed class Ets2BusLoadOptions {
    public bool IncludeChassis = true;
    public bool IncludeCabin = true;
    public bool IncludeInterior = true;
    public bool IncludeDoors = true;
    /// <summary>Compose the cabin's <c>wiper_model</c> (windshield wipers) and its PMA clip.</summary>
    public bool IncludeWiper = true;
    public bool IncludeWheels = true;
    /// <summary>
    /// Which PMA clips start playing: <c>wiper</c>, <c>doors</c>, <c>both</c> (empty = rigs only, no
    /// playback). Mirrors the <c>BUSDRIVER_ETS2_ANIM</c> env variable of the dev scene.
    /// </summary>
    public string Animation = "";
    /// <summary>
    /// Deterministic animation phase in 0..1: freezes every requested clip at that phase instead of
    /// advancing with time (mirrors <c>BUSDRIVER_ETS2_ANIM_T</c>). Negative = animate normally.
    /// </summary>
    public float AnimationPhase = -1f;
    /// <summary>Compose PMC collision boxes of the chassis/cabin/interior slots (future physics).</summary>
    public bool IncludeCollisions = true;
    /// <summary>Compose addon accessories (bumpers, lights...) that close the coach silhouette.</summary>
    public bool IncludeAddons = true;
    /// <summary>
    /// Addon accessory slots to compose. Empty (the default) composes every resolved
    /// <c>accessory_addon_data</c> slot that has a matching cabin PMG locator, i.e. the coach's
    /// factory-default bumpers, lights, badges, mirrors and window frames.
    /// </summary>
    public string[] AddonSlots = Array.Empty<string>();
    /// <summary>Compose the cabin's <c>windows_model</c> (opening window panes).</summary>
    public bool IncludeWindows = true;
    /// <summary>Multiply ETS2 vertex colours (baked AO/weights) into albedo.</summary>
    public bool UseVertexColors = true;
    /// <summary>Flip the V texel coordinate when normalising UVs (diagnostic).</summary>
    public bool FlipV;
    /// <summary>Override the paint-job base colour (linear RGB).</summary>
    public Vector3? PaintColorOverride;
    /// <summary>
    /// Apply the PMG wheel locator rotation. Off by default: the chassis wheel locators of the coach models
    /// carry a 180° rotation about the model Z axis, which turns every tyre inside-out (the inner sidewall
    /// faces the camera) even though the wheel models are already authored per side (PMD variants
    /// <c>left</c>/<c>right</c>). Enable only for a model family whose locators really rotate the wheel.
    /// </summary>
    public bool UseWheelLocatorRotation;
}

/// <summary>Composed coach: chain resolution + built Node3D tree + aggregate diagnostics.</summary>
public sealed class Ets2BusVehicle {
    public string VehicleDefPath = "";
    public Ets2VehicleChain Chain = null!;
    public Node3D? Root;
    public Vector3 PaintColor = Vector3.One;
    public bool PaintColorResolved;
    public string CabinModelPath = "";
    public List<Ets2BusPart> Parts { get; } = new();
    public List<Ets2WheelInstance> WheelInstances { get; } = new();
    /// <summary>PMA clips attached to bone rigs (wiper, entrance doors, ...).</summary>
    public List<Ets2BusAnimationClip> AnimationClips { get; } = new();
    public List<string> Warnings { get; } = new();
    public List<string> Errors { get; } = new();

    public string WiperModelPath = "";
    /// <summary>Sum of PMG bone counts over every part that carries a bone rig.</summary>
    public int Bones;
    /// <summary>Number of parts whose model has a bone rig (doors, wiper, ...).</summary>
    public int RigParts;
    /// <summary>PMC collision boxes composed under <c>Ets2Coach/Collision</c>.</summary>
    public int CollisionBoxes;
    /// <summary>PMC piece locators seen (placement anchors; not collision shapes).</summary>
    public int CollisionPieces;

    public int MeshInstances;
    public int ShadowMeshInstances;
    public int Triangles;
    public int MaterialSlots;
    public int TexturedMaterials;
    public int MissingMaterials;
    public int MissingTextures;
    public int SkippedCubeTextures;
    public Aabb Bounds;
    public bool HasBounds;

    public bool HasError => Errors.Count > 0;
}

/// <summary>
/// Resolves an ETS2 coach <c>vehicle</c> definition through the M2 accessory chain and composes the
/// visible vehicle in a Godot <see cref="Node3D"/>: chassis locators (the visible shell lives in the
/// cabin model), cabin body, interior, entrance doors and the wheels/rims from the wheel slots.
/// </summary>
/// <remarks>
/// ETS2 accessory models share the vehicle model space (+X right, +Y up, +Z rear), so every part is
/// mounted at identity under the coach root. Wheels are placed at the chassis PMG locators named
/// <c>wheel_&lt;group&gt;_&lt;offset*2 + side&gt;</c> (even suffix = left, odd = right); the PMD
/// variant <c>left</c>/<c>right</c> then hides the mirrored half of the wheel model.
/// </remarks>
public static class Ets2BusVehicleLoader {

    /// <summary>Loads and composes a coach. Caller owns <see cref="Ets2BusVehicle.Root"/>.</summary>
    public static Ets2BusVehicle Load(IVirtualFileSystem vfs, string vehicleDefPath,
        Ets2BusLoadOptions? options = null) {
        options ??= new Ets2BusLoadOptions();
        var result = new Ets2BusVehicle {
            VehicleDefPath = Ets2BusMeshBuilder.NormalizePath(vehicleDefPath),
        };

        try {
            LoadCore(vfs, result, options);
        } catch (Exception exception) {
            result.Errors.Add($"{exception.GetType().Name}: {exception.Message}");
        }

        return result;
    }

    static void LoadCore(IVirtualFileSystem vfs, Ets2BusVehicle result, Ets2BusLoadOptions options) {
        string defPath = result.VehicleDefPath;
        if (!vfs.Exists(defPath)) {
            result.Errors.Add($"vehicle def not found in mounted VFS: {defPath}");
            return;
        }

        var library = new Ets2DefLibrary(vfs);
        result.Chain = Ets2VehicleChainResolver.Resolve(library, defPath);
        foreach (string error in result.Chain.Errors) {
            result.Warnings.Add($"chain: {error}");
        }

        var root = new Node3D { Name = "Ets2Coach" };
        result.Root = root;

        var context = new Ets2BusMeshBuilder.Ets2BusBuildContext(vfs) {
            UseVertexColors = options.UseVertexColors,
            FlipV = options.FlipV,
        };
        result.PaintColor = ResolvePaintColor(result.Chain, options, out bool paintResolved);
        result.PaintColorResolved = paintResolved;
        context.PaintColor = result.PaintColor;

        Ets2ModelBuild? chassis = null;
        if (options.IncludeChassis) {
            chassis = AttachAccessory(context, result, root, "chassis", Ets2BusPartKind.Chassis);
        }

        Ets2ModelBuild? cabin = null;
        Ets2ModelBuild? interior = null;
        if (options.IncludeCabin) {
            cabin = AttachAccessory(context, result, root, "cabin", Ets2BusPartKind.Cabin);
            result.CabinModelPath = cabin?.PmdPath ?? "";
        }

        if (options.IncludeInterior) {
            // The ETS2 interior model is authored in its own space; the cabin PMG carries the
            // `interior` locator (LHD) that places it inside the shell.
            Transform3D interiorPlacement = Transform3D.Identity;
            if (cabin != null && cabin.Locators.TryGetValue("interior", out Transform3D interiorLocator)) {
                interiorPlacement = interiorLocator;
            } else {
                result.Warnings.Add("interior: cabin has no 'interior' locator, mounting at identity");
            }
            interior = AttachAccessory(context, result, root, "interior", Ets2BusPartKind.Interior, interiorPlacement);
        }

        if (options.IncludeDoors && cabin != null) {
            Ets2ModelBuild? doors = AttachDoors(context, result, root, library, cabin, out string? doorsAnimPath);
            AttachClip(context.Vfs, result, doors, "doors", doorsAnimPath, Ets2PmaPlaybackMode.Doors);
        }

        if (options.IncludeWiper && cabin != null) {
            Ets2ModelBuild? wiper = AttachWiper(context, result, root, library, out string? wiperAnimPath);
            AttachClip(context.Vfs, result, wiper, "wiper", wiperAnimPath, Ets2PmaPlaybackMode.WiperLoop);
        }

        if (options.IncludeWindows && cabin != null) {
            AttachWindows(context, result, root, library);
        }

        if (options.IncludeAddons && cabin != null) {
            AttachAddons(context, result, root, library, cabin, options);
        }

        if (options.IncludeWheels && chassis != null) {
            AttachWheels(context, result, root, library, chassis, options);
        }

        AttachCollisions(context, result, root, library, chassis, cabin, interior, options.IncludeCollisions);
        ApplyAnimationOptions(result, options);

        result.SkippedCubeTextures = context.SkippedCubeTextures;

        // The coach is a moving object: keep it out of the SDFGI SDF (ghost occluders after driving).
        DynamicGi.MarkDisabled(root);
    }

    static Ets2ModelBuild? AttachAccessory(Ets2BusMeshBuilder.Ets2BusBuildContext context,
        Ets2BusVehicle result, Node3D root, string slotName, Ets2BusPartKind kind,
        Transform3D? placement = null) {
        Transform3D placedTransform = placement ?? Transform3D.Identity;
        bool placed = placement.HasValue;
        Ets2AccessorySlot? slot = result.Chain.Get(slotName);
        if (slot?.Unit == null) {
            result.Warnings.Add($"{slotName}: accessory not resolved ({slot?.Error ?? "missing"})");
            return null;
        }

        string modelPath = slot.Unit.Str("model") ?? "";
        if (modelPath.Length == 0) {
            result.Warnings.Add($"{slotName}: accessory has no model (data-only slot)");
            return null;
        }

        string look = slot.Unit.Str("look") ?? "";
        string variant = slot.Unit.Str("variant") ?? "";
        var request = new Ets2BusMeshBuilder.Ets2ModelRequest {
            PmdPath = modelPath,
            Look = look,
            Variants = variant.Length > 0 ? new[] { variant } : Array.Empty<string>(),
            PartName = slotName,
        };
        Ets2ModelBuild build = Ets2BusMeshBuilder.Build(context, request);
        var part = new Ets2BusPart {
            Kind = kind,
            Slot = slotName,
            DefPath = slot.DataPath,
            ModelPath = build.PmdPath,
            Look = look,
            Variant = variant,
            Build = build,
        };
        result.Parts.Add(part);
        Accumulate(result, build, 1, placedTransform);

        if (build.Root == null) {
            result.Errors.Add($"{slotName}: {build.Error ?? "build produced no root"}");
            return build;
        }

        build.Root.Name = slotName;
        if (placed) {
            build.Root.Transform = placedTransform;
        }
        root.AddChild(build.Root);
        part.Instances = 1;

        foreach (string warning in build.Warnings) {
            result.Warnings.Add($"{slotName}: {warning}");
        }
        return build;
    }

    static Ets2ModelBuild? AttachDoors(Ets2BusMeshBuilder.Ets2BusBuildContext context, Ets2BusVehicle result,
        Node3D root, Ets2DefLibrary library, Ets2ModelBuild cabin, out string? animPath) {
        animPath = null;
        Ets2AccessorySlot? cabinSlot = result.Chain.Get("cabin");
        if (cabinSlot?.Unit == null || cabinSlot.DataPath.Length == 0) {
            return null;
        }

        string? doorsModel = null;
        try {
            SiiDocument document = library.Load(cabinSlot.DataPath);
            foreach (SiiUnit unit in document.UnitsOfClass("vehicle_animation_data")) {
                string type = unit.Str("type") ?? "";
                string model = unit.Str("model") ?? "";
                if (model.Length > 0 && type.Contains("entrance", StringComparison.OrdinalIgnoreCase)) {
                    doorsModel = model;
                    animPath = unit.Str("anim");
                    break;
                }
            }
        } catch (Exception exception) {
            result.Warnings.Add($"doors: cabin animation lookup failed: {exception.Message}");
            return null;
        }

        if (doorsModel == null) {
            result.Warnings.Add("doors: no entrance_doors animation model in the cabin def");
            return null;
        }

        var request = new Ets2BusMeshBuilder.Ets2ModelRequest {
            PmdPath = doorsModel,
            PartName = "doors",
        };
        Ets2ModelBuild build = Ets2BusMeshBuilder.Build(context, request);
        result.Parts.Add(new Ets2BusPart {
            Kind = Ets2BusPartKind.Doors,
            Slot = "cabin",
            DefPath = cabinSlot.DataPath,
            ModelPath = build.PmdPath,
            Look = "default",
            Variant = "default",
            Build = build,
            Instances = 1,
        });
        Accumulate(result, build, 1);

        if (build.Root == null) {
            result.Errors.Add($"doors: {build.Error ?? "build produced no root"}");
            return build;
        }
        build.Root.Name = "doors";
        root.AddChild(build.Root);
        return build;
    }

    /// <summary>
    /// Composes the cabin's <c>wiper_model</c> (the wiper arms/blades, authored in cabin model space
    /// and skinned to <c>wiper.pmg</c> bones 1..6) together with its <c>wiper_anim</c> clip path.
    /// </summary>
    static Ets2ModelBuild? AttachWiper(Ets2BusMeshBuilder.Ets2BusBuildContext context, Ets2BusVehicle result,
        Node3D root, Ets2DefLibrary library, out string? animPath) {
        animPath = null;
        Ets2AccessorySlot? cabinSlot = result.Chain.Get("cabin");
        if (cabinSlot?.Unit == null || cabinSlot.DataPath.Length == 0) {
            return null;
        }

        string? wiperModel;
        try {
            SiiDocument document = library.Load(cabinSlot.DataPath);
            SiiUnit? cabin = document.UnitsOfClass("accessory_cabin_data").FirstOrDefault();
            wiperModel = cabin?.Str("wiper_model");
            animPath = cabin?.Str("wiper_anim");
        } catch (Exception exception) {
            result.Warnings.Add($"wiper: cabin def load failed: {exception.Message}");
            return null;
        }

        if (string.IsNullOrEmpty(wiperModel)) {
            return null;
        }

        var request = new Ets2BusMeshBuilder.Ets2ModelRequest {
            PmdPath = wiperModel,
            PartName = "wiper",
        };
        Ets2ModelBuild build = Ets2BusMeshBuilder.Build(context, request);
        result.Parts.Add(new Ets2BusPart {
            Kind = Ets2BusPartKind.Wiper,
            Slot = "cabin",
            DefPath = cabinSlot.DataPath,
            ModelPath = build.PmdPath,
            Build = build,
            Instances = 1,
        });
        Accumulate(result, build, 1);
        result.WiperModelPath = build.PmdPath;

        if (build.Root == null) {
            result.Warnings.Add($"wiper: {build.Error ?? "build produced no root"}");
            return build;
        }
        build.Root.Name = "wiper";
        root.AddChild(build.Root);
        return build;
    }

    /// <summary>
    /// Loads one PMA clip and attaches it to the built model's bone rig. Clips are only attached when
    /// every channel maps to an existing bone; the rig itself is created by the mesh builder.
    /// </summary>
    static void AttachClip(IVirtualFileSystem vfs, Ets2BusVehicle result, Ets2ModelBuild? build,
        string name, string? animPath, Ets2PmaPlaybackMode mode) {
        if (build?.Rig == null) {
            if (build != null) {
                result.Warnings.Add($"{name}: model has no bone rig, animation skipped");
            }
            return;
        }
        if (string.IsNullOrEmpty(animPath)) {
            result.Warnings.Add($"{name}: animation path missing in the def");
            return;
        }

        string path = Ets2BusMeshBuilder.NormalizePath(animPath);
        if (!vfs.Exists(path)) {
            result.Warnings.Add($"{name}: animation not found in VFS: {path}");
            return;
        }
        if (!Ets2Pma.TryLoad(vfs, path, out Ets2Pma? clip, out string error) || clip == null) {
            result.Warnings.Add($"{name}: {error}");
            return;
        }

        int outOfRange = 0;
        foreach (byte bone in clip.ChannelBoneIndices) {
            if (bone >= build.Bones) {
                outOfRange++;
            }
        }
        if (outOfRange > 0) {
            result.Warnings.Add(
                $"{name}: {outOfRange}/{clip.ChannelBoneIndices.Length} channels reference bones beyond the rig ({build.Bones})");
            return;
        }

        build.Rig.SetClip(clip, mode, autoAdvance: false);
        result.AnimationClips.Add(new Ets2BusAnimationClip {
            Name = name,
            AnimPath = path,
            Clip = clip,
            Player = build.Rig,
            Mode = mode,
            FrameCount = clip.Frames,
            ChannelCount = clip.ChannelCount,
        });
    }

    /// <summary>Starts/freezes the requested clips (<c>wiper</c>, <c>doors</c>, <c>both</c>).</summary>
    static void ApplyAnimationOptions(Ets2BusVehicle result, Ets2BusLoadOptions options) {
        string requested = (options.Animation ?? "").Trim().ToLowerInvariant();
        if (requested.Length == 0 || result.AnimationClips.Count == 0) {
            return;
        }

        bool wantWiper = requested is "wiper" or "both" or "all";
        bool wantDoors = requested is "doors" or "door" or "both" or "all";
        float phase = options.AnimationPhase;
        bool freeze = phase >= 0f;

        foreach (Ets2BusAnimationClip entry in result.AnimationClips) {
            bool active = entry.Name switch {
                "wiper" => wantWiper,
                "doors" => wantDoors,
                _ => false,
            };
            if (!active || entry.Player == null) {
                if (entry.Player != null) {
                    entry.Player.Mode = Ets2PmaPlaybackMode.None;
                    entry.Player.AutoAdvance = false;
                }
                continue;
            }

            entry.Player.Mode = entry.Mode;
            entry.Player.AutoAdvance = !freeze;
            if (entry.Name == "doors") {
                // The shipped entrance clip is one complete open→close sweep; use it for both halves.
                entry.Player.DoorOpenTime = Mathf.Max(0.25f, entry.Player.ClipDuration);
                entry.Player.DoorCloseTime = Mathf.Max(0.25f, entry.Player.ClipDuration);
            }
            if (freeze) {
                entry.Player.SetPhase(Mathf.Clamp(phase, 0f, 1f));
            }
        }
    }

    /// <summary>
    /// Reads the <c>collision</c> PMC of the chassis/cabin/interior slots and composes their box
    /// locators as a <see cref="StaticBody3D"/> named <c>Collision</c> under the coach root. ETS2 PMC
    /// v6 uses the classic 40-byte header; box <c>size</c> is stored as full extents and the rotation
    /// is a raw <c>(w,x,y,z)</c> quaternion. Boxes are placement-accurate but not required to be
    /// physically exact — they exist so a future physics pass has hulls to work with.
    /// </summary>
    static void AttachCollisions(Ets2BusMeshBuilder.Ets2BusBuildContext context, Ets2BusVehicle result,
        Node3D root, Ets2DefLibrary library, Ets2ModelBuild? chassis, Ets2ModelBuild? cabin,
        Ets2ModelBuild? interior, bool enabled) {
        if (!enabled || (chassis == null && cabin == null && interior == null)) {
            return;
        }

        Transform3D interiorPlacement = Transform3D.Identity;
        if (cabin != null && TryGetLocator(cabin, "interior", out Transform3D interiorLocator)) {
            interiorPlacement = interiorLocator;
        }

        var body = new StaticBody3D { Name = "Collision" };
        int boxes = 0;
        int pieces = 0;
        boxes += AddPmcBoxes(context.Vfs, result, body, library, "chassis", Transform3D.Identity, ref pieces);
        boxes += AddPmcBoxes(context.Vfs, result, body, library, "cabin", Transform3D.Identity, ref pieces);
        boxes += AddPmcBoxes(context.Vfs, result, body, library, "interior", interiorPlacement, ref pieces);
        result.CollisionBoxes = boxes;
        result.CollisionPieces = pieces;

        if (boxes > 0) {
            root.AddChild(body);
        }
    }

    static int AddPmcBoxes(IVirtualFileSystem vfs, Ets2BusVehicle result, StaticBody3D body,
        Ets2DefLibrary library, string slotName, Transform3D placement, ref int pieces) {
        Ets2AccessorySlot? slot = result.Chain.Get(slotName);
        if (slot?.DataPath.Length == 0) {
            return 0;
        }

        string? collisionPath = null;
        try {
            SiiDocument document = library.Load(slot!.DataPath);
            SiiUnit? unit = document.UnitsOfClass(Ets2VehicleChainResolver.ExpectedClassForSlot(slotName))
                .FirstOrDefault();
            collisionPath = unit?.Str("collision");
        } catch (Exception exception) {
            result.Warnings.Add($"{slotName}: collision def load failed: {exception.Message}");
            return 0;
        }
        if (string.IsNullOrEmpty(collisionPath)) {
            return 0;
        }

        PmcFile pmc;
        try {
            pmc = new PmcFile(vfs, collisionPath, allowEmpty: true);
        } catch (Exception exception) {
            result.Warnings.Add($"{slotName}: collision PMC failed ({collisionPath}): {exception.Message}");
            return 0;
        }

        pieces += pmc.PieceLocatorCount;
        int added = 0;
        foreach (PmcFile.PmcBlock block in pmc.Collisions) {
            if (!block.IsValid) {
                continue;
            }
            var shape = new BoxShape3D {
                Size = new Vector3(block.Size.x, block.Size.y, block.Size.z),
            };
            var quaternion = new Quaternion(block.Rotation.y, block.Rotation.z, block.Rotation.w, block.Rotation.x);
            var collider = new CollisionShape3D {
                Name = $"collision_{slotName}_{added}",
                Shape = shape,
                Transform = placement * new Transform3D(new Basis(quaternion),
                    new Vector3(block.Center.x, block.Center.y, block.Center.z)),
            };
            body.AddChild(collider);
            added++;
        }
        return added;
    }

    /// <summary>
    /// Composes the cabin def's <c>windows_model</c> (the opening window panes, authored in cabin
    /// space). The shell model only carries the fixed glass and frames, so without this the side
    /// window openings stay open.
    /// </summary>
    static void AttachWindows(Ets2BusMeshBuilder.Ets2BusBuildContext context, Ets2BusVehicle result,
        Node3D root, Ets2DefLibrary library) {
        Ets2AccessorySlot? cabinSlot = result.Chain.Get("cabin");
        if (cabinSlot?.DataPath.Length == 0) {
            return;
        }

        string? windowsModel = null;
        try {
            SiiDocument document = library.Load(cabinSlot!.DataPath);
            SiiUnit? cabin = document.UnitsOfClass("accessory_cabin_data").FirstOrDefault();
            windowsModel = cabin?.Str("windows_model");
        } catch (Exception exception) {
            result.Warnings.Add($"windows: cabin def load failed: {exception.Message}");
            return;
        }

        if (string.IsNullOrEmpty(windowsModel)) {
            return;
        }

        var request = new Ets2BusMeshBuilder.Ets2ModelRequest {
            PmdPath = windowsModel,
            PartName = "windows",
        };
        Ets2ModelBuild build = Ets2BusMeshBuilder.Build(context, request);
        result.Parts.Add(new Ets2BusPart {
            Kind = Ets2BusPartKind.Window,
            Slot = "cabin",
            DefPath = cabinSlot.DataPath,
            ModelPath = build.PmdPath,
            Build = build,
            Instances = 1,
        });
        Accumulate(result, build, 1);

        if (build.Root == null) {
            result.Warnings.Add($"windows: {build.Error ?? "build produced no root"}");
            return;
        }
        build.Root.Name = "windows";
        root.AddChild(build.Root);
    }

    /// <summary>
    /// Composes addon accessories (bumpers, lights, mirrors...) on top of the cabin shell. Addon
    /// definitions use <c>accessory_addon_data</c> with an <c>exterior_model</c> field (not
    /// <c>model</c>) and no locator of their own: the host model carries a locator whose base-38
    /// token decodes to the accessory slot name (e.g. <c>f_bumper</c>), which we use as placement.
    /// </summary>
    static void AttachAddons(Ets2BusMeshBuilder.Ets2BusBuildContext context, Ets2BusVehicle result,
        Node3D root, Ets2DefLibrary library, Ets2ModelBuild cabin, Ets2BusLoadOptions options) {
        bool explicitList = options.AddonSlots.Length > 0;
        var candidates = new List<string>();
        if (explicitList) {
            foreach (string rawSlot in options.AddonSlots) {
                string name = NormalizeSlot(rawSlot ?? "");
                if (name.Length > 0) {
                    candidates.Add(name);
                }
            }
        } else {
            // Auto mode: compose every resolved addon accessory that the cabin can host. The coach
            // data def's defaults[] (factory equipment) resolve through the chain as
            // accessory_addon_data slots; their models are the grille/bumper/light/mirror pieces
            // that close the front and rear of the shell.
            foreach (Ets2AccessorySlot slot in result.Chain.Slots) {
                if (slot.Unit == null || slot.DataPath.Length == 0) {
                    continue;
                }
                if (!string.Equals(slot.Unit.ClassName, "accessory_addon_data", StringComparison.OrdinalIgnoreCase)) {
                    continue;
                }
                string name = NormalizeSlot(slot.Slot);
                if (name.Length == 0 || !HasLocator(cabin, name)) {
                    continue;
                }
                candidates.Add(name);
            }
        }

        foreach (string slotName in candidates) {
            Ets2AccessorySlot? wrapper = result.Chain.Get(slotName);
            if (wrapper?.Unit == null || wrapper.DataPath.Length == 0) {
                result.Warnings.Add($"{slotName}: addon accessory not resolved ({wrapper?.Error ?? "missing"})");
                continue;
            }

            SiiUnit? addon;
            try {
                SiiDocument document = library.Load(wrapper.DataPath);
                addon = document.UnitsOfClass("accessory_addon_data").FirstOrDefault();
            } catch (Exception exception) {
                result.Warnings.Add($"{slotName}: addon def load failed: {exception.Message}");
                continue;
            }

            if (addon == null) {
                result.Warnings.Add($"{slotName}: no accessory_addon_data unit in {wrapper.DataPath}");
                continue;
            }

            string modelPath = addon.Str("exterior_model") ?? addon.Str("model") ?? "";
            if (modelPath.Length == 0) {
                result.Warnings.Add($"{slotName}: addon definition has no exterior_model");
                continue;
            }

            Transform3D placement = Transform3D.Identity;
            if (!TryGetLocator(cabin, slotName, out placement)) {
                if (explicitList) {
                    result.Warnings.Add($"{slotName}: cabin PMG has no '{slotName}' locator, mounting at identity");
                }
                continue;
            }

            string look = addon.Str("look") ?? "";
            string variant = addon.Str("variant") ?? "";
            var request = new Ets2BusMeshBuilder.Ets2ModelRequest {
                PmdPath = modelPath,
                Look = look,
                Variants = variant.Length > 0 ? new[] { variant } : Array.Empty<string>(),
                PartName = slotName,
            };
            Ets2ModelBuild build = Ets2BusMeshBuilder.Build(context, request);
            result.Parts.Add(new Ets2BusPart {
                Kind = Ets2BusPartKind.Addon,
                Slot = slotName,
                DefPath = wrapper.DataPath,
                ModelPath = build.PmdPath,
                Look = look,
                Variant = variant,
                Build = build,
                Instances = 1,
            });
            Accumulate(result, build, 1, placement);

            if (build.Root == null) {
                result.Errors.Add($"{slotName}: {build.Error ?? "build produced no root"}");
                continue;
            }

            build.Root.Name = slotName;
            build.Root.Transform = placement;
            root.AddChild(build.Root);
            foreach (string warning in build.Warnings) {
                result.Warnings.Add($"{slotName}: {warning}");
            }
        }
    }

    static bool HasLocator(Ets2ModelBuild build, string name) => TryGetLocator(build, name, out _);

    static bool TryGetLocator(Ets2ModelBuild build, string name, out Transform3D transform) {
        if (build.Locators.TryGetValue(name, out transform)) {
            return true;
        }
        foreach (KeyValuePair<string, Transform3D> pair in build.Locators) {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)) {
                transform = pair.Value;
                return true;
            }
        }
        transform = Transform3D.Identity;
        return false;
    }

    static void AttachWheels(Ets2BusMeshBuilder.Ets2BusBuildContext context, Ets2BusVehicle result,
        Node3D root, Ets2DefLibrary library, Ets2ModelBuild chassis, Ets2BusLoadOptions options) {
        if (chassis.Locators.Count == 0) {
            result.Warnings.Add("wheels: chassis PMG has no locators, wheels cannot be placed");
            return;
        }

        // (group letter, offset) -> accessory slots: tire first so the rim parts sit on top of it.
        var buckets = new SortedDictionary<(string Letter, int Offset), List<string>>(new WheelBucketComparer());
        SiiDocument document;
        try {
            document = library.Load(result.VehicleDefPath);
        } catch (Exception exception) {
            result.Warnings.Add($"wheels: vehicle def reload failed: {exception.Message}");
            return;
        }

        foreach (Ets2AccessorySlot slot in result.Chain.Slots) {
            if (!TryParseWheelSlot(slot.Slot, out string letter, out int suffix)) {
                continue;
            }
            if (slot.Unit == null) {
                continue;
            }
            int offset = ReadWheelOffset(document, slot.Slot) ?? (suffix / 2);
            if (!buckets.TryGetValue((letter, offset), out List<string>? slots)) {
                slots = new List<string>();
                buckets[(letter, offset)] = slots;
            }
            slots.Add(slot.Slot);
        }

        if (buckets.Count == 0) {
            result.Warnings.Add("wheels: the vehicle def has no vehicle_wheel_accessory slots");
            return;
        }

        var templates = new Dictionary<string, (Ets2ModelBuild Build, Node3D Node)>(StringComparer.Ordinal);
        foreach (KeyValuePair<(string Letter, int Offset), List<string>> bucket in buckets) {
            string letter = bucket.Key.Letter;
            int offset = bucket.Key.Offset;
            List<string> slots = bucket.Value;
            slots.Sort((left, right) => RimRank(left).CompareTo(RimRank(right)));

            for (int side = 0; side < 2; side++) {
                string sideName = side == 0 ? "left" : "right";
                string locatorName = WheelLocatorName(letter, offset, side);
                if (!chassis.Locators.TryGetValue(locatorName, out Transform3D locatorTransform)) {
                    result.Warnings.Add($"wheels: chassis has no locator '{locatorName}'");
                    continue;
                }
                Transform3D placement = locatorTransform;
                if (!options.UseWheelLocatorRotation) {
                    placement = new Transform3D(Basis.Identity, locatorTransform.Origin);
                }

                foreach (string slotName in slots) {
                    Ets2AccessorySlot? slot = result.Chain.Get(slotName);
                    string modelPath = slot?.Unit?.Str("model") ?? "";
                    if (modelPath.Length == 0) {
                        continue;
                    }
                    string look = slot!.Unit!.Str("look") ?? "";
                    string key = $"{modelPath}|{look}|{sideName}";
                    if (!templates.TryGetValue(key, out (Ets2ModelBuild Build, Node3D Node) template)) {
                        var request = new Ets2BusMeshBuilder.Ets2ModelRequest {
                            PmdPath = modelPath,
                            Look = look,
                            Variants = new[] { sideName },
                            PartName = slotName,
                        };
                        Ets2ModelBuild build = Ets2BusMeshBuilder.Build(context, request);
                        if (build.Root == null) {
                            result.Warnings.Add($"{slotName}: wheel model {modelPath} failed: {build.Error}");
                            continue;
                        }
                        templates[key] = (build, build.Root);
                        Accumulate(result, build, 1);
                        result.Parts.Add(new Ets2BusPart {
                            Kind = Ets2BusPartKind.Wheel,
                            Slot = slotName,
                            DefPath = slot.DataPath,
                            ModelPath = build.PmdPath,
                            Look = look,
                            Variant = sideName,
                            Build = build,
                        });
                        template = (build, build.Root);
                    }

                    var instance = (Node3D)template.Node.Duplicate();
                    instance.Name = $"wheel_{letter}_{offset + side}_{slotName}";
                    instance.Transform = placement;
                    root.AddChild(instance);

                    result.WheelInstances.Add(new Ets2WheelInstance {
                        Slot = slotName,
                        Locator = locatorName,
                        ModelPath = template.Build.PmdPath,
                        Side = sideName,
                        Offset = offset,
                        Transform = placement,
                        Node = instance,
                    });
                    result.MeshInstances += template.Build.MeshInstances;
                    result.Triangles += template.Build.Triangles;

                    if (template.Build.HasBounds) {
                        Aabb placed = TransformBounds(template.Build.Bounds, placement);
                        MergeBounds(result, placed);
                    }
                }
            }
        }
    }

    static string NormalizeSlot(string slot) => slot.TrimStart('.');

    /// <summary>Wheel locator index for a wheel slot: chassis locators use <c>offset + side</c>
    /// (offset 0 -> 0/1, offset 2 -> 2/3), not <c>offset*2 + side</c>.</summary>
    static string WheelLocatorName(string letter, int offset, int side) => $"wheel_{letter}_{offset + side}";

    static bool TryParseWheelSlot(string slotName, out string letter, out int suffix) {
        letter = "";
        suffix = 0;
        string name = NormalizeSlot(slotName);
        if (name.Length < 3) {
            return false;
        }
        char group = name[0];
        if (group is not ('a' or 'b')) {
            return false;
        }
        string rest = name.Substring(2); // skip "<letter>_"
        int trim = rest.Length;
        while (trim > 0 && char.IsDigit(rest[trim - 1])) {
            trim--;
        }
        string kind = rest.Substring(0, trim);
        if (kind is not ("cover" or "disc" or "hub" or "nuts" or "tire")) {
            return false;
        }
        string digits = rest.Substring(trim);
        if (digits.Length > 0) {
            suffix = int.Parse(digits, System.Globalization.CultureInfo.InvariantCulture);
        }
        if (suffix != 0 && suffix != 2) {
            // a_cover2 wrapper: "2" is the axle offset marker, not a wheel number.
            suffix = 2;
        }
        letter = group.ToString();
        return true;
    }

    static int? ReadWheelOffset(SiiDocument document, string slotName) {
        string unitName = "." + NormalizeSlot(slotName);
        foreach (SiiUnit unit in document.UnitsOfClass("vehicle_wheel_accessory")) {
            if (!string.Equals(unit.Name, unitName, StringComparison.OrdinalIgnoreCase)) {
                continue;
            }
            return unit.Int("offset");
        }
        return null;
    }

    /// <summary>Ordering inside one wheel bucket: tire first, then rim parts from outer to inner.</summary>
    static int RimRank(string slotName) {
        string name = NormalizeSlot(slotName);
        int index = name.IndexOf('_');
        string kind = index >= 0 ? name.Substring(index + 1).TrimEnd('2') : name;
        return kind switch {
            "tire" => 0,
            "cover" => 1,
            "disc" => 2,
            "hub" => 3,
            "nuts" => 4,
            _ => 5,
        };
    }

    static Vector3 ResolvePaintColor(Ets2VehicleChain chain, Ets2BusLoadOptions options, out bool resolved) {
        resolved = false;
        if (options.PaintColorOverride is { } overrideColor) {
            resolved = true;
            return overrideColor;
        }

        SiiUnit? paint = chain.UnitOf("paint");
        IReadOnlyList<double> color = paint?.Tuple("base_color") ?? Array.Empty<double>();
        if (color.Count >= 3) {
            resolved = true;
            return new Vector3((float)color[0], (float)color[1], (float)color[2]);
        }
        return Vector3.One;
    }

    static void Accumulate(Ets2BusVehicle result, Ets2ModelBuild build, int instances,
        Transform3D placement = default) {
        result.MeshInstances += build.MeshInstances * instances;
        result.ShadowMeshInstances += build.ShadowMeshInstances;
        result.Triangles += build.Triangles * instances;
        result.MaterialSlots += build.MaterialSlots;
        result.TexturedMaterials += build.TexturedMaterials;
        result.MissingMaterials += build.MissingMaterials;
        result.MissingTextures += build.MissingTextures;
        if (build.Bones > 0) {
            result.Bones += build.Bones;
            result.RigParts++;
        }

        if (build.HasBounds) {
            MergeBounds(result, placement.IsEqualApprox(Transform3D.Identity)
                ? build.Bounds
                : TransformBounds(build.Bounds, placement));
        }
    }

    static void MergeBounds(Ets2BusVehicle result, Aabb bounds) {
        if (!bounds.HasVolume()) {
            return;
        }
        result.Bounds = result.HasBounds ? result.Bounds.Merge(bounds) : bounds;
        result.HasBounds = true;
    }

    static Aabb TransformBounds(Aabb local, Transform3D transform) {
        Vector3 min = new(float.MaxValue, float.MaxValue, float.MaxValue);
        Vector3 max = new(float.MinValue, float.MinValue, float.MinValue);
        for (int corner = 0; corner < 8; corner++) {
            var point = new Vector3(
                (corner & 1) == 0 ? local.Position.X : local.End.X,
                (corner & 2) == 0 ? local.Position.Y : local.End.Y,
                (corner & 4) == 0 ? local.Position.Z : local.End.Z);
            Vector3 transformed = transform * point;
            min = min.Min(transformed);
            max = max.Max(transformed);
        }
        return new Aabb(min, max - min);
    }

    sealed class WheelBucketComparer : IComparer<(string Letter, int Offset)> {
        public int Compare((string Letter, int Offset) left, (string Letter, int Offset) right) {
            int letter = string.CompareOrdinal(left.Letter, right.Letter);
            return letter != 0 ? letter : left.Offset.CompareTo(right.Offset);
        }
    }
}
