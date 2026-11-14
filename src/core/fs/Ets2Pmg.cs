using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BusDriver.Core;
using BusDriver.Core.Vfs;

namespace BusDriver.Core.fs;

/// <summary>
/// Bounding volume stored in a PMG header / mesh record: an oriented box described by its centre,
/// diagonal size and two additional coordinate-system vectors.
/// </summary>
public sealed class Ets2PmgBound {
    public Vec3 Center;
    public float DiagonalSize;
    public Vec3 Coord1;
    public Vec3 Coord2;

    public bool IsFinite =>
        float.IsFinite(Center.x) && float.IsFinite(Center.y) && float.IsFinite(Center.z) &&
        float.IsFinite(DiagonalSize) &&
        float.IsFinite(Coord1.x) && float.IsFinite(Coord1.y) && float.IsFinite(Coord1.z) &&
        float.IsFinite(Coord2.x) && float.IsFinite(Coord2.y) && float.IsFinite(Coord2.z);

    public override string ToString() =>
        $"center=({Center.x:0.###},{Center.y:0.###},{Center.z:0.###}) diag={DiagonalSize:0.###}";
}

/// <summary>
/// One bone of an ETS2 1.50+ PMG (200-byte record). The layout is identical to the classic
/// (<c>PmgFile.Bone</c>) record: name token, local transform, its inverse, then the decomposed
/// stretch / rotation / translation / scale.
/// </summary>
public sealed class Ets2PmgBone {
    public Token Name;
    public float[,] Transform = new float[4, 4];
    public float[,] TransformReversed = new float[4, 4];
    public Vec4 Stretch;
    public Vec4 Rotation;
    public Vec3 Translation;
    public Vec3 Scale;
    public float SignOfDeterminantOfMatrix;

    /// <summary>Index of the parent bone, 0xFF for the root.</summary>
    public byte Parent;
}

/// <summary>
/// One draw group of an ETS2 1.50+ PMG (24-byte record): the range of meshes it covers and the
/// range of locators attached to it. Groups are the unit the PMD variant/visibility table masks.
/// </summary>
public sealed class Ets2PmgGroup {
    public Token Name;
    public int MeshCount;
    public int MeshId;
    public int LocatorCount;
    public int LocatorId;

    public bool ContainsMesh(int meshIndex) => meshIndex >= MeshId && meshIndex < MeshId + MeshCount;
}

/// <summary>
/// One attachment point of an ETS2 1.50+ PMG (44-byte record). The full name lives in the PMG
/// name block and may be empty (wheels, interior mounts use e.g. <c>wheel.particles</c>,
/// <c>interior</c>, <c>wheel_f_0_0</c>).
/// </summary>
public sealed class Ets2PmgLocator {
    public Token Name;
    public Vec3 Position;
    /// <summary>Uniform scale, normally 1.0.</summary>
    public float Scale;
    /// <summary>
    /// Raw rotation as stored in the file: <b>(w, x, y, z)</b> in <see cref="Vec4"/>'s
    /// <c>x/y/z/w</c> slots (i.e. <c>Rotation.x</c> is the scalar part). Use
    /// <see cref="RotationXyzw"/> for the conventional <c>(x, y, z, w)</c> order.
    /// </summary>
    public Vec4 Rotation;
    /// <summary>Rotation in conventional <c>(x, y, z, w)</c> order.</summary>
    public Vec4 RotationXyzw => new(Rotation.y, Rotation.z, Rotation.w, Rotation.x);
    /// <summary>Offset of the name in the PMG name block, or -1 when the locator has no name.</summary>
    public int NameOffset;
    /// <summary>Full locator name resolved from the name block ("" when absent).</summary>
    public string FullName = "";

    public override string ToString() => FullName.Length > 0 ? FullName : $"locator(NameOffset={NameOffset})";
}

