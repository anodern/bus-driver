using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using BusDriver.Core.Audio;
using BusDriver.Core.Vehicle.Powertrain;
using BusDriver.Core.Vfs;

namespace BusDriver.Smoke;

/// <summary>
/// VVVF（异步电机平均 V/f）声音后端的无头验收测试：确定性、无分配、静音/励磁/倒车、载波模式与
/// 滞回/斜率、跨 block 相位连续性、真实频谱（Goertzel/FFT）断言，并导出 WAV + 频谱 CSV 供试听/复核。
///
/// <para><b>覆盖</b>：<c>VvvfAudioProfile</c>（默认值与 VFS 加载/回退/非法回退，含仓库
/// <c>config/audio/vvvf.json</c> 与 <see cref="VvvfAudioProfile.Default"/> 逐字段一致）、
/// <c>VvvfMotorSynth</c>、以及 <c>ElectricMotorFallbackSynth</c> 的新 <see cref="IMotorSynth"/>
/// 入口与<b>倒车静音回归修复</b>（负 rpm 仍可听，且与 +rpm 逐样本一致）。</para>
///
/// <para>输出 <c>VvvfAudioTests: N checks, M failures</c> 与 PASS/FAIL；<c>Run</c> 返回 0/1。
/// 产物目录：<c>BUSDRIVER_VVVF_ARTIFACT_DIR</c>，未设置则 <c>&lt;repo&gt;/recon/vvvf-audio/</c>。</para>
/// </summary>
public static class VvvfAudioTests {
    private const int SampleRate = 48000;
    private const int BlockFrames = 512;
    private const int BlockSamples = BlockFrames * 2;
    private const int FftSize = 1 << 17;
    private const float NyquistGuard = 0.45f * SampleRate;

    private static int _checks;
    private static int _failures;

    public static int Run() {
        _checks = 0;
        _failures = 0;

        Console.WriteLine($"[vvvf] sampleRate={SampleRate} blockFrames={BlockFrames} profile={nameof(VvvfAudioProfile.Default)}");

        TestProfileDefaults();
        TestProfileLoader();
        TestGenericSynthInterfaceAndReverse();
        TestDeterminism();
        TestNoRenderAllocation();
        TestSilenceAndExcitationHum();
        TestVvvfReverse();
        TestCarrierFixedAndSlew();
        TestCarrierModesAndHysteresis();
        TestCrossBlockContinuity();
        TestHostileControls();
        TestSpectrumDriveOrdersAndSidebands();
        TestSpectrumCarrierSidebands();
        TestTractionVersusRegenSpectrum();
        TestArtifacts();

        Console.WriteLine($"VvvfAudioTests: {_checks} checks, {_failures} failures");
        if (_failures == 0) {
            Console.WriteLine("VvvfAudioTests PASS");
            return 0;
        }

        Console.WriteLine("VvvfAudioTests FAIL");
        return 1;
    }

    // =============================================================================================
    // 1. Profile: built-in defaults + exact schema values.
    // =============================================================================================
    private static void TestProfileDefaults() {
        VvvfAudioProfile profile = VvvfAudioProfile.Default;

        Check(profile.SchemaVersion == 1, $"default schema_version == 1 (actual={profile.SchemaVersion})");
        Check(profile.Carrier.Mode == VvvfCarrierMode.Fixed, $"default carrier mode Fixed (actual={profile.Carrier.Mode})");
        CheckNear(profile.Carrier.FixedHz, 4000f, 1e-6f, "default carrier.fixed_hz");
        CheckNear(profile.Carrier.SyncPulseRatio, 15f, 1e-6f, "default carrier.sync_pulse_ratio");
        Check(profile.Carrier.Segmented.Count == 3, $"default carrier.segmented has 3 bands (actual={profile.Carrier.Segmented.Count})");
        CheckNear(profile.Carrier.Segmented[0].MaxElectricalHz, 45f, 1e-6f, "default segmented[0].max_electrical_hz");
        CheckNear(profile.Carrier.Segmented[0].CarrierHz, 2000f, 1e-6f, "default segmented[0].carrier_hz");
        CheckNear(profile.Carrier.Segmented[1].MaxElectricalHz, 110f, 1e-6f, "default segmented[1].max_electrical_hz");
        CheckNear(profile.Carrier.Segmented[1].CarrierHz, 3200f, 1e-6f, "default segmented[1].carrier_hz");
        CheckNear(profile.Carrier.Segmented[2].CarrierHz, 5000f, 1e-6f, "default segmented[2].carrier_hz");
        CheckNear(profile.Carrier.HysteresisHz, 4f, 1e-6f, "default carrier.hysteresis_hz");
        CheckNear(profile.Carrier.SlewHzPerSecond, 8000f, 1e-6f, "default carrier.slew_hz_per_second");

        Check(profile.Harmonics.ElectromagneticOrders.Count == 5, "default harmonics has 5 orders");
        CheckOrders(profile.Harmonics.ElectromagneticOrders, new[] { 1, 2, 3, 6, 12 }, "default electromagnetic_orders");
        CheckWeights(profile.Harmonics.Weights, new[] { 0.5f, 0.2f, 0.12f, 0.1f, 0.08f }, "default harmonic weights");
        Check(profile.Harmonics.SlipSidebandOrders.Count == 2, "default slip sideband orders count == 2");
        CheckNear(profile.Harmonics.SlipSidebandWeight, 0.18f, 1e-6f, "default harmonics.slip_sideband_weight");
        float weightSum = 0f;
        foreach (float weight in profile.Harmonics.Weights) {
            weightSum += weight;
        }
        CheckNear(weightSum, 1f, 1e-6f, "default harmonic weights sum to 1");

        CheckNear(profile.CarrierBand.SidebandWeight, 0.22f, 1e-6f, "default carrier_band.sideband_weight");
        CheckNear(profile.CarrierBand.NoiseWeight, 0.05f, 1e-6f, "default carrier_band.noise_weight");
        CheckNear(profile.CarrierBand.NoiseBwHz, 1200f, 1e-6f, "default carrier_band.noise_bw_hz");

        Check(profile.Resonances.Count == 2, $"default resonances count == 2 (actual={profile.Resonances.Count})");
        CheckNear(profile.Resonances[0].FreqHz, 320f, 1e-6f, "default resonances[0].freq_hz");
        CheckNear(profile.Resonances[0].Q, 6f, 1e-6f, "default resonances[0].q");
        CheckNear(profile.Resonances[0].Gain, 0.18f, 1e-6f, "default resonances[0].gain");
        Check(profile.Resonances[0].DriveOrder == 2, "default resonances[0].drive_order == 2");
        CheckNear(profile.Resonances[1].FreqHz, 780f, 1e-6f, "default resonances[1].freq_hz");
        Check(profile.Resonances[1].DriveOrder == 6, "default resonances[1].drive_order == 6");

        CheckNear(profile.Texture.NoiseHz, 900f, 1e-6f, "default texture.noise_hz");
        CheckNear(profile.Texture.NoiseGain, 0.05f, 1e-6f, "default texture.noise_gain");

        CheckNear(profile.Traction.DriveGain, 1.0f, 1e-6f, "default traction.drive_gain");
        CheckNear(profile.Traction.CoastGain, 0.55f, 1e-6f, "default traction.coast_gain");
        CheckNear(profile.Traction.RegenGain, 0.8f, 1e-6f, "default traction.regen_gain");
        CheckNear(profile.Traction.DriveOrderBoost, 1.0f, 1e-6f, "default traction.drive_order_boost");
        CheckNear(profile.Traction.RegenSidebandBoost, 1.3f, 1e-6f, "default traction.regen_sideband_boost");

        CheckNear(profile.ZeroSpeed.ExcitationHumHz, 90f, 1e-6f, "default zero_speed.excitation_hum_hz");
        CheckNear(profile.ZeroSpeed.ExcitationHumGain, 0.04f, 1e-6f, "default zero_speed.excitation_hum_gain");
        CheckNear(profile.Output.SoftKnee, 0.55f, 1e-6f, "default output.soft_knee");
        CheckNear(profile.Output.HardLimit, 0.6f, 1e-6f, "default output.hard_limit");
    }

