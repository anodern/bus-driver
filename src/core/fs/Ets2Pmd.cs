using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BusDriver.Core;
using BusDriver.Core.Vfs;

namespace BusDriver.Core.fs;

/// <summary>
/// One <c>attrib</c> definition of an ETS2 1.50+ PMD (16-byte record): the attribute name token,
/// its type and the byte offset of its value inside an <c>attrib_value</c> row. PMD visibility
/// (which PMG groups a variant shows) is expressed with these attributes, exactly like the classic
/// format read by <see cref="PmdFile"/>.
/// </summary>
public sealed class Ets2PmdAttribDef {
    public Token Name;
    public int Type;
    public int Offset;
}

/// <summary>
/// One group/part binding of an ETS2 1.50+ PMD (8-byte record): the PMG mesh-group index the row
/// applies to, and the attribute definition index that drives it.
/// </summary>
public sealed class Ets2PmdAttribLink {
    public int GroupIndex;
    public int AttribIndex;
}

/// <summary>
/// Decoded ETS2 (1.50+) <c>.pmd</c> material/variant table — the successor of the classic PMD read
/// by <see cref="PmdFile"/>. Format version is the u32 <c>4</c>; the header is 16 u32 (64 bytes).
/// The new header drops the explicit variant count of the classic format: it is derived from
/// <c>attribValueSize / 4</c>. Material path table entries are <b>absolute file offsets</b> to
/// NUL-terminated <c>/automat/xx/hash.mat</c> strings.
/// </summary>
public sealed class Ets2Pmd {
    public const uint ExpectedVersion = 4;
    public const int HeaderSize = 64;

    public string Name = "";
    public uint Version;
    public int MaterialCount;
    public int LookCount;
    /// <summary>Header word 3, always 0 on the shipped 1.50+ models (formerly the variant count).</summary>
    public uint UnknownWord;
    public int MeshCount;
    public int GroupCount;
    public int AttribCount;
    /// <summary>Byte size of one <c>attrib_value</c> row (4 * variant count).</summary>
    public int AttribValueSize;
    public int MaterialPathLength;

    public int LookOffset, VariantOffset, PartAttribOffset, AttribValueOffset, AttribOffset;
    public int MaterialOffsetTableOffset, MaterialPathOffset;

    public Token[] Looks = Array.Empty<Token>();
    public Token[] Variants = Array.Empty<Token>();
    public Ets2PmdAttribLink[] AttribLinks = Array.Empty<Ets2PmdAttribLink>();
    public Ets2PmdAttribDef[] AttribDefs = Array.Empty<Ets2PmdAttribDef>();
    /// <summary>Raw visibility matrix: <c>VariantCount</c> rows of <c>AttribValueSize</c> bytes.</summary>
    public byte[] AttribValues = Array.Empty<byte>();
    /// <summary>Material path string per (look, material) slot, indexed <c>look * MaterialCount + material</c>.</summary>
    public string[] MaterialPaths = Array.Empty<string>();

    private readonly List<string> _problems = new();

    /// <summary>Non-fatal structural problems found while decoding (empty on every shipped model).</summary>
    public IReadOnlyList<string> Problems => _problems;

    /// <summary>Variant count derived from <see cref="AttribValueSize"/> (the header does not store it).</summary>
    public int VariantCount => AttribValueSize > 0 ? AttribValueSize / 4 : 0;

    /// <summary>Number of (look, material) material slots.</summary>
    public int MaterialSlotCount => LookCount * MaterialCount;

    public string GetLookName(int look) =>
        look >= 0 && look < Looks.Length ? Looks[look].Text : "";

    public string GetVariantName(int variant) =>
        variant >= 0 && variant < Variants.Length ? Variants[variant].Text : "";

    /// <summary>Look index by name (case-insensitive), -1 when absent.</summary>
    public int GetLookIndex(string name) {
        for (int i = 0; i < Looks.Length; i++) {
            if (string.Equals(Looks[i].Text, name, StringComparison.OrdinalIgnoreCase)) {
                return i;
            }
        }
        return -1;
    }

    /// <summary>Variant index by name (case-insensitive), -1 when absent.</summary>
    public int GetVariantIndex(string name) {
        for (int i = 0; i < Variants.Length; i++) {
            if (string.Equals(Variants[i].Text, name, StringComparison.OrdinalIgnoreCase)) {
                return i;
            }
        }
        return -1;
    }

    /// <summary>
    /// Material path for a slot as stored in the PMD (def-style, usually with a leading slash,
    /// e.g. <c>/automat/cd/cdf5f847400443ac.mat</c>). Empty for an out-of-range slot.
    /// </summary>
    public string GetMaterialPath(int look, int material) {
        if (look < 0 || look >= LookCount || material < 0 || material >= MaterialCount) {
            return "";
        }
        int index = look * MaterialCount + material;
        return index < MaterialPaths.Length ? MaterialPaths[index] : "";
    }

