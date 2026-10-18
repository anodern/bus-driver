using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using BusDriver.Core;

namespace BusDriver.Core.fs;

/// <summary>
/// A parsed <c>.tobj</c> texture object.
///
/// <para>The record is a small binary header followed by 1 (2D) or 6 (cube) ASCII texture paths.
/// Layout (verified on all 350 shipped files): magic <c>0x70B10A01</c> at 0, type at 24
/// (2 = 2D, 5 = cube), sampler state at 26..32, first record at 40
/// (<c>uint32 length, uint32 reserved, path</c>); subsequent records repeat
/// <c>uint32 length, uint32 reserved, path</c>.</para>
///
/// <para>Cube faces are the six paths in stored order. The shipped
/// <c>vehicle_reflection</c>/<c>water_reflection</c>/<c>generic_reflection</c> tobjs reference
/// <c>generic_s/t/b.dds</c> placeholder faces because the original engine bakes those cubes at
/// runtime from the sky/reflection boxes.</para>
/// </summary>
public class TobjFile {
    public string tobjPath;
    public uint commonHead;
    public byte bias;
    /// <summary>2 = 2D texture, 5 = cube map (other values are not used by the shipped data).</summary>
    public byte type;
    public byte filterMag;
    public byte filterMin;
    public byte filterMip;
    public byte addrU;
    public byte addrV;
    public byte addrW;
    /// <summary>Length in bytes of the first path record.</summary>
    public uint length;
    /// <summary>First path (kept for backwards compatibility).</summary>
    public string path = "";
    /// <summary>All texture paths: 1 for a 2D tobj, 6 for a cube tobj.</summary>
    public string[] Paths = [];
    /// <summary>Decoded DDS faces in the same order as <see cref="Paths"/>.</summary>
    public DdsImageData?[] FaceImages = [];

    /// <summary>True when this is a 6-face cube texture object.</summary>
    public bool IsCube => type == 5;

    /// <summary>First decoded face (2D textures) — legacy accessor used by the old material pipeline.</summary>
    public DdsImageData? ImageData => FaceImages.Length > 0 ? FaceImages[0] : null;

    /// <summary>Decoded DDS cache keyed by texture path; the three environment cubes share faces.</summary>
    static readonly Dictionary<string, DdsImageData?> DdsCache = [];

    /// <param name="loadImages">When false, only the header/path records are parsed (no DDS decoding).</param>
    public TobjFile(string path, bool loadImages = true) {
        tobjPath = GamePaths.NormalizeRelativePath(path);
        try {
            using var br = FsIO.OpenBinaryReader(tobjPath);
            Read(br, loadImages);
        } catch (FileNotFoundException e) {
            CoreLog.Warn($"[fs] Unable to open file for reading. ({tobjPath}) |{e.Message}");
        } catch (Exception e) {
            CoreLog.Error($"[tobj] Can not open '{tobjPath}' |{e.Message}");
        }
    }

    void Read(BinaryReader br, bool loadImages) {
        long fileLength = br.BaseStream.Length;
        commonHead = br.ReadUInt32();
        br.BaseStream.Seek(18, SeekOrigin.Current);
        bias = br.ReadByte();
        br.ReadByte();
        type = br.ReadByte();
        br.ReadByte();
        filterMag = br.ReadByte();
        filterMin = br.ReadByte();
        filterMip = br.ReadByte();
        br.ReadByte();
        addrU = br.ReadByte();
        addrV = br.ReadByte();
        addrW = br.ReadByte();
        br.ReadByte();
        br.BaseStream.Seek(4, SeekOrigin.Current);
        br.ReadByte();
        br.ReadByte();
        length = br.ReadUInt32();
        br.ReadUInt32();

        var paths = new List<string>(IsCube ? 6 : 1);
        uint recordLength = length;
        while (paths.Count < 16) {
            long remaining = fileLength - br.BaseStream.Position;
            if (recordLength == 0 || recordLength > remaining) {
                break;
            }
            string facePath = Encoding.ASCII.GetString(br.ReadBytes((int)recordLength)).Replace("\0", "");
            paths.Add(facePath);
            if (paths.Count == 1) {
                path = facePath;
            }
            // Peek the next record header (uint32 length + uint32 reserved).
            if (fileLength - br.BaseStream.Position < 8) {
                break;
            }
            recordLength = br.ReadUInt32();
            br.ReadUInt32();
        }

        Paths = [.. paths];
        FaceImages = new DdsImageData?[Paths.Length];
        if (!loadImages) {
            return;
        }
        for (int i = 0; i < Paths.Length; i++) {
            FaceImages[i] = LoadImageData(Paths[i]);
        }
    }

    DdsImageData? LoadImageData(string rawPath) {
        if (string.IsNullOrEmpty(rawPath)) {
            CoreLog.Warn($"空纹理路径:tobj({tobjPath})");
            return null;
        }

        string texPath = GamePaths.NormalizeRelativePath(rawPath);
        if (texPath.IndexOf('/') < 0) {
            string tobjDir = tobjPath.Contains('/') ? tobjPath[..(tobjPath.LastIndexOf('/') + 1)] : "";
            texPath = GamePaths.NormalizeRelativePath(tobjDir + rawPath);
        }
        if (DdsCache.TryGetValue(texPath, out DdsImageData? cached)) {
            return cached;
        }

        DdsImageData? image = null;
        try {
            image = new DdsFile(texPath).Image;
        } catch (Exception e) {
            CoreLog.Error($"DDS({texPath})读取错误:{e}");
        }
        DdsCache[texPath] = image;
        return image;
    }
}