    // =============================================================================================
    // 2. Profile loader: null/missing/invalid VFS inputs fall back, repo config parses to defaults.
    // =============================================================================================
    private static void TestProfileLoader() {
        VvvfAudioProfile nullDefault = VvvfAudioProfileLoader.Load(null, out string nullStatus);
        Check(nullStatus.StartsWith("NoVfs", StringComparison.Ordinal),
            $"null VFS -> NoVfs status (actual='{nullStatus}')");
        CheckProfilesEqual(nullDefault, VvvfAudioProfile.Default, "null VFS profile equals built-in default");

        VvvfAudioProfile nullVfsDefault = VvvfAudioProfileLoader.Load(NullVfs.Instance, out string nullVfsStatus);
        Check(nullVfsStatus.StartsWith("NoVfs", StringComparison.Ordinal),
            $"NullVfs -> NoVfs status (actual='{nullVfsStatus}')");
        CheckProfilesEqual(nullVfsDefault, VvvfAudioProfile.Default, "NullVfs profile equals built-in default");

        var missing = new MapVfs();
        VvvfAudioProfile missingDefault = VvvfAudioProfileLoader.Load(missing, "audio/vvvf.json", out string missingStatus);
        Check(missingStatus.StartsWith("BuiltInDefault", StringComparison.Ordinal),
            $"missing file -> BuiltInDefault (actual='{missingStatus}')");
        CheckProfilesEqual(missingDefault, VvvfAudioProfile.Default, "missing file profile equals built-in default");

        var invalid = new MapVfs {
            ["audio/vvvf.json"] = "{ \"schema_version\": 2 }",
        };
        VvvfAudioProfile invalidDefault = VvvfAudioProfileLoader.Load(invalid, "audio/vvvf.json", out string invalidStatus);
        Check(invalidStatus.StartsWith("InvalidFallback", StringComparison.Ordinal),
            $"bad schema version -> InvalidFallback (actual='{invalidStatus}')");
        Check(invalidStatus.Contains("schema_version", StringComparison.Ordinal),
            "invalid fallback status names the offending field");
        CheckProfilesEqual(invalidDefault, VvvfAudioProfile.Default, "invalid profile falls back to default values");

        var brokenJson = new MapVfs { ["audio/vvvf.json"] = "{ this is not json" };
        VvvfAudioProfile broken = VvvfAudioProfileLoader.Load(brokenJson, "audio/vvvf.json", out string brokenStatus);
        Check(brokenStatus.StartsWith("InvalidFallback", StringComparison.Ordinal),
            $"broken JSON -> InvalidFallback (actual='{brokenStatus}')");
        CheckProfilesEqual(broken, VvvfAudioProfile.Default, "broken JSON falls back to default values");

        var throwing = new ThrowingVfs();
        VvvfAudioProfile throwingProfile = VvvfAudioProfileLoader.Load(throwing, "audio/vvvf.json", out string throwingStatus);
        Check(throwingStatus.StartsWith("InvalidFallback", StringComparison.Ordinal),
            $"VFS read throws -> InvalidFallback, never an exception (actual='{throwingStatus}')");
        CheckProfilesEqual(throwingProfile, VvvfAudioProfile.Default, "throwing VFS falls back to default values");

        // Forward compatibility: unknown keys are ignored, known keys are honoured.
        var custom = new MapVfs {
            ["audio/vvvf.json"] = """
            {
              "schema_version": 1,
              "future_extension": { "whatever": [1, 2, 3] },
              "carrier": {
                "mode": "synchronous",
                "fixed_hz": 5000,
                "sync_pulse_ratio": 21,
                "hysteresis_hz": 6,
                "slew_hz_per_second": 12000
              },
              "harmonics": { "electromagnetic_orders": [1, 2, 4], "weights": [0.6, 0.3, 0.1] },
              "output": { "soft_knee": 0.4, "hard_limit": 0.5 }
            }
            """,
        };
        VvvfAudioProfile loaded = VvvfAudioProfileLoader.Load(custom, "audio/vvvf.json", out string loadedStatus);
        Check(loadedStatus.StartsWith("LoadedFromVfs", StringComparison.Ordinal),
            $"valid custom profile -> LoadedFromVfs (actual='{loadedStatus}')");
        Check(loaded.Carrier.Mode == VvvfCarrierMode.Synchronous, "custom carrier.mode parsed as Synchronous");
        CheckNear(loaded.Carrier.FixedHz, 5000f, 1e-4f, "custom carrier.fixed_hz parsed");
        CheckNear(loaded.Carrier.SyncPulseRatio, 21f, 1e-4f, "custom carrier.sync_pulse_ratio parsed");
        CheckNear(loaded.Carrier.HysteresisHz, 6f, 1e-4f, "custom carrier.hysteresis_hz parsed");
        CheckNear(loaded.Carrier.SlewHzPerSecond, 12000f, 1e-4f, "custom carrier.slew_hz_per_second parsed");
        CheckOrders(loaded.Harmonics.ElectromagneticOrders, new[] { 1, 2, 4 }, "custom electromagnetic_orders parsed");
        CheckNear(loaded.Output.SoftKnee, 0.4f, 1e-4f, "custom output.soft_knee parsed");
        CheckNear(loaded.Output.HardLimit, 0.5f, 1e-4f, "custom output.hard_limit parsed");
        CheckNear(loaded.Traction.DriveGain, 1.0f, 1e-4f, "omitted section keeps built-in default");

        // The repository config overlay must parse and be field-identical to the built-in default.
        string? repoRoot = FindRepoRoot();
        bool configChecked = false;
        if (repoRoot != null) {
            string configDir = Path.Combine(repoRoot, "config");
            if (Directory.Exists(Path.Combine(configDir, "audio"))) {
                VvvfAudioProfile configProfile = VvvfAudioProfileLoader.Load(
                    new DirectoryFs(configDir), out string configStatus);
                Check(configStatus.StartsWith("LoadedFromVfs", StringComparison.Ordinal),
                    $"repo config/audio/vvvf.json -> LoadedFromVfs (actual='{configStatus}')");
                CheckProfilesEqual(configProfile, VvvfAudioProfile.Default,
                    "repo config/audio/vvvf.json equals the built-in default profile (every field)");
                configChecked = true;
                Console.WriteLine($"[vvvf] config profile: {configStatus}");
            } else {
                Console.WriteLine("[vvvf] SKIP repo config check: config/audio/vvvf.json missing");
            }
        }
        Check(configChecked, "repo config/audio/vvvf.json was parsed (repo root found)");

        // A synth built from the in-repo config must behave identically to the default profile.
        if (repoRoot != null) {
            VvvfAudioProfile configProfile = VvvfAudioProfileLoader.Load(
                new DirectoryFs(Path.Combine(repoRoot, "config")), out _);
            CheckSynthsEquivalent(configProfile, "config profile synth matches default profile synth");
        }
    }

    // =============================================================================================
    // 3. Generic synth: IMotorSynth entry, Enabled gating, reverse-rpm regression fix.
    // =============================================================================================
    private static void TestGenericSynthInterfaceAndReverse() {
        // Reverse-silence regression: -2000 rpm must be audible and sample-identical to +2000 rpm.
        var forward = new ElectricMotorFallbackSynth(SampleRate);
        var reverse = new ElectricMotorFallbackSynth(SampleRate);
        forward.SetControl(2000f, 0.7f);
        reverse.SetControl(-2000f, 0.7f);

        var bufferForward = new float[BlockSamples];
        var bufferReverse = new float[BlockSamples];
        int mismatches = 0;
        float forwardPeak = 0f;
        float reversePeak = 0f;
        for (int block = 0; block < 48; block++) {
            forward.Render(bufferForward);
            reverse.Render(bufferReverse);
            for (int i = 0; i < BlockSamples; i++) {
                if (BitConverter.SingleToInt32Bits(bufferForward[i]) != BitConverter.SingleToInt32Bits(bufferReverse[i])) {
                    mismatches++;
                }
                forwardPeak = MathF.Max(forwardPeak, MathF.Abs(bufferForward[i]));
                reversePeak = MathF.Max(reversePeak, MathF.Abs(bufferReverse[i]));
            }
        }

        Check(mismatches == 0, $"generic synth: -2000 rpm renders sample-identical to +2000 rpm (mismatches={mismatches})");
        Check(reversePeak > 0.02f, $"generic synth: reverse rpm is audible (peak={reversePeak:G4})");
        CheckNear(reversePeak, forwardPeak, 1e-6f, "generic synth: reverse peak equals forward peak");
        CheckNear(ElectricMotorFallbackSynth.FundamentalFrequencyHz(-3000f), 200f, 1e-4f,
            "generic synth: FundamentalFrequencyHz(-3000) uses |rpm|");
        Check(ElectricMotorFallbackSynth.FundamentalFrequencyHz(0f) == 0f,
            "generic synth: 0 rpm fundamental is 0 Hz");

        // IMotorSynth interface: SetControl(in MotorSynthControl) honours Enabled.
        IMotorSynth interfaceSynth = new ElectricMotorFallbackSynth(SampleRate);
        var blocked = new MotorSynthControl { Rpm = 3000f, Load01 = 0.8f, Enabled = false };
        interfaceSynth.SetControl(blocked);
        var buffer = new float[BlockSamples];
        for (int block = 0; block < 40; block++) {
            interfaceSynth.Render(buffer);
        }
        float disabledPeak = 0f;
        for (int block = 0; block < 20; block++) {
            interfaceSynth.Render(buffer);
            foreach (float sample in buffer) {
                disabledPeak = MathF.Max(disabledPeak, MathF.Abs(sample));
            }
        }
        Check(disabledPeak == 0f, $"generic synth IMotorSynth: Enabled=false fades to exact silence (peak={disabledPeak:G9})");

        var enabled = new MotorSynthControl { Rpm = 3000f, Load01 = 0.8f, Enabled = true };
        interfaceSynth.SetControl(enabled);
        float enabledRms = MeasureRms(RenderMono(interfaceSynth, enabled, 1.0f, 0.3f));
        Check(enabledRms > 0.02f, $"generic synth IMotorSynth: Enabled=true with rpm is audible (rms={enabledRms:G4})");
    }

