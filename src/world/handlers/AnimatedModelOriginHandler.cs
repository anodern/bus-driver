using System;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.World;

/// <summary>
/// Spawns world <c>AnimatedModel</c> origins (type <c>0x0F</c>).
///
/// <para>Reference behaviour: the MBD record
/// only carries a <c>model.def</c> model number, so the visible mesh comes from the model table.
/// The animation itself lives in a separate <c>.pma</c> file that the MBD record does <b>not</b>
/// name — the world data pairs a PMD with a sibling <c>.pma</c> (see <c>mover.def</c>:
/// <c>/model/misc/vehicles/heli.pmd |/model/misc/vehicles/heli_a.pma</c>).</para>
///
/// <para><b>Visible animation.</b> When a sibling <c>.pma</c> resolves, the model is built by
/// <see cref="PmgMeshBuilder"/> with the PMG bone table, so every active mesh is <b>split per bone</b>
/// and parented to the bone node it belongs to (<see cref="PmgSkinBinding"/>). The
/// <see cref="PmaAnimationPlayer"/> then drives those same bone nodes, so the moving parts are the
/// real geometry rather than an empty rig. Without a resolvable <c>.pma</c> the model is spawned
/// statically as before.</para>
/// </summary>
public sealed class AnimatedModelOriginHandler : IOriginHandler {
    public OriginType OriginType => OriginType.AnimatedModel;

    public Node3D? Spawn(OriginSpawnContext ctx, Origin origin) {
        if (origin is not MbdFile.AnimatedModel animated) {
            return null;
        }

        var pseudo = new MbdFile.Model {
            modelNum = animated.modelNum,
            matNum = animated.matNum,
            nodeIndex = animated.nodeIndex,
            rotation = animated.rotation,
            scale = animated.scale,
        };

        try {
            string? modelPath = ResolveModelPath(animated.modelNum, ctx.OriginIndex);
            string? pmaPath = modelPath == null ? null : PmaAnimationPlayer.ResolveSiblingPma(modelPath);
            PmgBoneTable? bones = pmaPath == null ? null : LoadBoneTable(modelPath!);

            if (modelPath != null && pmaPath == null) {
                GD.Print(
                    $"AnimatedModel {ctx.OriginIndex}: no sibling .pma next to '{modelPath}'; " +
                    "static model only (world animations are named by the data, not by the MBD record).");
            }

            var node = MbdModelSpawner.Spawn(ctx.Mbd, pseudo, ctx.OriginIndex, bones);
            if (node == null) {
                return null;
            }

            node.Name = $"animated_model_{ctx.OriginIndex}_{animated.modelNum}";
            if (pmaPath != null) {
                AttachAnimation(ctx, node, modelPath!, pmaPath);
            }

            return node;
        } catch (Exception e) {
            GD.PushWarning($"AnimatedModel {ctx.OriginIndex} spawn failed: {e.Message}");
            return null;
        }
    }

    /// <summary>
    /// Attaches playback for an already spawned, bone-split model. Never throws: a failure leaves the
    /// static model in place.
    /// </summary>
    static void AttachAnimation(OriginSpawnContext ctx, Node3D node, string modelPath, string pmaPath) {
        // World AnimatedModel / Mover animations loop by default; `one_shot` exists only on the
        // vehicle `animated_model_data_u` unit, not on this world origin.
        PmaAnimationPlayer? player = PmaAnimationPlayer.TryAttach(
            node, pmaPath, loop: true, logScope: $"AnimatedModel {ctx.OriginIndex}", pmgPath: modelPath);

        if (player == null) {
            GD.PushWarning(
                $"AnimatedModel {ctx.OriginIndex}: '{pmaPath}' could not be played; static model retained.");
            return;
        }

        if (!player.HasTransformTrack) {
            GD.PushWarning(
                $"AnimatedModel {ctx.OriginIndex}: '{pmaPath}' was attached without transform channels.");
        }
    }

    /// <summary>PMG bone table of a model path, or null when the <c>.pmg</c> is absent/unreadable.</summary>
    static PmgBoneTable? LoadBoneTable(string modelPath) {
        string pmgPath = modelPath.EndsWith(".pmd", StringComparison.OrdinalIgnoreCase)
            ? modelPath[..^4] + ".pmg"
            : modelPath + ".pmg";
        try {
            PmgBoneTable bones = PmgBoneTable.Load(pmgPath);
            return bones.Count > 0 ? bones : null;
        } catch (Exception e) {
            CoreLog.Warn($"AnimatedModel: bone table '{pmgPath}' failed: {e.Message}");
            return null;
        }
    }

    /// <summary>PMD path for an AnimatedModel record, via the shared <c>model.def</c> table.</summary>
    static string? ResolveModelPath(uint modelNum, uint originIndex) {
        try {
            var entry = ModelDefLoader.GetModel(modelNum);
            if (entry == null) {
                CoreLog.Warn($"AnimatedModel {originIndex}: model {modelNum} missing from model.def.");
                return null;
            }
            return entry.PmdPath;
        } catch (Exception e) {
            CoreLog.Warn($"AnimatedModel {originIndex}: model.def lookup failed: {e.Message}");
            return null;
        }
    }
}
