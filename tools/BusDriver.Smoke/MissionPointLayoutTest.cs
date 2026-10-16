using System;
using System.IO;
using BusDriver.Core.fs;

namespace BusDriver.Smoke;

/// <summary>
/// MBD origin 记录布局的纯数据回归测试（不依赖 <c>base/</c> 数据）：
/// <list type="number">
/// <item><c>MissionPoint</c>(0x05) 记录体必须恰好 **65 字节**且读写对称
///   （layout: dataHead 40 + flag 4 + distance 1 + 未知 8 + nodeIndexs[3] × 4）。</item>
/// <item>未知类型码必须**致命失败**：历史上 <c>ReadFile</c> 的 default 只报错并 <c>continue</c>，
///   不消费记录体 → 后续所有 origin 错位（静默数据损坏）。</item>
/// </list>
/// 注：<c>base</c> 的 10 张地图实测均无 0x05，故第 1 项只能做自校验。
/// </summary>
static class MissionPointLayoutTest {
    public static int Run() {
        int failures = 0;
        failures += RoundTrip();
        failures += UnknownTypeIsFatal();

        Console.WriteLine(failures == 0
            ? "MissionPointLayoutTest: PASS"
            : $"MissionPointLayoutTest: FAIL ({failures})");
        return failures;
    }

    static int RoundTrip() {
        return RoundTripBody();
    }

    static int RoundTripBody() {
        int failures = 0;
        var point = new MbdFile.MissionPoint(7) {
            flag = 0x1234_5678,
            distance = 3,
            unknownA = 0xDEAD_BEEF,
            unknownB = 1,
        };
        point.nodeIndexs = [11, 22, 33];

        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true)) {
            point.Write(bw);
            bw.Flush();
        }

        failures += Assert(ms.Length == 65, $"MissionPoint record must be 65 bytes, got {ms.Length}");

        ms.Position = 0;
        var reader = new BinaryReader(ms, System.Text.Encoding.UTF8, leaveOpen: true);
        var back = new MbdFile.MissionPoint(reader);

        failures += Assert(ms.Position == 65, $"reader consumed {ms.Position} bytes, expected 65");
        failures += Assert(back.nodeType == OriginType.MissionPoint, "nodeType round-trip");
        failures += Assert(back.flag == point.flag, "flag round-trip");
        failures += Assert(back.distance == point.distance, "distance round-trip");
        failures += Assert(back.unknownA == point.unknownA, "unknownA round-trip");
        failures += Assert(back.unknownB == point.unknownB, "unknownB round-trip");
        failures += Assert(
            back.nodeIndexs is { Length: 3 } && back.nodeIndexs[0] == 11 && back.nodeIndexs[1] == 22 && back.nodeIndexs[2] == 33,
            "nodeIndexs round-trip");
        return failures;
    }

    static int UnknownTypeIsFatal() {
        int failures = 0;

        // 0x06 在原版工厂里落到 "Unsupported item type !" 断言分支；我们要求解析器直接失败，
        // 而不是 continue（后者会让后续 origin 全部错位）。
        var mbd = new MbdFile {
            originCount = 1,
            origins = new Origin[1],
        };

        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true)) {
            bw.Write(0x06u);
            bw.Flush();
        }

        ms.Position = 0;
        bool threw = false;
        try {
            mbd.ReadFile(new BinaryReader(ms, System.Text.Encoding.UTF8, leaveOpen: true));
        } catch (InvalidDataException) {
            threw = true;
        } catch (Exception e) {
            Console.WriteLine($"  FAIL unknown type produced {e.GetType().Name} instead of InvalidDataException");
            return 1;
        }

        failures += Assert(threw, "unknown origin type 0x06 must throw InvalidDataException (not skip + desync)");
        return failures;
    }

    static int Assert(bool condition, string name) {
        if (!condition) {
            Console.WriteLine($"  FAIL {name}");
            return 1;
        }

        return 0;
    }
}
