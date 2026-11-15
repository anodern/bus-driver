using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.World;

/// <summary>
/// Spawns and animates world <b>Mover</b> origins (MBD type <c>0x08</c>) — the world object that
/// actually consumes <c>.pma</c> animations (the shipped <c>map/bus1.mbd</c> contains no
/// <c>0x0F</c> AnimatedModel origin at all).
///
/// <para><b>Assembly.</b> The record's <c>moverNum</c> indexes <c>def/world/mover.def</c>
/// (<see cref="MoverDefLoader"/>), which names the PMD, its <c>.pma</c> animation, a sound and the
/// sound distance coefficient. The model is built with the PMG bone table so its parts are split per
/// bone (<see cref="PmgSkinBinding"/> inside <see cref="PmgMeshBuilder"/>, via
/// <see cref="MbdModelSpawner.Spawn(MbdFile, MbdFile.Model, uint, PmgBoneTable?)"/>), and the
/// animation is attached to that same rig.</para>
///
/// <para><b>Motion.</b> The record carries <c>nodeCount</c> MBD node indices, <c>tangentCount</c>
/// control lengths, <c>speed</c> (units/s) and <c>delay</c> (pause at the end). With
/// <see cref="MbdFile.Mover.Flag.UseCurve"/> the path is sampled as a cubic Hermite spline using the
/// per-node tangents (the original's "control line length"), otherwise each segment is traversed
/// linearly. <c>FollowDir</c> yaws the model along the travel direction;
/// <c>BounceAtEnd</c> reverses at the ends, otherwise the path loops back to the start after
/// <c>delay</c>.</para>
///
/// <para><b>Day/night.</b> <c>ActiveDay</c>/<c>ActiveNight</c> are honoured through
/// <see cref="IsDay"/>, which is fed by <see cref="OutdoorSceneLighting"/>'s sun when a
/// <see cref="DirectionalLight3D"/> is reachable from the spawned node and can be overridden with
/// <see cref="OverrideDayNight"/> once a real clock/mission <c>sun_idx</c> consumer exists (the project
/// has no day-night clock today — see the report's "unknown" list).</para>
/// </summary>
public sealed partial class MoverOriginHandler : IOriginHandler {
    public OriginType OriginType => OriginType.Mover;

    /// <summary>Length of a control "tangent" is multiplied by this to get the Hermite derivative.</summary>
    public const float TangentScale = 1f;

    /// <summary>Scene group of the spawned mover roots (diagnostics/tests).</summary>
    public const string MoverGroup = "world_mover";

    static bool? _dayOverride;
    static MoverDefLoader? _table;
    static bool _tableFailed;

    /// <summary>True while movers with <c>ActiveDay</c> may be visible (default: day).</summary>
    public static bool IsDay => _dayOverride ?? true;

    /// <summary>Fixes the day/night state (null restores the default). For tests and a future clock.</summary>
    public static void OverrideDayNight(bool? isDay) => _dayOverride = isDay;

    /// <summary>Drops the cached <c>mover.def</c> table (VFS remount, tests).</summary>
    public static void ResetCache() {
        _table = null;
        _tableFailed = false;
    }

