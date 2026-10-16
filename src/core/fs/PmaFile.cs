using System;
using System.Collections.Generic;
using System.IO;
using BusDriver.Core.Vfs;

namespace BusDriver.Core.fs;

/// <summary>
/// Prism3D <c>.pma</c> (Prism Model Animation) parser — engine-agnostic, reads exclusively through
/// <see cref="GamePaths.Vfs"/>. Produces decoded per-part transform channels; it never touches Godot.
///
/// <para><b>Header + body layout, verified byte-level on all 47 shipped <c>.pma</c> files</b>
/// (8 loose under <c>base/model/**</c> plus 39 inside <c>base.scs</c>):</para>
///
/// <code>
/// +0x00  u32  version                  always 3                                  47/47
/// +0x04  u32  per-file signature/checksum (not constant, not a float)
/// +0x08  u16  device/module id + u16 reserved
/// +0x0C  u32  frame count              == the float count of the frame-time table 47/47
/// +0x10  u32  bone/channel count       <= the number of bones in the sibling .pmg
/// +0x14  f32  duration (s)             == (frames - 1) * frameTime  EXACT         47/47
/// +0x18  u32  frame-time area offset   always 44 (0x2C)                          47/47
/// +0x1C  u32  BODY byte offset         == 0x2C + 4 * frames  EXACT               47/47
/// +0x20  u32  record-grid byte offset  == +0x1C + bones      EXACT               47/47
/// +0x24  u32  declared size in bytes   == +0x20 + frames*bones*56 == file length 47/47
/// +0x28  u32  extended size            == +0x24 + 12 * frames (points PAST EOF)  47/47
/// +0x2C  f32  frame time (s)           == FrameTimes[0]                          47/47
/// +0x30  f32[frames]  frame-time table (all entries identical on 47/47 -> uniform sampling)
/// ...
/// [+0x1C, +0x20)  u8[bones]  channel -&gt; PMG bone index (0-based, unique, &lt; pmg.boneCount)
/// [+0x20, +0x24)  56 bytes per (frame, channel), frame-major: index = frame * bones + channel
///                  +0x00 f32[4] second unit quaternion   (see <see cref="PmaSample.AuxRotation"/>)
///                  +0x10 f32[4] local rotation, bind included  <- the animation channel
///                  +0x20 f32[3] local translation
///                  +0x2C f32[3] local (uniform) scale
/// </code>
///
/// <para><b>Correction of two earlier mis-readings of the same header.</b> (1) <c>+0x1C</c> is a
/// <b>byte</b> offset, not a DWORD offset: it equals <c>0x2C + 4*frames</c> on 47/47, so the body
/// starts right after the frame-time table. (2) Because of that, dividing the leftover bytes by
/// <c>frames * bones</c> previously produced the meaningless range 41.8…55.1; with the correct body
/// start the record grid is exactly <c>frames * bones * 56</c> bytes with <b>zero</b> remainder on
/// 47/47, and every record decodes to two unit quaternions (max |q|-1 = 1.4e-7 over 8102 records).</para>
///
/// <para><b>The <c>+0x28</c> field does not describe data present in the file.</b> It equals
/// <c>fileSize + 12*frames</c>, i.e. it points past the end of every shipped file, and the record
/// grid already reaches exactly to <c>+0x24</c>. In the original engine one accessor returns
/// <c>image + [+0x28]</c> and another returns <c>image + [+0x24]</c>; the two are gated by flag bits 2
/// and 4 of the <c>u16</c> at <c>+0x0E</c>. So <c>+0x28</c> is a virtual end-of-image marker for a
/// per-frame array the loader materialises, not a serialized trailer — treat it as
/// <see cref="ExtendedSize"/>, not as file data.</para>
///
/// <para><b>Interpolation.</b> Frame times are uniform (all entries equal) and the duration is
/// exactly <c>(frames-1)*frameTime</c>, so the file is a uniformly sampled keyframe track. Loop
/// closure is data-driven: every world/mover animation (heli, ufo, flag, crane, restaurant, water)
/// has frame[last] bit-identical to frame[0], while the <c>one_shot</c> vehicle door animations do
/// not. <see cref="PmaAnimationPlayer"/> therefore slerps between keyframes and lets the caller pick
/// loop vs one-shot.</para>
/// </summary>
public sealed class PmaFile {
    public const uint ExpectedVersion = 3;

