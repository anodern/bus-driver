using System;
using System.Collections.Generic;
using System.IO;
using BusDriver.Core.Vfs;

namespace BusDriver.Core.fs;

/// <summary>
/// One keyframe record of an ETS2 1.50+ <c>.pma</c> animation channel (56 bytes). The record carries
/// the <b>absolute local (parent-relative)</b> transform of one PMG bone, i.e. the bind-pose transform
/// is included: applying frame 0 of a clip reproduces the PMG bone bind pose (verified on every coach
/// door / wiper / interior clip shipped in <c>dlc_bus.scs</c>).
/// </summary>
public sealed class Ets2PmaSample {
    /// <summary>
    /// Auxiliary quaternion stored at record +0x00, raw <b>(w, x, y, z)</b> component order (same slot
    /// convention as the rotation). Identity on most records; its role is unresolved (the classic
    /// Bus Driver v3 PMA had the same field). Never used for playback.
    /// </summary>
    public Vec4 AuxRotation;
    /// <summary>Local bone rotation quaternion, raw <b>(w, x, y, z)</b> order (unlike Godot's x,y,z,w).</summary>
    public Vec4 Rotation;
    /// <summary>Local bone translation (parent-relative).</summary>
    public Vec3 Position;
    /// <summary>Local bone scale; (1,1,1) on every shipped clip.</summary>
    public Vec3 Scale;

    public override string ToString() =>
        $"rot=({Rotation.x:0.####},{Rotation.y:0.####},{Rotation.z:0.####},{Rotation.w:0.####}) " +
        $"pos=({Position.x:0.####},{Position.y:0.####},{Position.z:0.####})";
}

/// <summary>
/// Decoded ETS2 1.50+ <c>.pma</c> animation container (version 5): a frame-major grid of 56-byte bone
/// keyframes plus a channel map that indexes the bones of the sibling <c>.pmg</c>.
/// </summary>
/// <remarks>
/// <para>
/// Verified header (0x54 bytes), against all 184 PMAs of <c>dlc_bus.scs</c> and every sample checked:
/// </para>
/// <code>
/// +0x00 u32 version        = 5
/// +0x04 u32 packed         = (flags &lt;&lt; 16) | frameCount   (do NOT read raw frameCount)
/// +0x08 u32 channelCount
/// +0x0C u32 checksum       (varies, not a CRC of the payload)
/// +0x10        44 bytes    unknown per-file metadata (family-constant; not a transform)
/// +0x3C f32 duration       = (frameCount - 1) * frameTime
/// +0x40 u32 frameTimesOffset = 0x54
/// +0x44 u32 channelMapOffset = 0x54 + 4 * frameCount
/// +0x48 u32 gridOffset       = channelMapOffset + channelCount
/// +0x4C u32 declaredSize     = gridOffset + frameCount * channelCount * 56
/// +0x50 u32 extendedSize     = declaredSize + 12 * frameCount (virtual, points past EOF)
/// </code>
/// <para>
/// Then <c>f32[frameCount]</c> frame times (all 1/24 s on the shipped data), <c>u8[channelCount]</c>
/// bone indices (0-based into the PMG bone table), and the keyframe grid: <b>contiguous frame-major,
/// stride = channelCount * 56</b> (record index = frame * channelCount + channel).
/// </para>
/// <para>
/// <b>Unknown trailing block.</b> Every clip with <c>flags &amp; 0x0006 != 0</c> (vehicle
/// interior/wiper/door animations) carries an extra <c>28 * frameCount</c> byte block appended
/// <i>after</i> <c>declaredSize</c> — it is <b>not</b> interleaved between frames (an interleaved read
/// produces 60-180 degree jumps between frame 0 and 1). The bytes decode as a grid of 0.0 / 1.0 floats
/// in most files (occasionally other values); the semantics are unknown. It is parsed and exposed raw
/// through <see cref="TailBytes"/> / <see cref="TailBytesPerFrame"/> but never used for playback.
/// </para>
/// </remarks>
public sealed class Ets2Pma {
    /// <summary>Version word of every ETS2 1.50+ animation file.</summary>
    public const uint ExpectedVersion = 5;
    /// <summary>Header size in bytes.</summary>
    public const int HeaderSize = 0x54;
    /// <summary>Size of one keyframe record.</summary>
    public const int RecordSize = 56;
    public const int RecordAuxRotationOffset = 0x00;
    public const int RecordRotationOffset = 0x10;
    public const int RecordPositionOffset = 0x20;
    public const int RecordScaleOffset = 0x2C;
    /// <summary>Size of one record of the unknown trailing block (see class remarks).</summary>
    public const int TailRecordSize = 28;
    /// <summary>Frame rate of every shipped clip (frame times are 1/24 s).</summary>
    public const float ShippedFrameTime = 1.0f / 24.0f;

