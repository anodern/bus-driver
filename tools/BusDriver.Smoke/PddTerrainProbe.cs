using System;
using System.IO;
using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver.Smoke;

static class PddTerrainProbe {
    public static void Run(string[] paths) {
        foreach (var path in paths) {
            Probe(path);
        }
    }

    static void Probe(string path) {
        Stream stream = path.Contains(':') || path.StartsWith('/')
            ? File.OpenRead(path)
            : FsIO.OpenRead(path);
        using var br = new BinaryReader(stream);
        if (br.ReadUInt32() != PddFile.fileHead) {
            Console.WriteLine($"BAD: {path}");
            return;
        }

        int nodeCount = br.ReadInt32();
        int curveCount = br.ReadInt32();
        int unCount = br.ReadInt32();
        int lightCount = br.ReadInt32();
        int terCount = br.ReadInt32();
        int terVarCount = br.ReadInt32();
        int un2Count = br.ReadInt32();
        int endDataCount = br.ReadInt32();

        int nodeOffset = br.ReadInt32();
        int curveOffset = br.ReadInt32();
        int unOffset = br.ReadInt32();
        int lightOffset = br.ReadInt32();
        int terOffset = br.ReadInt32();
        int terNorOffset = br.ReadInt32();
        int terVarOffset = br.ReadInt32();
        int un2Offset = br.ReadInt32();
        int endDataOffset = br.ReadInt32();

        Console.WriteLine($"=== {Path.GetFileName(path)} ===");
        Console.WriteLine(
            $"nodes={nodeCount} curves={curveCount} lights={lightCount} " +
            $"ter={terCount} terVar={terVarCount} un2={un2Count} end={endDataCount}");
        Console.WriteLine(
            $"offsets: node={nodeOffset} curve={curveOffset} light={lightOffset} " +
            $"ter={terOffset} terNor={terNorOffset} terVar={terVarOffset} end={endDataOffset}");

        long fileLen = br.BaseStream.Length;
        int terSpan = terNorOffset > terOffset ? terNorOffset - terOffset : 0;
        int terNorSpan = terVarOffset > terNorOffset ? terVarOffset - terNorOffset : 0;
        int terVarSpan = un2Offset > terVarOffset ? un2Offset - terVarOffset : 0;
        Console.WriteLine($"spans: ter={terSpan} terNor={terNorSpan} terVar={terVarSpan} fileLen={fileLen}");

        if (terCount > 0 && terOffset > 0) {
            DumpGlobalTerrainTable(br, terOffset, terNorOffset, terVarOffset, terCount);
        }

        if (terNorOffset > 0 && terNorOffset < fileLen) {
            int norCount = terVarCount > 0 ? terVarCount : terCount;
            if (norCount > 0) {
                DumpTerrainSection(br, terNorOffset, norCount, "terNor");
            }
        }

        if (terVarCount > 0 && terVarOffset > 0) {
            DumpTerrainSection(br, terVarOffset, terVarCount, "terVar");
        }

        ProbeNodePadding(br, nodeOffset, nodeCount);
    }

    static void DumpGlobalTerrainTable(BinaryReader br, int terOffset, int terNorOffset, int terVarOffset, int terCount) {
        Console.WriteLine($"-- global terrain table terCount={terCount} --");
        br.BaseStream.Seek(terOffset, SeekOrigin.Begin);
        for (int i = 0; i < Math.Min(terCount, 16); i++) {
            long row = br.BaseStream.Position;
            var pos = ReadVec3(br);
            float f0 = br.ReadSingle();
            int i0 = br.ReadInt32();
            int i1 = br.ReadInt32();
            Console.WriteLine($"  ter[{i}]@0x{row:X}: pos=({pos.x:F2},{pos.y:F2},{pos.z:F2}) f0={f0:F3} i=({i0},{i1})");
        }

        if (terNorOffset > terOffset) {
            br.BaseStream.Seek(terNorOffset, SeekOrigin.Begin);
            Console.WriteLine($"-- terNor @ {terNorOffset} --");
            for (int i = 0; i < Math.Min(terCount, 4); i++) {
                var n = ReadVec3(br);
                Console.WriteLine($"  nor[{i}]=({n.x:F3},{n.y:F3},{n.z:F3})");
            }
        }
    }

    static void DumpTerrainSection(BinaryReader br, int offset, int count, string label) {
        br.BaseStream.Seek(offset, SeekOrigin.Begin);
        Console.WriteLine($"-- {label} @ {offset} count={count} --");

        int strideGuess = 0;
        if (count > 1) {
            long pos0 = br.BaseStream.Position;
            var a = ReadVec3(br);
            var b = ReadVec3(br);
            br.BaseStream.Seek(pos0 + (br.BaseStream.Length - pos0) / count, SeekOrigin.Begin);
            var c = ReadVec3(br);
            strideGuess = (int)(br.BaseStream.Position - pos0);
            br.BaseStream.Seek(offset, SeekOrigin.Begin);
            Console.WriteLine($"  stride guess ~{strideGuess} first=({a.x:F2},{a.y:F2},{a.z:F2}) second=({b.x:F2},{b.y:F2},{b.z:F2})");
        }

        for (int i = 0; i < Math.Min(count, 12); i++) {
            long rowStart = br.BaseStream.Position;
            var pos = ReadVec3(br);
            float f0 = br.ReadSingle();
            float f1 = br.ReadSingle();
            float f2 = br.ReadSingle();
            int i0 = br.ReadInt32();
            int i1 = br.ReadInt32();
            Console.WriteLine(
                $"  [{i}] pos=({pos.x:F2},{pos.y:F2},{pos.z:F2}) " +
                $"f=({f0:F3},{f1:F3},{f2:F3}) i=({i0},{i1}) rowBytes={br.BaseStream.Position - rowStart}");
            if (strideGuess > 0 && i == 0) {
                br.BaseStream.Seek(rowStart + strideGuess, SeekOrigin.Begin);
            }
        }
    }