    /// <summary>Bytes of one decoded (frame, channel) record. Constant across all 47 files.</summary>
    public const int RecordSize = 56;

    /// <summary>Size in bytes of the fixed header ending at the frame-time scalar (<c>+0x2C</c>).</summary>
    public const int HeaderSize = 0x2C;

    /// <summary>Offset of <see cref="PmaSample.Rotation"/> inside a record.</summary>
    public const int RecordRotationOffset = 0x10;

    /// <summary>Offset of <see cref="PmaSample.Position"/> inside a record.</summary>
    public const int RecordPositionOffset = 0x20;

    /// <summary>Offset of <see cref="PmaSample.Scale"/> inside a record.</summary>
    public const int RecordScaleOffset = 0x2C;

    public uint Version;
    public uint Signature;

    /// <summary>Frame count (identical to the number of floats in the frame-time table).</summary>
    public uint Frames;

    /// <summary>Bone / channel count — the number of animated parts, not necessarily the PMG bone count.</summary>
    public uint Bones;

    /// <summary>Animation duration in seconds; <c>(Frames - 1) * FrameTime</c>.</summary>
    public float Duration;

    /// <summary>Header field <c>+0x18</c>: byte offset of the frame-time area; observed 44 (0x2C).</summary>
    public uint FrameTimeAreaOffset;

    /// <summary>Header field <c>+0x1C</c>: <b>byte</b> offset of the body (= channel table).</summary>
    public uint BodyOffset;

    /// <summary>Header field <c>+0x20</c>: byte offset of the transform record grid (= body offset + bones).</summary>
    public uint RecordGridOffset;

    /// <summary>Header field <c>+0x24</c>: declared total file size in bytes; equals FileLength on 47/47.</summary>
    public uint DeclaredFileSize;

    /// <summary>
    /// Header field <c>+0x28</c>: <c>DeclaredFileSize + 12 * Frames</c> on 47/47 — a virtual
    /// end-of-image marker for a per-frame array the original loader appends; no such bytes exist in
    /// the file (it points past EOF), and the record grid already fills everything up to
    /// <see cref="DeclaredFileSize"/>.
    /// </summary>
    public uint ExtendedSize;

    /// <summary>Per-frame time in seconds (<c>+0x2C</c>, equal to <c>FrameTimes[0]</c>).</summary>
    public float FrameTime;

    /// <summary>Per-frame time table: <c>Frames</c> floats starting at <see cref="HeaderSize"/>.</summary>
    public float[] FrameTimes = Array.Empty<float>();

    /// <summary>
    /// Channel to PMG bone mapping, one byte per channel, taken from the body's first
    /// <c>Bones</c> bytes (<c>[+0x1C, +0x20)</c>). Values are 0-based indices into the sibling
    /// <c>.pmg</c> bone table: verified against <c>flags.pmg</c> (16 channels &lt;-&gt; 16 bones),
    /// <c>crane1a.pmg</c> (3), <c>crane2a.pmg</c> (5), <c>heli.pmg</c> (3), <c>ufo.pmg</c>
    /// (1 channel at index 2 of 3), <c>restaurant1.pmg</c> (indices 1..3 of 4).
    /// </summary>
    public byte[] ChannelBoneIndices = Array.Empty<byte>();

    /// <summary>
    /// Decoded transform records, <c>Frames * Bones</c> of them, frame-major:
    /// <c>index = frame * Bones + channel</c>.
    /// </summary>
    public PmaSample[] Samples = Array.Empty<PmaSample>();

    /// <summary>Raw animated body bytes, from <see cref="BodyOffset"/> to <see cref="DeclaredFileSize"/>.</summary>
    public byte[] Body = Array.Empty<byte>();

    /// <summary>Raw record-grid bytes, from <see cref="RecordGridOffset"/> to <see cref="DeclaredFileSize"/>.</summary>
    public byte[] RecordBytes = Array.Empty<byte>();