    public string Name = "";
    public uint Version;
    /// <summary>Raw packed header word: low 16 bits frame count, high 16 bits flags.</summary>
    public uint PackedHeaderWord;
    public int Frames;
    /// <summary>Flags from the high 16 bits of <see cref="PackedHeaderWord"/> (0x0000 or 0x0006).</summary>
    public int Flags;
    public int ChannelCount;
    public uint Checksum;
    /// <summary>Raw 44 header bytes (+0x10..+0x3B) whose meaning is unresolved.</summary>
    public byte[] HeaderMetadata = Array.Empty<byte>();
    public float Duration;
    public uint FrameTimesOffset;
    public uint ChannelMapOffset;
    public uint GridOffset;
    public uint DeclaredFileSize;
    public uint ExtendedSize;

    public float[] FrameTimes = Array.Empty<float>();
    /// <summary>Time (seconds) at which each frame starts, accumulated from <see cref="FrameTimes"/>.</summary>
    public float[] FrameStartTimes = Array.Empty<float>();
    /// <summary>PMG bone index driven by each channel (0-based into the sibling PMG bone table).</summary>
    public byte[] ChannelBoneIndices = Array.Empty<byte>();
    /// <summary>Frame-major keyframe grid, index = frame * <see cref="ChannelCount"/> + channel.</summary>
    public Ets2PmaSample[] Samples = Array.Empty<Ets2PmaSample>();

    /// <summary>Raw unknown trailing block (empty when the file has none).</summary>
    public byte[] TailBytes = Array.Empty<byte>();
    /// <summary>Bytes of unknown trailing data per frame (0 or <see cref="TailRecordSize"/>).</summary>
    public int TailBytesPerFrame;

    public List<string> Warnings { get; } = new();

    // --- decoded statistics (used by the headless verification suite) ---------------------------

    /// <summary>Number of keyframe records containing a NaN/Inf value.</summary>
    public int NonFiniteTransformCount;
    /// <summary>Largest |1 - length(rotation quaternion)| seen in the grid.</summary>
    public float MaxRotationNormError;
    /// <summary>Number of rotation quaternions whose norm deviates from 1 by more than 1e-2.</summary>
    public int NonUnitRotationCount;
    /// <summary>Number of records whose auxiliary quaternion is not the identity (diagnostic only).</summary>
    public int NonIdentityAuxCount;

    /// <summary>Size the header offsets/record counts imply.</summary>
    public int ExpectedFileSize =>
        Frames <= 0 || ChannelCount < 0
            ? 0
            : HeaderSize + 4 * Frames + ChannelCount + Frames * ChannelCount * RecordSize +
              Frames * TailBytesPerFrame;

    public bool HasTail => TailBytesPerFrame > 0;

    public int SampleCount => Frames * ChannelCount;

    public float FrameRate {
        get {
            if (Frames > 1 && Duration > 0.0f) {
                return (Frames - 1) / Duration;
            }
            return FrameTimes.Length > 0 && FrameTimes[0] > 0.0f ? 1.0f / FrameTimes[0] : 24.0f;
        }
    }

    public int SampleIndex(int frame, int channel) => frame * ChannelCount + channel;

    public Ets2PmaSample SampleAt(int index) => Samples[index];

    public Ets2PmaSample SampleAt(int frame, int channel) => Samples[SampleIndex(frame, channel)];

    /// <summary>Channel driving <paramref name="boneIndex"/>, or -1 when this clip does not touch it.</summary>
    public int ChannelForBone(int boneIndex) {
        for (int channel = 0; channel < ChannelBoneIndices.Length; channel++) {
            if (ChannelBoneIndices[channel] == boneIndex) {
                return channel;
            }
        }
        return -1;
    }

    /// <summary>Accumulated time (seconds) at which <paramref name="frame"/> starts.</summary>
    public float TimeAtFrame(int frame) {
        if (FrameStartTimes.Length == 0) {
            return 0.0f;
        }
        int index = Math.Clamp(frame, 0, FrameStartTimes.Length - 1);
        return FrameStartTimes[index];
    }

