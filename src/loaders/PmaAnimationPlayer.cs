using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver;

/// <summary>
/// Godot-side construction and playback for Prism3D <c>.pma</c> model animations.
///
/// <para><b>What plays.</b> The <c>.pma</c> body is fully decoded (see <see cref="PmaFile"/>), so this
/// class binds a real transform animation: one rotation / position / scale track per animated part,
/// keyed at the file's per-frame times, slerped between keyframes, targeting a <b>rig</b> of
/// <see cref="Node3D"/> bones that mirrors the model's PMG bone tree
/// (<see cref="PmgBoneTable"/>). <see cref="HasTransformTrack"/> is true and
/// <see cref="TryApplyFrame"/> applies a decoded pose directly (skeleton bones when a
/// <see cref="Skeleton3D"/> is supplied, otherwise the generated rig).</para>
///
/// <para><b>Rig construction.</b> The preferred target is the rig <see cref="PmgMeshBuilder"/> already
/// built for the model (<c>PmaRig/Bone{i}</c>, with every active mesh split per bone and parented to
/// its bone via <see cref="PmgSkinBinding"/>) — reusing it is what makes the animation move the
/// <i>visible</i> geometry. When that rig is absent (a model built without a bone table, or an
/// explicit <see cref="Skeleton3D"/>) one <see cref="Node3D"/> per PMG bone is created here with the
/// bone's bind transform and the PMG parent hierarchy. When no <c>.pmg</c> resolves at all, a flat rig
/// is built from the animation's own frame-0 samples (the record is a complete parent-relative
/// transform, so frame 0 is the bind pose).</para>
/// </summary>
public sealed class PmaAnimationPlayer {
    /// <summary>Node name used for the generated <see cref="AnimationPlayer"/>.</summary>
    public const string PlayerNodeName = "PmaAnim";

    /// <summary>Node name used for the generated rig root.</summary>
    public const string RigNodeName = "PmaRig";

    /// <summary>Animation name inside the generated library.</summary>
    public const string AnimationName = "pma";

    /// <summary>Prefix of one generated rig bone node; the suffix is the PMG bone index.</summary>
    public const string BoneNodePrefix = "Bone";

    /// <summary>Track path prefix, relative to the target node.</summary>
    public const string RigTrackPrefix = RigNodeName + "/";

    public PmaFile Pma { get; }
    public AnimationPlayer Player { get; }
    public string SourcePath { get; }
    public bool Loop { get; }

    /// <summary>The generated rig root (null when an existing skeleton was used instead).</summary>
    public Node3D? Rig { get; private set; }

    /// <summary>PMG bone table backing the rig (empty when it could not be resolved).</summary>
    public PmgBoneTable Bones { get; private set; } = new();

    /// <summary>Rig bone node per PMG bone index; -1 entries mean "no node for this bone".</summary>
    int[] _boneNodeIndex = Array.Empty<int>();

    /// <summary>Rig bone nodes in creation order (index = value of <see cref="_boneNodeIndex"/>).</summary>
    readonly List<Node3D> _boneNodes = new();

    /// <summary>Set when the target already provides a <see cref="Skeleton3D"/> to drive.</summary>
    Skeleton3D? _skeleton;

    /// <summary>True when <see cref="Rig"/> was created here (and must therefore be freed here).</summary>
    bool _ownsRig;

    /// <summary>
    /// True: the decoded body drives real transform tracks. The animation body grammar is resolved
    /// (<c>56</c>-byte records = two unit quaternions + position + scale, frame-major), so no
    /// fabrication is involved; see <see cref="PmaSample"/> for the byte-level evidence.
    /// </summary>
    public bool HasTransformTrack => Pma.HasDecodedChannels;

    /// <summary>Number of rig bone nodes created (0 when a skeleton or no model was available).</summary>
    public int RigBoneCount => _boneNodes.Count;

    PmaAnimationPlayer(PmaFile pma, AnimationPlayer player, string sourcePath, bool loop) {
        Pma = pma;
        Player = player;
        SourcePath = sourcePath;
        Loop = loop;
    }