    // =============================================================================================
    // 4. Determinism: identical control sequences -> bit-identical samples.
    // =============================================================================================
    private static void TestDeterminism() {
        var a = new VvvfMotorSynth(SampleRate);
        var b = new VvvfMotorSynth(SampleRate);
        var bufferA = new float[BlockSamples];
        var bufferB = new float[BlockSamples];
        int mismatches = 0;

        for (int block = 0; block < 64; block++) {
            MotorSynthControl control = block switch {
                < 8 => Control(rpm: block * 250f, load: 0.2f, driving: true, carrier: 4000f,
                    modulation: MotorModulationMode.FixedCarrier),
                < 20 => Control(rpm: 2000f + (block - 8) * 120f, load: 0.9f, driving: true, slip: 0.05f,
                    carrier: 4000f, modulation: MotorModulationMode.FixedCarrier),
                < 32 => Control(rpm: 3400f - (block - 20) * 80f, load: 0.1f, coasting: true, slip: -0.02f,
                    carrier: 3200f, modulation: MotorModulationMode.FixedCarrier),
                < 44 => Control(rpm: 2400f, load: 0.6f, regenerating: true, slip: -0.1f,
                    carrier: 3200f, modulation: MotorModulationMode.SegmentedCarrier),
                < 56 => Control(rpm: 600f, load: 0.0f, driving: false, excitation: true,
                    carrier: 2000f, modulation: MotorModulationMode.SegmentedCarrier),
                _ => Control(rpm: 0f, load: 0f, enabled: false, excitation: true),
            };
            a.SetControl(control);
            b.SetControl(control);
            a.Render(bufferA);
            b.Render(bufferB);
            for (int i = 0; i < BlockSamples; i++) {
                if (BitConverter.SingleToInt32Bits(bufferA[i]) != BitConverter.SingleToInt32Bits(bufferB[i])) {
                    mismatches++;
                }
            }
        }

        Check(mismatches == 0, $"two VVVF synths render bit-identical output for the same sequence (mismatches={mismatches})");
    }

