using System;
using BusDriver.Core.Audio;

namespace BusDriver.Smoke;

/// <summary>
/// P3 headless acceptance tests for the generic electric-motor audio synth and the motor audio frame
/// contract (docs/electrified-powertrain-impl.md §6.4 “声音：电机层”).
///
/// <para>Deterministic, allocation-free, no Godot and no file IO: the synth is core code and is linked
/// directly by this project. Checks: identical sample stream for the same control sequence, exact
/// silence at 0 rpm, finite + soft-limited output for hostile controls, fundamental tracking motor
/// rpm (Goertzel), Reset reproducibility, no managed allocation inside Render, and the
/// <see cref="ElectricMotorAudioFrame"/> availability/sign contract.</para>
///
/// Prints <c>ElectricAudioTests: N checks, M failures</c> plus one PASS/FAIL line; <c>Run</c> returns
/// 0 for PASS and 1 for FAIL.
/// </summary>
internal static class ElectricAudioTests {
    const int SampleRate = 48000;
    const int BlockFrames = 512;
    const int BlockSamples = BlockFrames * 2;
    const float PeakLimit = 0.6f;

    static int _checks;
    static int _failures;

    public static int Run() {
        _checks = 0;
        _failures = 0;

        TestDeterminism();
        TestSilenceAtZeroRpm();
        TestFiniteAndSoftLimited();
        TestFundamentalTracksRpm();
        TestResetReproducibility();
        TestNoRenderAllocation();
        TestMotorFrameContract();

        Console.WriteLine($"ElectricAudioTests: {_checks} checks, {_failures} failures");
        if (_failures == 0) {
            Console.WriteLine("ElectricAudioTests PASS");
            return 0;
        }

        Console.WriteLine("ElectricAudioTests FAIL");
        return 1;
    }

    // -------------------------------------------------------------------------------------------
    // Same sample rate + same control sequence => sample-identical output (determinism).
    // -------------------------------------------------------------------------------------------
    static void TestDeterminism() {
        var a = new ElectricMotorFallbackSynth(SampleRate);
        var b = new ElectricMotorFallbackSynth(SampleRate);
        var bufferA = new float[BlockSamples];
        var bufferB = new float[BlockSamples];
        int mismatches = 0;

        for (int block = 0; block < 48; block++) {
            // Covers fade-in from 0, ramp to the top of the scale, load steps and a regen-like drop.
            float rpm = block switch {
                < 8 => block * 250f,
                < 24 => 2000f + (block - 8) * 200f,
                < 36 => 5200f - (block - 24) * 300f,
                _ => 400f + (block - 36) * 40f,
            };
            float load = block switch {
                < 12 => 0f,
                < 28 => (block - 12) / 16f,
                < 40 => 1f - (block - 28) / 12f,
                _ => 0.35f,
            };

            a.SetControl(rpm, load);
            b.SetControl(rpm, load);
            a.Render(bufferA);
            b.Render(bufferB);
            for (int i = 0; i < BlockSamples; i++) {
                if (BitConverter.SingleToInt32Bits(bufferA[i]) != BitConverter.SingleToInt32Bits(bufferB[i])) {
                    mismatches++;
                }
            }
        }

        Check(mismatches == 0, $"same control sequence renders sample-identical output (mismatches={mismatches})");
    }

    // -------------------------------------------------------------------------------------------
    // 0 rpm must be exact silence (both with and without pedal/load present).
    // -------------------------------------------------------------------------------------------
    static void TestSilenceAtZeroRpm() {
        var synth = new ElectricMotorFallbackSynth(SampleRate);
        var buffer = new float[BlockSamples];
        float peak = 0f;

        for (int block = 0; block < 6; block++) {
            synth.SetControl(0f, block % 2 == 0 ? 0f : 1f);
            Array.Clear(buffer);
            synth.Render(buffer);
            foreach (float sample in buffer) {
                peak = MathF.Max(peak, MathF.Abs(sample));
            }
        }

        Check(peak == 0f, $"0 rpm renders exact silence (peak={peak:G9})");
    }

