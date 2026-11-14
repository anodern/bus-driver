using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver;

/// <summary>Playback behaviour of an <see cref="Ets2PmaPlayer"/>.</summary>
public enum Ets2PmaPlaybackMode {
    /// <summary>Static: the clip is not evaluated (bones stay at their bind pose).</summary>
    None = 0,
    /// <summary>Continuous loop through the clip frames.</summary>
    Loop,
    /// <summary>Wiper sweep followed by a configurable park delay, looping.</summary>
    WiperLoop,
    /// <summary>Door cycle: open, hold open, close, hold closed.</summary>
    Doors,
}

/// <summary>
/// Plays an ETS2 1.50+ <see cref="Ets2Pma"/> clip on the bone hierarchy of one skinned accessory
/// model (doors, wiper, windscreen shade, ...).
/// </summary>
/// <remarks>
/// <para>
/// The rig is created by <see cref="Ets2BusMeshBuilder"/>: one <see cref="Node3D"/> per PMG bone
/// (<c>Bone0</c>, <c>Bone1</c>, ... parented by the PMG bone parent index) with the PMG bind pose as
/// local transform. Skinned meshes are split per dominant bone and parented under those bone nodes
/// with the inverse bind transform, so applying frame 0 of a clip (which equals the bind pose —
/// PMA records store absolute local transforms) reproduces the model exactly.
/// </para>
/// <para>
/// Playback writes the sampled rotation/translation/scale straight into the bone node's local
/// transform: the PMA stores parent-relative transforms, not deltas against the bind pose.
/// </para>
/// </remarks>
public sealed partial class Ets2PmaPlayer : Node3D {
    public const string RigNodeName = "PmaRig";
    public const string BoneNodePrefix = "Bone";

    /// <summary>Frames per second assumed when a clip carries no usable frame times (all shipped clips use 24).</summary>
    public const float DefaultFps = 24.0f;

    readonly List<Node3D> _boneNodes = new();
    Ets2Pmg? _pmg;
    Ets2Pma? _clip;

    /// <summary>Bone nodes by PMG bone index (missing bones are null).</summary>
    public IReadOnlyList<Node3D> BoneNodes => _boneNodes;

    public Ets2Pmg? Pmg => _pmg;

    public Ets2Pma? Clip => _clip;

    public Ets2PmaPlaybackMode Mode { get; set; } = Ets2PmaPlaybackMode.None;

    /// <summary>Advances automatically in <c>_Process</c> (disable for deterministic captures).</summary>
    public bool AutoAdvance { get; set; } = true;

    /// <summary>Playback speed multiplier.</summary>
    public float Speed { get; set; } = 1.0f;

    /// <summary>Current clip time in seconds (or phase time for the composite modes).</summary>
    public float Time { get; set; }

    // WiperLoop timing (from animations.sui `wiper_duration_and_delay[]`).
    public float WiperSweepDuration { get; set; } = 1.8f;
    public float WiperDelay { get; set; } = 2.0f;

    // Doors timing: open → hold → close → hold closed.
    public float DoorOpenTime { get; set; } = 3.0f;
    public float DoorHoldOpen { get; set; } = 2.0f;
    public float DoorCloseTime { get; set; } = 3.0f;
    public float DoorHoldClosed { get; set; } = 1.0f;

    /// <summary>Clip frame that shows the doors fully open (mouth of the clip; 0..Frames-1).</summary>
    public float DoorOpenFrame { get; set; } = -1.0f;

    public float FrameCount => _clip?.Frames ?? 0;

    public float ClipDuration => _clip?.Duration ?? 0.0f;

    public float Fps {
        get {
            if (_clip != null && _clip.FrameTimes.Length > 0 && _clip.FrameTimes[0] > 0.0f) {
                return 1.0f / _clip.FrameTimes[0];
            }
            return DefaultFps;
        }
    }

    /// <summary>Total length of the current composite cycle in seconds.</summary>
    public float CycleDuration => Mode switch {
        Ets2PmaPlaybackMode.WiperLoop => Mathf.Max(0.01f, WiperSweepDuration) + Mathf.Max(0.0f, WiperDelay),
        Ets2PmaPlaybackMode.Doors => Mathf.Max(0.01f, DoorOpenTime) + Mathf.Max(0.0f, DoorHoldOpen)
                                     + Mathf.Max(0.01f, DoorCloseTime) + Mathf.Max(0.0f, DoorHoldClosed),
        Ets2PmaPlaybackMode.Loop => Mathf.Max(0.001f, ClipDuration),
        _ => 0.0f,
    };

