using System;
using System.IO;
using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver.Smoke;

static class PrefabTerrainDump {
    public static void Run(string prefabName, int originFilter = -1) {
        GamePaths.MountGameData();
        Cache.PreLoadPrefabDef();

        int prefabNum = -1;
        var def = new DefReader("/def/world/prefab.def");
        def.keys.TryGetValue("prefab_count", out string? countStr);
        int count = int.Parse(countStr ?? "0");
        for (int i = 0; i < count; i++) {
            if (!def.keys.TryGetValue("prefab" + i, out string? temp) || temp == "\"\"") {
                continue;
            }

            string path = temp.Trim('"');
            if (path.Contains(prefabName, StringComparison.OrdinalIgnoreCase)) {
                prefabNum = i;
                Console.WriteLine($"prefabNum={i} path={path}");
                break;
            }
        }

        if (prefabNum < 0) {
            Console.WriteLine($"prefab not found: {prefabName}");
            return;
        }

        var mbd = new MbdFile("/map/bus1.mbd");
        int found = 0;
        for (uint i = 0; i < mbd.originCount; i++) {
            if (originFilter >= 0 && i != originFilter) {
                continue;
            }

            if (mbd.origins[i] is not MbdFile.Prefab prefab) {
                continue;
            }

            if (prefabNum >= 0 && prefab.prefabNum != prefabNum) {
                continue;
            }

            found++;
            if (originFilter < 0 && found > 5) {
                break;
            }

            Console.WriteLine($"=== origin={i} nodeIndex={prefab.nodeIndex} look={prefab.lookNum} ===");
            for (int n = 0; n < prefab.terrain.Length; n++) {
                var t = prefab.terrain[n];
                Console.WriteLine(
                    $"  node{n}: quad={t.terrQuad} mat={t.terrMatNum} type={t.terrType} " +
                    $"coef={t.terCoef:F3} tree=0x{t.tree:X4} matPath={TerrainDefLoader.GetMaterialPath(t.terrMatNum)} " +
                    $"profile={TerrainDefLoader.GetProfile(t.terrType).name}");
            }

            var pdd = Cache.GetPdd(prefab.prefabNum);
            if (pdd != null) {
                for (int n = 0; n < pdd.node.Length; n++) {
                    var span = pdd.GetNodeTerrainPoints(n);
                    Console.WriteLine(
                        $"  pdd node{n}: ptIdx={pdd.node[n].terrainPointIndex} ptCount={pdd.node[n].terrainPointCount} " +
                        $"edgePts={span.Length}");
                }
            }

            if (originFilter >= 0) {
                DumpOriginTerrainRaw((int)i, prefab.prefabNum);
            }
        }

        if (found == 0) {
            Console.WriteLine("no prefab instances on bus1.mbd");
        }

        DumpRawTerrainBytes(prefabNum);
    }

    static void DumpOriginTerrainRaw(int originIndex, uint expectedPrefabNum) {
        string mbdPath = GamePaths.CombineBase("map/bus1.mbd");
        using var fs = File.OpenRead(mbdPath);
        using var br = new BinaryReader(fs);

        if (br.ReadUInt32() != MbdFile.fileHead) {
            Console.WriteLine("bad mbd header");
            return;
        }

        _ = br.ReadUInt32(); // nodeCount
        uint originCount = br.ReadUInt32();

        for (uint i = 0; i < originCount; i++) {
            uint nodeType = br.ReadUInt32();

            if (i == (uint)originIndex && nodeType == 0x03) {
                DumpPrefabTerrainAt(br, originIndex, expectedPrefabNum);
                return;
            }

            switch (nodeType) {
                case 0x02: new MbdFile.Road(br); break;
                case 0x03: new MbdFile.Prefab(br); break;
                case 0x01: new MbdFile.Building(br); break;
                case 0x04: new MbdFile.Model(br); break;
                case 0x07: new MbdFile.CutPlane(br); break;
                case 0x08: new MbdFile.Mover(br); break;
                case 0x0B: new MbdFile.City(br); break;
                case 0x0D: new MbdFile.QuestPoint(br); break;
                case 0x0A: new MbdFile.NoWeather(br); break;
                case 0x0E: new MbdFile.BusStop(br); break;
                case 0x0F: new MbdFile.AnimatedModel(br); break;
                case 0x10: new MbdFile.MissionModel(br); break;
                default:
                    Console.WriteLine($"origin {originIndex}: cannot skip type 0x{nodeType:X}");
                    return;
            }
        }

        Console.WriteLine($"origin {originIndex} not found (count={originCount})");
    }