    public Node3D? Spawn(OriginSpawnContext ctx, Origin origin) {
        if (origin is not MbdFile.Mover mover) {
            return null;
        }

        if (!ctx.SpawnMovers) {
            // Model switched off for this scene: keep the marker-only behaviour so a world-inspection
            // scene can still see where movers would be, or nothing at all.
            return ctx.ShowMoverPaths || ctx.ShowDebugMarkers ? BuildDebugPath(ctx, mover) : null;
        }

        if (mover.nodeCount < 1) {
            return null;
        }

        MoverDefLoader.MoverDef? def = ResolveDef(mover.moverNum, ctx.OriginIndex);
        if (def == null || !def.IsUsed) {
            // Unused slot (or unreadable table): nothing to show. This is the state the old placeholder
            // ignored, and the shipped map does contain such records.
            return null;
        }

        PmgBoneTable? bones = def.HasAnimation ? LoadBoneTable(def.PmdPath) : null;
        if (!TryResolveModel(ctx, def, bones, out Node3D? model)) {
            return null;
        }

        var moverNode = new MoverPathNode {
            Name = $"mover_{ctx.OriginIndex}_{mover.moverNum}",
            MoverNumber = mover.moverNum,
            FollowDirection = Has(mover, MbdFile.Mover.Flag.FollowDir),
        };

        moverNode.AddChild(model!);
        moverNode.Configure(MoverPath.FromMoverRecord(
            mover.moverNum,
            BuildPath(ctx, mover),
            mover.tangents,
            mover.speed,
            mover.delay,
            Has(mover, MbdFile.Mover.Flag.UseCurve),
            Has(mover, MbdFile.Mover.Flag.BounceAtEnd)));

        ApplyActivity(moverNode, mover);

        // NOTE: do not parent here — WorldChunkManager.AddChild's the node the handler returns (like every
        // other handler). Adding it here as well made Godot reject the second AddChild
        // ("already has a parent"), which is what produced ~26 ERROR lines per map load.
        moverNode.AddToGroup(MoverGroup);

        if (ctx.ShowMoverPaths) {
            moverNode.AddChild(BuildPathNode(ctx, mover));
        }

        if (def.HasAnimation) {
            PmaAnimationPlayer? player = PmaAnimationPlayer.TryAttach(
                model!, def.PmaPath, loop: true,
                logScope: $"Mover {ctx.OriginIndex} (mover{mover.moverNum})", pmgPath: def.PmdPath);

            if (player == null) {
                CoreLog.Warn($"Mover {ctx.OriginIndex}: '{def.PmaPath}' could not be played; model stays static.");
            } else {
                moverNode.Animation = player;
            }
        }

        CoreLog.Info(
            $"Mover {ctx.OriginIndex}: mover{mover.moverNum} '{def.PmdPath}' nodes={mover.nodeCount} " +
            $"speed={mover.speed:F2} delay={mover.delay:F2} flags={DescribeFlags(mover.flag)} " +
            $"parts={(bones == null ? 0 : bones.Count)} animation={(def.HasAnimation ? def.PmaPath : "-")} " +
            $"start={DescribeStart(ctx, mover)}");

        return moverNode;
    }

    /// <summary>
    /// Builds the mover's model: its <c>mover.def</c> PMD (with the bone table when the slot declares
    /// an animation, so the parts are split onto the rig). Falls back to building the PMD directly when
    /// the path is not registered in <c>model.def</c>.
    /// </summary>
    static bool TryResolveModel(
        OriginSpawnContext ctx,
        MoverDefLoader.MoverDef def,
        PmgBoneTable? bones,
        out Node3D? model) {
        model = null;

        ModelDefEntry? entry = ModelDefLoader.FindByPmd(def.PmdPath);
        if (entry == null) {
            CoreLog.Info(
                $"Mover {ctx.OriginIndex}: '{def.PmdPath}' is not in model.def; spawning the PMD directly.");
        }

        try {
            model = entry != null
                ? MbdModelSpawner.Spawn(
                    ctx.Mbd,
                    new MbdFile.Model { modelNum = entry.ModelNum, matNum = 0, nodeIndex = 0 },
                    ctx.OriginIndex,
                    bones)
                : PmgMeshBuilder.Build(def.PmdPath, 0, null, false, true, bones);
        } catch (Exception e) {
            CoreLog.Warn($"Mover {ctx.OriginIndex}: building '{def.PmdPath}' failed: {e.Message}");
            return false;
        }

        if (model == null) {
            return false;
        }

        // The mover node drives the transform; the model is its child at the origin.
        // Movers travel along their routes: keep them out of the SDFGI SDF (no ghost occluders).
        DynamicGi.MarkDisabled(model);
        model.Position = Vector3.Zero;
        model.RotationDegrees = Vector3.Zero;
        return true;
    }