    /// <summary>
    /// Interpolates the transform of one channel at a fractional frame position. Rotation uses slerp,
    /// translation and scale use linear interpolation. Results are local transforms ready to be written
    /// to the bone node (they include the bind pose, so frame 0 == PMG bind transform).
    /// </summary>
    public void SampleBlended(float framePosition, int channel,
        out Vec4 rotation, out Vec3 position, out Vec3 scale) {
        rotation = default;
        position = default;
        scale = default;
        if (ChannelCount <= 0 || Frames <= 0 || channel < 0 || channel >= ChannelCount) {
            return;
        }
        if (framePosition <= 0.0f) {
            Ets2PmaSample first = SampleAt(0, channel);
            rotation = first.Rotation;
            position = first.Position;
            scale = first.Scale;
            return;
        }
        float lastFrame = Frames - 1;
        if (framePosition >= lastFrame) {
            Ets2PmaSample last = SampleAt(Frames - 1, channel);
            rotation = last.Rotation;
            position = last.Position;
            scale = last.Scale;
            return;
        }

        int lower = (int)MathF.Floor(framePosition);
        float blend = framePosition - lower;
        Ets2PmaSample a = SampleAt(lower, channel);
        Ets2PmaSample b = SampleAt(lower + 1, channel);
        rotation = Slerp(a.Rotation, b.Rotation, blend);
        position = Lerp(a.Position, b.Position, blend);
        scale = Lerp(a.Scale, b.Scale, blend);
    }

    // --- validation -----------------------------------------------------------------------------

    /// <summary>
    /// Structural validation: header offsets, declared size, size formula (including the unknown tail),
    /// frame times, channel map and keyframe finiteness. Returns an empty list for a well-formed file.
    /// </summary>
    public List<string> Validate() {
        var issues = new List<string>();
        if (Version != ExpectedVersion) {
            issues.Add($"version {Version} (expected {ExpectedVersion})");
        }
        if (Frames <= 0) {
            issues.Add($"frame count {Frames} (must be > 0)");
        }
        if (ChannelCount <= 0) {
            issues.Add($"channel count {ChannelCount} (must be > 0)");
        }
        if (Frames > 0 && ChannelCount > 0) {
            if (FrameTimesOffset != HeaderSize) {
                issues.Add($"frame times offset 0x{FrameTimesOffset:X} (expected 0x{HeaderSize:X})");
            }
            uint expectedChannelMap = FrameTimesOffset + 4u * (uint)Frames;
            if (ChannelMapOffset != expectedChannelMap) {
                issues.Add($"channel map offset 0x{ChannelMapOffset:X} (expected 0x{expectedChannelMap:X})");
            }
            uint expectedGrid = ChannelMapOffset + (uint)ChannelCount;
            if (GridOffset != expectedGrid) {
                issues.Add($"grid offset 0x{GridOffset:X} (expected 0x{expectedGrid:X})");
            }
            uint expectedDeclared = GridOffset + (uint)Frames * (uint)ChannelCount * RecordSize;
            if (DeclaredFileSize != expectedDeclared) {
                issues.Add($"declared size {DeclaredFileSize} (expected {expectedDeclared})");
            }
            uint expectedExtended = DeclaredFileSize + 12u * (uint)Frames;
            if (ExtendedSize != expectedExtended) {
                issues.Add($"extended size {ExtendedSize} (expected {expectedExtended})");
            }
            if (TailBytes.Length > 0 && TailBytesPerFrame != TailRecordSize) {
                issues.Add($"tail is {TailBytes.Length} bytes = {TailBytesPerFrame}/frame (expected {TailRecordSize})");
            }
            if (Samples.Length != SampleCount) {
                issues.Add($"decoded {Samples.Length} keyframes (expected {SampleCount})");
            }
            if (FrameTimes.Length != Frames) {
                issues.Add($"decoded {FrameTimes.Length} frame times (expected {Frames})");
            }
            if (ChannelBoneIndices.Length != ChannelCount) {
                issues.Add($"decoded {ChannelBoneIndices.Length} channel bone indices (expected {ChannelCount})");
            }
            if (NonFiniteTransformCount > 0) {
                issues.Add($"{NonFiniteTransformCount} non-finite keyframe records");
            }
        }
        return issues;
    }

