using System;
using System.IO;
using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver.Smoke;

static class PddPaddingDump {
    public static void Run(string pddPath) {
        using var br = new BinaryReader(File.OpenRead(pddPath));
        if (br.ReadUInt32() != PddFile.fileHead) {
            return;
        }

        int nodeCount = br.ReadInt32();
        for (int i = 0; i < 7; i++) {
            br.ReadInt32();
        }
        for (int i = 0; i < 9; i++) {
            br.ReadInt32();
        }

        for (int n = 0; n < nodeCount; n++) {
            br.ReadInt32();
            br.ReadInt32();
            float px = br.ReadSingle();
            float py = br.ReadSingle();
            float pz = br.ReadSingle();
            float dx = br.ReadSingle();
            float dy = br.ReadSingle();
            float dz = br.ReadSingle();
            byte[] pad = br.ReadBytes(1280);
            for (int i = 0; i < 16; i++) {
                br.ReadInt32();
            }

            Console.WriteLine($"node{n} pos=({px:F1},{pz:F1}) dir=({dx:F2},{dz:F2})");
            for (int off = 0; off < 128; off += 4) {
                int iv = BitConverter.ToInt32(pad, off);
                if (iv != 0) {
                    Console.WriteLine($"  0x{off:X2}: int={iv} float={BitConverter.ToSingle(pad, off):G9}");
                }
            }
        }
    }

    static void DumpPolyline(byte[] pad, int start, string label) {
        Console.WriteLine($"  {label}@0x{start:X3}:");
        for (int k = 0; k < 16; k++) {
            int o = start + k * 12;
            if (o + 12 > pad.Length) {
                break;
            }

            float x = BitConverter.ToSingle(pad, o);
            float y = BitConverter.ToSingle(pad, o + 4);
            float z = BitConverter.ToSingle(pad, o + 8);
            if (MathF.Abs(x) < 0.01f && MathF.Abs(y) < 0.01f && MathF.Abs(z) < 0.01f) {
                break;
            }

            if (x > 900f || y > 900f || z > 900f) {
                Console.WriteLine($"    [{k}] sentinel/end");
                break;
            }

            Console.WriteLine($"    [{k}] ({x:F2},{y:F2},{z:F2})");
        }
    }
}