    /// <summary>World positions of the mover's path nodes, in order.</summary>
    static Vec3[] BuildPath(OriginSpawnContext ctx, MbdFile.Mover mover) {
        var points = new List<Vec3>((int)mover.nodeCount);
        for (uint i = 0; i < mover.nodeCount; i++) {
            uint nodeIndex = mover.nodeIndexs[i];
            if (nodeIndex >= ctx.Mbd.nodes.Length) {
                continue;
            }
            points.Add(ctx.Mbd.nodes[nodeIndex].position);
        }
        return points.ToArray();
    }

    /// <summary>Animated/static model plus the debug path — the behaviour the placeholder implemented.</summary>
    static Node3D? BuildDebugPath(OriginSpawnContext ctx, MbdFile.Mover mover) {
        if (mover.nodeCount < 2) {
            return null;
        }

        var root = new Node3D { Name = $"mover_{ctx.OriginIndex}_{mover.moverNum}" };
        root.AddChild(BuildPathNode(ctx, mover));
        return root;
    }

    /// <summary>The MBD node path as a <see cref="Path3D"/> (a curve holder; it draws no geometry).</summary>
    static Path3D BuildPathNode(OriginSpawnContext ctx, MbdFile.Mover mover) {
        var curve = new Path3D { Name = "path" };
        var curve3D = new Curve3D();
        foreach (Vec3 point in BuildPath(ctx, mover)) {
            curve3D.AddPoint(FsVec.ToGodot(point));
        }

        curve.Curve = curve3D;
        return curve;
    }

    /// <summary>Travel start (the LAST stored node) in world coordinates, for logs and camera aiming.</summary>
    static string DescribeStart(OriginSpawnContext ctx, MbdFile.Mover mover) {
        Vec3[] stored = BuildPath(ctx, mover);
        if (stored.Length == 0) {
            return "-";
        }

        Vec3 start = stored[stored.Length - 1];
        return $"({start.x:F0},{start.y:F0},{start.z:F0})";
    }

    static MoverDefLoader.MoverDef? ResolveDef(int moverNum, uint originIndex) {
        if (_tableFailed) {
            return null;
        }

        if (_table == null) {
            try {
                _table = MoverDefLoader.Load();
                CoreLog.Info(
                    $"mover.def: {_table.Movers.Length} slots, {_table.UsedCount} used, " +
                    $"{_table.AnimatedCount} animated");
            } catch (Exception e) {
                _tableFailed = true;
                CoreLog.Warn($"mover.def unavailable: {e.Message}; movers stay empty");
                return null;
            }
        }

        MoverDefLoader.MoverDef? def = _table.Get(moverNum);
        if (def == null || !def.IsUsed) {
            CoreLog.Warn($"Mover {originIndex}: moverNum {moverNum} has no model in mover.def");
            return null;
        }
        return def;
    }

    static PmgBoneTable? LoadBoneTable(string pmdPath) {
        string pmgPath = pmdPath.EndsWith(".pmd", StringComparison.OrdinalIgnoreCase)
            ? pmdPath[..^4] + ".pmg"
            : pmdPath + ".pmg";
        try {
            PmgBoneTable bones = PmgBoneTable.Load(pmgPath);
            return bones.Count > 0 ? bones : null;
        } catch (Exception e) {
            CoreLog.Warn($"Mover: bone table '{pmgPath}' failed: {e.Message}");
            return null;
        }
    }

    static void ApplyActivity(Node3D node, MbdFile.Mover mover) {
        bool day = Has(mover, MbdFile.Mover.Flag.ActiveDay);
        bool night = Has(mover, MbdFile.Mover.Flag.ActiveNight);
        if (!day && !night) {
            return;
        }

        bool visible = (day && IsDay) || (night && !IsDay);
        node.Visible = visible;
        node.ProcessMode = visible ? Node.ProcessModeEnum.Inherit : Node.ProcessModeEnum.Disabled;
    }

    static bool Has(MbdFile.Mover mover, MbdFile.Mover.Flag flag) =>
        (mover.flag & (uint)flag) != 0;