    public bool IsValid => Validate().Count == 0;

    // --- loading ---------------------------------------------------------------------------------

    /// <summary>Reads and decodes a PMA through the mounted VFS (game-relative path).</summary>
    public static Ets2Pma Load(IVirtualFileSystem vfs, string gamePath) {
        if (!TryLoad(vfs, gamePath, out Ets2Pma? pma, out string error)) {
            throw new InvalidDataException(error);
        }
        return pma!;
    }

    /// <summary>Reads and decodes a PMA; returns false with a message instead of throwing.</summary>
    public static bool TryLoad(IVirtualFileSystem vfs, string gamePath, out Ets2Pma? pma, out string error) {
        pma = null;
        if (!Ets2ModelIo.TryReadAll(vfs, gamePath, out byte[] data, out error)) {
            return false;
        }
        try {
            pma = Parse(data, gamePath);
            return true;
        } catch (Exception exception) when (exception is EndOfStreamException or InvalidDataException or ArgumentException) {
            error = $"{gamePath}: {exception.Message}";
            return false;
        }
    }

    /// <summary>
    /// Reads a PMA payload straight from a HashFS v2 archive. Animation payloads are never GDeflate
    /// compressed (that pipeline is reserved for texture entries), so a compressed PMA is a hard error
    /// rather than something to decode.
    /// </summary>
    public static bool TryReadArchive(HashFsV2Archive archive, string gamePath, out byte[] data, out string error) {
        data = Array.Empty<byte>();
        error = "";
        string path = Ets2ModelIo.Normalize(gamePath);
        try {
            if (!archive.TryResolve(path, out HashFsV2Archive.Entry entry)) {
                error = $"not in archive {archive.ArchivePath}: {path}";
                return false;
            }
            if (entry.Compression == HashFsV2Archive.CompressionGDeflate) {
                error = $"PMA entry is GDeflate-compressed (animation payloads never are): {path}";
                return false;
            }
            data = archive.ReadEntry(entry.Hash);
            return true;
        } catch (Exception exception) when (exception is IOException or InvalidDataException
                                                or NotSupportedException or ArgumentException) {
            error = $"archive read failed: {path}: {exception.Message}";
            return false;
        }
    }

    /// <summary>Decodes and validates a PMA payload read from a HashFS v2 archive.</summary>
    public static bool TryLoadFromArchive(HashFsV2Archive archive, string gamePath,
        out Ets2Pma? pma, out string error) {
        pma = null;
        if (!TryReadArchive(archive, gamePath, out byte[] data, out error)) {
            return false;
        }
        try {
            pma = Parse(data, gamePath);
            return true;
        } catch (Exception exception) when (exception is EndOfStreamException or InvalidDataException or ArgumentException) {
            error = $"{gamePath}: {exception.Message}";
            return false;
        }
    }