    /// <summary>Non-fatal anomalies found while parsing (populated on success as well).</summary>
    public List<string> Warnings { get; } = new();

    /// <summary>Largest <c>| |q| - 1 |</c> over both quaternions of every decoded record.</summary>
    public float MaxQuaternionNormError { get; private set; }

    /// <summary>Number of decoded records whose rotation norm differs from 1 by more than 1e-3.</summary>
    public int NonUnitRotationCount { get; private set; }

    public float Fps => FrameTime > 0f ? 1f / FrameTime : 0f;

    /// <summary>True when the body is a fully decoded <c>Frames x Bones</c> record grid.</summary>
    public bool HasDecodedChannels => Samples.Length == Frames * Bones && Frames > 0 && Bones > 0;

    /// <summary>Index of the sample for a (frame, channel) pair; clamps into range. -1 when undecoded.</summary>
    public int SampleIndex(int frame, int channel) {
        if (!HasDecodedChannels) {
            return -1;
        }
        int f = Math.Clamp(frame, 0, (int)Frames - 1);
        int c = Math.Clamp(channel, 0, (int)Bones - 1);
        return f * (int)Bones + c;
    }

    /// <summary>Decoded record at a flat index; default when out of range.</summary>
    public PmaSample SampleAt(int index) =>
        index >= 0 && index < Samples.Length ? Samples[index] : default;

    /// <summary>Decoded record for a (frame, channel) pair.</summary>
    public PmaSample SampleAt(int frame, int channel) => SampleAt(SampleIndex(frame, channel));

    /// <summary>Channel index whose PMG bone index is <paramref name="boneIndex"/>, or -1.</summary>
    public int ChannelForBone(int boneIndex) {
        for (int i = 0; i < ChannelBoneIndices.Length; i++) {
            if (ChannelBoneIndices[i] == boneIndex) {
                return i;
            }
        }
        return -1;
    }

    /// <summary>Loads and parses a <c>.pma</c> through the mounted game VFS.</summary>
    /// <exception cref="FsException">VFS/file access failure, or a structurally invalid file.</exception>
    public static PmaFile Load(string gameRelativePath) {
        byte[] bytes;
        try {
            using Stream stream = GamePaths.Vfs.OpenRead(gameRelativePath);
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            bytes = ms.ToArray();
        } catch (Exception e) when (e is not FsException) {
            throw new FsException($"PMA '{gameRelativePath}': read failed: {e.Message}", e);
        }

        return Parse(bytes, gameRelativePath);
    }

    /// <summary>Parses an in-memory <c>.pma</c> image.</summary>
    /// <exception cref="FsException">Truncated header, wrong version, or impossible counts/extents.</exception>
    public static PmaFile Parse(byte[] bytes, string sourceName = "<memory>") {
        if (bytes == null || bytes.Length < HeaderSize) {
            throw new FsException($"PMA '{sourceName}': truncated header ({bytes?.Length ?? 0} bytes < {HeaderSize}).");
        }

        var pma = new PmaFile();
        pma.Read(bytes, sourceName);
        return pma;
    }

