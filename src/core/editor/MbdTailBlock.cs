using System;
using System.IO;
using System.Text;
using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver.Core.Editor;

/// <summary>
/// MBD 文件尾部 40 B 编辑器块（原版写方固定产物，位于节点数组之后、EOF 之前）。
///
/// 布局（2026-10-29 由原版保存的受控 A/B 实测，observed）：
/// <code>
/// +0x00  f32[3]  Run Map 起点（Place Start Position / S）
/// +0x0C  u8[12]  口令 "3d1t0rh34d3r"（leet 拼写 editorheader）
/// +0x18  f32[3]  编辑器相机世界坐标
/// +0x24  f32     俯视相机 top_camera 的缩放/高度参数（V7）；cameraY = V7×10250−250
/// </code>
/// 本类型只做"拆字段/合回 raw"，不参与几何；保存策略默认 raw 原样写回。
/// </summary>
public sealed class MbdTailBlock {
    public const int Size = 40;
    public const int MarkerOffset = 12;
    public const int MarkerLength = 12;
    public const int CameraOffset = 24;
    public const string MarkerText = "3d1t0rh34d3r";

    /// <summary>原版 top_camera 的缩放/高度换算常量：cameraY = V7 × 10250 − 250（反汇编 0x501FD0，15/15 地图验证）。</summary>
    public const float CameraParamScale = 10250f;

    /// <summary>cameraY = V7 × 10250 − 250 中的偏移。</summary>
    public const float CameraParamOffset = -250f;

    /// <summary>由相机世界高度反推 V7（原版公式，无钳制）。</summary>
    public static float DeriveCameraParam(float cameraY) =>
        (cameraY - CameraParamOffset) / CameraParamScale;

    /// <summary>由 V7 反推相机世界高度（原版公式）。</summary>
    public static float CameraHeightForParam(float cameraParam) =>
        cameraParam * CameraParamScale + CameraParamOffset;

    /// <summary>编辑器写入用：由高度反推并钳制到原版允许范围（上限 1.0；下限未取证，取 0）。</summary>
    public static float DeriveCameraParamClamped(float cameraY) =>
        Math.Clamp(DeriveCameraParam(cameraY), 0f, 1f);

    readonly byte[] _raw;

    MbdTailBlock(byte[] raw) {
        if (raw.Length != Size) {
            throw new ArgumentException($"MBD 尾块必须 {Size} B，实际 {raw.Length} B", nameof(raw));
        }
        _raw = raw;
    }

    /// <summary>完整 40 B 原始字节（副本）。</summary>
    public byte[] ToBytes() => (byte[])_raw.Clone();

    /// <summary>原始字节的只读视图。</summary>
    public ReadOnlySpan<byte> Raw => _raw;

    public static MbdTailBlock FromBytes(ReadOnlySpan<byte> raw) {
        if (raw.Length != Size) {
            throw new InvalidDataException($"MBD 尾块必须 {Size} B，实际 {raw.Length} B");
        }
        return new MbdTailBlock(raw.ToArray());
    }

    /// <summary>从 MbdFile 的 raw 尾块构造；null 时返回 null（旧文件无尾块）。</summary>
    public static MbdTailBlock? FromMbd(MbdFile mbd) =>
        mbd.editorTail is { Length: Size } raw ? new MbdTailBlock((byte[])raw.Clone()) : null;

    /// <summary>创建原版形状的默认尾块（用于"新建地图"；口令固定，字段初值由调用方给）。</summary>
    public static MbdTailBlock CreateDefault(Vec3 runMapStart, Vec3 camera, float cameraParam) {
        var raw = new byte[Size];
        WriteVec3(raw, 0, runMapStart);
        Encoding.ASCII.GetBytes(MarkerText, 0, MarkerLength, raw, MarkerOffset);
        WriteVec3(raw, CameraOffset, camera);
        BitConverter.TryWriteBytes(raw.AsSpan(CameraOffset + 12, 4), cameraParam);
        return new MbdTailBlock(raw);
    }

    public Vec3 RunMapStart => new(
        BitConverter.ToSingle(_raw, 0),
        BitConverter.ToSingle(_raw, 4),
        BitConverter.ToSingle(_raw, 8));

    public Vec3 EditorCamera => new(
        BitConverter.ToSingle(_raw, CameraOffset),
        BitConverter.ToSingle(_raw, CameraOffset + 4),
        BitConverter.ToSingle(_raw, CameraOffset + 8));

    /// <summary>V7：原版 top_camera 的缩放/高度参数；与相机 Y 的关系见 <see cref="CameraHeightForParam"/>。</summary>
    public float CameraParam => BitConverter.ToSingle(_raw, CameraOffset + 12);

    public string Marker => Encoding.ASCII.GetString(_raw, MarkerOffset, MarkerLength);

    public bool HasValidMarker => Marker == MarkerText;

    public MbdTailBlock WithRunMapStart(Vec3 value) {
        var raw = (byte[])_raw.Clone();
        WriteVec3(raw, 0, value);
        return new MbdTailBlock(raw);
    }

    /// <summary>修改编辑器相机位置；V7 原样保留（语义未取证前不得臆改）。</summary>
    public MbdTailBlock WithEditorCamera(Vec3 value) {
        var raw = (byte[])_raw.Clone();
        WriteVec3(raw, CameraOffset, value);
        return new MbdTailBlock(raw);
    }

    /// <summary>修改编辑器相机位置并按原版公式重算 V7（保存编辑器相机状态时使用）。</summary>
    public MbdTailBlock WithEditorCameraAndDerivedParam(Vec3 value) {
        var raw = (byte[])_raw.Clone();
        WriteVec3(raw, CameraOffset, value);
        BitConverter.TryWriteBytes(raw.AsSpan(CameraOffset + 12, 4), DeriveCameraParamClamped(value.y));
        return new MbdTailBlock(raw);
    }

    /// <summary>仅在明确知道 V7 含义后使用（例如后续 A/B 或反汇编结论）。</summary>
    public MbdTailBlock WithCameraParam(float value) {
        var raw = (byte[])_raw.Clone();
        BitConverter.TryWriteBytes(raw.AsSpan(CameraOffset + 12, 4), value);
        return new MbdTailBlock(raw);
    }

    static void WriteVec3(byte[] raw, int offset, Vec3 value) {
        BitConverter.TryWriteBytes(raw.AsSpan(offset, 4), value.x);
        BitConverter.TryWriteBytes(raw.AsSpan(offset + 4, 4), value.y);
        BitConverter.TryWriteBytes(raw.AsSpan(offset + 8, 4), value.z);
    }

    public override string ToString() =>
        $"Tail(start={RunMapStart.x:F3},{RunMapStart.y:F3},{RunMapStart.z:F3} " +
        $"camera={EditorCamera.x:F3},{EditorCamera.y:F3},{EditorCamera.z:F3} " +
        $"v7={CameraParam:F6} marker={(HasValidMarker ? "ok" : Marker)})";
}