    /// <summary>Decodes a PMA from raw bytes. Throws <see cref="InvalidDataException"/> on a bad header.</summary>
    public static Ets2Pma Parse(byte[] data, string name = "") {
        if (data.Length < HeaderSize) {
            throw new InvalidDataException($"PMA too small ({data.Length} bytes, header is {HeaderSize})");
        }

        var pma = new Ets2Pma { Name = name };
        using var br = new BinaryReader(new MemoryStream(data, writable: false));
        pma.Version = br.ReadUInt32();
        pma.PackedHeaderWord = br.ReadUInt32();
        pma.ChannelCount = (int)br.ReadUInt32();
        pma.Checksum = br.ReadUInt32();
        pma.HeaderMetadata = br.ReadBytes(0x2C);
        pma.Duration = br.ReadSingle();
        pma.FrameTimesOffset = br.ReadUInt32();
        pma.ChannelMapOffset = br.ReadUInt32();
        pma.GridOffset = br.ReadUInt32();
        pma.DeclaredFileSize = br.ReadUInt32();
        pma.ExtendedSize = br.ReadUInt32();

        if (pma.Version != ExpectedVersion) {
            // Only version 5 is known; other versions have different headers, so refuse instead of
            // silently decoding garbage (the old Bus Driver v3 uses PmaFile).
            throw new InvalidDataException($"unsupported PMA version {pma.Version} (expected {ExpectedVersion})");
        }

        pma.Frames = (int)(pma.PackedHeaderWord & 0xFFFF);
        pma.Flags = (int)(pma.PackedHeaderWord >> 16);

        // The frame count lives in the low 16 bits; cross-check against the offsets and recover from
        // them when a file was written with a different packing convention.
        long framesFromOffsets = (long)pma.ChannelMapOffset - pma.FrameTimesOffset;
        if (framesFromOffsets < 0 || framesFromOffsets % 4 != 0) {
            framesFromOffsets = -1;
        } else {
            framesFromOffsets /= 4;
        }
        if (framesFromOffsets >= 0 && framesFromOffsets != pma.Frames &&
            pma.FrameTimesOffset == HeaderSize) {
            pma.Warnings.Add($"header frame count {pma.Frames} disagrees with offsets ({framesFromOffsets}); " +
                             "using the offset-derived value");
            pma.Frames = (int)framesFromOffsets;
        }
        if (pma.Frames <= 0) {
            throw new InvalidDataException($"PMA has no frames ({pma.PackedHeaderWord:x8})");
        }
        if (pma.ChannelCount <= 0) {
            throw new InvalidDataException($"PMA has no channels ({pma.ChannelCount})");
        }

        // Frame times.
        long frameTimesEnd = (long)pma.FrameTimesOffset + 4L * pma.Frames;
        if (pma.FrameTimesOffset < HeaderSize || frameTimesEnd > data.Length) {
            pma.Warnings.Add($"frame times out of range (offset 0x{pma.FrameTimesOffset:X})");
        } else {
            pma.FrameTimes = new float[pma.Frames];
            br.BaseStream.Position = pma.FrameTimesOffset;
            for (int frame = 0; frame < pma.Frames; frame++) {
                pma.FrameTimes[frame] = br.ReadSingle();
            }
        }
        pma.FrameStartTimes = BuildFrameStartTimes(pma.FrameTimes, pma.Frames);

        // Channel map (0-based PMG bone indices).
        long channelMapEnd = (long)pma.ChannelMapOffset + pma.ChannelCount;
        if (pma.ChannelMapOffset >= data.Length || channelMapEnd > data.Length) {
            pma.Warnings.Add($"channel map out of range (offset 0x{pma.ChannelMapOffset:X})");
        } else {
            pma.ChannelBoneIndices = new byte[pma.ChannelCount];
            Array.Copy(data, (int)pma.ChannelMapOffset, pma.ChannelBoneIndices, 0, pma.ChannelCount);
        }

        // Keyframe grid: contiguous frame-major, stride = channels * 56.
        int sampleCount = pma.Frames * pma.ChannelCount;
        long gridEnd = (long)pma.GridOffset + (long)sampleCount * RecordSize;
        if (pma.GridOffset < HeaderSize || gridEnd > data.Length) {
            throw new InvalidDataException(
                $"PMA keyframe grid out of range (grid 0x{pma.GridOffset:X} + {sampleCount} records = {gridEnd}, " +
                $"file {data.Length})");
        }

        pma.Samples = new Ets2PmaSample[sampleCount];
        float maxNormError = 0.0f;
        for (int index = 0; index < sampleCount; index++) {
            long at = pma.GridOffset + (long)index * RecordSize;
            var sample = new Ets2PmaSample {
                AuxRotation = ReadVec4(data, at + RecordAuxRotationOffset),
                Rotation = ReadVec4(data, at + RecordRotationOffset),
                Position = ReadVec3(data, at + RecordPositionOffset),
                Scale = ReadVec3(data, at + RecordScaleOffset),
            };
            pma.Samples[index] = sample;

            if (!IsFinite(sample)) {
                pma.NonFiniteTransformCount++;
                continue;
            }
            float norm = MathF.Sqrt(sample.Rotation.x * sample.Rotation.x + sample.Rotation.y * sample.Rotation.y +
                                    sample.Rotation.z * sample.Rotation.z + sample.Rotation.w * sample.Rotation.w);
            float error = MathF.Abs(1.0f - norm);
            if (error > maxNormError) {
                maxNormError = error;
            }
            if (error > 1e-2f) {
                pma.NonUnitRotationCount++;
            }
            if (MathF.Abs(sample.AuxRotation.x - 1.0f) > 1e-3f ||
                MathF.Abs(sample.AuxRotation.y) > 1e-3f ||
                MathF.Abs(sample.AuxRotation.z) > 1e-3f ||
                MathF.Abs(sample.AuxRotation.w) > 1e-3f) {
                pma.NonIdentityAuxCount++;
            }
        }
        pma.MaxRotationNormError = maxNormError;

        // Trailing unknown block: 28 bytes * frames appended after declaredSize (flags & 0x0006).
        int tailLength = data.Length - (int)Math.Min(pma.DeclaredFileSize, (uint)data.Length);
        if (pma.DeclaredFileSize > data.Length) {
            pma.Warnings.Add($"declared size {pma.DeclaredFileSize} exceeds file length {data.Length}");
        } else if (tailLength > 0) {
            pma.TailBytes = new byte[tailLength];
            Array.Copy(data, (int)pma.DeclaredFileSize, pma.TailBytes, 0, tailLength);
            if (tailLength % pma.Frames == 0) {
                pma.TailBytesPerFrame = tailLength / pma.Frames;
            } else {
                pma.Warnings.Add($"trailing block of {tailLength} bytes is not a whole number of {pma.Frames}-frame records");
            }
        }

        return pma;
    }