    static void DumpPrefabTerrainAt(BinaryReader br, int originIndex, uint expectedPrefabNum) {
        _ = new NodeBoundData(br);
        br.ReadUInt32(); // flag
        br.ReadByte();   // distance
        uint prefabNum = br.ReadUInt32();
        br.ReadUInt32(); // lookNum

        int pddNodes = Cache.GetPdd(prefabNum)?.nodeCount ?? 4;
        br.ReadBytes(pddNodes * 4); // indexs
        br.ReadBytes(8);            // unknown, nodeIndex, rotY, rotZ

        long terrainStart = br.BaseStream.Position;
        byte[] block = br.ReadBytes(pddNodes * 12);
        Console.WriteLine(
            $"-- origin={originIndex} terrain@0x{terrainStart:X} prefabNum={prefabNum} nodes={pddNodes} --");

        for (int n = 0; n < pddNodes; n++) {
            int o = n * 12;
            Console.WriteLine($"  node{n} raw: {Hex(block, o, 12)}");
            Decode(block, o);
        }

        if (prefabNum != expectedPrefabNum) {
            Console.WriteLine($"  warn: prefabNum {prefabNum} != expected {expectedPrefabNum}");
        }
    }

    static void SkipNodeBoundData(BinaryReader br) {
        br.BaseStream.Seek(40, SeekOrigin.Current);
    }

    static void SkipOrigin(BinaryReader br, uint nodeType) {
        switch (nodeType) {
            case 0x02: SkipRoad(br); break;
            case 0x03: SkipPrefab(br); break;
            case 0x01: SkipBuilding(br); break;
            case 0x04: SkipModel(br); break;
            case 0x07:
                SkipNodeBoundData(br);
                br.ReadUInt32();
                br.ReadByte();
                br.ReadUInt32();
                br.ReadUInt32();
                break;
            case 0x08: SkipMover(br); break;
            case 0x0B:
                SkipNodeBoundData(br);
                br.ReadUInt32();
                br.ReadByte();
                br.ReadUInt64();
                br.ReadSingle();
                br.ReadSingle();
                br.ReadUInt32();
                break;
            case 0x0D: SkipQuestPoint(br); break;
            case 0x0A:
                SkipNodeBoundData(br);
                br.ReadUInt32();
                br.ReadByte();
                br.ReadSingle();
                br.ReadSingle();
                br.ReadUInt32();
                break;
            case 0x0E:
                SkipNodeBoundData(br);
                br.ReadUInt32();
                br.ReadByte();
                br.ReadUInt16();
                br.ReadUInt32();
                br.ReadUInt32();
                break;
            case 0x0F: SkipModel(br); break;
            case 0x10: SkipMissionModel(br); break;
            default:
                throw new InvalidDataException($"unknown origin type 0x{nodeType:X} at skip");
        }
    }

    static void SkipRoad(BinaryReader br) {
        SkipNodeBoundData(br);
        br.ReadUInt32();
        br.ReadByte();
        br.ReadUInt32();
        br.ReadUInt32();
        br.ReadUInt32();
        br.ReadUInt32();
        SkipRoadData(br);
        SkipRoadData(br);
        br.ReadUInt16();
        br.ReadSingle();
        br.ReadUInt32();
        uint signCount = br.ReadUInt32();
        br.BaseStream.Seek(signCount * 8, SeekOrigin.Current);
        uint brushCount = br.ReadUInt32();
        br.BaseStream.Seek(brushCount * 16, SeekOrigin.Current);
    }

    static void SkipRoadData(BinaryReader br) {
        br.BaseStream.Seek(32, SeekOrigin.Current);
    }

    static void SkipPrefab(BinaryReader br) {
        SkipNodeBoundData(br);
        br.ReadUInt32();
        br.ReadByte();
        uint prefabNum = br.ReadUInt32();
        br.ReadUInt32();
        int pddNodes = Cache.GetPdd(prefabNum)?.nodeCount ?? 4;
        br.BaseStream.Seek(pddNodes * 4 + 8, SeekOrigin.Current);
        br.BaseStream.Seek(pddNodes * 12, SeekOrigin.Current);
    }