/// <summary>
/// One mesh of an ETS2 1.50+ PMG. Unlike the classic format, every vertex attribute
/// (position, normal, colour, tangent, bone indices/weights, UV sets) is <b>interleaved</b> in a
/// single vertex stream with its own stride, and each attribute's location is an absolute file
/// offset stored in the 100-byte mesh record. <see cref="Ets2Pmg"/> decodes the stream into
/// per-attribute arrays.
/// </summary>
public sealed class Ets2PmgMesh {
    public int Index;
    /// <summary>Draw index count (the record stores an index <b>count</b>, not a triangle count).</summary>
    public int IndexCount;
    public int VertexCount;
    /// <summary>Raw format/flags word from the mesh record (semantics still unknown; exposed raw).</summary>
    public uint FormatFlags;
    /// <summary>Raw look hint from the mesh record (matches the PMD look index on the samples).</summary>
    public uint LookHint;
    public int MaterialIndex;
    public Ets2PmgBound Bound;
    public int VertexStride;
    /// <summary>Absolute file offsets read from the record; -1 means the attribute is absent.</summary>
    public int PositionOffset, NormalOffset, UvOffset, ColorOffset, UnusedOffset, TangentOffset, BoneIndicesOffset, BoneWeightsOffset, TriangleOffset;

    public Vec3[] Positions = Array.Empty<Vec3>();
    public Vec3[] Normals = Array.Empty<Vec3>();
    public Vec2[] Uvs = Array.Empty<Vec2>();
    public uint[] Colors = Array.Empty<uint>();
    public Vec4[] Tangents = Array.Empty<Vec4>();
    /// <summary>Second and third UV sets, present on some materials (interpretation unconfirmed).</summary>
    public Vec2[] Uv2 = Array.Empty<Vec2>();
    public Vec2[] Uv3 = Array.Empty<Vec2>();
    /// <summary>Four bone indices per vertex (byte-quantised, 0xFF = unused), empty when unskinned.</summary>
    public byte[] BoneIndices = Array.Empty<byte>();
    /// <summary>Four bone weights per vertex (byte-quantised, sum ≈ 255), empty when unskinned.</summary>
    public byte[] BoneWeights = Array.Empty<byte>();
    /// <summary>Triangle list as u16 indices.</summary>
    public ushort[] Indices = Array.Empty<ushort>();

    public int TriangleCount => IndexCount / 3;
    public bool HasUvs => Uvs.Length > 0;
    public bool HasTangents => Tangents.Length > 0;
    public bool HasColors => Colors.Length > 0;
    public bool IsSkinned => BoneIndices.Length > 0;

    /// <summary>Computes the axis-aligned box of <see cref="Positions"/>.</summary>
    public (Vec3 Min, Vec3 Max) ComputePositionBounds() {
        var min = new Vec3(float.MaxValue, float.MaxValue, float.MaxValue);
        var max = new Vec3(float.MinValue, float.MinValue, float.MinValue);
        foreach (Vec3 p in Positions) {
            min.x = MathF.Min(min.x, p.x);
            min.y = MathF.Min(min.y, p.y);
            min.z = MathF.Min(min.z, p.z);
            max.x = MathF.Max(max.x, p.x);
            max.y = MathF.Max(max.y, p.y);
            max.z = MathF.Max(max.z, p.z);
        }
        return (min, max);
    }

    public override string ToString() =>
        $"mesh[{Index}] verts={VertexCount} indices={IndexCount} tris={TriangleCount} stride={VertexStride} material={MaterialIndex}";
}

/// <summary>
/// Decoded ETS2 (1.50+) <c>.pmg</c> model container — the successor of the classic PMG read by
/// <see cref="PmgFile"/>. File magic is the little-endian u32 <c>0x506D6715</c> ("Pmg" with a
/// 0x15 format byte), the header is 112 bytes and all sections are addressed by absolute file
/// offsets. The vertex stream is interleaved: each attribute of a mesh is located by its own
/// absolute offset inside the vertex block and advances by the mesh's stride.
/// </summary>
public sealed class Ets2Pmg {
    /// <summary>Little-endian magic of an ETS2 1.50+ PMG (<c>"Pmg"</c> followed by format 0x15).</summary>
    public const uint Magic = 0x506D6715;

    public const int HeaderSize = 112;
    public const int BoneSize = 200;
    public const int GroupSize = 24;
    public const int LocatorSize = 44;
    public const int MeshRecordSize = 100;

    /// <summary>Magic read from the file (equal to <see cref="Magic"/> on a valid PMG v0x15).</summary>
    public uint MagicNumber;
    /// <summary>Format byte, 0x15 on every ETS2 1.50+ model.</summary>
    public byte FormatVersion;