    void Read(byte[] b, string sourceName) {
        Version = BitConverter.ToUInt32(b, 0x00);
        Signature = BitConverter.ToUInt32(b, 0x04);
        Frames = BitConverter.ToUInt32(b, 0x0C);
        Bones = BitConverter.ToUInt32(b, 0x10);
        Duration = BitConverter.ToSingle(b, 0x14);
        FrameTimeAreaOffset = BitConverter.ToUInt32(b, 0x18);
        BodyOffset = BitConverter.ToUInt32(b, 0x1C);
        RecordGridOffset = BitConverter.ToUInt32(b, 0x20);
        DeclaredFileSize = BitConverter.ToUInt32(b, 0x24);
        ExtendedSize = BitConverter.ToUInt32(b, 0x28);
        FrameTime = BitConverter.ToSingle(b, 0x2C);

        if (Version != ExpectedVersion) {
            throw new FsException(
                $"PMA '{sourceName}': incorrect file version {Version} - expected version {ExpectedVersion}.");
        }
        if (Frames == 0) {
            throw new FsException($"PMA '{sourceName}': frame count is zero.");
        }
        if (Bones == 0) {
            throw new FsException($"PMA '{sourceName}': bone count is zero.");
        }
        if (Frames > 1_000_000 || Bones > 4096) {
            throw new FsException($"PMA '{sourceName}': implausible counts (frames={Frames}, bones={Bones}).");
        }

        long frameTimesEnd = HeaderSize + (long)Frames * 4;
        if (frameTimesEnd > b.Length) {
            throw new FsException(
                $"PMA '{sourceName}': frame-time table overruns the file " +
                $"(needs {frameTimesEnd} bytes, file has {b.Length}).");
        }

        // ---- header invariants (all exact on 47/47 shipped files) -------------------------------
        if (FrameTimeAreaOffset != HeaderSize) {
            Warnings.Add($"header +0x18 = {FrameTimeAreaOffset}, expected {HeaderSize}.");
        }
        if (BodyOffset != frameTimesEnd) {
            Warnings.Add($"header +0x1C = {BodyOffset}, expected {frameTimesEnd} (0x2C + 4*frames).");
        }
        if (RecordGridOffset != BodyOffset + Bones) {
            Warnings.Add($"header +0x20 = {RecordGridOffset}, expected {BodyOffset + Bones} (+0x1C + bones).");
        }

        long expectedRecordsEnd = (long)RecordGridOffset + (long)Frames * Bones * RecordSize;
        if (DeclaredFileSize != expectedRecordsEnd) {
            Warnings.Add(
                $"header +0x24 = {DeclaredFileSize}, expected {expectedRecordsEnd} " +
                $"(record grid + 56*frames*bones).");
        }
        if (DeclaredFileSize != b.Length) {
            Warnings.Add($"header +0x24 = {DeclaredFileSize} but the file is {b.Length} bytes.");
        }
        if (ExtendedSize != DeclaredFileSize + 12L * Frames) {
            Warnings.Add(
                $"header +0x28 = {ExtendedSize}, expected {DeclaredFileSize + 12L * Frames} " +
                "(+0x24 + 12*frames).");
        }

        FrameTimes = new float[Frames];
        for (int i = 0; i < Frames; i++) {
            FrameTimes[i] = BitConverter.ToSingle(b, HeaderSize + i * 4);
        }

        if (FrameTime > 0f) {
            float expected = (Frames - 1) * FrameTime;
            if (Math.Abs(expected - Duration) > 1e-3f) {
                Warnings.Add($"duration {Duration:F6} != (frames-1)*frameTime {expected:F6}.");
            }
        } else {
            Warnings.Add("frame time is zero or negative.");
        }

        if (FrameTimes.Length > 0 && Math.Abs(FrameTimes[0] - FrameTime) > 1e-5f) {
            Warnings.Add($"frameTimes[0] {FrameTimes[0]:F6} != frameTime {FrameTime:F6}.");
        }

        // ---- body extents ----------------------------------------------------------------------
        // +0x24 (declared size) is authoritative and equals the physical length on 47/47.
        long bodyEnd = DeclaredFileSize <= b.Length ? DeclaredFileSize : b.Length;
        long bodyStart = BodyOffset;
        if (bodyStart > bodyEnd) {
            throw new FsException(
                $"PMA '{sourceName}': body start 0x{bodyStart:X} is past the declared end 0x{bodyEnd:X}.");
        }

        Body = new byte[(int)(bodyEnd - bodyStart)];
        Buffer.BlockCopy(b, (int)bodyStart, Body, 0, Body.Length);

        if (DeclaredFileSize > b.Length) {
            Warnings.Add($"declared size {DeclaredFileSize} exceeds the physical file length {b.Length}; body clamped.");
        }

        DecodeRecords(b, sourceName, bodyEnd);
    }