    static void SkipBuilding(BinaryReader br) {
        SkipNodeBoundData(br);
        br.ReadUInt32();
        br.ReadByte();
        br.ReadUInt32();
        br.BaseStream.Seek(4 * 4, SeekOrigin.Current);
        br.ReadSingle();
        br.ReadUInt32();
        br.ReadUInt32();
        br.ReadUInt32();
        br.ReadSingle();
        uint modelCount = br.ReadUInt32();
        br.BaseStream.Seek(modelCount * 8, SeekOrigin.Current);
        uint addCount = br.ReadUInt32();
        br.BaseStream.Seek(addCount * 12, SeekOrigin.Current);
    }

    static void SkipModel(BinaryReader br) {
        SkipNodeBoundData(br);
        br.ReadUInt32();
        br.ReadByte();
        br.ReadUInt32();
        br.ReadUInt32();
        br.ReadUInt32();
        br.BaseStream.Seek(24, SeekOrigin.Current);
    }

    static void SkipMover(BinaryReader br) {
        SkipNodeBoundData(br);
        br.ReadUInt32();
        br.ReadByte();
        br.ReadUInt16();
        br.ReadSingle();
        br.ReadSingle();
        uint tangentCount = br.ReadUInt32();
        br.BaseStream.Seek(tangentCount * 4, SeekOrigin.Current);
        uint nodeCount = br.ReadUInt32();
        br.BaseStream.Seek(nodeCount * 4, SeekOrigin.Current);
    }

    static void SkipQuestPoint(BinaryReader br) {
        SkipNodeBoundData(br);
        br.ReadUInt32();
        br.ReadByte();
        br.ReadUInt64();
        uint nodeCount = br.ReadUInt32();
        br.BaseStream.Seek(nodeCount * 4, SeekOrigin.Current);
    }

    static void SkipMissionModel(BinaryReader br) {
        SkipModel(br);
        uint missionCount = br.ReadUInt32();
        br.BaseStream.Seek(missionCount * 8, SeekOrigin.Current);
    }

    static void DumpRawTerrainBytes(int prefabNum) {
        string mbdPath = GamePaths.CombineBase("map/bus1.mbd");
        using var br = new BinaryReader(File.OpenRead(mbdPath));
        // Scan for prefab origin type 0x03 with matching prefabNum - heavy; use loaded offset instead.
        Console.WriteLine("-- raw 12-byte blocks (first instance via manual scan) --");
        var bytes = File.ReadAllBytes(mbdPath);
        var pat = BitConverter.GetBytes((uint)prefabNum);
        for (int i = 0; i < bytes.Length - 40; i++) {
            if (bytes[i] != 0x03) {
                continue;
            }

            // weak scan: find prefabNum little-endian after some header bytes
            for (int off = i + 20; off < i + 120 && off + 4 <= bytes.Length; off++) {
                if (bytes[off] != pat[0] || bytes[off + 1] != pat[1] || bytes[off + 2] != pat[2] || bytes[off + 3] != pat[3]) {
                    continue;
                }

                // terrain follows indexs + 8 bytes shorts
                int pddNodes = Cache.GetPdd((uint)prefabNum)?.nodeCount ?? 4;
                int terrainStart = off + 4 + 4 + pddNodes * 4 + 8;
                if (terrainStart + 12 > bytes.Length) {
                    continue;
                }

                Console.WriteLine($"  candidate@0x{terrainStart:X}: {Hex(bytes, terrainStart, 12)}");
                Decode(bytes, terrainStart);
                return;
            }
        }
    }

    static void Decode(byte[] b, int o) {
        byte quad = b[o];
        byte typeByte = b[o + 1];
        ushort mat = BitConverter.ToUInt16(b, o + 4);
        float coef = BitConverter.ToSingle(b, o + 6);
        ushort tree = BitConverter.ToUInt16(b, o + 10);
        Console.WriteLine(
            $"    layout: quad={quad} type={typeByte} mat={mat} coef={coef:F3} tree=0x{tree:X4} " +
            $"matPath={TerrainDefLoader.GetMaterialPath((byte)mat)} profile={TerrainDefLoader.GetProfile(typeByte).name}");
    }

    static string Hex(byte[] b, int o, int n) {
        var parts = new string[n];
        for (int i = 0; i < n; i++) {
            parts[i] = b[o + i].ToString("X2");
        }

        return string.Join(" ", parts);
    }
}