    public string Name = "";
    public int MeshCount;
    public int GroupCount;
    public int BoneCount;
    /// <summary>Header word 4: 0 on static models, 4 on every skinned model (max bone influences).</summary>
    public uint MaxBoneInfluencesField;
    public int LocatorCount;
    /// <summary>Unknown header words (0 on static models, nonzero on skinned ones; exposed raw).</summary>
    public uint UnknownHeaderWord0;
    public uint UnknownHeaderWord1;

    public Ets2PmgBound Bound = new();

    public int BoneOffset, GroupOffset, LocatorOffset, MeshOffset;
    public int LocatorNameOffset, LocatorNameSize;
    public int VertexOffset, VertexSize;
    public int TriangleOffset, TriangleSize;

    public Ets2PmgBone[] Bones = Array.Empty<Ets2PmgBone>();
    public Ets2PmgGroup[] Groups = Array.Empty<Ets2PmgGroup>();
    public Ets2PmgLocator[] Locators = Array.Empty<Ets2PmgLocator>();
    public Ets2PmgMesh[] Meshes = Array.Empty<Ets2PmgMesh>();
    /// <summary>Raw NUL-separated locator-name block (empty when the file has no names).</summary>
    public byte[] LocatorNameBlock = Array.Empty<byte>();

    private readonly List<string> _problems = new();

    /// <summary>Non-fatal structural problems found while decoding (empty on every shipped model).</summary>
    public IReadOnlyList<string> Problems => _problems;

    public int TotalVertices {
        get {
            int total = 0;
            foreach (Ets2PmgMesh mesh in Meshes) {
                total += mesh.VertexCount;
            }
            return total;
        }
    }

    public int TotalIndices {
        get {
            int total = 0;
            foreach (Ets2PmgMesh mesh in Meshes) {
                total += mesh.IndexCount;
            }
            return total;
        }
    }

    public int TotalTriangles => TotalIndices / 3;

    /// <summary>Locator lookup by full name (case-insensitive).</summary>
    public Ets2PmgLocator? FindLocator(string name) {
        foreach (Ets2PmgLocator locator in Locators) {
            if (string.Equals(locator.FullName, name, StringComparison.OrdinalIgnoreCase)) {
                return locator;
            }
        }
        return null;
    }

    /// <summary>Reads and decodes a PMG through the mounted VFS (game-relative path, no leading slash).</summary>
    public static Ets2Pmg Load(IVirtualFileSystem vfs, string gamePath) {
        if (!TryLoad(vfs, gamePath, out Ets2Pmg? pmg, out string error)) {
            throw new InvalidDataException(error);
        }
        return pmg!;
    }