    /// <summary>Names the mover flag bits (shared with the smoke probe).</summary>
    public static string DescribeFlags(uint flag) {
        if (flag == 0) {
            return "none";
        }

        var names = new List<string>();
        if ((flag & (uint)MbdFile.Mover.Flag.UseCurve) != 0) {
            names.Add("UseCurve");
        }
        if ((flag & (uint)MbdFile.Mover.Flag.ActiveDay) != 0) {
            names.Add("ActiveDay");
        }
        if ((flag & (uint)MbdFile.Mover.Flag.ActiveNight) != 0) {
            names.Add("ActiveNight");
        }
        if ((flag & (uint)MbdFile.Mover.Flag.BounceAtEnd) != 0) {
            names.Add("BounceAtEnd");
        }
        if ((flag & (uint)MbdFile.Mover.Flag.FollowDir) != 0) {
            names.Add("FollowDir");
        }
        return string.Join("|", names);
    }

    /// <summary>
    /// The spawned mover: owns the engine-free <see cref="Core.fs.MoverPath"/> motion and applies its
    /// sample to the node transform every frame. All path maths lives in the core
    /// (<c>src/core/fs/MoverPath.cs</c>) so the motion is testable headlessly; this class only converts
    /// <see cref="Vec3"/> to Godot transforms.
    /// </summary>
    public sealed partial class MoverPathNode : Node3D {
        public int MoverNumber;

        /// <summary>Yaw the model to the direction of travel (MBD <c>FollowDir</c>).</summary>
        public bool FollowDirection;

        /// <summary>Attached animation (null for the movers whose slot declares none).</summary>
        public PmaAnimationPlayer? Animation;

        /// <summary>Engine-free motion state; set by <see cref="Configure"/>.</summary>
        public MoverPath? Path { get; private set; }

        /// <summary>Path length in model units.</summary>
        public float PathLength => Path?.PathLength ?? 0f;

        /// <summary>Distance travelled along the path.</summary>
        public float Travelled => Path?.Distance ?? 0f;

        /// <summary>Completed traversals (proves the mover advances in a running game).</summary>
        public int Legs => Path?.Legs ?? 0;

        public void Configure(MoverPath path) {
            Path = path;
            Position = FsVec.ToGodot(path.Position);
            ApplyDirection();
            SetProcess(true);
        }

        public override void _Process(double delta) {
            if (Path == null) {
                return;
            }

            Position = FsVec.ToGodot(Path.Advance((float)delta));
            ApplyDirection();

            // Debug aid: BUSDRIVER_MOVER_TRACE=1 logs one line per second per mover (position + yaw), which
            // is how a camera can be aimed at a specific mover and how its facing can be verified.
            _trace ??= OS.GetEnvironment("BUSDRIVER_MOVER_TRACE") == "1";
            if (_trace == true && ++_traceFrames % 60 == 0) {
                GD.Print($"MoverPath {Name}: mover{MoverNumber} " +
                         $"pos=({Position.X:F0},{Position.Y:F0},{Position.Z:F0}) yaw={RotationDegrees.Y:F1}");
            }
        }

        static bool? _trace;
        int _traceFrames;

        void ApplyDirection() {
            if (!FollowDirection || Path == null) {
                return;
            }

            Vec3 forward = Path.Forward;
            var flat = new Vector3(forward.x, 0f, forward.z);
            if (flat.LengthSquared() < 1e-6f) {
                return;
            }

            // SCS/PMG models face -Z (the vehicle path compensates with the same π yaw correction), so the
            // nose only leads when -Z is aimed along the travel direction. Aiming +Z at it made the
            // FollowDir plane fly tail-first.
            RotationDegrees = new Vector3(0f, Mathf.RadToDeg(Mathf.Atan2(-flat.X, -flat.Z)), 0f);
        }

        /// <summary>Stops playback and frees the attached animation.</summary>
        public void Stop() {
            Animation?.Dispose();
            Animation = null;
        }

        public override void _ExitTree() {
            Stop();
            Path = null;
        }
    }
}