    // -------------------------------------------------------------------------------------------
    // Hostile controls (NaN/Inf/negative/huge) must never produce NaN/Inf or exceed the hard limit.
    // -------------------------------------------------------------------------------------------
    static void TestFiniteAndSoftLimited() {
        var synth = new ElectricMotorFallbackSynth(SampleRate);
        var buffer = new float[BlockSamples];
        float peak = 0f;
        bool finite = true;

        for (int block = 0; block < 64; block++) {
            float rpm = (block % 8) switch {
                0 => float.NaN,
                1 => float.PositiveInfinity,
                2 => -1000f,
                3 => 1e9f,
                4 => 12000f,
                5 => 6000f,
                6 => 0.4f,
                _ => 3200f,
            };
            float load = (block % 6) switch {
                0 => float.NaN,
                1 => float.NegativeInfinity,
                2 => -5f,
                3 => 42f,
                4 => 0.5f,
                _ => 1f,
            };
            synth.SetControl(rpm, load);
            synth.Render(buffer);
            foreach (float sample in buffer) {
                if (!float.IsFinite(sample)) {
                    finite = false;
                } else {
                    peak = MathF.Max(peak, MathF.Abs(sample));
                }
            }
        }

        Check(finite, "hostile rpm/load controls keep every sample finite");
        Check(peak <= PeakLimit + 1e-6f, $"soft limit keeps peak below {PeakLimit} (peak={peak:G6})");
        Check(float.IsFinite(synth.SmoothedRpm) && float.IsFinite(synth.SmoothedLoad01),
            $"smoothed control state stays finite (rpm={synth.SmoothedRpm:G6}, load={synth.SmoothedLoad01:G6})");
    }

    // -------------------------------------------------------------------------------------------
    // Fundamental frequency must follow rpm (f1 = rpm/60 × pole pairs).
    // -------------------------------------------------------------------------------------------
    static void TestFundamentalTracksRpm() {
        CheckNear(ElectricMotorFallbackSynth.FundamentalFrequencyHz(3000f), 200f, 1e-4f,
            "3000 rpm with 4 pole pairs => 200 Hz fundamental");
        CheckNear(ElectricMotorFallbackSynth.FundamentalFrequencyHz(6000f), 400f, 1e-4f,
            "6000 rpm with 4 pole pairs => 400 Hz fundamental");
        Check(ElectricMotorFallbackSynth.FundamentalFrequencyHz(0f) == 0f,
            "0 rpm fundamental is 0 Hz");

        const float rpm = 3000f;
        float fundamental = ElectricMotorFallbackSynth.FundamentalFrequencyHz(rpm);
        var synth = new ElectricMotorFallbackSynth(SampleRate);
        var buffer = new float[BlockSamples];
        var mono = new float[SampleRate];

        // Warm up smoothing, then capture 1 s of the left channel.
        synth.SetControl(rpm, 1f);
        for (int block = 0; block < 8; block++) {
            synth.Render(buffer);
        }
        int written = 0;
        while (written < mono.Length) {
            synth.Render(buffer);
            for (int frame = 0; frame < BlockFrames && written < mono.Length; frame++) {
                mono[written++] = buffer[frame * 2];
            }
        }

        float fundamentalMag = GoertzelMagnitude(mono, fundamental);
        float halfMag = GoertzelMagnitude(mono, fundamental * 0.5f);
        float oneAndHalfMag = GoertzelMagnitude(mono, fundamental * 1.5f);
        Check(fundamentalMag > 3f * MathF.Max(halfMag, 1e-9f),
            $"fundamental dominates the half-order bin (fund={fundamentalMag:G4}, half={halfMag:G4})");
        Check(fundamentalMag > 3f * MathF.Max(oneAndHalfMag, 1e-9f),
            $"fundamental dominates the non-integer 1.5× bin (fund={fundamentalMag:G4}, 1.5x={oneAndHalfMag:G4})");
        Check(fundamentalMag > 0.02f, $"fundamental has audible energy at full load (mag={fundamentalMag:G4})");
    }

    // -------------------------------------------------------------------------------------------
    // Reset() must reproduce the same stream from the same control sequence (deterministic restart).
    // -------------------------------------------------------------------------------------------
    static void TestResetReproducibility() {
        var synth = new ElectricMotorFallbackSynth(SampleRate);
        var first = new float[BlockSamples * 16];
        var second = new float[BlockSamples * 16];
        var buffer = new float[BlockSamples];

        RenderSequence(synth, first, buffer);
        synth.Reset();
        RenderSequence(synth, second, buffer);

        int mismatches = 0;
        for (int i = 0; i < first.Length; i++) {
            if (BitConverter.SingleToInt32Bits(first[i]) != BitConverter.SingleToInt32Bits(second[i])) {
                mismatches++;
            }
        }

        Check(mismatches == 0, $"Reset() reproduces the same stream (mismatches={mismatches})");
    }

