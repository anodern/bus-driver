using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using BusDriver.Core;
using BusDriver.Core.Editor;
using BusDriver.Core.fs;

namespace BusDriver.Smoke;

/// <summary>
/// E1 地图编辑器回归：MBD 40 B 编辑器尾块读写保真。
/// L1 合成 fixture（无需 base）：构造 Model + node + 尾块 → 序列化 → 解析 → 再序列化逐字节一致；
/// 负例（magic/尾块长度/截断/未知类型）必须报错。
/// L2 真实数据（挂了 base 时）：13 张可解析图 + opalin/new1.mbd 全量 read→ToBytes→cmp；
/// A/B 三样本（test-default/test-move-camera/test-move-start）尾块字段断言；nj.mbd 跨 base 负例。
/// </summary>
static class MbdEditorTests {
    static int _failures;
    static int _checks;

    static readonly string[] ParseableMaps = [
        "as", "b", "bus1", "c", "col", "q", "r", "ui", "v", "w",
        "test-default", "test-move-camera", "test-move-start",
    ];

    public static int Run(string? basePath = null) {
        _failures = 0;
        _checks = 0;
        Console.WriteLine("== MbdEditorTests (E1: MBD tail fidelity) ==");

        SyntheticRoundTrip();
        SyntheticNegatives();
        PrefabTerrainReservedRoundTrip();
        AtomicSaveRoundTrip();

        bool baseReady = false;
        try {
            GamePaths.MountGameData(basePath);
            baseReady = GamePaths.ValidateBase(out string mountMessage);
            Console.WriteLine($"  base: {mountMessage}");
        } catch (Exception e) {
            Console.WriteLine($"  base mount skipped: {e.Message}");
        }
        if (baseReady) {
            RealMapRoundTrips();
            TailAbSamples();
            CrossBaseNegative();
        } else {
            Console.WriteLine("  [SKIP] 真实地图/尾块 A/B 断言（base 未挂载）");
        }

        Console.WriteLine(_failures == 0
            ? $"MbdEditorTests: PASS ({_checks} checks)"
            : $"MbdEditorTests: FAIL ({_failures}/{_checks})");
        return _failures;
    }

    static void SyntheticRoundTrip() {
        var mbd = BuildModelMap(new Vec3(1.5f, 0, -2.5f), new Vec3(0, 258.4f, 0), 0.0496f);
        byte[] bytes = mbd.ToBytes();
        Assert(bytes.Length == 12 + 85 + 37 + 40, $"synthetic length = 12+85+37+40 (got {bytes.Length})");
        Assert(Encoding.ASCII.GetString(bytes, bytes.Length - 28, 12) == MbdFile.EditorTailMarker,
            "synthetic tail marker at EOF-28");

        var back = MbdFile.FromBytes(bytes);
        Assert(back.nodeCount == 1 && back.originCount == 1, "counts round-trip");
        Assert(back.origins[0] is MbdFile.Model, "origin type round-trip (Model)");
        Assert(back.HasEditorTail, "HasEditorTail");
        Assert(back.HasValidEditorTailMarker, "HasValidEditorTailMarker");
        var tail = MbdTailBlock.FromMbd(back);
        Assert(tail != null, "tail parsed");
        Assert(Near(tail!.EditorCamera.y, 258.4f), "camera Y round-trip");
        Assert(Near(tail.CameraParam, 0.0496f), "V7 round-trip");

        byte[] again = back.ToBytes();
        Assert(again.SequenceEqual(bytes), "serialize(parse(bytes)) == bytes");

        // V7 语义（反汇编 0x501FD0）：cameraY = V7 × 10250 − 250
        Assert(Near(MbdTailBlock.CameraHeightForParam(0.0496f), 258.4f, 0.01f),
            "V7 formula: 0.0496 → 258.4 m");
        Assert(Near(MbdTailBlock.DeriveCameraParam(258.4f), 0.0496f, 1e-5f),
            "V7 formula: 258.4 m → 0.0496");
        Assert(Near(MbdTailBlock.DeriveCameraParam(168.2f), 0.0408f, 1e-4f),
            "V7 formula: 168.2 m → 0.0408");
        var moved = tail.WithEditorCameraAndDerivedParam(new Vec3(-49.0322f, 168.2002f, -42.5586f));
        Assert(Near(moved.CameraParam, 0.0408f, 1e-4f), "WithEditorCameraAndDerivedParam recomputes V7");
    }

    static void SyntheticNegatives() {
        byte[] good = BuildModelMap(Vec3.Zero, new Vec3(0, 100, 0), 0.03f).ToBytes();

        var badMagic = (byte[])good.Clone();
        badMagic[0] = 0x00;
        ExpectThrows<InvalidDataException>(() => MbdFile.FromBytes(badMagic), "bad magic throws");

        var shortTail = good[..^1];
        ExpectThrows<InvalidDataException>(() => MbdFile.FromBytes(shortTail), "39 B tail throws");

        var truncatedOrigin = good[..20];
        ExpectThrows<Exception>(() => MbdFile.FromBytes(truncatedOrigin), "truncated origin throws");

        var unknownType = (byte[])good.Clone();
        unknownType[12] = 0x06; // origin[0] 类型码 → 非法 0x06
        ExpectThrows<InvalidDataException>(() => MbdFile.FromBytes(unknownType), "unknown type 0x06 throws");
    }