    /// <summary>
    /// Splits the body into the <c>bones</c>-byte channel table and the 56-byte-per-(frame, channel)
    /// record grid and decodes every record. Degrades to "no channels" (with a warning) rather than
    /// throwing when the extents do not line up, so a malformed file can never fabricate transforms.
    /// </summary>
    void DecodeRecords(byte[] b, string sourceName, long bodyEnd) {
        long tableStart = BodyOffset;
        long gridStart = RecordGridOffset;
        long needed = gridStart + (long)Frames * Bones * RecordSize;

        if (BodyOffset + Bones > b.Length || gridStart > b.Length || needed > b.Length) {
            Warnings.Add(
                $"body does not fit the file (channel table 0x{tableStart:X}+{Bones}, " +
                $"records 0x{gridStart:X}+{Frames * Bones * RecordSize} > file {b.Length}); channels not decoded.");
            return;
        }

        ChannelBoneIndices = new byte[Bones];
        Buffer.BlockCopy(b, (int)tableStart, ChannelBoneIndices, 0, (int)Bones);

        int count = checked((int)(Frames * Bones));
        Samples = new PmaSample[count];
        RecordBytes = new byte[count * RecordSize];
        Buffer.BlockCopy(b, (int)gridStart, RecordBytes, 0, RecordBytes.Length);

        float maxErr = 0f;
        int nonUnit = 0;
        for (int i = 0; i < count; i++) {
            int o = i * RecordSize;
            var aux = new PmaQuat(
                BitConverter.ToSingle(b, (int)gridStart + o + 0x00),
                BitConverter.ToSingle(b, (int)gridStart + o + 0x04),
                BitConverter.ToSingle(b, (int)gridStart + o + 0x08),
                BitConverter.ToSingle(b, (int)gridStart + o + 0x0C));
            var rot = new PmaQuat(
                BitConverter.ToSingle(b, (int)gridStart + o + 0x10),
                BitConverter.ToSingle(b, (int)gridStart + o + 0x14),
                BitConverter.ToSingle(b, (int)gridStart + o + 0x18),
                BitConverter.ToSingle(b, (int)gridStart + o + 0x1C));
            var pos = new Vec3(
                BitConverter.ToSingle(b, (int)gridStart + o + 0x20),
                BitConverter.ToSingle(b, (int)gridStart + o + 0x24),
                BitConverter.ToSingle(b, (int)gridStart + o + 0x28));
            var scale = new Vec3(
                BitConverter.ToSingle(b, (int)gridStart + o + 0x2C),
                BitConverter.ToSingle(b, (int)gridStart + o + 0x30),
                BitConverter.ToSingle(b, (int)gridStart + o + 0x34));

            Samples[i] = new PmaSample(aux, rot, pos, scale);

            float err = MathF.Max(rot.NormError, aux.NormError);
            if (err > maxErr) {
                maxErr = err;
            }
            if (err > 1e-3f) {
                nonUnit++;
            }
        }

        MaxQuaternionNormError = maxErr;
        NonUnitRotationCount = nonUnit;
        if (nonUnit > 0) {
            Warnings.Add($"{nonUnit} of {count} records carry a non-unit quaternion (max error {maxErr:E3}).");
        }

        _ = sourceName;
        _ = bodyEnd;
    }

    /// <summary>
    /// Presentation time of a frame in seconds, clamped to the valid range.
    ///
    /// <para>The table at <c>+0x2C</c> stores a <b>per-frame duration</b> (all entries equal to
    /// <see cref="FrameTime"/> on 47/47 shipped files), <b>not</b> a cumulative time line. Returning the
    /// raw entry made every key of every channel land on the same timestamp (~1/fps), which Godot
    /// collapses to a single key — the rig then held a constant pose. Frame <c>f</c> therefore sits at
    /// the accumulated time, and the last frame lands exactly on
    /// <c>Duration = (Frames - 1) * FrameTime</c>.</para>
    /// </summary>
    public float TimeAtFrame(int frame) {
        if (FrameTimes.Length == 0) {
            return 0f;
        }

        int clamped = Math.Clamp(frame, 0, FrameTimes.Length - 1);
        float time = 0f;
        for (int i = 0; i < clamped; i++) {
            time += FrameTimes[i];
        }

        return time;
    }
}