    /// <summary>
    /// Resolves and attaches a <c>.pma</c> animation under <paramref name="target"/>.
    /// Returns null (with a warning) when the path is missing or malformed — never throws.
    /// </summary>
    /// <param name="target">Node that receives the generated rig and <see cref="AnimationPlayer"/>.</param>
    /// <param name="pmaPath">Game-relative <c>.pma</c> path (quotes/leading slashes are tolerated).</param>
    /// <param name="loop">
    /// True for the model-animation default (world AnimatedModel / Mover). Pass false for the vehicle
    /// <c>one_shot</c> animations (doors, wipers).
    /// </param>
    /// <param name="logScope">Prefix used in log and warning messages.</param>
    /// <param name="pmgPath">
    /// Optional sibling <c>.pmg</c> used to build the bone rig. When omitted the stem of
    /// <paramref name="pmaPath"/> with the trailing <c>_a</c>/<c>_anim</c> removed is probed.
    /// </param>
    /// <param name="autoPlay">
    /// True: start playback immediately and apply frame 0 (world movers / animated models). False:
    /// prepare the tracks only and leave the rig in the mesh builder's bind pose (vehicle clips are
    /// event-driven: the door/wiper systems call <see cref="VehicleAnimationSet.Play"/> when needed,
    /// and most vehicle clips end in the opposite pose from their frame 0).
    /// </param>
    public static PmaAnimationPlayer? TryAttach(
        Node3D target,
        string pmaPath,
        bool loop,
        string logScope = "PmaAnimation",
        string? pmgPath = null,
        bool autoPlay = true) {
        if (target == null || string.IsNullOrWhiteSpace(pmaPath)) {
            return null;
        }

        string normalized = GamePaths.NormalizeRelativePath(pmaPath);
        if (!normalized.EndsWith(".pma", StringComparison.OrdinalIgnoreCase)) {
            return null;
        }

        if (!GamePaths.Vfs.Exists(normalized)) {
            GD.PushWarning($"{logScope}: '{normalized}' not found through the VFS.");
            return null;
        }

        PmaFile pma;
        try {
            pma = PmaFile.Load(normalized);
        } catch (Exception e) {
            GD.PushWarning($"{logScope}: failed to parse '{normalized}': {e.Message}");
            return null;
        }

        foreach (string warning in pma.Warnings) {
            GD.PushWarning($"{logScope}: '{normalized}': {warning}");
        }

        var player = new AnimationPlayer { Name = PlayerNodeName };
        var result = new PmaAnimationPlayer(pma, player, normalized, loop);

        if (!pma.HasDecodedChannels) {
            GD.PushWarning($"{logScope}: '{normalized}' has no decodable transform channels.");
            return null;
        }

        try {
            PmgBoneTable bones = ResolveBoneTable(normalized, pmgPath, out string boneSource);
            result.Bones = bones;

            // Prefer the rig the mesh builder already created and parented the parts to (that is the
            // rig whose bones the visible meshes actually hang from); otherwise fall back to a
            // Skeleton3D if the target provides one, and finally build a rig here.
            Node3D? existingRig = FindExistingRig(target, bones.Count);
            if (existingRig != null) {
                result.AdoptRig(existingRig, bones.Count);
                boneSource += " (reused mesh-builder rig)";
            } else {
                result._skeleton = FindSkeleton(target);
            }

            if (existingRig == null && result._skeleton == null) {
                result.BuildRig(target, bones);
            }

            target.AddChild(player);
            var library = new AnimationLibrary();
            library.AddAnimation(AnimationName, result.BuildTransformAnimation());
            player.AddAnimationLibrary("", library);
            if (autoPlay) {
                player.Play(AnimationName);
                result.ApplyFrame(0);
            }

            // When autoPlay is false the rig is left in the mesh builder's bind pose: for vehicle door
            // clips that is the authored "shut" pose. Applying frame 0 here would be wrong for a
            // door_close clip (its frame 0 is the open pose), which used to leave the bus spawned with
            // its doors open.

            GD.Print(
                $"{logScope}: attached '{normalized}' (frames={pma.Frames}, bones={pma.Bones}, " +
                $"duration={pma.Duration:F4}s, fps={pma.Fps:F3}, loop={loop}, " +
                $"transform-track={(result.HasTransformTrack ? "yes" : "no")}, " +
                $"{boneSource}, rig-nodes={result._boneNodes.Count}" +
                (result._skeleton != null ? $", skeleton='{result._skeleton.Name}'" : "") +
                (existingRig != null ? ", reused-rig=yes" : "") + ").");
        } catch (Exception e) {
            GD.PushWarning($"{logScope}: building '{normalized}' playback failed: {e.Message}");
            result.Dispose();
            return null;
        }

        return result;
    }

