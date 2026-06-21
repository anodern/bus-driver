using System;
using System.Collections.Generic;
using System.IO;

namespace BusDriver.Core.fs;

/// <summary>
/// Prism model collision (.pmc) — dynamic collision primitives for vehicle models.
/// Layout follows ConverterPIX <c>pmc_header_t</c> / <c>pmc_locator_*</c> (ETS2/ATS).
/// </summary>
public class PmcFile {
    const int HeaderSize = 40;
    const int LocatorTypeBox = 1;

    public byte Version { get; private set; }
    public PmcBlock[] Collisions { get; private set; } = Array.Empty<PmcBlock>();

    public PmcFile(string path) {
        string fullPath = GamePaths.CombineBase(path);
        if (!File.Exists(fullPath)) {
            throw new FileNotFoundException($"PMC not found: {fullPath}");
        }
        using var br = new BinaryReader(new FileStream(fullPath, FileMode.Open, FileAccess.Read));
        Read(br);
    }

    void Read(BinaryReader br) {
        if (br.BaseStream.Length < HeaderSize + 8) {
            throw new InvalidDataException("PMC file too small.");
        }

        uint version = br.ReadUInt32();
        Version = version > byte.MaxValue ? byte.MaxValue : (byte)version;
        uint lookCount = br.ReadUInt32();
        uint variantCount = br.ReadUInt32();
        uint materialCount = br.ReadUInt32();
        uint pieceCount = br.ReadUInt32();
        uint lookOffset = br.ReadUInt32();
        uint variantOffset = br.ReadUInt32();
        uint materialOffset = br.ReadUInt32();
        uint pieceOffset = br.ReadUInt32();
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

        if (blocks.Count == 0) {
            throw new InvalidDataException(
                $"PMC v{version}: no box locators at offset {locatorOffset} " +
                $"(looks={lookCount} variants={variantCount} pieces={pieceCount}).");
        }

        Collisions = blocks.ToArray();
    }

    static void ReadLocators(BinaryReader br, List<PmcBlock> output) {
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