    static void ProbeNodePadding(BinaryReader br, int nodeOffset, int nodeCount) {
        br.BaseStream.Seek(nodeOffset, SeekOrigin.Begin);
        for (int n = 0; n < nodeCount; n++) {
            long nodeStart = br.BaseStream.Position;
            br.ReadInt32();
            br.ReadInt32();
            var pos = ReadVec3(br);
            var dir = ReadVec3(br);
            long padStart = br.BaseStream.Position;
            var pad = br.ReadBytes(1280);

            int nonZero = 0;
            int floatPairs = 0;
            for (int i = 0; i <= pad.Length - 12; i += 4) {
                float v = BitConverter.ToSingle(pad, i);
                if (Math.Abs(v) > 0.01f && Math.Abs(v) < 10000f) {
                    nonZero++;
                }
            }

            for (int i = 0; i <= pad.Length - 12; i += 12) {
                float x = BitConverter.ToSingle(pad, i);
                float y = BitConverter.ToSingle(pad, i + 4);
                float z = BitConverter.ToSingle(pad, i + 8);
                if (Math.Abs(x) < 500f && Math.Abs(z) < 500f && (Math.Abs(x) > 0.5f || Math.Abs(z) > 0.5f)) {
                    floatPairs++;
                }
            }

            Console.WriteLine(
                $"node{n}: pos=({pos.x:F1},{pos.z:F1}) dir=({dir.x:F2},{dir.z:F2}) " +
                $"pad floats~={nonZero} vec3ish~={floatPairs}");

            DumpPaddingHeader(pad);

            br.BaseStream.Seek(padStart + 1280 + 8 * 4 * 2, SeekOrigin.Begin);
        }
    }

    static void DumpPaddingHeader(byte[] pad) {
        for (int off = 0x60; off <= 0x78; off += 4) {
            Console.WriteLine($"    int@0x{off:X2}={BitConverter.ToInt32(pad, off)}");
        }

        int start = 0x78;
        int points = 0;
        for (int off = start; off + 12 <= pad.Length; off += 12) {
            float x = BitConverter.ToSingle(pad, off);
            float y = BitConverter.ToSingle(pad, off + 4);
            float z = BitConverter.ToSingle(pad, off + 8);
            if (Math.Abs(x) < 0.01f && Math.Abs(y) < 0.01f && Math.Abs(z) < 0.01f) {
                break;
            }

            points++;
            if (points <= 12) {
                Console.WriteLine($"    terIdxOrPt[{points - 1}]@0x{off:X3}=({x:F2},{y:F2},{z:F2}) int={BitConverter.ToInt32(pad, off)}");
            }
        }

        Console.WriteLine($"    stride12 from 0x78 count={points}");

        for (int off = 0; off < 0x78; off += 4) {
            int v = BitConverter.ToInt32(pad, off);
            if (v > 0 && v < 32) {
                Console.WriteLine($"    smallInt@0x{off:X2}={v}");
            }
        }
    }

    static void DumpTerrainPointsInPadding(byte[] pad, Vec3 nodePos, Vec3 nodeDir) {
        float rx = -nodeDir.z;
        float rz = nodeDir.x;
        float rLen = MathF.Sqrt(rx * rx + rz * rz);
        if (rLen > 1e-8f) {
            rx /= rLen;
            rz /= rLen;
        }

        int pointCount = 0;
        for (int i = 0; i <= pad.Length - 12; i += 4) {
            float x = BitConverter.ToSingle(pad, i);
            float y = BitConverter.ToSingle(pad, i + 4);
            float z = BitConverter.ToSingle(pad, i + 8);
            if (Math.Abs(x) > 500f || Math.Abs(z) > 500f) {
                continue;
            }

            if (Math.Abs(x) < 0.05f && Math.Abs(z) < 0.05f) {
                continue;
            }

            float relX = x - nodePos.x;
            float relZ = z - nodePos.z;
            float lateral = relX * rx + relZ * rz;
            if (lateral < 0.1f) {
                continue;
            }

            pointCount++;
            if (pointCount <= 16) {
                Console.WriteLine(
                    $"    terrainPt[{pointCount - 1}] off=0x{i:X3} pos=({x:F2},{y:F2},{z:F2}) lateral={lateral:F2}");
            }
        }

        Console.WriteLine($"    terrainPt count (right side) ~= {pointCount}");
    }

    static Vec3 ReadVec3(BinaryReader br) {
        return new Vec3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
    }
}