    /// <summary>Material path converted to a mounted-VFS path (no leading slash).</summary>
    public string GetMaterialVfsPath(int look, int material) =>
        Ets2ModelIo.Normalize(GetMaterialPath(look, material));

    /// <summary>
    /// True when the PMG group is shown for a PMD variant. Mirrors the classic <c>PmdFile</c>
    /// semantics: the attribute definition whose index equals the group index carries the offset of
    /// that group's int32 inside the per-variant value block; a nonzero value means "visible".
    /// (<see cref="AttribLinks"/> is kept for diagnostics; shipped models store one visibility
    /// attribute per group and the link table's indices are 1-based, so it is not used to pick the
    /// definition here.) Unknown groups/variants are treated as visible.
    /// </summary>
    public bool IsGroupVisible(int variantIndex, int groupIndex) {
        if (variantIndex < 0 || variantIndex >= VariantCount || AttribValueSize <= 0) {
            return true;
        }
        if (groupIndex < 0 || groupIndex >= AttribDefs.Length) {
            return true;
        }
        int offset = variantIndex * AttribValueSize + AttribDefs[groupIndex].Offset;
        if (offset < 0 || offset + 4 > AttribValues.Length) {
            return true;
        }
        return BitConverter.ToInt32(AttribValues, offset) != 0;
    }

    /// <summary>True when the group is visible for every given variant.</summary>
    public bool IsGroupVisible(IReadOnlyList<int> variantIndexes, int groupIndex) {
        foreach (int variant in variantIndexes) {
            if (!IsGroupVisible(variant, groupIndex)) {
                return false;
            }
        }
        return true;
    }

    /// <summary>Reads and decodes a PMD through the mounted VFS (game-relative path, no leading slash).</summary>
    public static Ets2Pmd Load(IVirtualFileSystem vfs, string gamePath) {
        if (!TryLoad(vfs, gamePath, out Ets2Pmd? pmd, out string error)) {
            throw new InvalidDataException(error);
        }
        return pmd!;
    }