    static void PrefabTerrainReservedRoundTrip() {
        var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true)) {
            bw.Write((byte)3);       // terrQuad
            bw.Write((byte)1);       // terrType
            bw.Write((ushort)0x1234); // reserved（非 0，验证保留了）
            bw.Write((ushort)2);     // terrMatNum
            bw.Write(0.75f);         // terCoef
            bw.Write((ushort)0xFFFF); // tree
        }
        byte[] written = ms.ToArray();
        ms.Position = 0;
        var terr = new MbdFile.PrefabTerrain(new BinaryReader(ms, Encoding.UTF8, leaveOpen: true));
        Assert(terr.reserved == 0x1234, "PrefabTerrain.reserved read");

        var outMs = new MemoryStream();
        using (var bw = new BinaryWriter(outMs, Encoding.UTF8, leaveOpen: true)) {
            terr.Write(bw);
        }
        Assert(outMs.ToArray().SequenceEqual(written), "PrefabTerrain.reserved write-back byte exact");
    }

    static void AtomicSaveRoundTrip() {
        string dir = Path.Combine(Path.GetTempPath(), "busdriver-mbd-editor-" + Guid.NewGuid().ToString("N"));
        try {
            string target = Path.Combine(dir, "test.mbd");
            var mbd = BuildModelMap(new Vec3(3, 0, 4), new Vec3(0, 120, 0), 0.04f);
            byte[] bytes = mbd.ToBytes();
            MapFileWriter.SaveAtomic(target, bytes);
            Assert(File.Exists(target), "atomic save writes file");
            Assert(File.ReadAllBytes(target).SequenceEqual(bytes), "atomic save content byte exact");

            var back = MbdFile.FromBytes(File.ReadAllBytes(target));
            Assert(back.HasValidEditorTailMarker, "atomic save keeps tail marker");

            // 二次保存触发 .bak 备份
            MapFileWriter.SaveAtomic(target, bytes);
            Assert(File.Exists(target + ".bak"), "second save creates .bak");
            Assert(!File.Exists(target + ".tmp"), "no .tmp left behind");

            // 坏字节写盘必须被拒绝
            var bad = (byte[])bytes.Clone();
            bad[0] = 0x00;
            ExpectThrows<InvalidDataException>(() => MapFileWriter.SaveAtomic(Path.Combine(dir, "bad.mbd"), bad),
                "atomic save rejects non-roundtripping bytes");
        } finally {
            try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
        }
    }

    static void RealMapRoundTrips() {
        Console.WriteLine("-- real maps --");
        int passed = 0;
        int skipped = 0;
        foreach (string name in ParseableMaps) {
            string rel = "/map/" + name + ".mbd";
            if (!GamePaths.Vfs.Exists(rel)) {
                Console.WriteLine($"  [SKIP] {name}: not in base");
                skipped++;
                continue;
            }
            byte[] original = ReadVfs(rel);
            try {
                var mbd = MbdFile.FromBytes(original);
                byte[] again = mbd.ToBytes();
                Assert(mbd.ToBytes().SequenceEqual(original),
                    $"{name}: read→ToBytes byte-identical ({original.Length} B)");
                Assert(mbd.HasValidEditorTailMarker, $"{name}: tail marker");
                AssertTailFormula(mbd, name);
                passed++;
            } catch (Exception e) {
                Fail($"{name}: unexpected parse error {e.GetType().Name}: {e.Message}");
            }
        }
        Console.WriteLine($"  real maps: {passed} byte-identical, {skipped} skipped");

        const string new1 = "/vehicle/driveable/opalin/new1.mbd";
        if (GamePaths.Vfs.Exists(new1)) {
            byte[] original = ReadVfs(new1);
            try {
                var mbd = MbdFile.FromBytes(original);
                Assert(mbd.ToBytes().SequenceEqual(original), "opalin/new1.mbd: read→ToBytes byte-identical");
                Assert(mbd.HasValidEditorTailMarker, "opalin/new1.mbd: tail marker");
                AssertTailFormula(mbd, "opalin/new1.mbd");
            } catch (Exception e) {
                Fail($"opalin/new1.mbd: unexpected parse error {e.GetType().Name}: {e.Message}");
            }
        } else {
            Console.WriteLine("  [SKIP] opalin/new1.mbd not in base");
        }
    }

    static void TailAbSamples() {
        Console.WriteLine("-- tail A/B samples --");
        var def = ReadTail("/map/test-default.mbd");
        var cam = ReadTail("/map/test-move-camera.mbd");
        var start = ReadTail("/map/test-move-start.mbd");
        if (def == null || cam == null || start == null) {
            Console.WriteLine("  [SKIP] test-* A/B maps not in base");
            return;
        }

        Assert(Near(def.RunMapStart.x, 0) && Near(def.RunMapStart.z, 0), "default: start = (0,0,0)");
        Assert(Near(def.EditorCamera.y, 258.4f, 0.01f), "default: camera Y = 258.4");
        Assert(Near(def.CameraParam, 0.0496f, 1e-4f), "default: V7 = 0.0496");

        Assert(Near(cam.RunMapStart.x, 0) && Near(cam.RunMapStart.z, 0), "move-camera: start unchanged");
        Assert(Near(cam.EditorCamera.x, -49.0322f, 0.01f), "move-camera: camera X = -49.032");
        Assert(Near(cam.EditorCamera.y, 168.2002f, 0.01f), "move-camera: camera Y = 168.200");
        Assert(Near(cam.EditorCamera.z, -42.5586f, 0.01f), "move-camera: camera Z = -42.559");
        Assert(Near(cam.CameraParam, 0.0408f, 1e-4f), "move-camera: V7 = 0.0408");

        Assert(Near(start.RunMapStart.x, 50.8876f, 0.01f), "move-start: start X = 50.888");
        Assert(Near(start.RunMapStart.z, -39.1963f, 0.01f), "move-start: start Z = -39.196");
        Assert(start.EditorCamera.x == cam.EditorCamera.x || Near(start.EditorCamera.y, 258.4f, 0.01f),
            "move-start: camera unchanged");
        Assert(Near(start.CameraParam, 0.0496f, 1e-4f), "move-start: V7 unchanged");
        Console.WriteLine("  A/B: default/move-camera/move-start tail fields OK");
    }

    static void CrossBaseNegative() {
        Console.WriteLine("-- cross-base negative --");
        const string nj = "/map/nj.mbd";
        if (!GamePaths.Vfs.Exists(nj)) {
            Console.WriteLine("  [SKIP] nj.mbd not in base");
            return;
        }
        byte[] data = ReadVfs(nj);
        try {
            var mbd = MbdFile.FromBytes(data);
            Fail($"nj.mbd: expected clear rejection (current base lacks prefab #59), but parsed {mbd.originCount} origins");
        } catch (Exception e) {
            Console.WriteLine($"  [OK] nj.mbd rejected: {e.GetType().Name}: {e.Message}");
            _checks++;
        }
    }

    static MbdTailBlock? ReadTail(string rel) {
        if (!GamePaths.Vfs.Exists(rel)) {
            return null;
        }
        var mbd = MbdFile.FromBytes(ReadVfs(rel));
        return MbdTailBlock.FromMbd(mbd);
    }

    /// <summary>原版 top_camera 公式：cameraY = V7 × 10250 − 250（15/15 实测误差 0）。</summary>
    static void AssertTailFormula(MbdFile mbd, string name) {
        var tail = MbdTailBlock.FromMbd(mbd);
        if (tail == null) {
            return;
        }
        float derived = MbdTailBlock.CameraHeightForParam(tail.CameraParam);
        Assert(Math.Abs(derived - tail.EditorCamera.y) <= 0.05f,
            $"{name}: V7↔cameraY formula (y={tail.EditorCamera.y:F3}, V7-derived={derived:F3})");
    }

    static MbdFile BuildModelMap(Vec3 start, Vec3 camera, float cameraParam) {
        var model = new MbdFile.Model(0) {
            modelNum = 1,
            matNum = 0,
            nodeIndex = 0,
            rotation = Vec3.Zero,
            scale = Vec3.One,
        };
        model.dataHead.bound1 = new Vec3(-1, -1, -1);
        model.dataHead.bound2 = new Vec3(1, 1, 1);

        var node = new MbdNode(0);
        node.position = new Vec3(10, 0, 20);
        node.direction = new Vec3(0, 0, 1);
        node.backOrigin = 0xFFFFFFFF;
        node.thisOrigin = 0;
        node.flag = 0x01;
        node.divF = 0xFF;

        return new MbdFile {
            nodeCount = 1,
            originCount = 1,
            origins = [model],
            nodes = [node],
            editorTail = MbdTailBlock.CreateDefault(start, camera, cameraParam).ToBytes(),
        };
    }

    static byte[] ReadVfs(string rel) {
        using var stream = GamePaths.Vfs.OpenRead(rel);
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    static bool Near(float a, float b, float eps = 1e-5f) => Math.Abs(a - b) <= eps;

    static void ExpectThrows<T>(Action action, string name) where T : Exception {
        try {
            action();
            Fail($"{name}（未抛异常）");
        } catch (T) {
            _checks++;
        } catch (Exception e) {
            Fail($"{name}（抛了 {e.GetType().Name} 而非 {typeof(T).Name}: {e.Message}）");
        }
    }

    static void Assert(bool condition, string name) {
        _checks++;
        if (!condition) {
            Fail(name);
        }
    }

    static void Fail(string name) {
        _failures++;
        Console.WriteLine($"  FAIL {name}");
    }
}
