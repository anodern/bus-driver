using System;
using System.IO;

namespace BusDriver.Core.fs;

/// <summary>
/// Prism model collision (.pmc) — dynamic collision primitives for vehicle models.
/// First collision block is typically a box used as the chassis collider.
/// </summary>
public class PmcFile {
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
        if (br.BaseStream.Length < 8) {
            throw new InvalidDataException("PMC file too small.");
        }

        Version = br.ReadByte();
        br.ReadBytes(3);
        int count = br.ReadInt32();
        if (count <= 0 || count > 256) {
            throw new InvalidDataException($"PMC invalid collision count: {count}");
        }

        var blocks = new PmcBlock[count];
        for (int i = 0; i < count; i++) {
            blocks[i] = ReadBlock(br);
            if (!blocks[i].IsValid) {
                throw new InvalidDataException($"PMC block {i} has invalid dimensions.");
            }
        }
        Collisions = blocks;
    }

    static PmcBlock ReadBlock(BinaryReader br) {
        int type = br.ReadInt32();
        var block = new PmcBlock {
            Type = type,
            Center = Util.ReadVector3(br),
            Rotation = Util.ReadVector4(br),
            Size = Util.ReadVector3(br),
        };
        return block;
    }

    public class PmcBlock {
        public int Type;
        public Vec3 Center;
        public Vec4 Rotation;
        public Vec3 Size;

        public bool IsValid =>
            Size.x > 0.01f && Size.x < 100f &&
            Size.y > 0.01f && Size.y < 100f &&
            Size.z > 0.01f && Size.z < 100f;
    }
}
