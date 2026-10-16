using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.terrain;

namespace BusDriver.Smoke;

/// <summary>
/// Validates the reconstructed terrain noise table against docs/terrain-exe-recon.md §5.1/§5.3/§5.6:
/// 256×256 lookup by rounded world X/Z, seamless 256 m tiling, no interpolation,
/// ordered (non X/Z-symmetric) lattice hashing, side scales 1.5/0.85/0, and noise only from cross-section row 3 on.
/// </summary>
static class TerrainNoiseProbe {
    const int TableSize = TerrainNoiseSampler.TableSize;

    public static int Run() {
        int failures = 0;
        float interiorMax = 0f;
        float seamMax = 0f;
        float minValue = float.MaxValue;
        float maxValue = float.MinValue;

        for (int x = 0; x < TableSize; x++) {
            float previous = TerrainNoiseSampler.SampleTable(x, 0f);
            minValue = MathF.Min(minValue, previous);
            maxValue = MathF.Max(maxValue, previous);
            for (int z = 1; z < TableSize; z++) {
                float value = TerrainNoiseSampler.SampleTable(x, z);
                interiorMax = MathF.Max(interiorMax, MathF.Abs(value - previous));
                minValue = MathF.Min(minValue, value);
                maxValue = MathF.Max(maxValue, value);
                previous = value;
            }

            // 跨 256 回绕（列 255 → 列 0）本身也是正常相邻格，若无缝则与内部梯度同量级。
            seamMax = MathF.Max(seamMax,
                MathF.Abs(TerrainNoiseSampler.SampleTable(x, 0f) - TerrainNoiseSampler.SampleTable(x, 255f)));
        }

        Console.WriteLine(
            $"TerrainNoiseProbe: table={TableSize}x{TableSize} range=[{minValue:F3},{maxValue:F3}] " +
            $"interiorMaxDelta={interiorMax:F3} seamMaxDelta={seamMax:F3}");
        failures += Assert(maxValue - minValue > 0.5f, "table must vary (not constant)");
        failures += Assert(minValue >= -1f && maxValue < 1f, "table range must be [-1,1)");
        failures += Assert(seamMax <= MathF.Max(interiorMax * 2f, 1e-4f),
            $"seam must not jump (seam={seamMax:F3} interior={interiorMax:F3})");

        // 平铺：每 256 世界单位重复（含负数回绕）。
        int tilingFailures = 0;
        for (int i = 0; i < 128; i++) {
            float x = i * 7.31f - 512f;
            float z = i * 3.17f - 256f;
            float reference = TerrainNoiseSampler.SampleTable(x, z);
            tilingFailures += Near(reference, TerrainNoiseSampler.SampleTable(x + 256f, z)) ? 0 : 1;
            tilingFailures += Near(reference, TerrainNoiseSampler.SampleTable(x, z + 256f)) ? 0 : 1;
            tilingFailures += Near(reference, TerrainNoiseSampler.SampleTable(x - 512f, z - 768f)) ? 0 : 1;
        }

        failures += Assert(tilingFailures == 0, $"tiling by 256 failed {tilingFailures} times");

        // 对角不对称：原版另存一份转置表 B，说明表 A ≠ Aᵀ；我们的格点哈希必须是**有序对**。
        int asymmetryHits = 0;
        for (int i = 0; i < 128; i++) {
            float x = i * 5.53f - 300f;
            float z = i * 9.79f - 700f;
            if (!Near(TerrainNoiseSampler.SampleTable(x, z), TerrainNoiseSampler.SampleTable(z, x))) {
                asymmetryHits++;
            }
        }

        failures += Assert(asymmetryHits > 100, $"table must not be X/Z symmetric (only {asymmetryHits}/128 differ)");

        // 不插值：同一格内任意位置取到同一个值。
        int blockFailures = 0;
        for (int i = 0; i < 64; i++) {
            float x = i * 3f;
            float z = i * 5f;
            float reference = TerrainNoiseSampler.SampleTable(x, z);
            blockFailures += Near(reference, TerrainNoiseSampler.SampleTable(x + 0.4f, z + 0.4f)) ? 0 : 1;
            blockFailures += Near(reference, TerrainNoiseSampler.SampleTable(x - 0.4f, z - 0.4f)) ? 0 : 1;
        }

        failures += Assert(blockFailures == 0, $"no-interpolation lookup failed {blockFailures} times");

        // 世界空间跨 tile 边界扫描：不应出现远超内部梯度的断层。
        float boundaryJump = 0f;
        float previousSample = TerrainNoiseSampler.SampleTable(250f, 1f);
        for (float x = 250.5f; x <= 262f; x += 0.5f) {
            float sample = TerrainNoiseSampler.SampleTable(x, 1f);
            boundaryJump = MathF.Max(boundaryJump, MathF.Abs(sample - previousSample));
            previousSample = sample;
        }

        failures += Assert(boundaryJump <= MathF.Max(interiorMax * 2f, 1e-4f),
            $"world-space boundary jump too large ({boundaryJump:F3})");

        // 倍率：1.5 / 0.85 / 0（docs/terrain-exe-recon.md §5.2 / §5.5）。
        failures += AssertNear(1.5f, TerrainNoiseSampler.GetScale(TerrainNoiseLevel.Percent100), "scale 100%");
        failures += AssertNear(0.85f, TerrainNoiseSampler.GetScale(TerrainNoiseLevel.Percent50), "scale 50%");
        failures += AssertNear(0f, TerrainNoiseSampler.GetScale(TerrainNoiseLevel.Percent0), "scale 00%");
        failures += AssertNear(
            TerrainNoiseSampler.SampleTable(12f, 34f) * 0.85f,
            TerrainNoiseSampler.Sample(TerrainNoiseLevel.Percent50, 12f, 34f),
            "50% displacement");
        failures += AssertNear(0f, TerrainNoiseSampler.Sample(TerrainNoiseLevel.Percent0, 12f, 34f), "00% displacement");

        // 位掩码：0x01=左 50%、0x02=左 00%、0x04=右 50%、0x08=右 00%。
        failures += Assert(
            TerrainNoiseSampler.Resolve(0x01, true) == TerrainNoiseLevel.Percent50, "left 0x01 = 50%");
        failures += Assert(
            TerrainNoiseSampler.Resolve(0x02, true) == TerrainNoiseLevel.Percent0, "left 0x02 = 00%");
        failures += Assert(
            TerrainNoiseSampler.Resolve(0x04, false) == TerrainNoiseLevel.Percent50, "right 0x04 = 50%");
        failures += Assert(
            TerrainNoiseSampler.Resolve(0x08, false) == TerrainNoiseLevel.Percent0, "right 0x08 = 00%");
        failures += Assert(
            TerrainNoiseSampler.Resolve(0, true) == TerrainNoiseLevel.Percent100, "left default = 100%");

        failures += AssertRowRule();

        Console.WriteLine(failures == 0
            ? "TerrainNoiseProbe: PASS"
            : $"TerrainNoiseProbe: FAIL ({failures})");
        return failures;
    }