    /// <summary>Builds the transform animation: one rotation / position / scale track per rig bone.</summary>
    Animation BuildTransformAnimation() {
        var animation = new Animation {
            LoopMode = Loop ? Animation.LoopModeEnum.Linear : Animation.LoopModeEnum.None,
            Length = MathF.Max(Pma.Duration, Pma.FrameTime),
        };

        int frames = (int)Pma.Frames;
        int channels = (int)Pma.Bones;

        for (int c = 0; c < channels; c++) {
            int bone = Pma.ChannelBoneIndices[c];
            string? path;
            if (_skeleton != null) {
                path = SkeletonBonePath(bone);
            } else {
                // The rig mirrors the PMG parent chain, so a bone's path is hierarchical
                // (PmaRig/Bone{root}/.../Bone{bone}). A flat "PmaRig/Bone{bone}" only resolves for
                // root bones — using it silently dropped every child bone's tracks (caught by running
                // scenes/dev/MoverAnimTest.tscn headless: "couldn't resolve track: PmaRig/Bone4").
                path = NodeForBone(bone) >= 0 ? RigTrackPath(bone) : null;
            }
            if (path == null) {
                continue;
            }

            int rotTrack = animation.AddTrack(Animation.TrackType.Rotation3D);
            animation.TrackSetPath(rotTrack, new NodePath(path));
            animation.TrackSetInterpolationType(rotTrack, Animation.InterpolationType.Linear);

            int posTrack = animation.AddTrack(Animation.TrackType.Position3D);
            animation.TrackSetPath(posTrack, new NodePath(path));
            animation.TrackSetInterpolationType(posTrack, Animation.InterpolationType.Linear);

            int scaleTrack = animation.AddTrack(Animation.TrackType.Scale3D);
            animation.TrackSetPath(scaleTrack, new NodePath(path));
            animation.TrackSetInterpolationType(scaleTrack, Animation.InterpolationType.Linear);

            float previous = float.NegativeInfinity;
            for (int f = 0; f < frames; f++) {
                PmaSample s = Pma.SampleAt(f, c);
                float time = Pma.TimeAtFrame(f);
                if (time < previous) {
                    time = previous; // Godot requires non-decreasing key times.
                }
                previous = time;

                animation.TrackInsertKey(rotTrack, time, ToGodot(s.Rotation));
                animation.TrackInsertKey(posTrack, time, ToGodot(s.Position));
                animation.TrackInsertKey(scaleTrack, time, ToGodot(s.Scale));
            }

            if (frames > 0) {
                animation.Length = MathF.Max(animation.Length, Pma.TimeAtFrame(frames - 1));
            }
        }

        return animation;
    }

    // ---- pose application ---------------------------------------------------------------------

    /// <summary>
    /// Applies the decoded pose of <paramref name="frame"/> directly, bypassing the
    /// <see cref="AnimationPlayer"/>. Writes to <paramref name="skeleton"/>'s bones when given and to
    /// the generated rig otherwise. Returns false when there is nothing to write.
    /// </summary>
    public bool TryApplyFrame(int frame, Skeleton3D skeleton) {
        bool applied = false;
        int channels = (int)Pma.Bones;
        int frames = (int)Pma.Frames;
        if (channels <= 0 || frames <= 0) {
            return false;
        }

        int f = Math.Clamp(frame, 0, frames - 1);

        if (skeleton != null && GodotObject.IsInstanceValid(skeleton)) {
            int skeletonBones = skeleton.GetBoneCount();
            for (int c = 0; c < channels; c++) {
                int bone = Pma.ChannelBoneIndices[c];
                if (bone < 0 || bone >= skeletonBones) {
                    continue;
                }
                PmaSample s = Pma.SampleAt(f, c);
                skeleton.SetBonePosePosition(bone, ToGodot(s.Position));
                skeleton.SetBonePoseRotation(bone, ToGodot(s.Rotation).Normalized());
                skeleton.SetBonePoseScale(bone, ToGodot(s.Scale));
                applied = true;
            }
        }

        applied |= ApplyFrameToRig(f);
        return applied;
    }

    /// <summary>Applies the decoded pose of <paramref name="frame"/> to the generated rig.</summary>
    public bool ApplyFrame(int frame) => ApplyFrameToRig(Math.Clamp(frame, 0, (int)Pma.Frames - 1));