    /// <summary>Current frame position inside the clip (fractional).</summary>
    public float CurrentFramePosition { get; private set; }

    public override void _Process(double delta) {
        if (Mode == Ets2PmaPlaybackMode.None || _clip == null || !AutoAdvance) {
            return;
        }
        Time += (float)delta * Speed;
        ApplyTime(Time);
    }

    // --- rig creation -------------------------------------------------------------------------

    /// <summary>
    /// Creates the bone nodes for <paramref name="pmg"/> under a node named <see cref="RigNodeName"/>
    /// and returns the player holding them. The caller parents the rig under the model root.
    /// </summary>
    public static Ets2PmaPlayer CreateRig(Ets2Pmg pmg) {
        var player = new Ets2PmaPlayer { Name = RigNodeName, _pmg = pmg };
        if (pmg.Bones.Length == 0) {
            return player;
        }

        var nodes = new Node3D[pmg.Bones.Length];
        for (int index = 0; index < pmg.Bones.Length; index++) {
            var node = new Node3D { Name = BoneNodePrefix + index.ToString(System.Globalization.CultureInfo.InvariantCulture) };
            nodes[index] = node;
            player._boneNodes.Add(node);
        }
        for (int index = 0; index < pmg.Bones.Length; index++) {
            Ets2PmgBone bone = pmg.Bones[index];
            int parent = bone.Parent;
            Node3D parentNode = parent >= 0 && parent < nodes.Length && parent != index
                ? nodes[parent]
                : player;
            parentNode.AddChild(nodes[index]);
            nodes[index].Transform = BoneBindTransform(bone);
        }
        return player;
    }

    /// <summary>Local bind transform of one PMG bone (rotation raw order is w,x,y,z).</summary>
    public static Transform3D BoneBindTransform(Ets2PmgBone bone) {
        var quaternion = new Quaternion(bone.Rotation.y, bone.Rotation.z, bone.Rotation.w, bone.Rotation.x);
        Basis basis = new Basis(quaternion);
        Vector3 scale = new(bone.Scale.x, bone.Scale.y, bone.Scale.z);
        if (scale != Vector3.Zero) {
            basis = basis.Scaled(scale);
        }
        return new Transform3D(basis, new Vector3(bone.Translation.x, bone.Translation.y, bone.Translation.z));
    }

    /// <summary>
    /// Converts an ETS2 row-major 4x4 affine matrix (e.g. <see cref="Ets2PmgBone.TransformReversed"/>)
    /// into a Godot transform.
    /// </summary>
    public static Transform3D RowMajorToTransform(float[,] matrix) {
        var basis = new Basis(
            new Vector3(matrix[0, 0], matrix[1, 0], matrix[2, 0]),
            new Vector3(matrix[0, 1], matrix[1, 1], matrix[2, 1]),
            new Vector3(matrix[0, 2], matrix[1, 2], matrix[2, 2]));
        return new Transform3D(basis, new Vector3(matrix[0, 3], matrix[1, 3], matrix[2, 3]));
    }

    /// <summary>Finds an existing ETS2 player rig under <paramref name="root"/>.</summary>
    public static Ets2PmaPlayer? Find(Node3D? root) {
        if (root == null) {
            return null;
        }
        if (root.Name == RigNodeName && root is Ets2PmaPlayer direct) {
            return direct;
        }
        return root.FindChild(RigNodeName, recursive: true, owned: false) as Ets2PmaPlayer;
    }

    // --- playback -----------------------------------------------------------------------------

    /// <summary>Assigns a clip and starts playing it (or switches mode).</summary>
    public void SetClip(Ets2Pma clip, Ets2PmaPlaybackMode mode = Ets2PmaPlaybackMode.Loop, bool autoAdvance = true) {
        _clip = clip;
        Mode = mode;
        AutoAdvance = autoAdvance;
        Time = 0.0f;
        CurrentFramePosition = 0.0f;
        if (clip != null && DoorOpenFrame < 0.0f) {
            DoorOpenFrame = Mathf.Max(0.0f, (clip.Frames - 1) * 0.5f);
        }
        ApplyFramePosition(0.0f);
    }

