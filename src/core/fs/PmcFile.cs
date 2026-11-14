using System;
using System.Collections.Generic;
using System.IO;
using BusDriver.Core;
using BusDriver.Core.Vfs;

namespace BusDriver.Core.fs;

/// <summary>
/// Prism model collision (.pmc) — dynamic collision primitives for vehicle models.
/// Layout follows ConverterPIX <c>pmc_header_t</c> / <c>pmc_locator_*</c> (ETS2/ATS).
/// </summary>
/// <remarks>
/// ETS2 1.50 (version word 6) keeps the classic 40-byte header and the same locator-record stream:
/// <c>[i32 type][i32 size]</c> records terminated by <c>type=6 size=-1</c>. Two record types occur:
/// <c>type 1</c> box (64 bytes, center + rotation quaternion (w,x,y,z) + half extents) and
/// <c>type 8</c> piece locator (56 bytes, no collision shape — only a placement of one PMD piece;
/// its fields are not needed here, so only the count is exposed). Files may legitimately contain
/// <b>zero</b> boxes (e.g. a chassis with only piece locators), so the tolerant constructor does not
/// reject them.
/// </remarks>
public class PmcFile {
    const int HeaderSize = 40;
    const int LocatorTypeBox = 1;
    const int LocatorTypePiece = 8;

    public byte Version { get; private set; }
    public PmcBlock[] Collisions { get; private set; } = Array.Empty<PmcBlock>();

    /// <summary>Header counts (ETS2 v6: look/variant/material/piece lists).</summary>
    public uint LookCount { get; private set; }
    public uint VariantCount { get; private set; }
    public uint MaterialCount { get; private set; }
    public uint PieceCount { get; private set; }

    /// <summary>Number of <c>type 8</c> piece locators in the default variant.</summary>
    public int PieceLocatorCount { get; private set; }

    public int BoxCount => Collisions.Length;

    /// <summary>Reads a PMC through the currently mounted VFS. Throws when it has no collision boxes.</summary>
    public PmcFile(string path) : this(GamePaths.Vfs, path, allowEmpty: false) {
    }

    /// <summary>
    /// Reads a PMC through an explicit VFS. <paramref name="allowEmpty"/> keeps files whose default
    /// variant carries no box locators loadable (counts are still available).
    /// </summary>
    public PmcFile(IVirtualFileSystem vfs, string path, bool allowEmpty = false) {
        ArgumentNullException.ThrowIfNull(vfs);
        var normalized = SiiIncludeResolver.NormalizePath(path);
        if (!vfs.Exists(normalized)) {
            throw new FileNotFoundException($"PMC not found: {normalized}");
        }
        using Stream stream = vfs.OpenRead(normalized);
        using var br = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: false);
        Read(br, allowEmpty);
    }

    /// <summary>Reads a PMC from raw bytes (used by the offline format tests).</summary>
    public static PmcFile Parse(byte[] data, string sourceName = "<memory>", bool allowEmpty = true) {
        var pmc = new PmcFile();
        using var br = new BinaryReader(new MemoryStream(data, writable: false));
        pmc.Read(br, allowEmpty);
        return pmc;
    }

    PmcFile() {
    }

    void Read(BinaryReader br, bool allowEmpty) {
        if (br.BaseStream.Length < HeaderSize + 8) {
            throw new InvalidDataException("PMC file too small.");
        }

        uint version = br.ReadUInt32();
        Version = version > byte.MaxValue ? byte.MaxValue : (byte)version;
        LookCount = br.ReadUInt32();
        uint variantCount = br.ReadUInt32();
        VariantCount = variantCount;
        MaterialCount = br.ReadUInt32();
        PieceCount = br.ReadUInt32();
        uint lookCount = LookCount;
        uint pieceCount = PieceCount;
        // look/variant/material/piece list byte offsets (not needed to read the default variant).
        br.ReadUInt32();
        br.ReadUInt32();
        br.ReadUInt32();
        br.ReadUInt32();
        uint variantDefOffset = br.ReadUInt32();

        if (variantCount == 0 || variantCount > 64) {
            throw new InvalidDataException($"PMC invalid variant count: {variantCount}");
        }
        if (variantDefOffset >= br.BaseStream.Length || variantDefOffset + variantCount * 4L > br.BaseStream.Length) {
            throw new InvalidDataException($"PMC variant_def offset out of range: {variantDefOffset}");
        }

        // Default variant (index 0) → byte offset of its locator list.
        br.BaseStream.Position = variantDefOffset;
        uint locatorOffset = br.ReadUInt32();
        if (locatorOffset >= br.BaseStream.Length) {
            throw new InvalidDataException($"PMC locator offset out of range: {locatorOffset}");
        }

        var blocks = new List<PmcBlock>();
        br.BaseStream.Position = locatorOffset;
        ReadLocators(br, blocks);

        if (blocks.Count == 0 && !allowEmpty) {
            throw new InvalidDataException(
                $"PMC v{version}: no box locators at offset {locatorOffset} " +
                $"(looks={lookCount} variants={variantCount} pieces={pieceCount}).");
        }

        Collisions = blocks.ToArray();
    }

    void ReadLocators(BinaryReader br, List<PmcBlock> output) {
        long end = br.BaseStream.Length;
        while (br.BaseStream.Position + 8 <= end) {
            long recordStart = br.BaseStream.Position;
            int type = br.ReadInt32();
            int dataSize = br.ReadInt32();

            if (IsEndMarker(type, dataSize)) {
                break;
            }
            if (dataSize < 8 || recordStart + dataSize > end) {
                throw new InvalidDataException(
                    $"PMC locator at {recordStart}: invalid type={type} size={dataSize}.");
            }

            br.BaseStream.Position = recordStart;
            byte[] record = br.ReadBytes(dataSize);
            if (type == LocatorTypeBox) {
                PmcBlock block = ParseBox(record);
                if (!block.IsValid) {
                    throw new InvalidDataException(
                        $"PMC box at {recordStart}: invalid scale " +
                        $"({block.Size.x:F3},{block.Size.y:F3},{block.Size.z:F3}).");
                }
                output.Add(block);
            } else if (type == LocatorTypePiece) {
                PieceLocatorCount++;
            }
        }
    }

    static bool IsEndMarker(int type, int dataSize) =>
        type <= 0 || dataSize <= 0 || (type == 6 && dataSize == unchecked((int)0xFFFFFFFF));

    static PmcBlock ParseBox(byte[] record) {
        if (record.Length < 64) {
            throw new InvalidDataException($"PMC box record too short: {record.Length} bytes.");
        }
        using var br = new BinaryReader(new MemoryStream(record));
        int type = br.ReadInt32();
        int dataSize = br.ReadInt32();
        if (type != LocatorTypeBox) {
            throw new InvalidDataException($"PMC expected box type 1, got {type}.");
        }
        br.ReadUInt32(); // alias
        br.ReadSingle(); // weight
        br.ReadUInt64(); // name token
        return new PmcBlock {
            Type = type,
            DataSize = dataSize,
            Center = Util.ReadVector3(br),
            Rotation = Util.ReadVector4(br),
            Size = Util.ReadVector3(br),
        };
    }

    public class PmcBlock {
        public int Type;
        public int DataSize;
        public Vec3 Center;
        public Vec4 Rotation;
        public Vec3 Size;

        public bool IsValid =>
            Size.x > 0.01f && Size.x < 100f &&
            Size.y > 0.01f && Size.y < 100f &&
            Size.z > 0.01f && Size.z < 100f;
    }
}