    static float[] BuildFrameStartTimes(float[] frameTimes, int frames) {
        var times = new float[frames];
        float accumulated = 0.0f;
        for (int frame = 0; frame < frames; frame++) {
            times[frame] = accumulated;
            accumulated += frame < frameTimes.Length ? frameTimes[frame] : ShippedFrameTime;
        }
        return times;
    }

    static bool IsFinite(Ets2PmaSample sample) =>
        float.IsFinite(sample.Rotation.x) && float.IsFinite(sample.Rotation.y) &&
        float.IsFinite(sample.Rotation.z) && float.IsFinite(sample.Rotation.w) &&
        float.IsFinite(sample.AuxRotation.x) && float.IsFinite(sample.AuxRotation.y) &&
        float.IsFinite(sample.AuxRotation.z) && float.IsFinite(sample.AuxRotation.w) &&
        float.IsFinite(sample.Position.x) && float.IsFinite(sample.Position.y) && float.IsFinite(sample.Position.z) &&
        float.IsFinite(sample.Scale.x) && float.IsFinite(sample.Scale.y) && float.IsFinite(sample.Scale.z);

    static Vec4 ReadVec4(byte[] data, long offset) => new(
        BitConverter.ToSingle(data, (int)offset),
        BitConverter.ToSingle(data, (int)offset + 4),
        BitConverter.ToSingle(data, (int)offset + 8),
        BitConverter.ToSingle(data, (int)offset + 12));

    static Vec3 ReadVec3(byte[] data, long offset) => new(
        BitConverter.ToSingle(data, (int)offset),
        BitConverter.ToSingle(data, (int)offset + 4),
        BitConverter.ToSingle(data, (int)offset + 8));

    static Vec4 Slerp(Vec4 a, Vec4 b, float blend) {
        // Raw storage order is (w, x, y, z) in the x/y/z/w slots.
        float dot = a.x * b.x + a.y * b.y + a.z * b.z + a.w * b.w;
        if (dot < 0.0f) {
            b = new Vec4(-b.x, -b.y, -b.z, -b.w);
            dot = -dot;
        }
        if (dot > 0.9995f) {
            return Lerp(a, b, blend);
        }
        float theta = MathF.Acos(Math.Clamp(dot, -1.0f, 1.0f));
        float sinTheta = MathF.Sin(theta);
        float weightA = MathF.Sin((1.0f - blend) * theta) / sinTheta;
        float weightB = MathF.Sin(blend * theta) / sinTheta;
        return new Vec4(
            a.x * weightA + b.x * weightB,
            a.y * weightA + b.y * weightB,
            a.z * weightA + b.z * weightB,
            a.w * weightA + b.w * weightB);
    }

    static Vec4 Lerp(Vec4 a, Vec4 b, float blend) => new(
        a.x + (b.x - a.x) * blend,
        a.y + (b.y - a.y) * blend,
        a.z + (b.z - a.z) * blend,
        a.w + (b.w - a.w) * blend);

    static Vec3 Lerp(Vec3 a, Vec3 b, float blend) => new(
        a.x + (b.x - a.x) * blend,
        a.y + (b.y - a.y) * blend,
        a.z + (b.z - a.z) * blend);

    public override string ToString() =>
        $"{Name}: frames={Frames} channels={ChannelCount} flags=0x{Flags:X4} " +
        $"duration={Duration:0.###}s tail={TailBytes.Length}B";
}