    bool ApplyFrameToRig(int frame) {
        if (_boneNodes.Count == 0) {
            return false;
        }

        int channels = (int)Pma.Bones;
        int frames = (int)Pma.Frames;
        if (channels <= 0 || frames <= 0) {
            return false;
        }

        for (int c = 0; c < channels; c++) {
            int bone = Pma.ChannelBoneIndices[c];
            int node = NodeForBone(bone);
            if (node < 0) {
                continue;
            }

            PmaSample s = Pma.SampleAt(frame, c);
            Node3D n = _boneNodes[node];
            if (!GodotObject.IsInstanceValid(n)) {
                continue;
            }
            n.Quaternion = ToGodot(s.Rotation).Normalized();
            n.Position = ToGodot(s.Position);
            n.Scale = ToGodot(s.Scale);
        }

        return true;
    }

    // ---- rig construction ---------------------------------------------------------------------

    /// <summary>
    /// Creates one <see cref="Node3D"/> per PMG bone (bind transform + hierarchy) under a new
    /// <see cref="RigNodeName"/> child of <paramref name="target"/>. Falls back to a flat rig built
    /// from the animation's own frame-0 samples when the bone table is unavailable.
    /// </summary>
    void BuildRig(Node3D target, PmgBoneTable bones) {
        var rig = new Node3D { Name = RigNodeName };
        target.AddChild(rig);
        Rig = rig;
        _ownsRig = true;

        int channels = (int)Pma.Bones;
        int boneCount = Math.Max(bones.Count, 0);

        if (boneCount > 0) {
            _boneNodeIndex = new int[boneCount];
            for (int i = 0; i < _boneNodeIndex.Length; i++) {
                _boneNodeIndex[i] = -1;
            }

            var created = new Node3D[boneCount];
            for (int b = 0; b < boneCount; b++) {
                var node = new Node3D { Name = $"{BoneNodePrefix}{b}" };
                ApplyBind(node, bones, b);
                created[b] = node;
                _boneNodeIndex[b] = _boneNodes.Count;
                _boneNodes.Add(node);
            }

            for (int b = 0; b < boneCount; b++) {
                int parent = bones.Parents[b];
                Node3D parentNode = parent >= 0 && parent < boneCount ? created[parent] : rig;
                parentNode.AddChild(created[b]);
            }

            // The animation's own frame-0 sample is authoritative for the channels it covers
            // (it is the same bind pose; verified against flags.pmg / heli.pmg / crane*.pmg).
            for (int c = 0; c < channels; c++) {
                int bone = Pma.ChannelBoneIndices[c];
                if (bone < 0 || bone >= boneCount) {
                    continue;
                }
                PmaSample s = Pma.SampleAt(0, c);
                created[bone].Quaternion = ToGodot(s.Rotation).Normalized();
                created[bone].Position = ToGodot(s.Position);
                created[bone].Scale = ToGodot(s.Scale);
            }
            return;
        }

        // Fallback: flat rig from the animation's frame-0 samples (records are complete
        // parent-relative transforms, so frame 0 is a valid bind pose; parents are unknown).
        int maxBone = -1;
        for (int c = 0; c < channels; c++) {
            maxBone = Math.Max(maxBone, Pma.ChannelBoneIndices[c]);
        }
        _boneNodeIndex = new int[maxBone + 1];
        for (int i = 0; i < _boneNodeIndex.Length; i++) {
            _boneNodeIndex[i] = -1;
        }

        for (int c = 0; c < channels; c++) {
            int bone = Pma.ChannelBoneIndices[c];
            var node = new Node3D { Name = $"{BoneNodePrefix}{bone}" };
            PmaSample s = Pma.SampleAt(0, c);
            node.Quaternion = ToGodot(s.Rotation).Normalized();
            node.Position = ToGodot(s.Position);
            node.Scale = ToGodot(s.Scale);
            rig.AddChild(node);
            if (bone >= 0 && bone < _boneNodeIndex.Length) {
                _boneNodeIndex[bone] = _boneNodes.Count;
            }
            _boneNodes.Add(node);
        }
    }

    static void ApplyBind(Node3D node, PmgBoneTable bones, int b) {
        node.Quaternion = ToGodot(bones.LocalRotations[b]).Normalized();
        node.Position = ToGodot(bones.LocalPositions[b]);
        node.Scale = ToGodot(bones.LocalScales[b]);
    }