    /// <summary>只有横断面 rowOneBased &gt; 2 的行才位移，且位移随世界坐标变化。</summary>
    static int AssertRowRule() {
        var profile = new TerrainProfile {
            height = [0f, 1f, 2f, 3f, 4f],
            step = [5f, 5f, 5f, 5f, 5f],
        };

        const float lateralStep = 5f;
        float anchorX = 0f;
        for (int x = 0; x < 4096; x++) {
            if (MathF.Abs(TerrainNoiseSampler.SampleTable(x + 3f * lateralStep, 9f)) > 0.05f) {
                anchorX = x;
                break;
            }
        }

        var frame = new TerrainCrossSectionFrame {
            Anchor = new Vec3(anchorX, 0f, 9f),
            LateralDir = new Vec3(1f, 0f, 0f),
            LateralSign = 1f,
        };

        var rows = TerrainStripSampler.SampleCrossSection(
            profile, 1f, 5, 0f, TerrainNoiseLevel.Percent100, frame);

        int failures = 0;
        // 前两行（路缘/人行道）位移恒为 0。
        failures += AssertNear(1f, rows[0].HeightY, "row 1 displacement must be 0");
        failures += AssertNear(2f, rows[1].HeightY, "row 2 displacement must be 0");

        // 第 3 行起 = 剖面高度 + 按世界坐标查表的位移。
        for (int j = 2; j < rows.Length; j++) {
            int rowOneBased = j + 1;
            float lateral = TerrainTransitionBlend.SampleProfileRow(profile, 1f, rowOneBased, 0f).Lateral;
            float expected = TerrainTransitionBlend.SampleProfileRow(profile, 1f, rowOneBased, 0f).Height
                + TerrainNoiseSampler.Sample(
                    TerrainNoiseLevel.Percent100, anchorX + lateral, 9f);
            failures += AssertNear(expected, rows[j].HeightY, $"row {rowOneBased} displacement");
        }

        failures += Assert(MathF.Abs(rows[2].HeightY - 3f) > 0.01f, "row 3 must be perturbed");

        // 位移必须依赖世界坐标：换一个锚点后第 3 行位移应不同。
        var shiftedFrame = new TerrainCrossSectionFrame {
            Anchor = new Vec3(anchorX + 37f, 0f, 9f),
            LateralDir = new Vec3(1f, 0f, 0f),
            LateralSign = 1f,
        };
        var shifted = TerrainStripSampler.SampleCrossSection(
            profile, 1f, 5, 0f, TerrainNoiseLevel.Percent100, shiftedFrame);
        failures += Assert(
            MathF.Abs(rows[2].HeightY - shifted[2].HeightY) > 0.001f,
            "row 3 displacement must follow world coordinates");

        return failures;
    }

    static bool Near(float a, float b) => MathF.Abs(a - b) < 1e-6f;

    static int AssertNear(float expected, float actual, string name) {
        if (MathF.Abs(expected - actual) > 0.001f) {
            Console.WriteLine($"  FAIL {name}: expected {expected:F4}, got {actual:F4}");
            return 1;
        }

        return 0;
    }

    static int Assert(bool condition, string name) {
        if (!condition) {
            Console.WriteLine($"  FAIL {name}");
            return 1;
        }

        return 0;
    }
}