    /// <summary>Applies a phase in [0,1) over the current cycle (deterministic captures / selftest).</summary>
    public void SetPhase(float phase) {
        float normalized = Mathf.PosMod(phase, 1.0f);
        Time = normalized * CycleDuration;
        ApplyTime(Time);
    }

    /// <summary>Evaluates the clip at an absolute time (seconds) and writes the bone transforms.</summary>
    public void ApplyTime(float seconds) {
        if (Mode == Ets2PmaPlaybackMode.None || _clip == null) {
            return;
        }
        float framePosition = Mode switch {
            Ets2PmaPlaybackMode.Loop => LoopFramePosition(seconds),
            Ets2PmaPlaybackMode.WiperLoop => WiperFramePosition(seconds),
            Ets2PmaPlaybackMode.Doors => DoorsFramePosition(seconds),
            _ => 0.0f,
        };
        ApplyFramePosition(framePosition);
    }

    /// <summary>Writes one (possibly fractional) clip frame into the bone nodes.</summary>
    public void ApplyFramePosition(float framePosition) {
        if (_clip == null) {
            return;
        }
        CurrentFramePosition = framePosition;
        int channels = Mathf.Min(_clip.ChannelCount, _clip.ChannelBoneIndices.Length);
        for (int channel = 0; channel < channels; channel++) {
            int bone = _clip.ChannelBoneIndices[channel];
            if (bone < 0 || bone >= _boneNodes.Count) {
                continue;
            }
            _clip.SampleBlended(framePosition, channel, out Vec4 rotation, out Vec3 position, out Vec3 scale);
            var quaternion = new Quaternion(rotation.y, rotation.z, rotation.w, rotation.x);
            Vector3 scaleVector = new(scale.x, scale.y, scale.z);
            if (scaleVector == Vector3.Zero) {
                scaleVector = Vector3.One;
            }
            bool previous = _boneNodes[bone].Transform.Origin != Vector3.Zero || true;
            _ = previous;
            _boneNodes[bone].Quaternion = quaternion;
            _boneNodes[bone].Position = new Vector3(position.x, position.y, position.z);
            _boneNodes[bone].Scale = scaleVector;
        }
    }

    /// <summary>Restores the bind pose of every bone node.</summary>
    public void ResetToBind() {
        if (_pmg == null) {
            return;
        }
        for (int index = 0; index < _pmg.Bones.Length && index < _boneNodes.Count; index++) {
            _boneNodes[index].Transform = BoneBindTransform(_pmg.Bones[index]);
        }
        CurrentFramePosition = 0.0f;
    }

    float LoopFramePosition(float seconds) {
        float frames = Mathf.Max(1.0f, _clip!.Frames);
        float position = Mathf.PosMod(seconds * Fps, frames);
        return position;
    }

    float WiperFramePosition(float seconds) {
        float sweep = Mathf.Max(0.01f, WiperSweepDuration);
        float cycle = sweep + Mathf.Max(0.0f, WiperDelay);
        float local = Mathf.PosMod(seconds, cycle);
        float last = Mathf.Max(0.0f, _clip!.Frames - 1);
        return local <= sweep ? local / sweep * last : 0.0f;
    }

    float DoorsFramePosition(float seconds) {
        float open = Mathf.Max(0.01f, DoorOpenTime);
        float holdOpen = Mathf.Max(0.0f, DoorHoldOpen);
        float close = Mathf.Max(0.01f, DoorCloseTime);
        float holdClosed = Mathf.Max(0.0f, DoorHoldClosed);
        float cycle = open + holdOpen + close + holdClosed;
        float local = Mathf.PosMod(seconds, cycle);
        float openFrame = DoorOpenFrame >= 0.0f ? DoorOpenFrame : Mathf.Max(0.0f, (_clip!.Frames - 1) * 0.5f);
        if (local < open) {
            return local / open * openFrame;
        }
        local -= open;
        if (local < holdOpen) {
            return openFrame;
        }
        local -= holdOpen;
        if (local < close) {
            return openFrame * (1.0f - local / close);
        }
        return 0.0f;
    }

    public override string ToString() =>
        $"{Name}: mode={Mode} clip={_clip?.Name ?? ""} bones={_boneNodes.Count} time={Time:0.###}";
}