    // =============================================================================================
    // 5. Render must not allocate managed memory.
    // =============================================================================================
    private static void TestNoRenderAllocation() {
        var synth = new VvvfMotorSynth(SampleRate);
        var buffer = new float[BlockSamples];
        MotorSynthControl control = Control(rpm: 1900f, load: 0.8f, driving: true, slip: 0.08f,
            carrier: 4000f, modulation: MotorModulationMode.FixedCarrier);
        synth.SetControl(control);
        for (int i = 0; i < 8; i++) {
            synth.Render(buffer); // warm up JIT, phases, filters, noise
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int block = 0; block < 64; block++) {
            synth.SetControl(control);
            synth.Render(buffer);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Check(allocated <= 64, $"VVVF Render does not allocate managed memory (allocated={allocated} bytes)");
    }

    // =============================================================================================
    // 6. Silence / excitation hum / audible drive.
    // =============================================================================================
    private static void TestSilenceAndExcitationHum() {
        // (a) Disabled inverter at 0 rpm -> exact silence.
        var disabledSynth = new VvvfMotorSynth(SampleRate);
        MotorSynthControl disabled = Control(rpm: 0f, load: 1.0f, enabled: false, excitation: false);
        float[] disabledAudio = RenderMono(disabledSynth, disabled, 1.0f, 0.0f);
        Check(Peak(disabledAudio) == 0f,
            $"Enabled=false at 0 rpm renders exact silence (peak={Peak(disabledAudio):G9})");

        // (b) Enabled + excitation at 0 rpm -> low but non-zero hum at 90 Hz.
        var humSynth = new VvvfMotorSynth(SampleRate);
        MotorSynthControl hum = Control(rpm: 0f, load: 0f, enabled: true, excitation: true, driving: false);
        float[] humAudio = RenderMono(humSynth, hum, 2.0f, 0.5f);
        float humRms = MeasureRms(humAudio);
        float humPeak = Peak(humAudio);
        double humMag = GoertzelMagnitude(humAudio, 90f);
        double humHalf = GoertzelMagnitude(humAudio, 45f);
        Check(humRms > 0.004f, $"Enabled+Excitation at 0 rpm produces a low hum (rms={humRms:G4})");
        Check(humPeak < 0.1f, $"excitation hum stays low level (peak={humPeak:G4})");
        Check(humMag > 3.0 * Math.Max(humHalf, 1e-9), $"hum energy is at 90 Hz, not 45 Hz (90Hz={humMag:G4}, 45Hz={humHalf:G4})");
        Check(humSynth.HumEnvelope > 0.9f, $"hum envelope settled high (hum={humSynth.HumEnvelope:G4})");
        Console.WriteLine($"[vvvf] excitation hum: rms={humRms:G4} peak={humPeak:G4} H(90Hz)={humMag:G4}");

        // (c) Enabled, 0 rpm, excitation disabled -> silence (no sustained hum without excitation).
        var quietSynth = new VvvfMotorSynth(SampleRate);
        MotorSynthControl quiet = Control(rpm: 0f, load: 0f, enabled: true, excitation: false);
        float[] quietAudio = RenderMono(quietSynth, quiet, 1.0f, 0.2f);
        Check(Peak(quietAudio) == 0f,
            $"Enabled without excitation at 0 rpm stays silent (peak={Peak(quietAudio):G9})");

        // (d) Enabled with rpm -> audible.
        var runSynth = new VvvfMotorSynth(SampleRate);
        MotorSynthControl run = Control(rpm: 1200f, load: 0.6f, driving: true, carrier: 4000f,
            modulation: MotorModulationMode.FixedCarrier);
        float[] runAudio = RenderMono(runSynth, run, 1.5f, 0.4f);
        float runRms = MeasureRms(runAudio);
        Check(runRms > 0.02f, $"Enabled with rpm is audible (rms={runRms:G4})");
        Console.WriteLine($"[vvvf] drive 1200 rpm: rms={runRms:G4} peak={Peak(runAudio):G4}");

        // (e) Enabled -> disabled transition reaches exact silence (no sustained hum).
        var fadeSynth = new VvvfMotorSynth(SampleRate);
        RenderMono(fadeSynth, Control(rpm: 1500f, load: 0.5f, driving: true, excitation: true,
            carrier: 4000f, modulation: MotorModulationMode.FixedCarrier), 0.5f, 0f);
        float[] faded = RenderMono(fadeSynth, Control(rpm: 0f, load: 0f, enabled: false, excitation: true), 0.6f, 0.3f);
        float fadedPeak = 0f;
        for (int i = faded.Length / 2; i < faded.Length; i++) {
            fadedPeak = MathF.Max(fadedPeak, MathF.Abs(faded[i]));
        }
        Check(fadedPeak == 0f, $"disabling reaches exact silence after the fade (peak={fadedPeak:G9})");
        Check(fadeSynth.EnableEnvelope == 0f, "Enable envelope snapped to 0 (exact silence path)");
    }

    // =============================================================================================
    // 7. VVVF reverse: -rpm must be audible and identical to +rpm at the same |f_e|.
    // =============================================================================================
    private static void TestVvvfReverse() {
        MotorSynthControl Base(bool reverse) => Control(
            rpm: reverse ? -1900f : 1900f,
            load: 0.7f,
            electricalHz: 0f, // derived from |rpm| × pole pairs
            driving: true,
            slip: 0.05f,
            polePairs: 2,
            carrier: 4000f,
            modulation: MotorModulationMode.FixedCarrier);

        var forwardSynth = new VvvfMotorSynth(SampleRate);
        var reverseSynth = new VvvfMotorSynth(SampleRate);
        float[] forward = RenderMono(forwardSynth, Base(false), 2.0f, 0.5f);
        float[] reverse = RenderMono(reverseSynth, Base(true), 2.0f, 0.5f);

        Check(Peak(reverse) > 0.02f, $"VVVF: reverse rpm (-1900) is audible (peak={Peak(reverse):G4})");
        int mismatches = 0;
        int length = Math.Min(forward.Length, reverse.Length);
        for (int i = 0; i < length; i++) {
            if (BitConverter.SingleToInt32Bits(forward[i]) != BitConverter.SingleToInt32Bits(reverse[i])) {
                mismatches++;
            }
        }
        Check(mismatches == 0, $"VVVF: -1900 rpm renders sample-identical to +1900 rpm (mismatches={mismatches})");
        float fe = 1900f / 60f * 2f;
        double mag = GoertzelMagnitude(reverse, fe);
        Check(mag > 0.02, $"VVVF reverse spectrum peaks at |f_e|={fe:F2} Hz (mag={mag:G4})");
        Console.WriteLine($"[vvvf] reverse 1900 rpm: peak={Peak(reverse):G4} H(|fe|={fe:F2}Hz)={mag:G4}");
    }

    // =============================================================================================
    // 8. Fixed carrier + slew limiting.
    // =============================================================================================
    private static void TestCarrierFixedAndSlew() {
        var synth = new VvvfMotorSynth(SampleRate);
        var buffer = new float[BlockSamples];
        MotorSynthControl fixedCarrier = Control(rpm: 1900f, load: 0.7f, driving: true,
            carrier: 4000f, modulation: MotorModulationMode.FixedCarrier);
        synth.SetControl(fixedCarrier);
        for (int block = 0; block < 60; block++) {
            synth.Render(buffer);
        }
        CheckNear(synth.SmoothedCarrierHz, 4000f, 0.5f, "fixed carrier settles at the commanded 4000 Hz");
        CheckNear(synth.TargetCarrierHz, 4000f, 1e-3f, "fixed carrier target equals the commanded value");

        // Slew: 2000 -> 5000 Hz must be bounded by slew_hz_per_second (8000 Hz/s).
        var slewSynth = new VvvfMotorSynth(SampleRate);
        MotorSynthControl low = Control(rpm: 1900f, load: 0.7f, driving: true,
            carrier: 2000f, modulation: MotorModulationMode.FixedCarrier);
        slewSynth.SetControl(low);
        for (int block = 0; block < 60; block++) {
            slewSynth.Render(buffer);
        }
        CheckNear(slewSynth.SmoothedCarrierHz, 2000f, 0.5f, "carrier starts at 2000 Hz");

        MotorSynthControl high = Control(rpm: 1900f, load: 0.7f, driving: true,
            carrier: 5000f, modulation: MotorModulationMode.FixedCarrier);
        slewSynth.SetControl(high);
        float maxStepPerBlock = 0f;
        float maxCarrier = float.MinValue;
        float previous = slewSynth.SmoothedCarrierHz;
        for (int block = 0; block < 80; block++) {
            slewSynth.Render(buffer);
            float current = slewSynth.SmoothedCarrierHz;
            maxStepPerBlock = MathF.Max(maxStepPerBlock, MathF.Abs(current - previous));
            maxCarrier = MathF.Max(maxCarrier, current);
            previous = current;
        }
        float allowedStep = 8000f * BlockFrames / SampleRate;
        Check(maxStepPerBlock <= allowedStep + 0.5f,
            $"carrier slew is bounded ({maxStepPerBlock:F2} Hz/block <= {allowedStep:F2} Hz/block)");
        Check(maxCarrier <= 5000f + 0.5f, $"carrier does not overshoot the target (max={maxCarrier:F2} Hz)");
        CheckNear(slewSynth.SmoothedCarrierHz, 5000f, 0.5f, "carrier reaches 5000 Hz after the slew");

        // Target clamping keeps the carrier below the 0.45×Fs anti-aliasing guard.
        var clampSynth = new VvvfMotorSynth(SampleRate);
        clampSynth.SetControl(Control(rpm: 1900f, load: 0.5f, driving: true,
            carrier: 30000f, modulation: MotorModulationMode.FixedCarrier));
        Check(clampSynth.TargetCarrierHz <= NyquistGuard + 1e-3f,
            $"carrier target is clamped to 0.45×Fs ({clampSynth.TargetCarrierHz:F1} <= {NyquistGuard:F1})");
    }

    // =============================================================================================
    // 9. Carrier modes: synchronous ratio tracking + segmented band hysteresis (no chatter).
    // =============================================================================================
    private static void TestCarrierModesAndHysteresis() {
        // --- Synchronous PWM: carrier = sync_pulse_ratio × f_e (profile mode, physics silent). ---
        VvvfAudioProfile synchronousProfile = VvvfAudioProfile.Default with {
            Carrier = VvvfAudioProfile.Default.Carrier with { Mode = VvvfCarrierMode.Synchronous },
        };
        var synchronousSynth = new VvvfMotorSynth(SampleRate, synchronousProfile);
        var buffer = new float[BlockSamples];
        for (int i = 0; i < 2; i++) {
            float fe = i == 0 ? 200f : 100f;
            synchronousSynth.SetControl(Control(rpm: fe * 30f, load: 0.6f, electricalHz: fe,
                driving: true, polePairs: 2));
            for (int block = 0; block < 60; block++) {
                synchronousSynth.Render(buffer);
            }
            float expected = 15f * fe;
            CheckNear(synchronousSynth.SmoothedCarrierHz, expected, expected * 0.01f,
                $"synchronous carrier tracks {expected:F0} Hz (15 × f_e={fe:F0})");
        }

        // --- Segmented: backend-owned band state machine with hysteresis. ---
        VvvfAudioProfile segmentedProfile = VvvfAudioProfile.Default with {
            Carrier = VvvfAudioProfile.Default.Carrier with { Mode = VvvfCarrierMode.Segmented },
        };
        var segmentedSynth = new VvvfMotorSynth(SampleRate, segmentedProfile);

        void Step(double electricalHz) {
            MotorSynthControl segmented = Control(
                rpm: (float)(electricalHz * 30.0), load: 0.6f, electricalHz: (float)electricalHz,
                driving: true, polePairs: 2, carrier: 0f,
                modulation: MotorModulationMode.SegmentedCarrier);
            segmentedSynth.SetControl(segmented);
            segmentedSynth.Render(buffer);
        }

        Step(40.0);
        Check(segmentedSynth.CarrierBandIndex == 0, $"segmented: f_e=40 Hz stays in band 0 (actual={segmentedSynth.CarrierBandIndex})");
        CheckNear(segmentedSynth.TargetCarrierHz, 2000f, 1e-3f, "segmented band 0 commands 2000 Hz");

        Step(46.0); // boundary 45, hysteresis 4 => must stay in band 0 until 49
        Check(segmentedSynth.CarrierBandIndex == 0,
            $"segmented: f_e=46 Hz (edge 45 + hyst 4) stays in band 0 (actual={segmentedSynth.CarrierBandIndex})");
        Step(49.5);
        Check(segmentedSynth.CarrierBandIndex == 1,
            $"segmented: f_e=49.5 Hz crosses the hysteresis band into band 1 (actual={segmentedSynth.CarrierBandIndex})");
        CheckNear(segmentedSynth.TargetCarrierHz, 3200f, 1e-3f, "segmented band 1 commands 3200 Hz");

        Step(46.0); // down edge 45 - 4 = 41 => still band 1
        Check(segmentedSynth.CarrierBandIndex == 1,
            $"segmented: f_e=46 Hz going down stays in band 1 (actual={segmentedSynth.CarrierBandIndex})");
        Step(41.5);
        Check(segmentedSynth.CarrierBandIndex == 1,
            $"segmented: f_e=41.5 Hz stays in band 1 (down edge is 41) (actual={segmentedSynth.CarrierBandIndex})");
        Step(40.5);
        Check(segmentedSynth.CarrierBandIndex == 0,
            $"segmented: f_e=40.5 Hz drops into band 0 (actual={segmentedSynth.CarrierBandIndex})");

        // Oscillation around the 45 Hz edge must not chatter (band 0 for 44..46, band 1 for 44..46 after up-crossing).
        int switches = 0;
        int previousBand = segmentedSynth.CarrierBandIndex;
        for (int i = 0; i < 24; i++) {
            Step(i % 2 == 0 ? 44.0 : 46.0);
            if (segmentedSynth.CarrierBandIndex != previousBand) {
                switches++;
                previousBand = segmentedSynth.CarrierBandIndex;
            }
        }
        Check(switches == 0, $"segmented: ±1 Hz oscillation around the 45 Hz edge causes no chatter (switches={switches})");

        // Cross the upper edge and oscillate around 110 Hz: must latch band 2 and stay there.
        Step(111.0); // > 110 + 4 = 114? no: 111 < 114 -> still band 1
        Check(segmentedSynth.CarrierBandIndex == 1,
            $"segmented: f_e=111 Hz (edge 110 + hyst 4) stays in band 1 (actual={segmentedSynth.CarrierBandIndex})");
        Step(115.0);
        Check(segmentedSynth.CarrierBandIndex == 2,
            $"segmented: f_e=115 Hz crosses into band 2 (actual={segmentedSynth.CarrierBandIndex})");
        CheckNear(segmentedSynth.TargetCarrierHz, 5000f, 1e-3f, "segmented band 2 commands 5000 Hz");
        for (int i = 0; i < 12; i++) {
            Step(i % 2 == 0 ? 109.0 : 111.0);
        }
        Check(segmentedSynth.CarrierBandIndex == 2,
            $"segmented: oscillation around 110 Hz keeps band 2 (actual={segmentedSynth.CarrierBandIndex})");
    }

    // =============================================================================================
    // 10. Cross-block phase continuity: 4096-frame buffer == two 2048-frame blocks.
    // =============================================================================================
    private static void TestCrossBlockContinuity() {
        MotorSynthControl control = Control(rpm: 1900f, load: 0.8f, driving: true, slip: 0.1f,
            carrier: 4000f, modulation: MotorModulationMode.FixedCarrier);

        var single = new VvvfMotorSynth(SampleRate);
        var split = new VvvfMotorSynth(SampleRate);
        single.SetControl(control);
        split.SetControl(control);

        var singleBuffer = new float[4096 * 2];
        var splitBuffer = new float[4096 * 2];
        single.Render(singleBuffer);
        split.Render(splitBuffer.AsSpan(0, 2048 * 2));
        split.Render(splitBuffer.AsSpan(2048 * 2, 2048 * 2));

        float maxDifference = 0f;
        for (int i = 0; i < singleBuffer.Length; i++) {
            maxDifference = MathF.Max(maxDifference, MathF.Abs(singleBuffer[i] - splitBuffer[i]));
        }
        Check(maxDifference <= 1e-6f,
            $"one 4096-frame render equals two 2048-frame blocks across the block boundary (maxDiff={maxDifference:G4})");

        // The same holds across uneven block sizes (prime-ish block lengths).
        var odd = new VvvfMotorSynth(SampleRate);
        odd.SetControl(control);
        var oddBuffer = new float[4096 * 2];
        int offsetFrames = 0;
        int[] chunkFrames = { 777, 1024, 1295, 1000 };
        foreach (int frames in chunkFrames) {
            odd.Render(oddBuffer.AsSpan(offsetFrames * 2, frames * 2));
            offsetFrames += frames;
        }
        float oddDifference = 0f;
        for (int i = 0; i < oddBuffer.Length; i++) {
            oddDifference = MathF.Max(oddDifference, MathF.Abs(singleBuffer[i] - oddBuffer[i]));
        }
        Check(oddDifference <= 1e-6f,
            $"uneven block sizes (777/1024/1295/1000) remain sample-continuous (maxDiff={oddDifference:G4})");
    }

    // =============================================================================================
    // 11. Hostile controls: finite output, soft limit holds, state recovers via Reset.
    // =============================================================================================
    private static void TestHostileControls() {
        var synth = new VvvfMotorSynth(SampleRate);
        var buffer = new float[BlockSamples];
        bool finite = true;
        float peak = 0f;

        for (int block = 0; block < 96; block++) {
            MotorSynthControl hostile = (block % 12) switch {
                0 => Control(rpm: float.NaN, load: float.NaN, electricalHz: float.NaN, slip: float.NaN,
                    carrier: float.NaN, modulation: MotorModulationMode.FixedCarrier, voltage: float.NaN),
                1 => Control(rpm: float.PositiveInfinity, load: float.NegativeInfinity,
                    electricalHz: float.PositiveInfinity, slip: float.NegativeInfinity,
                    carrier: float.PositiveInfinity, modulation: MotorModulationMode.SynchronousPwm),
                2 => Control(rpm: -30000f, load: 42f, electricalHz: 5000f, slip: -12f,
                    carrier: 30000f, modulation: MotorModulationMode.FixedCarrier, flux: -3f, voltage: -9f),
                3 => Control(rpm: 30000f, load: 1e9f, electricalHz: 0f, slip: 1e9f,
                    carrier: 0f, modulation: MotorModulationMode.SegmentedCarrier, polePairs: 99),
                4 => Control(rpm: 0f, load: 0f, enabled: false, excitation: true),
                5 => Control(rpm: 3000f, load: 1f, driving: true, regenerating: true, slip: 0.5f,
                    carrier: 4000f, modulation: MotorModulationMode.FixedCarrier),
                6 => Control(rpm: -1500f, load: 0.5f, regenerating: true, slip: -0.5f,
                    carrier: 6000f, modulation: MotorModulationMode.SegmentedCarrier),
                7 => Control(rpm: 12f, load: 0.1f, driving: true, excitation: true, carrier: 2000f,
                    modulation: MotorModulationMode.SynchronousPwm),
                8 => Control(rpm: 0f, load: 1f, enabled: true, excitation: true),
                9 => Control(rpm: 40000f, load: 1f, driving: true, slip: 0.3f, polePairs: 16,
                    carrier: 4000f, modulation: MotorModulationMode.FixedCarrier),
                10 => Control(rpm: -40000f, load: 0f, coasting: true, slip: -0.3f, polePairs: 16,
                    carrier: 4000f, modulation: MotorModulationMode.FixedCarrier),
                _ => Control(rpm: 950f, load: 0.7f, driving: true, slip: 0.1f, excitation: true,
                    carrier: 4000f, modulation: MotorModulationMode.FixedCarrier),
            };
            synth.SetControl(hostile);
            synth.Render(buffer);
            foreach (float sample in buffer) {
                if (!float.IsFinite(sample)) {
                    finite = false;
                } else {
                    peak = MathF.Max(peak, MathF.Abs(sample));
                }
            }
        }

        Check(finite, "hostile controls keep every rendered sample finite");
        Check(peak <= 0.6f + 1e-6f, $"soft/hard limiter keeps peak <= 0.6 (peak={peak:G6})");
        Check(peak > 0.01f, $"hostile sequence still produced audible output somewhere (peak={peak:G6})");

        synth.Reset();
        synth.SetControl(Control(rpm: 1900f, load: 0.8f, driving: true, carrier: 4000f,
            modulation: MotorModulationMode.FixedCarrier));
        float[] afterReset = RenderMono(synth, Control(rpm: 1900f, load: 0.8f, driving: true,
            carrier: 4000f, modulation: MotorModulationMode.FixedCarrier), 1.0f, 0.2f);
        Check(Peak(afterReset) > 0.02f && Peak(afterReset) <= 0.6f,
            $"synth recovers after Reset (peak={Peak(afterReset):G4})");
    }

    // =============================================================================================
    // 12. Spectral verification: electromagnetic orders + slip sidebands (drive).
    // =============================================================================================
    private static void TestSpectrumDriveOrdersAndSidebands() {
        const float rpm = 1900f;
        const float polePairs = 2f;
        const float slip = 0.1f;
        const float carrier = 4000f;
        float fe = rpm / 60f * polePairs; // 63.333 Hz

        var synth = new VvvfMotorSynth(SampleRate);
        MotorSynthControl drive = Control(rpm: rpm, load: 0.8f, electricalHz: fe, driving: true,
            slip: slip, polePairs: (int)polePairs, carrier: carrier,
            modulation: MotorModulationMode.FixedCarrier);
        float[] audio = RenderMono(synth, drive, 4.0f, 0.5f);

        double magFe = GoertzelMagnitude(audio, fe);
        double magOrder2 = GoertzelMagnitude(audio, 2f * fe);
        double magOrder3 = GoertzelMagnitude(audio, 3f * fe);
        double magHalfOrder = GoertzelMagnitude(audio, 1.5f * fe);
        double magSlipPlus = GoertzelMagnitude(audio, fe * (1f + slip));
        double magSlipMinus = GoertzelMagnitude(audio, fe * (1f - slip));
        double magOffPlus = GoertzelMagnitude(audio, fe * (1f + 2f * slip));
        double magOffMinus = GoertzelMagnitude(audio, fe * (1f - 2f * slip));

        Check(magFe > 0.02, $"spectrum: fundamental f_e={fe:F2} Hz has audible energy (mag={magFe:G4})");
        Check(magFe > 3.0 * Math.Max(magHalfOrder, 1e-9),
            $"spectrum: f_e dominates the non-integer 1.5×f_e bin (fe={magFe:G4}, 1.5fe={magHalfOrder:G4})");
        Check(magOrder2 > 0.20 * magFe,
            $"spectrum: 2nd electromagnetic order (2·f_e) is present (2fe={magOrder2:G4}, fe={magFe:G4})");
        Check(magOrder3 > 0.12 * magFe,
            $"spectrum: 3rd electromagnetic order (3·f_e) is present (3fe={magOrder3:G4}, fe={magFe:G4})");
        Check(magSlipPlus > 2.0 * Math.Max(magOffPlus, 1e-9),
            $"spectrum: slip sideband f_e·(1+slip)={fe * (1f + slip):F2} Hz dominates the off-side bin "
            + $"(side={magSlipPlus:G4}, off={magOffPlus:G4})");
        Check(magSlipMinus > 2.0 * Math.Max(magOffMinus, 1e-9),
            $"spectrum: slip sideband f_e·(1-slip)={fe * (1f - slip):F2} Hz dominates the off-side bin "
            + $"(side={magSlipMinus:G4}, off={magOffMinus:G4})");

        // Baseline: without slip the sideband bins must collapse (proves the sidebands are slip-driven).
        var noSlipSynth = new VvvfMotorSynth(SampleRate);
        MotorSynthControl noSlip = drive;
        noSlip.Slip = 0f;
        float[] noSlipAudio = RenderMono(noSlipSynth, noSlip, 4.0f, 0.5f);
        double noSlipPlus = GoertzelMagnitude(noSlipAudio, fe * (1f + slip));
        Check(magSlipPlus > 2.0 * Math.Max(noSlipPlus, 1e-9),
            $"spectrum: slip sidebands vanish at slip=0 (+side={magSlipPlus:G4}, slip0={noSlipPlus:G4})");

        Console.WriteLine($"[vvvf] drive spectrum: H(fe)={magFe:G4} H(2fe)={magOrder2:G4} H(3fe)={magOrder3:G4} "
                          + $"H(fe(1+s))={magSlipPlus:G4} H(fe(1-s))={magSlipMinus:G4}");
    }

    // =============================================================================================
    // 13. Spectral verification: carrier sidebands around the commanded carrier.
    // =============================================================================================
    private static void TestSpectrumCarrierSidebands() {
        const float rpm = 1900f;
        const float carrier = 4000f;
        float fe = rpm / 60f * 2f;

        var synth = new VvvfMotorSynth(SampleRate);
        MotorSynthControl drive = Control(rpm: rpm, load: 0.8f, electricalHz: fe, driving: true,
            slip: 0.05f, polePairs: 2, carrier: carrier,
            modulation: MotorModulationMode.FixedCarrier);
        float[] audio = RenderMono(synth, drive, 4.0f, 0.5f);

        double magCarrier = GoertzelMagnitude(audio, carrier);
        double magPlus = GoertzelMagnitude(audio, carrier + fe);
        double magMinus = GoertzelMagnitude(audio, carrier - fe);
        double magPlus2 = GoertzelMagnitude(audio, carrier + 2f * fe);
        double magOffPlus = GoertzelMagnitude(audio, carrier + 0.5f * fe);
        double magOffMinus = GoertzelMagnitude(audio, carrier - 0.5f * fe);

        Check(magCarrier > 0.004, $"spectrum: carrier f_c={carrier:F0} Hz has energy (mag={magCarrier:G4})");
        Check(magPlus > 2.0 * Math.Max(magOffPlus, 1e-9),
            $"spectrum: carrier sideband f_c+f_e={carrier + fe:F1} Hz dominates the off bin "
            + $"(side={magPlus:G4}, off={magOffPlus:G4})");
        Check(magMinus > 2.0 * Math.Max(magOffMinus, 1e-9),
            $"spectrum: carrier sideband f_c-f_e={carrier - fe:F1} Hz dominates the off bin "
            + $"(side={magMinus:G4}, off={magOffMinus:G4})");
        Check(magPlus2 > 0.01, $"spectrum: second carrier sideband f_c+2·f_e has energy (mag={magPlus2:G4})");
        Console.WriteLine($"[vvvf] carrier spectrum: H(fc)={magCarrier:G4} H(fc+fe)={magPlus:G4} "
                          + $"H(fc-fe)={magMinus:G4} H(fc+2fe)={magPlus2:G4}");
    }

    // =============================================================================================
    // 14. Traction vs regen must differ in spectral shape, not just loudness.
    // =============================================================================================
    private static void TestTractionVersusRegenSpectrum() {
        const float rpm = 1900f;
        const float fe = 1900f / 60f * 2f;
        const float carrier = 4000f;

        var driveSynth = new VvvfMotorSynth(SampleRate);
        MotorSynthControl drive = Control(rpm: rpm, load: 0.8f, electricalHz: fe, driving: true,
            slip: 0.1f, polePairs: 2, carrier: carrier,
            modulation: MotorModulationMode.FixedCarrier);
        float[] driveAudio = RenderMono(driveSynth, drive, 3.0f, 0.5f);

        var regenSynth = new VvvfMotorSynth(SampleRate);
        MotorSynthControl regen = Control(rpm: rpm, load: 0.8f, electricalHz: fe, regenerating: true,
            slip: -0.1f, polePairs: 2, carrier: carrier,
            modulation: MotorModulationMode.FixedCarrier);
        float[] regenAudio = RenderMono(regenSynth, regen, 3.0f, 0.5f);

        double[] driveMagnitude = FftMagnitude(driveAudio, FftSize);
        double[] regenMagnitude = FftMagnitude(regenAudio, FftSize);
        double driveRatio = HighFrequencyRatio(driveMagnitude);
        double regenRatio = HighFrequencyRatio(regenMagnitude);
        float driveRms = MeasureRms(driveAudio);
        float regenRms = MeasureRms(regenAudio);
        double driveFe = GoertzelMagnitude(driveAudio, fe);
        double regenFe = GoertzelMagnitude(regenAudio, fe);

        Check(driveRms > regenRms * 1.05f,
            $"traction is louder than regen at equal |load| (driveRms={driveRms:G4}, regenRms={regenRms:G4})");
        Check(regenRatio > driveRatio * 1.15,
            $"regen has a measurably higher carrier/high-frequency energy ratio "
            + $"(regen={regenRatio:G4}, drive={driveRatio:G4})");
        Check(driveFe > regenFe * 1.2,
            $"drive boosts the electromagnetic order family vs regen (drive H(fe)={driveFe:G4}, regen={regenFe:G4})");

        Console.WriteLine($"[vvvf] traction vs regen: drive rms={driveRms:G4} hfRatio={driveRatio:G4} H(fe)={driveFe:G4}; "
                          + $"regen rms={regenRms:G4} hfRatio={regenRatio:G4} H(fe)={regenFe:G4}");
    }

    // =============================================================================================
    // 15. Export WAV + spectrum CSV artifacts for listening/analysis.
    // =============================================================================================
    private static void TestArtifacts() {
        string artifactDirectory = ResolveArtifactDirectory(out string source);
        try {
            Directory.CreateDirectory(artifactDirectory);
        } catch (Exception exception) {
            Check(false, $"artifact directory creatable ('{artifactDirectory}'): {exception.GetType().Name}: {exception.Message}");
            return;
        }

        Console.WriteLine($"[vvvf] artifact dir ({source}): {artifactDirectory}");

        const float fe = 1900f / 60f * 2f;
        const float carrier = 4000f;

        // (a) Drive at 1900 rpm (2 pole pairs => f_e = 63.33 Hz).
        var driveSynth = new VvvfMotorSynth(SampleRate);
        MotorSynthControl drive = Control(rpm: 1900f, load: 0.8f, electricalHz: fe, driving: true,
            slip: 0.1f, polePairs: 2, carrier: carrier,
            modulation: MotorModulationMode.FixedCarrier);
        float[] driveAudio = RenderInterleaved(driveSynth, drive, 0.5f, 3.0f);
        string driveWav = Path.Combine(artifactDirectory, "vvvf-drive-1900rpm.wav");
        string driveCsv = Path.Combine(artifactDirectory, "vvvf-drive-1900rpm.spectrum.csv");
        WriteWav(driveWav, driveAudio);
        WriteSpectrumCsv(driveCsv, driveAudio, 8000f, 1f);
        Check(File.Exists(driveWav) && new FileInfo(driveWav).Length > 1000,
            $"wrote drive WAV artifact ({driveWav})");
        Check(File.Exists(driveCsv) && new FileInfo(driveCsv).Length > 1000,
            $"wrote drive spectrum CSV artifact ({driveCsv})");

        // (b) Regen at 1900 rpm (negative slip; higher carrier-band ratio).
        var regenSynth = new VvvfMotorSynth(SampleRate);
        MotorSynthControl regen = Control(rpm: 1900f, load: 0.8f, electricalHz: fe, regenerating: true,
            slip: -0.1f, polePairs: 2, carrier: carrier,
            modulation: MotorModulationMode.FixedCarrier);
        float[] regenAudio = RenderInterleaved(regenSynth, regen, 0.5f, 3.0f);
        string regenWav = Path.Combine(artifactDirectory, "vvvf-regen.wav");
        string regenCsv = Path.Combine(artifactDirectory, "vvvf-regen.spectrum.csv");
        WriteWav(regenWav, regenAudio);
        WriteSpectrumCsv(regenCsv, regenAudio, 8000f, 2f);
        Check(File.Exists(regenWav) && new FileInfo(regenWav).Length > 1000,
            $"wrote regen WAV artifact ({regenWav})");
        Check(File.Exists(regenCsv) && new FileInfo(regenCsv).Length > 1000,
            $"wrote regen spectrum CSV artifact ({regenCsv})");

        // (c) Segmented carrier sweep: f_e 20 -> 130 Hz (audible band steps at 45/110 Hz).
        VvvfAudioProfile segmentedProfile = VvvfAudioProfile.Default with {
            Carrier = VvvfAudioProfile.Default.Carrier with { Mode = VvvfCarrierMode.Segmented },
        };
        var segmentedSynth = new VvvfMotorSynth(SampleRate, segmentedProfile);
        const float sweepSeconds = 4f;
        int totalFrames = (int)(sweepSeconds * SampleRate);
        var segmentedAudio = new float[totalFrames * 2];
        var sweepBuffer = new float[BlockSamples];
        var bandsVisited = new HashSet<int>();
        int writtenFrames = 0;
        while (writtenFrames < totalFrames) {
            float progress = (float)writtenFrames / totalFrames;
            float electricalHz = 20f + 110f * progress;
            MotorSynthControl sweep = Control(
                rpm: electricalHz * 30f, load: 0.6f, electricalHz: electricalHz, driving: true,
                slip: 0.07f, polePairs: 2, carrier: 0f,
                modulation: MotorModulationMode.SegmentedCarrier);
            segmentedSynth.SetControl(sweep);
            int frames = Math.Min(BlockFrames, totalFrames - writtenFrames);
            segmentedSynth.Render(sweepBuffer.AsSpan(0, frames * 2));
            Array.Copy(sweepBuffer, 0, segmentedAudio, writtenFrames * 2, frames * 2);
            bandsVisited.Add(segmentedSynth.CarrierBandIndex);
            writtenFrames += frames;
        }
        Check(bandsVisited.Count == 3,
            $"segmented sweep visits all 3 carrier bands (visited={bandsVisited.Count})");
        string segmentedWav = Path.Combine(artifactDirectory, "vvvf-carrier-segmented.wav");
        string segmentedCsv = Path.Combine(artifactDirectory, "vvvf-carrier-segmented.spectrum.csv");
        WriteWav(segmentedWav, segmentedAudio);
        WriteSpectrumCsv(segmentedCsv, segmentedAudio, 8000f, 2f);
        Check(File.Exists(segmentedWav) && new FileInfo(segmentedWav).Length > 1000,
            $"wrote segmented-carrier WAV artifact ({segmentedWav})");
        Check(File.Exists(segmentedCsv) && new FileInfo(segmentedCsv).Length > 1000,
            $"wrote segmented-carrier spectrum CSV artifact ({segmentedCsv})");

        // (d) Excitation hum at standstill (documents the zero-speed behavior audibly).
        var humSynth = new VvvfMotorSynth(SampleRate);
        float[] humAudio = RenderInterleaved(humSynth,
            Control(rpm: 0f, load: 0f, enabled: true, excitation: true), 0.2f, 2.0f);
        string humWav = Path.Combine(artifactDirectory, "vvvf-excitation-hum-standstill.wav");
        WriteWav(humWav, humAudio);
        Check(File.Exists(humWav) && new FileInfo(humWav).Length > 1000,
            $"wrote excitation-hum WAV artifact ({humWav})");

        Console.WriteLine("[vvvf] artifacts:");
        Console.WriteLine($"  {driveWav}");
        Console.WriteLine($"  {driveCsv}");
        Console.WriteLine($"  {regenWav}");
        Console.WriteLine($"  {regenCsv}");
        Console.WriteLine($"  {segmentedWav}");
        Console.WriteLine($"  {segmentedCsv}");
        Console.WriteLine($"  {humWav}");
    }

    // =============================================================================================
    // Control helpers
    // =============================================================================================

    private static MotorSynthControl Control(
        float rpm = 0f,
        float load = 0f,
        float electricalHz = 0f,
        float slip = 0f,
        bool enabled = true,
        bool excitation = false,
        bool driving = false,
        bool regenerating = false,
        bool coasting = false,
        int polePairs = 2,
        float carrier = 0f,
        MotorModulationMode modulation = MotorModulationMode.None,
        float flux = 1f,
        float voltage = 400f) =>
        new() {
            Rpm = rpm,
            Load01 = load,
            ElectricalFrequencyHz = electricalHz,
            Slip = slip,
            StatorVoltageV = voltage,
            FluxPerUnit = flux,
            CarrierFrequencyHz = carrier,
            Modulation = modulation,
            Enabled = enabled,
            ExcitationEnabled = excitation,
            Driving = driving,
            Regenerating = regenerating,
            Coasting = coasting,
            PolePairs = polePairs,
            CurrentProvenance = MotorCurrentProvenance.Estimated,
            StatorCurrentArms = 120f,
        };

    // =============================================================================================
    // Rendering / measurement helpers (all allocations happen outside the measured Render calls)
    // =============================================================================================

    /// <summary>Set the control once and render <paramref name="seconds"/> of mono (left/right average).</summary>
    private static float[] RenderMono(IMotorSynth synth, in MotorSynthControl control, float seconds, float warmupSeconds) {
        var result = new float[(int)(seconds * SampleRate)];
        var block = new float[BlockSamples];
        synth.SetControl(control);

        int warmupFrames = (int)(warmupSeconds * SampleRate);
        int warmupWritten = 0;
        while (warmupWritten < warmupFrames) {
            int frames = Math.Min(BlockFrames, warmupFrames - warmupWritten);
            synth.Render(block.AsSpan(0, frames * 2));
            warmupWritten += frames;
        }

        int written = 0;
        while (written < result.Length) {
            int frames = Math.Min(BlockFrames, result.Length - written);
            synth.Render(block.AsSpan(0, frames * 2));
            for (int frame = 0; frame < frames; frame++) {
                result[written + frame] = (block[frame * 2] + block[frame * 2 + 1]) * 0.5f;
            }
            written += frames;
        }
        return result;
    }

    /// <summary>Set the control once and render interleaved stereo, with a warm-up discard.</summary>
    private static float[] RenderInterleaved(IMotorSynth synth, in MotorSynthControl control, float warmupSeconds, float seconds) {
        var result = new float[(int)(seconds * SampleRate) * 2];
        var block = new float[BlockSamples];
        synth.SetControl(control);

        int warmupFrames = (int)(warmupSeconds * SampleRate);
        int warmupWritten = 0;
        while (warmupWritten < warmupFrames) {
            int frames = Math.Min(BlockFrames, warmupFrames - warmupWritten);
            synth.Render(block.AsSpan(0, frames * 2));
            warmupWritten += frames;
        }

        int totalFrames = result.Length / 2;
        int written = 0;
        while (written < totalFrames) {
            int frames = Math.Min(BlockFrames, totalFrames - written);
            synth.Render(block.AsSpan(0, frames * 2));
            Array.Copy(block, 0, result, written * 2, frames * 2);
            written += frames;
        }
        return result;
    }

    private static float[] MonoFromInterleaved(float[] interleaved) {
        int frames = interleaved.Length / 2;
        var mono = new float[frames];
        for (int frame = 0; frame < frames; frame++) {
            mono[frame] = (interleaved[frame * 2] + interleaved[frame * 2 + 1]) * 0.5f;
        }
        return mono;
    }

    private static float Peak(ReadOnlySpan<float> samples) {
        float peak = 0f;
        foreach (float sample in samples) {
            peak = MathF.Max(peak, MathF.Abs(sample));
        }
        return peak;
    }

    private static float MeasureRms(ReadOnlySpan<float> samples) {
        if (samples.Length == 0) {
            return 0f;
        }
        double sum = 0.0;
        foreach (float sample in samples) {
            sum += (double)sample * sample;
        }
        return (float)Math.Sqrt(sum / samples.Length);
    }

    /// <summary>Goertzel magnitude at one frequency, normalized to the tone amplitude (2/N scaling).</summary>
    private static double GoertzelMagnitude(ReadOnlySpan<float> samples, float frequencyHz) {
        int n = samples.Length;
        if (n == 0 || !(frequencyHz > 0f) || frequencyHz >= SampleRate * 0.5f) {
            return 0.0;
        }
        double omega = 2.0 * Math.PI * frequencyHz / SampleRate;
        double coeff = 2.0 * Math.Cos(omega);
        double s0 = 0.0;
        double s1 = 0.0;
        double s2 = 0.0;
        for (int i = 0; i < n; i++) {
            s0 = samples[i] + coeff * s1 - s2;
            s2 = s1;
            s1 = s0;
        }
        double real = s1 - s2 * Math.Cos(omega);
        double imaginary = s2 * Math.Sin(omega);
        return Math.Sqrt(real * real + imaginary * imaginary) * (2.0 / n);
    }

    /// <summary>Hann-windowed radix-2 FFT magnitude spectrum (amplitude-normalized, first N samples).</summary>
    private static double[] FftMagnitude(ReadOnlySpan<float> samples, int fftSize) {
        int n = fftSize;
        var re = new double[n];
        var im = new double[n];
        int count = Math.Min(samples.Length, n);
        double windowSum = 0.0;
        for (int i = 0; i < count; i++) {
            double window = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / (n - 1));
            re[i] = samples[i] * window;
            windowSum += window;
        }
        double scale = windowSum > 0.0 ? 2.0 / windowSum : 0.0;

        // Bit-reversal permutation.
        for (int i = 1, j = 0; i < n; i++) {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) {
                j ^= bit;
            }
            j ^= bit;
            if (i < j) {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        for (int length = 2; length <= n; length <<= 1) {
            double angle = -2.0 * Math.PI / length;
            double wReal = Math.Cos(angle);
            double wImaginary = Math.Sin(angle);
            for (int start = 0; start < n; start += length) {
                double curReal = 1.0;
                double curImaginary = 0.0;
                int half = length >> 1;
                for (int k = 0; k < half; k++) {
                    int even = start + k;
                    int odd = even + half;
                    double oddReal = re[odd] * curReal - im[odd] * curImaginary;
                    double oddImaginary = re[odd] * curImaginary + im[odd] * curReal;
                    re[odd] = re[even] - oddReal;
                    im[odd] = im[even] - oddImaginary;
                    re[even] += oddReal;
                    im[even] += oddImaginary;
                    double nextReal = curReal * wReal - curImaginary * wImaginary;
                    curImaginary = curReal * wImaginary + curImaginary * wReal;
                    curReal = nextReal;
                }
            }
        }

        var magnitude = new double[n / 2];
        for (int i = 0; i < magnitude.Length; i++) {
            magnitude[i] = Math.Sqrt(re[i] * re[i] + im[i] * im[i]) * scale;
        }
        return magnitude;
    }

    /// <summary>Carrier/high band (3–6 kHz) energy divided by total (20 Hz–6 kHz) energy.</summary>
    private static double HighFrequencyRatio(double[] magnitude) {
        double band = 48000.0 / (magnitude.Length * 2);
        double high = 0.0;
        double total = 0.0;
        for (int i = 1; i < magnitude.Length; i++) {
            double frequency = i * band;
            if (frequency < 20.0) {
                continue;
            }
            if (frequency > 6000.0) {
                break;
            }
            double energy = magnitude[i] * magnitude[i];
            total += energy;
            if (frequency >= 3000.0) {
                high += energy;
            }
        }
        return total > 0.0 ? high / total : 0.0;
    }

    // =============================================================================================
    // Profile comparison helpers
    // =============================================================================================

    private static void CheckProfilesEqual(VvvfAudioProfile actual, VvvfAudioProfile expected, string label) {
        bool equal = actual.SchemaVersion == expected.SchemaVersion
                     && actual.Carrier.Mode == expected.Carrier.Mode
                     && NearlyEqual(actual.Carrier.FixedHz, expected.Carrier.FixedHz)
                     && NearlyEqual(actual.Carrier.SyncPulseRatio, expected.Carrier.SyncPulseRatio)
                     && NearlyEqual(actual.Carrier.HysteresisHz, expected.Carrier.HysteresisHz)
                     && NearlyEqual(actual.Carrier.SlewHzPerSecond, expected.Carrier.SlewHzPerSecond)
                     && SegmentsEqual(actual.Carrier.Segmented, expected.Carrier.Segmented)
                     && OrdersEqual(actual.Harmonics.ElectromagneticOrders, expected.Harmonics.ElectromagneticOrders)
                     && WeightsEqual(actual.Harmonics.Weights, expected.Harmonics.Weights)
                     && OrdersEqual(actual.Harmonics.SlipSidebandOrders, expected.Harmonics.SlipSidebandOrders)
                     && NearlyEqual(actual.Harmonics.SlipSidebandWeight, expected.Harmonics.SlipSidebandWeight)
                     && NearlyEqual(actual.CarrierBand.SidebandWeight, expected.CarrierBand.SidebandWeight)
                     && NearlyEqual(actual.CarrierBand.NoiseWeight, expected.CarrierBand.NoiseWeight)
                     && NearlyEqual(actual.CarrierBand.NoiseBwHz, expected.CarrierBand.NoiseBwHz)
                     && ResonancesEqual(actual.Resonances, expected.Resonances)
                     && NearlyEqual(actual.Texture.NoiseHz, expected.Texture.NoiseHz)
                     && NearlyEqual(actual.Texture.NoiseGain, expected.Texture.NoiseGain)
                     && NearlyEqual(actual.Traction.DriveGain, expected.Traction.DriveGain)
                     && NearlyEqual(actual.Traction.CoastGain, expected.Traction.CoastGain)
                     && NearlyEqual(actual.Traction.RegenGain, expected.Traction.RegenGain)
                     && NearlyEqual(actual.Traction.DriveOrderBoost, expected.Traction.DriveOrderBoost)
                     && NearlyEqual(actual.Traction.RegenSidebandBoost, expected.Traction.RegenSidebandBoost)
                     && NearlyEqual(actual.ZeroSpeed.ExcitationHumHz, expected.ZeroSpeed.ExcitationHumHz)
                     && NearlyEqual(actual.ZeroSpeed.ExcitationHumGain, expected.ZeroSpeed.ExcitationHumGain)
                     && NearlyEqual(actual.Output.SoftKnee, expected.Output.SoftKnee)
                     && NearlyEqual(actual.Output.HardLimit, expected.Output.HardLimit);
        Check(equal, label);
    }

    private static void CheckSynthsEquivalent(VvvfAudioProfile profile, string label) {
        MotorSynthControl control = Control(rpm: 1900f, load: 0.8f, electricalHz: 1900f / 60f * 2f,
            driving: true, slip: 0.1f, polePairs: 2, carrier: 4000f,
            modulation: MotorModulationMode.FixedCarrier);
        var fromConfig = new VvvfMotorSynth(SampleRate, profile);
        var fromDefault = new VvvfMotorSynth(SampleRate);
        float[] configAudio = RenderMono(fromConfig, control, 1.0f, 0.2f);
        float[] defaultAudio = RenderMono(fromDefault, control, 1.0f, 0.2f);
        float maxDifference = 0f;
        for (int i = 0; i < configAudio.Length; i++) {
            maxDifference = MathF.Max(maxDifference, MathF.Abs(configAudio[i] - defaultAudio[i]));
        }
        Check(maxDifference == 0f, $"{label} (maxDiff={maxDifference:G4})");
    }

    private static bool NearlyEqual(float a, float b) => MathF.Abs(a - b) <= 1e-6f;

    private static bool OrdersEqual(IReadOnlyList<int> a, IReadOnlyList<int> b) {
        if (a.Count != b.Count) {
            return false;
        }
        for (int i = 0; i < a.Count; i++) {
            if (a[i] != b[i]) {
                return false;
            }
        }
        return true;
    }

    private static bool WeightsEqual(IReadOnlyList<float> a, IReadOnlyList<float> b) {
        if (a.Count != b.Count) {
            return false;
        }
        for (int i = 0; i < a.Count; i++) {
            if (!NearlyEqual(a[i], b[i])) {
                return false;
            }
        }
        return true;
    }

    private static bool SegmentsEqual(IReadOnlyList<VvvfCarrierSegment> a, IReadOnlyList<VvvfCarrierSegment> b) {
        if (a.Count != b.Count) {
            return false;
        }
        for (int i = 0; i < a.Count; i++) {
            if (!NearlyEqual(a[i].MaxElectricalHz, b[i].MaxElectricalHz)
                || !NearlyEqual(a[i].CarrierHz, b[i].CarrierHz)) {
                return false;
            }
        }
        return true;
    }

    private static bool ResonancesEqual(IReadOnlyList<VvvfResonanceSettings> a, IReadOnlyList<VvvfResonanceSettings> b) {
        if (a.Count != b.Count) {
            return false;
        }
        for (int i = 0; i < a.Count; i++) {
            if (!NearlyEqual(a[i].FreqHz, b[i].FreqHz)
                || !NearlyEqual(a[i].Q, b[i].Q)
                || !NearlyEqual(a[i].Gain, b[i].Gain)
                || a[i].DriveOrder != b[i].DriveOrder) {
                return false;
            }
        }
        return true;
    }

    private static void CheckOrders(IReadOnlyList<int> actual, int[] expected, string label) {
        bool equal = actual.Count == expected.Length;
        if (equal) {
            for (int i = 0; i < expected.Length; i++) {
                if (actual[i] != expected[i]) {
                    equal = false;
                    break;
                }
            }
        }
        Check(equal, $"{label} == [{string.Join(", ", expected)}]");
    }

    private static void CheckWeights(IReadOnlyList<float> actual, float[] expected, string label) {
        bool equal = actual.Count == expected.Length;
        if (equal) {
            for (int i = 0; i < expected.Length; i++) {
                if (!NearlyEqual(actual[i], expected[i])) {
                    equal = false;
                    break;
                }
            }
        }
        Check(equal, $"{label} == [{string.Join(", ", expected)}]");
    }

    // =============================================================================================
    // WAV / CSV writers
    // =============================================================================================

    private static void WriteWav(string path, float[] interleavedStereo) {
        const short channels = 2;
        const short bitsPerSample = 16;
        int dataBytes = interleavedStereo.Length * 2;
        using FileStream stream = File.Create(path);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: false);
        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + dataBytes);
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));
        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16);
        writer.Write((short)1); // PCM
        writer.Write(channels);
        writer.Write(SampleRate);
        writer.Write(SampleRate * channels * bitsPerSample / 8);
        writer.Write((short)(channels * bitsPerSample / 8));
        writer.Write(bitsPerSample);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(dataBytes);
        foreach (float sample in interleavedStereo) {
            float clamped = Math.Clamp(sample, -1f, 1f);
            writer.Write((short)Math.Round(clamped * 32767f));
        }
    }

    private static void WriteSpectrumCsv(string path, float[] interleavedStereo, float maxFrequencyHz, float stepHz) {
        float[] mono = MonoFromInterleaved(interleavedStereo);
        double[] magnitude = FftMagnitude(mono, FftSize);
        double binWidth = (double)SampleRate / FftSize;
        using var writer = new StreamWriter(path, false, new UTF8Encoding(false));
        writer.WriteLine("frequency_hz,magnitude_linear,magnitude_db");
        for (float frequency = 0f; frequency <= maxFrequencyHz; frequency += stepHz) {
            int bin = (int)Math.Round(frequency / binWidth);
            double value = bin >= 0 && bin < magnitude.Length ? magnitude[bin] : 0.0;
            double decibels = 20.0 * Math.Log10(value + 1e-12);
            writer.Write(frequency.ToString("F0", CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.Write(value.ToString("G6", CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.WriteLine(decibels.ToString("F2", CultureInfo.InvariantCulture));
        }
    }

    // =============================================================================================
    // Artifact directory / repo root
    // =============================================================================================

    private static string ResolveArtifactDirectory(out string source) {
        string? overridden = Environment.GetEnvironmentVariable("BUSDRIVER_VVVF_ARTIFACT_DIR");
        if (!string.IsNullOrWhiteSpace(overridden)) {
            source = "BUSDRIVER_VVVF_ARTIFACT_DIR";
            return overridden.Trim();
        }
        string? repoRoot = FindRepoRoot();
        if (repoRoot != null) {
            source = "repo/recon";
            return Path.Combine(repoRoot, "recon", "vvvf-audio");
        }
        source = "build-output fallback";
        return Path.Combine(AppContext.BaseDirectory, "vvvf-audio");
    }

    private static string? FindRepoRoot() {
        // BaseDirectory covers the normal `dotnet run` case; the current directory covers a published
        // binary started from the repository root.
        foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() }) {
            DirectoryInfo? directory = new(start);
            while (directory != null) {
                if (File.Exists(Path.Combine(directory.FullName, "AGENTS.md"))
                    && Directory.Exists(Path.Combine(directory.FullName, "src", "core", "audio"))) {
                    return directory.FullName;
                }
                directory = directory.Parent;
            }
        }
        return null;
    }

    // =============================================================================================
    // Check helpers
    // =============================================================================================

    private static void Check(bool condition, string message) {
        _checks++;
        if (condition) {
            return;
        }
        _failures++;
        Console.WriteLine($"VvvfAudioTests CHECK FAILED: {message}");
    }

    private static void CheckNear(float actual, float expected, float tolerance, string message) {
        bool ok = MathF.Abs(actual - expected) <= tolerance;
        Check(ok, $"{message} (actual={actual:G9}, expected={expected:G9}, tol={tolerance:G3})");
    }

    // =============================================================================================
    // Minimal in-memory VFS implementations for loader tests (never touches the real filesystem)
    // =============================================================================================

    private sealed class MapVfs : IVirtualFileSystem {
        private readonly Dictionary<string, string> _files = new(StringComparer.OrdinalIgnoreCase);

        public string this[string path] {
            set => _files[Normalize(path)] = value;
        }

        public bool Exists(string gameRelativePath) => _files.ContainsKey(Normalize(gameRelativePath));

        public Stream OpenRead(string gameRelativePath) {
            string normalized = Normalize(gameRelativePath);
            if (!_files.TryGetValue(normalized, out string? content)) {
                throw new FileNotFoundException($"not found in map VFS: {normalized}");
            }
            return new MemoryStream(Encoding.UTF8.GetBytes(content), writable: false);
        }

        public IEnumerable<string> EnumerateFiles(string prefix, string searchPattern = "*") =>
            Array.Empty<string>();

        private static string Normalize(string path) => path.Replace('\\', '/').TrimStart('/');
    }

    private sealed class ThrowingVfs : IVirtualFileSystem {
        public bool Exists(string gameRelativePath) => true;

        public Stream OpenRead(string gameRelativePath) =>
            throw new IOException("simulated VFS read failure");

        public IEnumerable<string> EnumerateFiles(string prefix, string searchPattern = "*") =>
            Array.Empty<string>();
    }
}