    // -------------------------------------------------------------------------------------------
    // Render must not allocate managed memory (preallocated state only).
    // -------------------------------------------------------------------------------------------
    static void TestNoRenderAllocation() {
        var synth = new ElectricMotorFallbackSynth(SampleRate);
        var buffer = new float[BlockSamples];
        synth.SetControl(4200f, 0.8f);
        for (int i = 0; i < 4; i++) {
            synth.Render(buffer); // warm up JIT/phases before measuring
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int block = 0; block < 64; block++) {
            synth.SetControl(4200f + block, 0.8f);
            synth.Render(buffer);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Check(allocated <= 64, $"Render does not allocate managed memory (allocated={allocated} bytes)");
    }

    // -------------------------------------------------------------------------------------------
    // Motor frame contract: availability + signed drive/regen semantics.
    // -------------------------------------------------------------------------------------------
    static void TestMotorFrameContract() {
        var unavailable = default(ElectricMotorAudioFrame);
        Check(!unavailable.IsAvailable, "default motor frame is unavailable");
        Check(unavailable.State == ElectricMotorAudioState.Unknown, "default motor frame state is Unknown");

        var driving = new ElectricMotorAudioFrame {
            State = ElectricMotorAudioState.Active,
            Rpm = AudioValue.Simulated(2100f),
            TorqueNm = AudioValue.Simulated(900f),
            PowerKw = AudioValue.Simulated(120f),
        };
        Check(driving.IsAvailable, "active motor frame with rpm is available");
        Check(driving.IsDriving && !driving.IsRegenerating, "positive power => driving");

        var regen = new ElectricMotorAudioFrame {
            State = ElectricMotorAudioState.Active,
            Rpm = AudioValue.Simulated(1800f),
            TorqueNm = AudioValue.Simulated(-600f),
            PowerKw = AudioValue.Simulated(-70f),
        };
        Check(regen.IsAvailable && regen.IsRegenerating && !regen.IsDriving,
            "negative power => regenerating");
        Check(MathF.Abs(regen.PowerKw.OrZero + 70f) < 1e-3f, "signed power keeps the regen sign");
        Check(regen.Rpm.IsAvailable, "simulated rpm is available");
    }

    // -------------------------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------------------------

    static void RenderSequence(ElectricMotorFallbackSynth synth, float[] destination, float[] buffer) {
        int offset = 0;
        for (int block = 0; block < 16; block++) {
            float rpm = 500f + block * 320f;
            float load = (block % 5) / 4f;
            synth.SetControl(rpm, load);
            synth.Render(buffer);
            Array.Copy(buffer, 0, destination, offset, BlockSamples);
            offset += BlockSamples;
        }
    }

    /// <summary>Goertzel magnitude of one frequency bin (normalized by N; deterministic, allocation-free).</summary>
    static float GoertzelMagnitude(ReadOnlySpan<float> samples, float frequencyHz) {
        int n = samples.Length;
        if (n == 0 || frequencyHz <= 0f || frequencyHz >= SampleRate * 0.5f) {
            return 0f;
        }

        float omega = 2f * MathF.PI * frequencyHz / SampleRate;
        float coeff = 2f * MathF.Cos(omega);
        float s0 = 0f;
        float s1 = 0f;
        float s2 = 0f;
        for (int i = 0; i < n; i++) {
            s0 = samples[i] + coeff * s1 - s2;
            s2 = s1;
            s1 = s0;
        }
        float real = s1 - s2 * MathF.Cos(omega);
        float imaginary = s2 * MathF.Sin(omega);
        return MathF.Sqrt(real * real + imaginary * imaginary) * (2f / n);
    }

    static void Check(bool condition, string message) {
        _checks++;
        if (condition) {
            return;
        }
        _failures++;
        Console.WriteLine($"ElectricAudioTests CHECK FAILED: {message}");
    }

    static void CheckNear(float actual, float expected, float tolerance, string message) {
        bool ok = MathF.Abs(actual - expected) <= tolerance;
        Check(ok, $"{message} (actual={actual:G9}, expected={expected:G9}, tol={tolerance:G3})");
    }
}