    /// <summary>Reads and decodes a PMG; returns false with a message instead of throwing.</summary>
    public static bool TryLoad(IVirtualFileSystem vfs, string gamePath, out Ets2Pmg? pmg, out string error) {
        pmg = null;
        if (!Ets2ModelIo.TryReadAll(vfs, gamePath, out byte[] data, out error)) {
            return false;
        }
        try {
            pmg = Parse(data, gamePath);
            return true;
        } catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or ArgumentException) {
            error = $"{gamePath}: {ex.Message}";
            return false;
        }
    }

    /// <summary>Decodes a PMG from raw bytes. Throws <see cref="InvalidDataException"/> on a bad header.</summary>
    public static Ets2Pmg Parse(byte[] data, string name = "") {
        var pmg = new Ets2Pmg { Name = name };
        pmg.Decode(data);
        return pmg;
    }

    private void Decode(byte[] data) {
        if (data.Length < HeaderSize) {
            throw new InvalidDataException($"PMG too small: {data.Length} bytes");
        }

        using var stream = new MemoryStream(data, writable: false);
        using var br = new BinaryReader(stream, Encoding.ASCII, leaveOpen: true);

        MagicNumber = br.ReadUInt32();
        if (MagicNumber != Magic) {
            throw new InvalidDataException($"bad PMG magic 0x{MagicNumber:X8} (expected 0x{Magic:X8})");
        }
        FormatVersion = (byte)(MagicNumber & 0xFF);

        MeshCount = br.ReadInt32();
        GroupCount = br.ReadInt32();
        BoneCount = br.ReadInt32();
        MaxBoneInfluencesField = br.ReadUInt32();
        LocatorCount = br.ReadInt32();
        UnknownHeaderWord0 = br.ReadUInt32();
        UnknownHeaderWord1 = br.ReadUInt32();

        Bound = new Ets2PmgBound {
            Center = Util.ReadVector3(br),
            DiagonalSize = br.ReadSingle(),
            Coord1 = Util.ReadVector3(br),
            Coord2 = Util.ReadVector3(br),
        };

        BoneOffset = br.ReadInt32();
        GroupOffset = br.ReadInt32();
        LocatorOffset = br.ReadInt32();
        MeshOffset = br.ReadInt32();
        LocatorNameOffset = br.ReadInt32();
        LocatorNameSize = br.ReadInt32();
        VertexOffset = br.ReadInt32();
        VertexSize = br.ReadInt32();
        TriangleOffset = br.ReadInt32();
        TriangleSize = br.ReadInt32();

        ValidateHeader(data.Length);
        DecodeBones(br, data.Length);
        DecodeGroups(br, data.Length);
        DecodeLocators(br, data.Length);
        DecodeMeshes(br, data.Length);
    }

    private void ValidateHeader(int length) {
        if (MeshCount < 0 || GroupCount < 0 || BoneCount < 0 || LocatorCount < 0) {
            throw new InvalidDataException("negative section count in PMG header");
        }
        if (VertexOffset < 0 || VertexOffset + VertexSize > length) {
            _problems.Add($"vertex block out of range ({VertexOffset}+{VertexSize} > {length})");
        }
        if (TriangleOffset < 0 || TriangleOffset + TriangleSize > length) {
            _problems.Add($"triangle block out of range ({TriangleOffset}+{TriangleSize} > {length})");
        }
        if (MeshOffset < 0 || MeshOffset + (long)MeshCount * MeshRecordSize > length) {
            _problems.Add($"mesh record table out of range ({MeshOffset}+{MeshCount}*100 > {length})");
        }
        if (!Bound.IsFinite) {
            _problems.Add("header bounds are not finite");
        }
    }

    private void DecodeBones(BinaryReader br, int length) {
        if (BoneCount == 0) {
            return;
        }
        if (BoneOffset < 0 || BoneOffset + (long)BoneCount * BoneSize > length) {
            _problems.Add($"bone block out of range ({BoneOffset}+{BoneCount}*200)");
            return;
        }
        br.BaseStream.Seek(BoneOffset, SeekOrigin.Begin);
        Bones = new Ets2PmgBone[BoneCount];
        for (int i = 0; i < BoneCount; i++) {
            var bone = new Ets2PmgBone { Name = new Token(br) };
            for (int r = 0; r < 4; r++) {
                for (int c = 0; c < 4; c++) {
                    bone.Transform[r, c] = br.ReadSingle();
                }
            }
            for (int r = 0; r < 4; r++) {
                for (int c = 0; c < 4; c++) {
                    bone.TransformReversed[r, c] = br.ReadSingle();
                }
            }
            bone.Stretch = Util.ReadVector4(br);
            bone.Rotation = Util.ReadVector4(br);
            bone.Translation = Util.ReadVector3(br);
            bone.Scale = Util.ReadVector3(br);
            bone.SignOfDeterminantOfMatrix = br.ReadSingle();
            bone.Parent = br.ReadByte();
            br.ReadBytes(3); // padding
            Bones[i] = bone;
        }
    }

    private void DecodeGroups(BinaryReader br, int length) {
        if (GroupCount == 0) {
            return;
        }
        if (GroupOffset < 0 || GroupOffset + (long)GroupCount * GroupSize > length) {
            _problems.Add($"group block out of range ({GroupOffset}+{GroupCount}*24)");
            return;
        }
        br.BaseStream.Seek(GroupOffset, SeekOrigin.Begin);
        Groups = new Ets2PmgGroup[GroupCount];
        for (int i = 0; i < GroupCount; i++) {
            Groups[i] = new Ets2PmgGroup {
                Name = new Token(br),
                MeshCount = br.ReadInt32(),
                MeshId = br.ReadInt32(),
                LocatorCount = br.ReadInt32(),
                LocatorId = br.ReadInt32(),
            };
        }
    }

    private void DecodeLocators(BinaryReader br, int length) {
        if (LocatorNameSize > 0 && LocatorNameOffset >= 0 && LocatorNameOffset + LocatorNameSize <= length) {
            br.BaseStream.Seek(LocatorNameOffset, SeekOrigin.Begin);
            LocatorNameBlock = br.ReadBytes(LocatorNameSize);
        } else if (LocatorNameSize != 0) {
            _problems.Add($"locator name block out of range ({LocatorNameOffset}+{LocatorNameSize})");
        }

        if (LocatorCount == 0) {
            return;
        }
        if (LocatorOffset < 0 || LocatorOffset + (long)LocatorCount * LocatorSize > length) {
            _problems.Add($"locator block out of range ({LocatorOffset}+{LocatorCount}*44)");
            return;
        }
        br.BaseStream.Seek(LocatorOffset, SeekOrigin.Begin);
        Locators = new Ets2PmgLocator[LocatorCount];
        for (int i = 0; i < LocatorCount; i++) {
            var locator = new Ets2PmgLocator {
                Name = new Token(br),
                Position = Util.ReadVector3(br),
                Scale = br.ReadSingle(),
                Rotation = Util.ReadVector4(br),
                NameOffset = br.ReadInt32(),
            };
            locator.FullName = ReadNameFromBlock(LocatorNameBlock, locator.NameOffset);
            Locators[i] = locator;
        }
    }

    private static string ReadNameFromBlock(byte[] block, int offset) {
        if (offset < 0 || offset >= block.Length) {
            return "";
        }
        int end = offset;
        while (end < block.Length && block[end] != 0) {
            end++;
        }
        return Encoding.ASCII.GetString(block, offset, end - offset);
    }

    private void DecodeMeshes(BinaryReader br, int length) {
        if (MeshCount == 0) {
            return;
        }
        if (MeshOffset < 0 || MeshOffset + (long)MeshCount * MeshRecordSize > length) {
            return;
        }

        br.BaseStream.Seek(MeshOffset, SeekOrigin.Begin);
        Meshes = new Ets2PmgMesh[MeshCount];
        for (int i = 0; i < MeshCount; i++) {
            var mesh = new Ets2PmgMesh { Index = i };
            mesh.IndexCount = br.ReadInt32();
            mesh.VertexCount = br.ReadInt32();
            mesh.FormatFlags = br.ReadUInt32();
            mesh.LookHint = br.ReadUInt32();
            mesh.MaterialIndex = br.ReadInt32();
            mesh.Bound = new Ets2PmgBound {
                Center = Util.ReadVector3(br),
                DiagonalSize = br.ReadSingle(),
                Coord1 = Util.ReadVector3(br),
                Coord2 = Util.ReadVector3(br),
            };
            mesh.VertexStride = br.ReadInt32();
            mesh.PositionOffset = br.ReadInt32();
            mesh.NormalOffset = br.ReadInt32();
            mesh.UvOffset = br.ReadInt32();
            mesh.ColorOffset = br.ReadInt32();
            mesh.UnusedOffset = br.ReadInt32();
            mesh.TangentOffset = br.ReadInt32();
            mesh.BoneIndicesOffset = br.ReadInt32();
            mesh.BoneWeightsOffset = br.ReadInt32();
            mesh.TriangleOffset = br.ReadInt32();
            Meshes[i] = mesh;
        }

        // Record table is fully read; decode the vertex/triangle payloads.
        foreach (Ets2PmgMesh mesh in Meshes) {
            DecodeMeshPayload(br, mesh, length);
        }
    }

    private void DecodeMeshPayload(BinaryReader br, Ets2PmgMesh mesh, int length) {
        if (mesh.IndexCount < 0 || mesh.VertexCount < 0) {
            _problems.Add($"mesh[{mesh.Index}]: negative count");
            return;
        }
        if (mesh.IndexCount % 3 != 0) {
            _problems.Add($"mesh[{mesh.Index}]: index count {mesh.IndexCount} is not a multiple of 3");
        }
        if (mesh.VertexCount == 0) {
            return;
        }
        int stride = mesh.VertexStride;
        if (stride <= 0 || stride % 4 != 0) {
            _problems.Add($"mesh[{mesh.Index}]: bad vertex stride {stride}");
            return;
        }
        if (mesh.PositionOffset < 0) {
            _problems.Add($"mesh[{mesh.Index}]: no position attribute");
            return;
        }
        long vertexEnd = (long)mesh.PositionOffset + (long)mesh.VertexCount * stride;
        if (vertexEnd > length) {
            _problems.Add($"mesh[{mesh.Index}]: vertex data out of range ({vertexEnd} > {length})");
            return;
        }

        // Attribute extents (relative to the vertex base) drive both the per-attribute reads and the
        // detection of the trailing extra UV sets.
        int GetRel(int absolute) => absolute < 0 ? -1 : absolute - mesh.PositionOffset;

        mesh.Positions = new Vec3[mesh.VertexCount];
        mesh.Normals = mesh.NormalOffset >= 0 ? new Vec3[mesh.VertexCount] : Array.Empty<Vec3>();
        mesh.Uvs = mesh.UvOffset >= 0 ? new Vec2[mesh.VertexCount] : Array.Empty<Vec2>();
        mesh.Colors = mesh.ColorOffset >= 0 ? new uint[mesh.VertexCount] : Array.Empty<uint>();
        mesh.Tangents = mesh.TangentOffset >= 0 ? new Vec4[mesh.VertexCount] : Array.Empty<Vec4>();
        mesh.BoneIndices = mesh.BoneIndicesOffset >= 0 ? new byte[mesh.VertexCount * 4] : Array.Empty<byte>();
        mesh.BoneWeights = mesh.BoneWeightsOffset >= 0 ? new byte[mesh.VertexCount * 4] : Array.Empty<byte>();

        int relNormal = GetRel(mesh.NormalOffset);
        int relUv = GetRel(mesh.UvOffset);
        int relColor = GetRel(mesh.ColorOffset);
        int relTangent = GetRel(mesh.TangentOffset);
        int relBoneIndices = GetRel(mesh.BoneIndicesOffset);
        int relBoneWeights = GetRel(mesh.BoneWeightsOffset);

        // Extra interleaved UV sets: after the last known attribute, every remaining whole 8-byte
        // slot that is not claimed by another attribute is one more Vec2 UV set (verified on the
        // shipped models: stride 44/52 carry uv2, stride 68/76 carry uv2+uv3).
        var occupied = new List<(int Offset, int Size)>();
        void Occupy(int rel, int size) {
            if (rel >= 0 && rel + size <= stride) {
                occupied.Add((rel, size));
            }
        }
        Occupy(0, 12);
        Occupy(relNormal, 12);
        Occupy(relColor, 4);
        Occupy(relUv, 8);
        Occupy(relTangent, 16);
        Occupy(relBoneIndices, 4);
        Occupy(relBoneWeights, 4);

        int cursor = 0;
        foreach ((int offset, int size) in occupied) {
            cursor = Math.Max(cursor, offset + size);
        }
        var extraUvs = new List<int>();
        while (cursor + 8 <= stride) {
            bool collides = false;
            foreach ((int offset, int size) in occupied) {
                if (cursor < offset + size && offset < cursor + 8) {
                    collides = true;
                    break;
                }
            }
            if (collides) {
                break;
            }
            extraUvs.Add(cursor);
            cursor += 8;
        }
        mesh.Uv2 = extraUvs.Count > 0 ? new Vec2[mesh.VertexCount] : Array.Empty<Vec2>();
        mesh.Uv3 = extraUvs.Count > 1 ? new Vec2[mesh.VertexCount] : Array.Empty<Vec2>();

        br.BaseStream.Seek(mesh.PositionOffset, SeekOrigin.Begin);
        for (int i = 0; i < mesh.VertexCount; i++) {
            mesh.Positions[i] = Util.ReadVector3(br);
            if (mesh.Normals.Length > 0) {
                br.BaseStream.Seek(mesh.PositionOffset + (long)i * stride + relNormal, SeekOrigin.Begin);
                mesh.Normals[i] = Util.ReadVector3(br);
            }
            if (mesh.Colors.Length > 0) {
                br.BaseStream.Seek(mesh.PositionOffset + (long)i * stride + relColor, SeekOrigin.Begin);
                mesh.Colors[i] = br.ReadUInt32();
            }
            if (mesh.Uvs.Length > 0) {
                br.BaseStream.Seek(mesh.PositionOffset + (long)i * stride + relUv, SeekOrigin.Begin);
                mesh.Uvs[i] = Util.ReadVector2(br);
            }
            if (mesh.Tangents.Length > 0) {
                br.BaseStream.Seek(mesh.PositionOffset + (long)i * stride + relTangent, SeekOrigin.Begin);
                mesh.Tangents[i] = Util.ReadVector4(br);
            }
            if (mesh.BoneIndices.Length > 0) {
                br.BaseStream.Seek(mesh.PositionOffset + (long)i * stride + relBoneIndices, SeekOrigin.Begin);
                mesh.BoneIndices[i * 4 + 0] = br.ReadByte();
                mesh.BoneIndices[i * 4 + 1] = br.ReadByte();
                mesh.BoneIndices[i * 4 + 2] = br.ReadByte();
                mesh.BoneIndices[i * 4 + 3] = br.ReadByte();
            }
            if (mesh.BoneWeights.Length > 0) {
                br.BaseStream.Seek(mesh.PositionOffset + (long)i * stride + relBoneWeights, SeekOrigin.Begin);
                mesh.BoneWeights[i * 4 + 0] = br.ReadByte();
                mesh.BoneWeights[i * 4 + 1] = br.ReadByte();
                mesh.BoneWeights[i * 4 + 2] = br.ReadByte();
                mesh.BoneWeights[i * 4 + 3] = br.ReadByte();
            }
            for (int uv = 0; uv < 2 && uv < extraUvs.Count; uv++) {
                br.BaseStream.Seek(mesh.PositionOffset + (long)i * stride + extraUvs[uv], SeekOrigin.Begin);
                Vec2 value = Util.ReadVector2(br);
                if (uv == 0) {
                    mesh.Uv2[i] = value;
                } else {
                    mesh.Uv3[i] = value;
                }
            }
            br.BaseStream.Seek(mesh.PositionOffset + (long)(i + 1) * stride, SeekOrigin.Begin);
        }

        if (mesh.IndexCount == 0) {
            return;
        }
        long triangleEnd = (long)mesh.TriangleOffset + (long)mesh.IndexCount * sizeof(ushort);
        if (mesh.TriangleOffset < 0 || triangleEnd > length) {
            _problems.Add($"mesh[{mesh.Index}]: index data out of range ({triangleEnd} > {length})");
            return;
        }
        br.BaseStream.Seek(mesh.TriangleOffset, SeekOrigin.Begin);
        mesh.Indices = new ushort[mesh.IndexCount];
        for (int i = 0; i < mesh.IndexCount; i++) {
            mesh.Indices[i] = br.ReadUInt16();
        }
        for (int i = 0; i < mesh.Indices.Length; i++) {
            if (mesh.Indices[i] >= mesh.VertexCount) {
                _problems.Add($"mesh[{mesh.Index}]: index {mesh.Indices[i]} >= vertex count {mesh.VertexCount}");
                break;
            }
        }
    }

    public override string ToString() =>
        $"{Name}: meshes={MeshCount} groups={GroupCount} bones={BoneCount} locators={LocatorCount} verts={TotalVertices} tris={TotalTriangles}";
}

/// <summary>Shared byte-reading helpers for the ETS2 model containers.</summary>
internal static class Ets2ModelIo {
    /// <summary>Reads a whole game-relative file through the VFS into a byte array.</summary>
    public static bool TryReadAll(IVirtualFileSystem vfs, string gamePath, out byte[] data, out string error) {
        data = Array.Empty<byte>();
        error = "";
        string path = Normalize(gamePath);
        try {
            if (!vfs.Exists(path)) {
                error = $"not found in VFS: {path}";
                return false;
            }
            using Stream stream = vfs.OpenRead(path);
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            data = buffer.ToArray();
            return true;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException) {
            error = $"read failed: {path}: {ex.Message}";
            return false;
        }
    }

    /// <summary>Converts a def-style path ("/vehicle/x.pmg") to a VFS path ("vehicle/x.pmg").</summary>
    public static string Normalize(string gamePath) {
        if (string.IsNullOrEmpty(gamePath)) {
            return "";
        }
        return gamePath.Replace('\\', '/').TrimStart('/');
    }
}