    /// <summary>
    /// Finds the rig that <c>PmgMeshBuilder</c> created for this model — a child named
    /// <see cref="RigNodeName"/> holding the <c>Bone{i}</c> nodes the visible parts are parented to.
    /// Returns null when it is absent or does not match <paramref name="expectedBones"/> (in which case
    /// the caller builds its own rig, leaving the mesh rig static rather than animating the wrong tree).
    /// </summary>
    static Node3D? FindExistingRig(Node target, int expectedBones) {
        if (expectedBones <= 0) {
            return null;
        }

        var rig = target.GetNodeOrNull<Node3D>(RigNodeName);
        if (rig == null) {
            return null;
        }

        // The rig nests bones along the PMG parent chain, so resolve them recursively (a flat
        // GetNodeOrNull("Bone{i}") would reject every valid mesh-builder rig that has child bones).
        Dictionary<int, Node3D> nodes = CollectBoneNodes(rig);
        for (int b = 0; b < expectedBones; b++) {
            if (!nodes.ContainsKey(b)) {
                return null;
            }
        }

        return rig;
    }

    /// <summary>
    /// Adopts an existing rig: the <c>Bone{i}</c> nodes are named after the PMG bone index, so the
    /// animation channels address them directly. Bone bind poses are left untouched until a frame is
    /// applied.
    /// </summary>
    void AdoptRig(Node3D rig, int boneCount) {
        Rig = rig;
        _boneNodeIndex = new int[boneCount];
        _boneNodes.Clear();

        Dictionary<int, Node3D> nodes = CollectBoneNodes(rig);
        for (int b = 0; b < boneCount; b++) {
            _boneNodeIndex[b] = nodes.TryGetValue(b, out Node3D? node) ? _boneNodes.Count : -1;
            if (nodes.ContainsKey(b)) {
                _boneNodes.Add(node!);
            }
        }
    }

    int NodeForBone(int bone) =>
        bone >= 0 && bone < _boneNodeIndex.Length ? _boneNodeIndex[bone] : -1;

    /// <summary>
    /// Node path of a bone inside the rig, walked up the PMG parent chain
    /// (<c>PmaRig/Bone2/Bone5/Bone7</c>). Falls back to the flat form when the bone table is absent.
    /// </summary>
    string RigTrackPath(int bone) {
        var parts = new List<string>();
        int current = bone;
        for (int guard = 0; current >= 0 && guard < 64; guard++) {
            parts.Add($"{BoneNodePrefix}{current}");
            if (current >= Bones.Count) {
                break;
            }

            int parent = Bones.Parents[current];
            if (parent < 0 || parent >= Bones.Count || parent == current) {
                break;
            }

            current = parent;
        }

        parts.Reverse();
        return RigTrackPrefix + string.Join('/', parts);
    }

    /// <summary>
    /// Collects the rig's <c>Bone{i}</c> nodes by index, walking the whole subtree: the rig nests
    /// bones along the PMG parent chain, so a flat <c>GetNodeOrNull("Bone{i}")</c> misses every child.
    /// </summary>
    static Dictionary<int, Node3D> CollectBoneNodes(Node rig) {
        var map = new Dictionary<int, Node3D>();
        Walk(rig);
        return map;

        void Walk(Node parent) {
            foreach (Node child in parent.GetChildren()) {
                if (child is Node3D node) {
                    string name = node.Name.ToString();
                    if (name.StartsWith(BoneNodePrefix, StringComparison.Ordinal) &&
                        int.TryParse(name.AsSpan(BoneNodePrefix.Length), out int index)) {
                        map[index] = node;
                    }
                }

                Walk(child);
            }
        }
    }

    string? SkeletonBonePath(int bone) {
        if (_skeleton == null || bone < 0 || bone >= _skeleton.GetBoneCount()) {
            return null;
        }
        return $"{_skeleton.Name}:{_skeleton.GetBoneName(bone)}";
    }

    static Skeleton3D? FindSkeleton(Node target) {
        if (target is Skeleton3D s) {
            return s;
        }
        return target.FindChild("*", true, false) as Skeleton3D;
    }