    /// <summary>Reads and decodes a PMD; returns false with a message instead of throwing.</summary>
    public static bool TryLoad(IVirtualFileSystem vfs, string gamePath, out Ets2Pmd? pmd, out string error) {
        pmd = null;
        if (!Ets2ModelIo.TryReadAll(vfs, gamePath, out byte[] data, out error)) {
            return false;
        }
        try {
            pmd = Parse(data, gamePath);
            return true;
        } catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException) {
            error = $"{gamePath}: {ex.Message}";
            return false;
        }
    }

    /// <summary>Decodes a PMD from raw bytes. Throws <see cref="InvalidDataException"/> on a bad header.</summary>
    public static Ets2Pmd Parse(byte[] data, string name = "") {
        var pmd = new Ets2Pmd { Name = name };
        pmd.Decode(data);
        return pmd;
    }

    private void Decode(byte[] data) {
        if (data.Length < HeaderSize) {
            throw new InvalidDataException($"PMD too small: {data.Length} bytes");
        }

        using var stream = new MemoryStream(data, writable: false);
        using var br = new BinaryReader(stream, Encoding.ASCII, leaveOpen: true);

        Version = br.ReadUInt32();
        if (Version != ExpectedVersion) {
            throw new InvalidDataException($"unsupported PMD version {Version} (expected {ExpectedVersion})");
        }
        MaterialCount = br.ReadInt32();
        LookCount = br.ReadInt32();
        UnknownWord = br.ReadUInt32();
        MeshCount = br.ReadInt32();
        GroupCount = br.ReadInt32();
        AttribCount = br.ReadInt32();
        AttribValueSize = br.ReadInt32();
        MaterialPathLength = br.ReadInt32();
        LookOffset = br.ReadInt32();
        VariantOffset = br.ReadInt32();
        PartAttribOffset = br.ReadInt32();
        AttribValueOffset = br.ReadInt32();
        AttribOffset = br.ReadInt32();
        MaterialOffsetTableOffset = br.ReadInt32();
        MaterialPathOffset = br.ReadInt32();

        if (MaterialCount < 0 || LookCount < 0 || GroupCount < 0 || AttribCount < 0 || AttribValueSize < 0) {
            throw new InvalidDataException("negative count in PMD header");
        }

        DecodeLooksAndVariants(br, data.Length);
        DecodeAttribs(br, data.Length);
        DecodeMaterialPaths(br, data.Length);
    }

    private void DecodeLooksAndVariants(BinaryReader br, int length) {
        if (LookCount > 0) {
            if (!IsRangeValid(LookOffset, (long)LookCount * 8, length)) {
                _problems.Add($"look table out of range ({LookOffset}+{LookCount}*8)");
            } else {
                br.BaseStream.Seek(LookOffset, SeekOrigin.Begin);
                Looks = new Token[LookCount];
                for (int i = 0; i < LookCount; i++) {
                    Looks[i] = new Token(br);
                }
            }
        }

        int variantCount = VariantCount;
        if (variantCount > 0) {
            if (!IsRangeValid(VariantOffset, (long)variantCount * 8, length)) {
                _problems.Add($"variant table out of range ({VariantOffset}+{variantCount}*8)");
            } else {
                br.BaseStream.Seek(VariantOffset, SeekOrigin.Begin);
                Variants = new Token[variantCount];
                for (int i = 0; i < variantCount; i++) {
                    Variants[i] = new Token(br);
                }
            }
        } else if (AttribValueSize % 4 != 0) {
            _problems.Add($"attrib value size {AttribValueSize} is not a multiple of 4");
        }
    }

    private void DecodeAttribs(BinaryReader br, int length) {
        if (GroupCount > 0) {
            if (!IsRangeValid(PartAttribOffset, (long)GroupCount * 8, length)) {
                _problems.Add($"attrib link table out of range ({PartAttribOffset}+{GroupCount}*8)");
            } else {
                br.BaseStream.Seek(PartAttribOffset, SeekOrigin.Begin);
                AttribLinks = new Ets2PmdAttribLink[GroupCount];
                for (int i = 0; i < GroupCount; i++) {
                    AttribLinks[i] = new Ets2PmdAttribLink {
                        GroupIndex = br.ReadInt32(),
                        AttribIndex = br.ReadInt32(),
                    };
                }
            }
        }

        if (AttribCount > 0) {
            if (!IsRangeValid(AttribOffset, (long)AttribCount * 16, length)) {
                _problems.Add($"attrib def table out of range ({AttribOffset}+{AttribCount}*16)");
            } else {
                br.BaseStream.Seek(AttribOffset, SeekOrigin.Begin);
                AttribDefs = new Ets2PmdAttribDef[AttribCount];
                for (int i = 0; i < AttribCount; i++) {
                    AttribDefs[i] = new Ets2PmdAttribDef {
                        Name = new Token(br),
                        Type = br.ReadInt32(),
                        Offset = br.ReadInt32(),
                    };
                }
            }
        }

        int valueCount = VariantCount;
        long valueBytes = (long)valueCount * AttribValueSize;
        if (valueBytes > 0) {
            if (!IsRangeValid(AttribValueOffset, valueBytes, length)) {
                _problems.Add($"attrib value block out of range ({AttribValueOffset}+{valueBytes})");
            } else {
                br.BaseStream.Seek(AttribValueOffset, SeekOrigin.Begin);
                AttribValues = br.ReadBytes((int)valueBytes);
            }
        }
    }

    private void DecodeMaterialPaths(BinaryReader br, int length) {
        int slots = MaterialSlotCount;
        if (slots <= 0) {
            return;
        }
        if (MaterialOffsetTableOffset < 0 || MaterialOffsetTableOffset + (long)slots * 4 > length) {
            _problems.Add($"material offset table out of range ({MaterialOffsetTableOffset}+{slots}*4 > {length})");
            return;
        }

        br.BaseStream.Seek(MaterialOffsetTableOffset, SeekOrigin.Begin);
        var offsets = new int[slots];
        for (int i = 0; i < slots; i++) {
            offsets[i] = br.ReadInt32();
        }

        MaterialPaths = new string[slots];
        for (int i = 0; i < slots; i++) {
            MaterialPaths[i] = ReadCString(br, offsets[i], length);
        }
    }

    private static string ReadCString(BinaryReader br, int absoluteOffset, int length) {
        if (absoluteOffset < 0 || absoluteOffset >= length) {
            return "";
        }
        br.BaseStream.Seek(absoluteOffset, SeekOrigin.Begin);
        var builder = new StringBuilder();
        while (br.BaseStream.Position < length) {
            byte value = br.ReadByte();
            if (value == 0) {
                break;
            }
            builder.Append((char)value);
        }
        return builder.ToString();
    }

    private static bool IsRangeValid(int offset, long size, int length) =>
        offset >= 0 && offset + size <= length;

    public override string ToString() =>
        $"{Name}: materials={MaterialCount} looks={LookCount} variants={VariantCount} meshes={MeshCount} groups={GroupCount} attribs={AttribCount}";
}