    /// <summary>
    /// Resolves the model bone table for an animation: the explicit <paramref name="pmgPath"/>, then
    /// the animation's own directory with the PMD-style <c>_a</c>/<c>_anim</c> suffix stripped.
    /// </summary>
    /// <summary>
    /// Sibling <c>.pma</c> basenames probed next to a model, in priority order. <c>{0}</c> is replaced
    /// with the PMD stem. The naming comes from the shipped data: <c>mover.def</c> pairs
    /// <c>heli.pmd</c> with <c>heli_a.pma</c> and <c>flags.pmd</c> with <c>flag_wind.pma</c> (the latter
    /// deliberately does <b>not</b> follow the stem rule, so the mover table stays the authority where
    /// one is available).
    /// </summary>
    public static readonly string[] SiblingAnimationCandidates = {
        "{0}_a.pma",
        "{0}_anim.pma",
        "{0}.pma",
        "anim.pma",
        "animation.pma",
    };

    /// <summary>
    /// Resolves the <c>.pma</c> shipped next to a model path using <see cref="SiblingAnimationCandidates"/>.
    /// Returns null when none exists. Never throws.
    /// </summary>
    public static string? ResolveSiblingPma(string modelPath) {
        if (string.IsNullOrWhiteSpace(modelPath)) {
            return null;
        }

        int slash = modelPath.LastIndexOf('/');
        string directory = slash >= 0 ? modelPath[..slash] : "";
        string stem = slash >= 0 ? modelPath[(slash + 1)..] : modelPath;
        if (stem.EndsWith(".pmd", StringComparison.OrdinalIgnoreCase) ||
            stem.EndsWith(".pmg", StringComparison.OrdinalIgnoreCase)) {
            stem = stem[..^4];
        }

        foreach (string pattern in SiblingAnimationCandidates) {
            string name = pattern.Contains("{0}") ? string.Format(pattern, stem) : pattern;
            string candidate = directory.Length == 0 ? name : $"{directory}/{name}";

            try {
                if (GamePaths.Vfs.Exists(candidate)) {
                    return GamePaths.NormalizeRelativePath(candidate);
                }
            } catch {
                // Probe failure: keep trying the remaining patterns.
            }
        }

        return null;
    }

    static PmgBoneTable ResolveBoneTable(string pmaPath, string? pmgPath, out string source) {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(pmgPath)) {
            string p = GamePaths.NormalizeRelativePath(pmgPath);
            if (p.EndsWith(".pmd", StringComparison.OrdinalIgnoreCase)) {
                p = p[..^4] + ".pmg";
            }
            candidates.Add(p);
        }

        int slash = pmaPath.LastIndexOf('/');
        string dir = slash >= 0 ? pmaPath[..slash] : "";
        string stem = slash >= 0 ? pmaPath[(slash + 1)..] : pmaPath;
        if (stem.EndsWith(".pma", StringComparison.OrdinalIgnoreCase)) {
            stem = stem[..^4];
        }
        foreach (string suffix in new[] { "_a", "_anim" }) {
            if (stem.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) {
                stem = stem[..^suffix.Length];
                break;
            }
        }
        if (stem.Length > 0) {
            candidates.Add(dir.Length == 0 ? $"{stem}.pmg" : $"{dir}/{stem}.pmg");
        }

        foreach (string candidate in candidates) {
            try {
                if (!GamePaths.Vfs.Exists(candidate)) {
                    continue;
                }
                PmgBoneTable table = PmgBoneTable.Load(candidate);
                if (table.Count > 0) {
                    source = $"rig='{candidate}' ({table.Count} bones)";
                    return table;
                }
            } catch {
                // Probe failure: keep trying, then fall back to the animation's own bind pose.
            }
        }

        source = "rig=animation bind pose (no PMG bone table)";
        return new PmgBoneTable();
    }

    static Quaternion ToGodot(PmaQuat q) => new(q.X, q.Y, q.Z, q.W);

    static Vector3 ToGodot(Vec3 v) => new(v.x, v.y, v.z);

    /// <summary>Stops playback and detaches the generated player and rig nodes.</summary>
    public void Dispose() {
        if (GodotObject.IsInstanceValid(Player)) {
            Player.Stop();
            Player.QueueFree();
        }
        if (Rig != null && _ownsRig && GodotObject.IsInstanceValid(Rig)) {
            Rig.QueueFree();
        }
        Rig = null;
        _ownsRig = false;
        _boneNodes.Clear();
        _boneNodeIndex = Array.Empty<int>();
    }
}
