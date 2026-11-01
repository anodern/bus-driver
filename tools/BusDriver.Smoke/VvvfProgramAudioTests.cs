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
/// TP3–TP7 acceptance tests for the VVVF program audio path: <c>stage_maps</c> profile schema (defaults ==
/// <c>config/audio/vvvf.json</c>, validation + loader fallback), physical carrier authority (a program
/// stage without a carrier must never produce a fake 4000 Hz audition carrier), legacy carrier fallback
/// compatibility, continuous stage-timbre crossfade (phase continuity, no reset, monotonic blend,
/// measurable spectral timbre difference), missing-map fallback + one-shot diagnostic, hostile control
/// sanitization and allocation-free <c>Render</c>.
///
/// <para>TP4–TP7 additions: reference modulation patterns (six-step / corner-fold must sound without a
/// carrier and never fabricate 4000 Hz), acoustic force-wave mapping (line-voltage harmonic pairs
/// 5/7→6, 11/13→12, … rendered as the induction-motor 6/12/18/24/30/36 × f_e family, no low-order main
/// tone), continuous fold-angle spectrum, carrier-led reference async/sync mixes (order_family_gain),
/// phase-locked synchronous carrier (q·f_e from the shared electrical phase), block-size independence,
/// intentional asynchronous carrier steps (program B 500 → 175 Hz), pattern-change crossfade without
/// Reset and pattern-path allocation-free rendering.</para>
///
/// Output: one PASS/FAIL line plus <c>VvvfProgramAudioTests: N checks, M failures</c>; <c>Run</c>
/// returns 0/1. Optional WAV/spectrum artifacts when <c>BUSDRIVER_VVVF_PROGRAM_AUDIO_EXPORT=1</c>
/// (directory: <c>BUSDRIVER_VVVF_PROGRAM_ARTIFACT_DIR</c>, else <c>&lt;repo&gt;/artifacts/vvvf-program-audio/</c>).
/// </summary>
public static class VvvfProgramAudioTests {
    private const int SampleRate = 48000;
    private const int BlockFrames = 512;
    private const int BlockSamples = BlockFrames * 2;
    private const int FftSize = 1 << 17;

    private static readonly string[] ProgramAMapIds = {
        "traction_async", "traction_sync15", "traction_sync9", "regen_async", "regen_sync9", "coast",
    };

    private static readonly string[] ProgramBMapIds = {
        "b_traction_sync15", "b_traction_sync9", "b_regen_sync9",
    };

    private static readonly string[] ReferenceProgramAMapIds = {
        "ref_a_async300", "ref_a_sync21", "ref_a_sync15", "ref_a_sync9", "ref_a_sync5", "ref_a_sync3",
        "ref_a_fold", "ref_a_sixstep", "ref_a_coast", "ref_a_regen",
    };

    private static readonly string[] ReferenceProgramBMapIds = {
        "ref_b_async400", "ref_b_ramp", "ref_b_async500", "ref_b_jump", "ref_b_taper", "ref_b_sync5",
        "ref_b_sixstep", "ref_b_coast", "ref_b_regen",
    };

    private static int _checks;
    private static int _failures;

    public static int Run() {
        _checks = 0;
        _failures = 0;

        Console.WriteLine($"[program-audio] sampleRate={SampleRate} blockFrames={BlockFrames} "
                          + $"profile={nameof(VvvfAudioProfile.Default)}");

        TestStageMapDefaultsMatchConfig();
        TestStageMapValidationFallback();
        TestPhysicalCarrierAuthority();
        TestLegacyCarrierFallback();
        TestStageMapTimbreDifference();
        TestStageMapCrossfadeContinuity();
        TestStageMapCrossfadeTiming();
        TestMissingStageMapFallback();
        TestControlSanitization();
        TestRenderAllocationFree();
        TestArtifacts();

        // ---- TP4-TP7 reference modulation patterns ----
        TestSixStepAndFoldRenderWithoutCarrier();
        TestSixStepHarmonicFamily();
        TestFoldAngleSpectralChange();
        TestReferenceAsyncCarrierDominance();
        TestSynchronousCarrierPhaseLock();
        TestSynchronousBlockSizeIndependence();
        TestCarrierStepVisibility();
        TestPatternSwitchContinuity();
        TestPatternHostileControls();
        TestPatternRenderAllocationFree();

        Console.WriteLine($"VvvfProgramAudioTests: {_checks} checks, {_failures} failures");
        if (_failures == 0) {
            Console.WriteLine("VvvfProgramAudioTests PASS");
            return 0;
        }

        Console.WriteLine("VvvfProgramAudioTests FAIL");
        return 1;
    }

    // =============================================================================================
    // 1. stage_maps defaults must be identical to config/audio/vvvf.json (the repo config overlay).
    // =============================================================================================
    private static void TestStageMapDefaultsMatchConfig() {
        VvvfAudioProfile profile = VvvfAudioProfile.Default;

        Check(profile.StageMaps.Count == 36,
            $"default stage_maps has 36 entries (actual={profile.StageMaps.Count})");
        foreach (string id in ProgramAMapIds) {
            Check(profile.StageMaps.ContainsKey(id), $"default stage_maps contains program A map '{id}'");
        }
        foreach (string id in ProgramBMapIds) {
            Check(profile.StageMaps.ContainsKey(id), $"default stage_maps contains program B map '{id}'");
        }
        foreach (string id in ReferenceProgramAMapIds) {
            Check(profile.StageMaps.ContainsKey(id),
                $"default stage_maps contains reference program A map '{id}'");
        }
        foreach (string id in ReferenceProgramBMapIds) {
            Check(profile.StageMaps.ContainsKey(id),
                $"default stage_maps contains reference program B map '{id}'");
        }
        Check(!profile.StageMaps.ContainsKey("b_traction_async"),
            "default stage_maps does not contain 'b_traction_async' (dev program B's missing-map path stays open)");
        Check(!profile.StageMaps.ContainsKey("b_coast"),
            "default stage_maps does not contain 'b_coast' (dev program B's missing-map path stays open)");
        Check(!profile.StageMaps.ContainsKey("ref_a_async"),
            "default stage_maps does not contain 'ref_a_async' (no accidental extra id)");

        // Every key is a restricted identifier and every map's own Id matches its key.
        bool idsValid = true;
        foreach (KeyValuePair<string, VvvfAcousticMapSettings> entry in profile.StageMaps) {
            if (!TractionProgramIdentifier.IsValid(entry.Key) || entry.Value.Id != entry.Key) {
                idsValid = false;
            }
        }
        Check(idsValid, "every default stage map id is a restricted identifier and matches its key");

        // Spot-check the deliberate timbre differences used by the tests below.
        VvvfAcousticMapSettings sync9 = profile.StageMaps["traction_sync9"];
        VvvfAcousticMapSettings coast = profile.StageMaps["coast"];
        Check(ContainsOrder(sync9.ElectromagneticOrders, 9), "traction_sync9 map has a 9th order");
        Check(!ContainsOrder(coast.ElectromagneticOrders, 9), "coast map has no 9th order");
        Check(sync9.CarrierSidebandWeight > coast.CarrierSidebandWeight,
            $"traction_sync9 carrier band is stronger than coast ({sync9.CarrierSidebandWeight} > {coast.CarrierSidebandWeight})");
        Check(profile.StageMaps["regen_async"].SlipSidebandWeight > profile.StageMaps["traction_async"].SlipSidebandWeight,
            "regen_async has more slip sideband than traction_async");

        // The dev-program maps keep their original (low-order) acoustic tuning: the audible-tuning
        // revision only touches the reference-program maps.
        VvvfAcousticMapSettings tractionAsync = profile.StageMaps["traction_async"];
        Check(OrdersEqual(tractionAsync.ElectromagneticOrders, new[] { 1, 2, 3, 6, 12 }),
            "dev map traction_async keeps its original orders (unchanged by the reference tuning)");
        Check(NearlyEqual(tractionAsync.CarrierSidebandWeight, 0.24f),
            "dev map traction_async keeps its original carrier weight (unchanged)");
        Check(!tractionAsync.HasOrderFamilyGain,
            "dev maps do not configure order_family_gain (inherit the common mix)");

        // Reference maps: real induction-motor force-wave family, no low-order main tone, carrier-led.
        bool referenceAcousticOk = true;
        bool referenceCarrierOk = true;
        bool referenceMixOk = true;
        string? referenceIssue = null;
        foreach (string id in ReferenceProgramAMapIds) {
            if (!CheckReferenceMapTuning(id, profile.StageMaps[id], ref referenceAcousticOk,
                    ref referenceCarrierOk, ref referenceMixOk, ref referenceIssue)) {
                referenceIssue ??= id;
            }
        }
        foreach (string id in ReferenceProgramBMapIds) {
            if (!CheckReferenceMapTuning(id, profile.StageMaps[id], ref referenceAcousticOk,
                    ref referenceCarrierOk, ref referenceMixOk, ref referenceIssue)) {
                referenceIssue ??= id;
            }
        }
        Check(referenceAcousticOk,
            $"reference maps use the 6/12/18/24/30/36 × f_e force-wave family with no low-order main tone "
            + $"(first issue: {referenceIssue ?? "none"})");
        Check(referenceCarrierOk,
            "reference maps raise carrier_sideband_weight to >= 0.7 and keep noise/texture low");
        Check(referenceMixOk, "reference maps set order_family_gain to ~0.32 so the carrier dominates");

        string? repoRoot = FindRepoRoot();
        bool configChecked = false;
        if (repoRoot != null) {
            string configDir = Path.Combine(repoRoot, "config");
            if (Directory.Exists(Path.Combine(configDir, "audio"))) {
                VvvfAudioProfile configProfile = VvvfAudioProfileLoader.Load(
                    new DirectoryFs(configDir), out string status);
                Check(status.StartsWith("LoadedFromVfs", StringComparison.Ordinal),
                    $"repo config/audio/vvvf.json -> LoadedFromVfs (actual='{status}')");
                CheckStageMapsEqual(configProfile.StageMaps, profile.StageMaps,
                    "repo config stage_maps equal the built-in default (every map, every field)");
                configChecked = true;
                Console.WriteLine($"[program-audio] config stage_maps: {configProfile.StageMaps.Count} maps ({status})");
            } else {
                Console.WriteLine("[program-audio] SKIP repo config check: config/audio/ missing");
            }
        }
        Check(configChecked, "repo config/audio/vvvf.json was parsed (repo root found)");

        // The parsed config map must drive a synth identically to the built-in default map bank.
        VvvfAudioProfile configMaps = configChecked
            ? VvvfAudioProfileLoader.Load(new DirectoryFs(Path.Combine(repoRoot!, "config")), out _)
            : profile;
        var fromConfig = new VvvfMotorSynth(SampleRate, configMaps);
        var fromDefault = new VvvfMotorSynth(SampleRate, profile);
        MotorSynthControl control = Control(rpm: 1900f, load: 0.8f, electricalHz: 1900f / 60f * 2f,
            driving: true, slip: 0.1f, carrier: 4000f, modulation: MotorModulationMode.FixedCarrier,
            acousticMapId: "traction_sync15");
        float[] configAudio = RenderMono(fromConfig, control, 1.0f, 0.5f);
        float[] defaultAudio = RenderMono(fromDefault, control, 1.0f, 0.5f);
        float maxDifference = 0f;
        for (int i = 0; i < configAudio.Length; i++) {
            maxDifference = MathF.Max(maxDifference, MathF.Abs(configAudio[i] - defaultAudio[i]));
        }
        Check(maxDifference == 0f,
            $"config and default stage map banks render bit-identical audio (maxDiff={maxDifference:G4})");
    }

    // =============================================================================================
    // 2. Invalid stage_maps configurations are rejected by the parser and fall back (never throw).
    // =============================================================================================
    private static void TestStageMapValidationFallback() {
        (string Label, string Json, string ExpectedPath)[] invalid = {
            ("orders without weights",
                """{"schema_version":1,"stage_maps":{"m1":{"orders":[1,2]}}}""",
                "$.stage_maps.m1"),
            ("weights length mismatch",
                """{"schema_version":1,"stage_maps":{"m1":{"orders":[1,2],"weights":[1.0]}}}""",
                "weights"),
            ("weights all zero",
                """{"schema_version":1,"stage_maps":{"m1":{"orders":[1,2],"weights":[0,0]}}}""",
                "weights"),
            ("order out of range",
                """{"schema_version":1,"stage_maps":{"m1":{"orders":[1,99],"weights":[0.5,0.5]}}}""",
                "orders"),
            ("too many orders",
                """{"schema_version":1,"stage_maps":{"m1":{"orders":[1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17],"weights":[0.1,0.1,0.1,0.1,0.1,0.1,0.1,0.1,0.1,0.1,0.1,0.1,0.1,0.1,0.1,0.1,0.1]}}}""",
                "orders"),
            ("resonance gain length mismatch",
                """{"schema_version":1,"stage_maps":{"m1":{"resonance_gains":[0.2]}}}""",
                "resonance_gains"),
            ("resonance gain out of range",
                """{"schema_version":1,"stage_maps":{"m1":{"resonance_gains":[0.2,5.0]}}}""",
                "resonance_gains"),
            ("texture gain out of range",
                """{"schema_version":1,"stage_maps":{"m1":{"texture_gain":2.0}}}""",
                "texture_gain"),
            ("order family gain out of range",
                """{"schema_version":1,"stage_maps":{"m1":{"order_family_gain":1.5}}}""",
                "order_family_gain"),
            ("order family gain negative",
                """{"schema_version":1,"stage_maps":{"m1":{"order_family_gain":-0.5}}}""",
                "order_family_gain"),
            ("drive gain out of range",
                """{"schema_version":1,"stage_maps":{"m1":{"drive_gain":9.0}}}""",
                "drive_gain"),
            ("transition seconds out of range",
                """{"schema_version":1,"stage_maps":{"m1":{"transition_seconds":3.0}}}""",
                "transition_seconds"),
            ("invalid map id",
                """{"schema_version":1,"stage_maps":{"../evil":{}}}""",
                "stage_maps"),
            ("duplicate map id",
                """{"schema_version":1,"stage_maps":{"m1":{"drive_gain":1.0},"m1":{"drive_gain":1.1}}}""",
                "stage_maps"),
            ("stage_maps not an object",
                """{"schema_version":1,"stage_maps":[]}""",
                "$.stage_maps"),
        };

        foreach ((string label, string json, string expected) in invalid) {
            var vfs = new MapVfs { ["audio/vvvf.json"] = json };
            VvvfAudioProfile loaded = VvvfAudioProfileLoader.Load(vfs, out string status);
            bool fellBack = status.StartsWith("InvalidFallback", StringComparison.Ordinal);
            bool namedPath = status.Contains(expected, StringComparison.Ordinal);
            Check(fellBack, $"invalid stage_maps ({label}) -> InvalidFallback (actual='{status}')");
            Check(namedPath, $"invalid stage_maps ({label}) diagnostic names '{expected}' (actual='{status}')");
            CheckStageMapsEqual(loaded.StageMaps, VvvfAudioProfile.Default.StageMaps,
                $"invalid stage_maps ({label}) falls back to the default map bank");
        }

        // More than 40 maps is rejected (bounded configuration).
        var builder = new StringBuilder("{\"schema_version\":1,\"stage_maps\":{");
        for (int i = 0; i <= 40; i++) {
            if (i > 0) {
                builder.Append(',');
            }
            builder.Append('"').Append("map").Append(i).Append("\":{}");
        }
        builder.Append("}}");
        var manyVfs = new MapVfs { ["audio/vvvf.json"] = builder.ToString() };
        VvvfAudioProfile many = VvvfAudioProfileLoader.Load(manyVfs, out string manyStatus);
        Check(manyStatus.StartsWith("InvalidFallback", StringComparison.Ordinal),
            $"stage_maps with >40 entries -> InvalidFallback (actual='{manyStatus}')");
        CheckStageMapsEqual(many.StageMaps, VvvfAudioProfile.Default.StageMaps,
            "stage_maps with >40 entries falls back to the default map bank");

        // An empty stage_maps object is legal: no maps, common timbre everywhere.
        var emptyVfs = new MapVfs { ["audio/vvvf.json"] = """{"schema_version":1,"stage_maps":{}}""" };
        VvvfAudioProfile empty = VvvfAudioProfileLoader.Load(emptyVfs, out string emptyStatus);
        Check(emptyStatus.StartsWith("LoadedFromVfs", StringComparison.Ordinal),
            $"empty stage_maps object is legal (actual='{emptyStatus}')");
        Check(empty.StageMaps.Count == 0, $"empty stage_maps -> 0 maps (actual={empty.StageMaps.Count})");

        // A map may mix the force-wave family under the carrier via order_family_gain.
        var tunedVfs = new MapVfs {
            ["audio/vvvf.json"] = """
            {"schema_version":1,"stage_maps":{"m1":{
              "orders":[6,12,18,24],"weights":[0.5,0.3,0.12,0.08],"order_family_gain":0.4}}}
            """,
        };
        VvvfAudioProfile tuned = VvvfAudioProfileLoader.Load(tunedVfs, out string tunedStatus);
        Check(tunedStatus.StartsWith("LoadedFromVfs", StringComparison.Ordinal),
            $"order_family_gain map config is legal (actual='{tunedStatus}')");
        Check(tuned.StageMaps.TryGetValue("m1", out VvvfAcousticMapSettings? tunedMap)
              && tunedMap!.HasOrderFamilyGain
              && MathF.Abs(tunedMap.OrderFamilyGain - 0.4f) <= 1e-6f,
            "order_family_gain parses into the acoustic map settings");
    }

    // =============================================================================================
    // 3. Physical authority: program stage without a carrier => target carrier 0, never 4000 Hz.
    // =============================================================================================
    private static void TestPhysicalCarrierAuthority() {
        // (a) Loaded program stage with CarrierAvailable=false and a stale 4000 Hz in the control.
        var synth = new VvvfMotorSynth(SampleRate);
        MotorSynthControl noCarrier = Control(
            rpm: 1900f, load: 0.8f, electricalHz: 1900f / 60f * 2f, driving: true, slip: 0.1f,
            carrier: 4000f, modulation: MotorModulationMode.FixedCarrier,
            stateAuthority: true, programActive: true, carrierAvailable: false,
            programStatus: DriveProgramStatus.Loaded, acousticMapId: "traction_async");
        synth.SetControl(noCarrier);
        CheckNear(synth.TargetCarrierHz, 0f, 1e-6f,
            "StateAuthority + CarrierAvailable=false => target carrier 0 Hz (no 4000 Hz fallback)");
        RenderInterleaved(synth, noCarrier, 0f, 0.5f, out float carrierPeakNoCarrier);
        CheckNear(synth.SmoothedCarrierHz, 0f, 1e-3f,
            $"authoritative no-carrier settles the smoothed carrier at 0 (actual={synth.SmoothedCarrierHz:F3})");
        Check(carrierPeakNoCarrier <= 0.6f + 1e-6f,
            $"authoritative no-carrier output stays within the limiter (peak={carrierPeakNoCarrier:G4})");

        // (b) Legal 0 Hz carrier reported as available (no modulation model): still 0, still no fallback.
        synth.SetControl(noCarrier with { CarrierAvailable = true, CarrierFrequencyHz = 0f });
        CheckNear(synth.TargetCarrierHz, 0f, 1e-6f,
            "StateAuthority + available 0 Hz carrier => target carrier 0 Hz (legal no modulation)");

        // (c) Available carrier uses the physical command, not the profile fixed/sync fallback.
        var commanded = new VvvfMotorSynth(SampleRate);
        MotorSynthControl sync9 = Control(
            rpm: 1900f, load: 0.8f, electricalHz: 30f, driving: true, slip: 0.08f,
            carrier: 270f, modulation: MotorModulationMode.SynchronousPwm,
            stateAuthority: true, programActive: true, carrierAvailable: true,
            programStatus: DriveProgramStatus.Loaded, acousticMapId: "traction_sync9",
            relation: MotorCarrierRelation.Synchronous, syncState: SynchronizationState.Locked,
            requestedPulseRatio: 9f, resolvedPulseRatio: 9f);
        commanded.SetControl(sync9);
        CheckNear(commanded.TargetCarrierHz, 270f, 1e-6f,
            "StateAuthority uses the commanded synchronous carrier (9 × 30 Hz)");
        RenderInterleaved(commanded, sync9, 0f, 0.6f, out _);
        CheckNear(commanded.SmoothedCarrierHz, 270f, 0.5f,
            $"smoothed carrier settles on the authoritative command (actual={commanded.SmoothedCarrierHz:F1})");

        // (d) Asynchronous authoritative carrier (2–6 kHz) is followed as-is.
        var asyncSynth = new VvvfMotorSynth(SampleRate);
        MotorSynthControl asyncCarrier = Control(
            rpm: 1900f, load: 0.7f, electricalHz: 63.3f, driving: true, slip: 0.05f,
            carrier: 3600f, modulation: MotorModulationMode.AsynchronousCurve,
            stateAuthority: true, programActive: true, carrierAvailable: true,
            programStatus: DriveProgramStatus.Loaded, acousticMapId: "traction_async",
            relation: MotorCarrierRelation.Asynchronous);
        asyncSynth.SetControl(asyncCarrier);
        CheckNear(asyncSynth.TargetCarrierHz, 3600f, 1e-6f,
            "StateAuthority uses the commanded asynchronous curve carrier");

        // (e) Authority without a loaded program (legacy VVVF publishes Legacy + carrier) still trusts it.
        var legacyAuthority = new VvvfMotorSynth(SampleRate);
        legacyAuthority.SetControl(Control(
            rpm: 1900f, load: 0.7f, electricalHz: 63.3f, driving: true,
            carrier: 3200f, modulation: MotorModulationMode.FixedCarrier,
            stateAuthority: true, programActive: false, carrierAvailable: true,
            programStatus: DriveProgramStatus.Legacy));
        CheckNear(legacyAuthority.TargetCarrierHz, 3200f, 1e-6f,
            "legacy VVVF with authority follows its published carrier (3200 Hz)");
    }

    // =============================================================================================
    // 4. Legacy (!StateAuthority) fallback must be exactly the pre-existing profile behaviour.
    // =============================================================================================
    private static void TestLegacyCarrierFallback() {
        // No modulation model: profile fixed carrier 4000 Hz.
        var fixedSynth = new VvvfMotorSynth(SampleRate);
        fixedSynth.SetControl(Control(rpm: 1900f, load: 0.7f, driving: true));
        CheckNear(fixedSynth.TargetCarrierHz, 4000f, 1e-6f,
            "legacy fallback: no modulation + no authority => profile fixed 4000 Hz");

        // Explicit fixed carrier command is honoured.
        var fixedCommanded = new VvvfMotorSynth(SampleRate);
        fixedCommanded.SetControl(Control(rpm: 1900f, load: 0.7f, driving: true,
            carrier: 3200f, modulation: MotorModulationMode.FixedCarrier));
        CheckNear(fixedCommanded.TargetCarrierHz, 3200f, 1e-6f,
            "legacy fallback: FixedCarrier command 3200 Hz is honoured");

        // Synchronous profile mode without authority: 15 × f_e.
        VvvfAudioProfile syncProfile = VvvfAudioProfile.Default with {
            Carrier = VvvfAudioProfile.Default.Carrier with { Mode = VvvfCarrierMode.Synchronous },
        };
        var syncSynth = new VvvfMotorSynth(SampleRate, syncProfile);
        syncSynth.SetControl(Control(rpm: 12000f, load: 0.6f, electricalHz: 200f, driving: true));
        CheckNear(syncSynth.TargetCarrierHz, 3000f, 1e-3f,
            "legacy fallback: synchronous profile mode computes 15 × f_e");
        CheckNear(syncSynth.TargetCarrierHz, 3000f, 1e-3f,
            "legacy fallback: synchronous mode still uses the profile ratio (no authority override)");

        // Segmented profile mode without authority: backend band state machine.
        VvvfAudioProfile segmentedProfile = VvvfAudioProfile.Default with {
            Carrier = VvvfAudioProfile.Default.Carrier with { Mode = VvvfCarrierMode.Segmented },
        };
        var segmentedSynth = new VvvfMotorSynth(SampleRate, segmentedProfile);
        segmentedSynth.SetControl(Control(rpm: 40f * 30f, load: 0.6f, electricalHz: 40f, driving: true,
            modulation: MotorModulationMode.SegmentedCarrier));
        CheckNear(segmentedSynth.TargetCarrierHz, 2000f, 1e-3f,
            "legacy fallback: segmented profile mode picks band 0 (2000 Hz)");

        // A zero carrier command without authority keeps the old profile fallback (not a legal no-carrier).
        var zeroLegacy = new VvvfMotorSynth(SampleRate);
        zeroLegacy.SetControl(Control(rpm: 1900f, load: 0.7f, driving: true,
            carrier: 0f, modulation: MotorModulationMode.FixedCarrier));
        CheckNear(zeroLegacy.TargetCarrierHz, 4000f, 1e-6f,
            "legacy fallback: a missing (0) carrier command still falls back to 4000 Hz without authority");
    }

    // =============================================================================================
    // 5. Switching stage maps must change the timbre measurably (spectrum), not just the volume.
    // =============================================================================================
    private static void TestStageMapTimbreDifference() {
        const float rpm = 1900f;
        const float fe = 1900f / 60f * 2f;
        const float carrier = 4000f;

        MotorSynthControl Base(string? mapId) => Control(
            rpm: rpm, load: 0.8f, electricalHz: fe, driving: true, slip: 0.1f, polePairs: 2,
            carrier: carrier, modulation: MotorModulationMode.FixedCarrier, acousticMapId: mapId);

        var sync9Synth = new VvvfMotorSynth(SampleRate);
        var coastSynth = new VvvfMotorSynth(SampleRate);
        float[] sync9Audio = RenderMono(sync9Synth, Base("traction_sync9"), 3.0f, 0.8f);
        float[] coastAudio = RenderMono(coastSynth, Base("coast"), 3.0f, 0.8f);

        double sync9Carrier = GoertzelMagnitude(sync9Audio, carrier);
        double coastCarrier = GoertzelMagnitude(coastAudio, carrier);
        double sync9Order9 = GoertzelMagnitude(sync9Audio, 9f * fe);
        double coastOrder9 = GoertzelMagnitude(coastAudio, 9f * fe);
        double sync9HighRatio = HighBandRatio(sync9Audio);
        double coastHighRatio = HighBandRatio(coastAudio);

        Check(sync9Carrier > 1.8 * Math.Max(coastCarrier, 1e-9),
            $"stage map timbre: traction_sync9 carrier band is stronger than coast "
            + $"(sync9={sync9Carrier:G4}, coast={coastCarrier:G4})");
        Check(sync9Order9 > 4.0 * Math.Max(coastOrder9, 1e-9),
            $"stage map timbre: the 9th order exists only in traction_sync9 "
            + $"(sync9={sync9Order9:G4}, coast={coastOrder9:G4})");
        Check(MathF.Abs((float)(sync9HighRatio - coastHighRatio)) > 0.02f,
            $"stage map timbre: carrier/high band energy ratio differs (sync9={sync9HighRatio:G4}, "
            + $"coast={coastHighRatio:G4})");
        CheckNear(sync9Synth.ActiveAcousticMapId, "traction_sync9", 0f,
            "active acoustic map id reports the applied map");
        Console.WriteLine($"[program-audio] timbre: H(fc) sync9={sync9Carrier:G4} coast={coastCarrier:G4}; "
                          + $"H(9fe) sync9={sync9Order9:G4} coast={coastOrder9:G4}; "
                          + $"hfRatio sync9={sync9HighRatio:G4} coast={coastHighRatio:G4}");

        // Regen_async vs traction_async: more slip sideband energy in the regen map.
        var regenMap = new VvvfMotorSynth(SampleRate);
        var driveMap = new VvvfMotorSynth(SampleRate);
        MotorSynthControl regenBase = Control(rpm: rpm, load: 0.8f, electricalHz: fe, regenerating: true,
            slip: -0.1f, polePairs: 2, carrier: carrier, modulation: MotorModulationMode.FixedCarrier,
            acousticMapId: "regen_async");
        MotorSynthControl driveBase = regenBase with { Driving = true, Regenerating = false, Slip = 0.1f,
            AcousticMapId = "traction_async" };
        float[] regenAudio = RenderMono(regenMap, regenBase, 3.0f, 0.8f);
        float[] driveAudio = RenderMono(driveMap, driveBase, 3.0f, 0.8f);
        double regenSlipBand = GoertzelMagnitude(regenAudio, fe * (1f - 0.1f));
        double driveSlipBand = GoertzelMagnitude(driveAudio, fe * (1f - 0.1f));
        Check(regenSlipBand > 1.3 * Math.Max(driveSlipBand, 1e-9),
            $"stage map timbre: regen_async has stronger slip sideband than traction_async "
            + $"(regen={regenSlipBand:G4}, drive={driveSlipBand:G4})");
    }

    // =============================================================================================
    // 6. Stage-map switch keeps phase/continuity: no reset click, no NaN, block-size independent.
    // =============================================================================================
    private static void TestStageMapCrossfadeContinuity() {
        MotorSynthControl Base(string? mapId) => Control(
            rpm: 1900f, load: 0.8f, electricalHz: 1900f / 60f * 2f, driving: true, slip: 0.1f,
            carrier: 4000f, modulation: MotorModulationMode.FixedCarrier, acousticMapId: mapId);

        var synth = new VvvfMotorSynth(SampleRate);
        MotorSynthControl steady = Base("traction_async");
        float[] baseline = RenderInterleaved(synth, steady, 0.5f, 1.0f, out _);
        float baselineStep = MaxSampleStep(baseline);

        // Switch map at a block boundary and render across the whole crossfade.
        MotorSynthControl switched = Base("coast");
        float[] switchAudio = RenderInterleaved(synth, switched, 0f, 1.0f, out _);
        float switchStep = MaxSampleStep(switchAudio);
        bool finite = true;
        float peak = 0f;
        for (int i = 0; i < switchAudio.Length; i++) {
            float sample = switchAudio[i];
            if (!float.IsFinite(sample)) {
                finite = false;
            } else {
                peak = MathF.Max(peak, MathF.Abs(sample));
            }
        }
        Check(finite, "stage map switch keeps every rendered sample finite");
        Check(peak <= 0.6f + 1e-6f, $"stage map switch stays inside the limiter (peak={peak:G4})");
        Check(switchStep <= MathF.Max(2.0f * baselineStep, 0.2f),
            $"stage map switch does not reset phases (maxStep={switchStep:G4}, "
            + $"steady={baselineStep:G4})");
        Console.WriteLine($"[program-audio] continuity: steadyMaxStep={baselineStep:G4} switchMaxStep={switchStep:G4}");

        // Block-size independence across a map switch (the switch happens at the same sample index).
        var oneShot = new VvvfMotorSynth(SampleRate);
        var splitBlocks = new VvvfMotorSynth(SampleRate);
        RenderInterleaved(oneShot, Base("traction_async"), 0.5f, 0.5f, out _);
        RenderInterleaved(splitBlocks, Base("traction_async"), 0.5f, 0.5f, out _);
        oneShot.SetControl(Base("traction_sync9"));
        splitBlocks.SetControl(Base("traction_sync9"));
        var oneShotBuffer = new float[4096 * 2];
        var splitBuffer = new float[4096 * 2];
        oneShot.Render(oneShotBuffer);
        splitBlocks.Render(splitBuffer.AsSpan(0, 2048 * 2));
        splitBlocks.Render(splitBuffer.AsSpan(2048 * 2, 2048 * 2));
        float splitDifference = 0f;
        for (int i = 0; i < oneShotBuffer.Length; i++) {
            splitDifference = MathF.Max(splitDifference, MathF.Abs(oneShotBuffer[i] - splitBuffer[i]));
        }
        Check(splitDifference <= 1e-6f,
            $"stage-map crossfade is block-size independent across the switch (maxDiff={splitDifference:G4})");

        // Determinism of the whole switch sequence.
        var a = new VvvfMotorSynth(SampleRate);
        var b = new VvvfMotorSynth(SampleRate);
        var bufferA = new float[BlockSamples];
        var bufferB = new float[BlockSamples];
        int mismatches = 0;
        string?[] sequence = { null, "traction_async", "traction_sync15", "coast", "regen_async", null };
        foreach (string? mapId in sequence) {
            MotorSynthControl control = Base(mapId);
            a.SetControl(control);
            b.SetControl(control);
            for (int block = 0; block < 8; block++) {
                a.Render(bufferA);
                b.Render(bufferB);
                for (int i = 0; i < BlockSamples; i++) {
                    if (BitConverter.SingleToInt32Bits(bufferA[i]) != BitConverter.SingleToInt32Bits(bufferB[i])) {
                        mismatches++;
                    }
                }
            }
        }
        Check(mismatches == 0, $"two synths with the same stage-map sequence are bit-identical (mismatches={mismatches})");
    }

    // =============================================================================================
    // 7. Crossfade duration: map transition_seconds wins, then control audio_transition_seconds,
    //    then the 0.08 s default; the blend progresses monotonically and finishes on time.
    // =============================================================================================
    private static void TestStageMapCrossfadeTiming() {
        // Default map bank: "coast" declares 0.12 s.
        var synth = new VvvfMotorSynth(SampleRate);
        MotorSynthControl warmup = Control(rpm: 1900f, load: 0.8f, electricalHz: 63.3f, driving: true,
            carrier: 4000f, modulation: MotorModulationMode.FixedCarrier, acousticMapId: "traction_async");
        RenderInterleaved(synth, warmup, 0f, 0.6f, out _);
        CheckNear(synth.AcousticMapBlend01, 1f, 1e-3f, "blend is 1 once the initial map crossfade finished");
        int switchesBefore = synth.AcousticMapSwitchCount;

        MotorSynthControl coast = warmup with { AcousticMapId = "coast" };
        synth.SetControl(coast);
        Check(synth.AcousticMapSwitchCount == switchesBefore + 1,
            $"stage map switch increments the switch count (before={switchesBefore}, after={synth.AcousticMapSwitchCount})");
        Check(synth.AcousticMapBlend01 < 0.2f,
            $"crossfade starts near 0 right after a switch (blend={synth.AcousticMapBlend01:G4})");

        var blend = new List<float>();
        var buffer = new float[BlockSamples];
        int blocksToComplete = -1;
        for (int block = 0; block < 40; block++) {
            synth.SetControl(coast);
            synth.Render(buffer);
            float value = synth.AcousticMapBlend01;
            blend.Add(value);
            if (blocksToComplete < 0 && value >= 1f) {
                blocksToComplete = block + 1;
            }
        }
        bool monotonic = true;
        for (int i = 1; i < blend.Count; i++) {
            if (blend[i] < blend[i - 1] - 1e-6f) {
                monotonic = false;
            }
        }
        Check(monotonic, "stage map crossfade blend progresses monotonically");
        float expectedSeconds = 0.12f;
        float actualSeconds = blocksToComplete * (float)BlockFrames / SampleRate;
        Check(MathF.Abs(actualSeconds - expectedSeconds) <= 0.03f,
            $"map transition_seconds drives the crossfade duration (actual={actualSeconds:F3}s, "
            + $"expected={expectedSeconds:F3}s)");
        CheckNear(synth.ActiveAcousticMapId, "coast", 0f, "active map id is the applied map after the switch");

        // Custom maps: declared 0.05 s wins over control.AudioTransitionSeconds = 0.3 s;
        // a map without transition_seconds inherits control.AudioTransitionSeconds.
        var maps = new Dictionary<string, VvvfAcousticMapSettings>(StringComparer.Ordinal) {
            ["fast"] = new VvvfAcousticMapSettings {
                Id = "fast",
                TransitionSeconds = 0.05f,
                ElectromagneticOrders = new List<int> { 1, 6 },
                Weights = new List<float> { 0.7f, 0.3f },
            },
            ["inherit"] = new VvvfAcousticMapSettings {
                Id = "inherit",
                ElectromagneticOrders = new List<int> { 1, 12 },
                Weights = new List<float> { 0.6f, 0.4f },
            },
        };
        VvvfAudioProfile custom = VvvfAudioProfile.Default with { StageMaps = maps };

        int MeasureBlocks(VvvfAudioProfile profile, string mapId, float controlTransition) {
            var timingSynth = new VvvfMotorSynth(SampleRate, profile);
            MotorSynthControl control = Control(rpm: 1900f, load: 0.8f, electricalHz: 63.3f, driving: true,
                carrier: 4000f, modulation: MotorModulationMode.FixedCarrier,
                acousticMapId: mapId, audioTransition: controlTransition);
            timingSynth.SetControl(control);
            for (int block = 0; block < 100; block++) {
                timingSynth.Render(buffer);
                if (timingSynth.AcousticMapBlend01 >= 1f) {
                    return block + 1;
                }
            }
            return -1;
        }

        int fastBlocks = MeasureBlocks(custom, "fast", 0.3f);
        float fastSeconds = fastBlocks * (float)BlockFrames / SampleRate;
        Check(fastBlocks > 0 && MathF.Abs(fastSeconds - 0.05f) <= 0.03f,
            $"map transition_seconds overrides audio_transition_seconds (actual={fastSeconds:F3}s, expected~0.05s)");

        int inheritBlocks = MeasureBlocks(custom, "inherit", 0.3f);
        float inheritSeconds = inheritBlocks * (float)BlockFrames / SampleRate;
        Check(inheritBlocks > 0 && MathF.Abs(inheritSeconds - 0.3f) <= 0.03f,
            $"control audio_transition_seconds is used when the map does not declare one "
            + $"(actual={inheritSeconds:F3}s, expected~0.3s)");

        // Without any declared duration the documented 0.08 s default applies.
        int defaultBlocks = MeasureBlocks(custom, "inherit", 0f);
        float defaultSeconds = defaultBlocks * (float)BlockFrames / SampleRate;
        Check(defaultBlocks > 0 && MathF.Abs(defaultSeconds - 0.08f) <= 0.03f,
            $"crossfade falls back to the 0.08 s default (actual={defaultSeconds:F3}s)");
    }

    // =============================================================================================
    // 8. Missing map: common timbre + one-shot diagnostic, no exception, no physics side effect.
    // =============================================================================================
    private static void TestMissingStageMapFallback() {
        MotorSynthControl Base(string? mapId) => Control(
            rpm: 1900f, load: 0.8f, electricalHz: 1900f / 60f * 2f, driving: true, slip: 0.1f,
            carrier: 4000f, modulation: MotorModulationMode.FixedCarrier, acousticMapId: mapId);

        var missingSynth = new VvvfMotorSynth(SampleRate);
        var commonSynth = new VvvfMotorSynth(SampleRate);
        MotorSynthControl missing = Base("b_missing_stage");
        MotorSynthControl common = Base(null);
        float[] missingAudio = RenderMono(missingSynth, missing, 2.0f, 0.5f);
        float[] commonAudio = RenderMono(commonSynth, common, 2.0f, 0.5f);

        Check(missingSynth.MissingStageMap, "missing stage map sets the one-shot MissingStageMap diagnostic");
        Check(missingSynth.LastMissingAcousticMapId == "b_missing_stage",
            $"missing stage map preserves the requested id (actual='{missingSynth.LastMissingAcousticMapId}')");
        Check(missingSynth.ActiveAcousticMapId == null,
            $"missing stage map applies the common timbre (active='{missingSynth.ActiveAcousticMapId}')");
        Check(missingSynth.AcousticMapSwitchCount == 1,
            $"missing stage map counts as one timbre switch (actual={missingSynth.AcousticMapSwitchCount})");
        float maxDifference = 0f;
        for (int i = 0; i < missingAudio.Length; i++) {
            maxDifference = MathF.Max(maxDifference, MathF.Abs(missingAudio[i] - commonAudio[i]));
        }
        Check(maxDifference == 0f,
            $"missing stage map falls back to the common timbre sample-exactly (maxDiff={maxDifference:G4})");

        // Another missing id just updates the diagnostic; the flag stays sticky and no exception escapes.
        missingSynth.SetControl(Base("b_also_missing"));
        Check(missingSynth.LastMissingAcousticMapId == "b_also_missing",
            "a later missing map updates LastMissingAcousticMapId");
        Check(missingSynth.MissingStageMap, "MissingStageMap stays sticky after a second missing map");

        // A known map after a missing one still applies (fallback is not latched into the timbre path).
        missingSynth.SetControl(Base("traction_async"));
        CheckNear(missingSynth.ActiveAcousticMapId, "traction_async", 0f,
            "a valid map still applies after a missing map was reported");
        Check(missingSynth.MissingStageMap, "the one-shot diagnostic remains observable after recovery");

        // Missing map while a program is authoritative: physical carrier command is untouched.
        var authoritySynth = new VvvfMotorSynth(SampleRate);
        authoritySynth.SetControl(Control(
            rpm: 1900f, load: 0.8f, electricalHz: 30f, driving: true,
            carrier: 1125f, modulation: MotorModulationMode.SynchronousPwm,
            stateAuthority: true, programActive: true, carrierAvailable: true,
            programStatus: DriveProgramStatus.Loaded, acousticMapId: "program_c_only_map",
            relation: MotorCarrierRelation.Synchronous, syncState: SynchronizationState.Locked));
        CheckNear(authoritySynth.TargetCarrierHz, 1125f, 1e-6f,
            "missing stage map never changes the authoritative carrier command");
        Check(authoritySynth.MissingStageMap, "missing stage map is reported even with physical authority");

        // An empty string id is treated as "no map" (not as missing).
        var emptyIdSynth = new VvvfMotorSynth(SampleRate);
        emptyIdSynth.SetControl(new MotorSynthControl {
            Rpm = 1900f, Load01 = 0.8f, ElectricalFrequencyHz = 63.3f, Enabled = true, Driving = true,
            CarrierFrequencyHz = 4000f, Modulation = MotorModulationMode.FixedCarrier, AcousticMapId = "   ",
        });
        Check(!emptyIdSynth.MissingStageMap, "whitespace-only map id is treated as no map, not as missing");
    }

    // =============================================================================================
    // 9. Hostile control sanitization: finite output, limiter holds, null strings never throw.
    // =============================================================================================
    private static void TestControlSanitization() {
        var synth = new VvvfMotorSynth(SampleRate);
        var buffer = new float[BlockSamples];
        bool finite = true;
        float peak = 0f;
        var hostileIds = new string?[] {
            null, "", "   ", "traction_async", "../evil", "totally_unknown_map",
            new string('x', 300), "\u0000map",
        };
        bool threw = false;

        try {
            for (int block = 0; block < 96; block++) {
                MotorSynthControl hostile = (block % 12) switch {
                    0 => Control(rpm: float.NaN, load: float.NaN, electricalHz: float.NaN, slip: float.NaN,
                        carrier: float.NaN, modulation: MotorModulationMode.FixedCarrier, voltage: float.NaN,
                        flux: float.NaN, acousticMapId: hostileIds[block % hostileIds.Length],
                        audioTransition: float.NaN),
                    1 => Control(rpm: float.PositiveInfinity, load: float.NegativeInfinity,
                        electricalHz: float.PositiveInfinity, slip: float.NegativeInfinity,
                        carrier: float.PositiveInfinity, modulation: MotorModulationMode.SynchronousPwm,
                        stateAuthority: true, programActive: true, carrierAvailable: true,
                        audioTransition: float.PositiveInfinity),
                    2 => Control(rpm: -30000f, load: 42f, electricalHz: 5000f, slip: -12f,
                        carrier: 30000f, modulation: MotorModulationMode.FixedCarrier, flux: -3f, voltage: -9f,
                        stateAuthority: true, carrierAvailable: false, acousticMapId: hostileIds[2]),
                    3 => Control(rpm: 30000f, load: 1e9f, electricalHz: 0f, slip: 1e9f,
                        carrier: 0f, modulation: MotorModulationMode.SegmentedCarrier, polePairs: 99,
                        stateAuthority: true, programActive: true, carrierAvailable: true,
                        acousticMapId: "traction_sync9", audioTransition: -5f),
                    4 => Control(rpm: 0f, load: 0f, enabled: false, excitation: true,
                        stateAuthority: true, programActive: true, carrierAvailable: false),
                    5 => Control(rpm: 3000f, load: 1f, driving: true, regenerating: true, slip: 0.5f,
                        carrier: 4000f, modulation: MotorModulationMode.FixedCarrier,
                        stateAuthority: true, programActive: true, carrierAvailable: true,
                        programStatus: (DriveProgramStatus)200, syncState: (SynchronizationState)200,
                        relation: (MotorCarrierRelation)200, mode: (ElectricOperatingMode)200,
                        region: (ElectricPowerRegion)200, transition: (TractionTransitionKind)200,
                        audioTransition: 1e9f),
                    6 => Control(rpm: -1500f, load: 0.5f, regenerating: true, slip: -0.5f,
                        carrier: 6000f, modulation: MotorModulationMode.SegmentedCarrier,
                        acousticMapId: hostileIds[6], audioTransition: float.NaN),
                    7 => Control(rpm: 12f, load: 0.1f, driving: true, excitation: true, carrier: 2000f,
                        modulation: MotorModulationMode.SynchronousPwm,
                        stateAuthority: true, carrierAvailable: true, acousticMapId: hostileIds[7]),
                    8 => Control(rpm: 0f, load: 1f, enabled: true, excitation: true,
                        requestedPulseRatio: float.NaN, resolvedPulseRatio: float.NegativeInfinity,
                        carrierLimited: true),
                    9 => Control(rpm: 40000f, load: 1f, driving: true, slip: 0.3f, polePairs: 16,
                        carrier: 4000f, modulation: MotorModulationMode.FixedCarrier,
                        acousticMapId: hostileIds[block % hostileIds.Length]),
                    10 => Control(rpm: -40000f, load: 0f, coasting: true, slip: -0.3f, polePairs: 16,
                        carrier: 4000f, modulation: MotorModulationMode.FixedCarrier,
                        stateAuthority: true, programActive: true, carrierAvailable: true,
                        audioTransition: 2f),
                    _ => Control(rpm: 950f, load: 0.7f, driving: true, slip: 0.1f, excitation: true,
                        carrier: 4000f, modulation: MotorModulationMode.FixedCarrier,
                        acousticMapId: "traction_async"),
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
        } catch (Exception exception) {
            threw = true;
            Console.WriteLine($"[program-audio] hostile control threw: {exception.GetType().Name}: {exception.Message}");
        }

        Check(!threw, "hostile program/stage controls never throw from SetControl/Render");
        Check(finite, "hostile program/stage controls keep every rendered sample finite");
        Check(peak <= 0.6f + 1e-6f, $"hostile program/stage controls respect the limiter (peak={peak:G6})");
        Check(peak > 0.01f, $"hostile sequence still produced audible output somewhere (peak={peak:G6})");

        // Recovery after hostile input plus Reset: normal operation works again.
        synth.Reset();
        float[] recovered = RenderMono(synth, Control(rpm: 1900f, load: 0.8f, driving: true,
            carrier: 4000f, modulation: MotorModulationMode.FixedCarrier, acousticMapId: "traction_async"),
            1.0f, 0.3f);
        Check(Peak(recovered) > 0.02f && Peak(recovered) <= 0.6f,
            $"synth recovers after hostile input and Reset (peak={Peak(recovered):G4})");
    }

    // =============================================================================================
    // 10. Render (including stage-map switching) must not allocate managed memory.
    // =============================================================================================
    private static void TestRenderAllocationFree() {
        var synth = new VvvfMotorSynth(SampleRate);
        var buffer = new float[BlockSamples];
        MotorSynthControl control = Control(rpm: 1900f, load: 0.8f, electricalHz: 63.3f, driving: true,
            slip: 0.08f, carrier: 4000f, modulation: MotorModulationMode.FixedCarrier,
            stateAuthority: true, programActive: true, carrierAvailable: true,
            programStatus: DriveProgramStatus.Loaded, acousticMapId: "traction_async");
        string?[] maps = { "traction_async", "traction_sync15", "traction_sync9", "coast", "regen_sync9" };
        for (int block = 0; block < 16; block++) {
            synth.SetControl(control with { AcousticMapId = maps[block % maps.Length] });
            synth.Render(buffer);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int block = 0; block < 64; block++) {
            synth.SetControl(control with {
                AcousticMapId = maps[block % maps.Length],
                StageId = maps[block % maps.Length],
                AudioTransitionSeconds = 0.08f,
            });
            synth.Render(buffer);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Check(allocated <= 64,
            $"stage-map Render + SetControl does not allocate managed memory (allocated={allocated} bytes)");
    }

    // =============================================================================================
    // 11. Optional audition artifacts: program stage sequence WAV + spectrum CSV.
    // =============================================================================================
    private static void TestArtifacts() {
        if (!string.Equals(Environment.GetEnvironmentVariable("BUSDRIVER_VVVF_PROGRAM_AUDIO_EXPORT"), "1",
                StringComparison.Ordinal)) {
            Console.WriteLine("[program-audio] artifact export disabled "
                              + "(set BUSDRIVER_VVVF_PROGRAM_AUDIO_EXPORT=1 to write WAV/CSV)");
            return;
        }

        string artifactDirectory = ResolveArtifactDirectory(out string source);
        try {
            Directory.CreateDirectory(artifactDirectory);
        } catch (Exception exception) {
            Check(false, $"artifact directory creatable ('{artifactDirectory}'): "
                         + $"{exception.GetType().Name}: {exception.Message}");
            return;
        }
        Console.WriteLine($"[program-audio] artifact dir ({source}): {artifactDirectory}");

        var synth = new VvvfMotorSynth(SampleRate);
        var block = new float[BlockSamples];
        (string Map, float Rpm, float Fe, float Load, bool Driving, bool Regen, float Carrier, float Slip)[]
            stages = {
                ("traction_async", 900f, 30f, 0.45f, true, false, 2400f, 0.05f),
                ("traction_sync15", 2400f, 80f, 0.70f, true, false, 1200f, 0.07f),
                ("traction_sync9", 4000f, 133f, 0.85f, true, false, 1197f, 0.09f),
                ("regen_async", 3000f, 100f, 0.80f, false, true, 3200f, -0.12f),
                ("regen_sync9", 2600f, 87f, 0.75f, false, true, 783f, -0.10f),
                ("coast", 1800f, 60f, 0.10f, false, false, 3000f, -0.02f),
            };
        const float secondsPerStage = 1.2f;
        int framesPerStage = (int)(secondsPerStage * SampleRate);
        var audio = new float[framesPerStage * stages.Length * 2];
        int writtenFrames = 0;
        foreach (var stage in stages) {
            MotorSynthControl control = Control(
                rpm: stage.Rpm, load: stage.Load, electricalHz: stage.Fe, slip: stage.Slip,
                driving: stage.Driving, regenerating: stage.Regen, carrier: stage.Carrier,
                modulation: stage.Driving || stage.Regen
                    ? MotorModulationMode.AsynchronousCurve
                    : MotorModulationMode.FixedCarrier,
                stateAuthority: true, programActive: true, carrierAvailable: true,
                programStatus: DriveProgramStatus.Loaded, acousticMapId: stage.Map,
                relation: MotorCarrierRelation.Asynchronous);
            synth.SetControl(control);
            int stageFrames = 0;
            while (stageFrames < framesPerStage) {
                int frames = Math.Min(BlockFrames, framesPerStage - stageFrames);
                synth.Render(block.AsSpan(0, frames * 2));
                Array.Copy(block, 0, audio, writtenFrames * 2, frames * 2);
                stageFrames += frames;
                writtenFrames += frames;
            }
        }

        string wavPath = Path.Combine(artifactDirectory, "vvvf-program-stage-sequence.wav");
        string csvPath = Path.Combine(artifactDirectory, "vvvf-program-stage-sequence.spectrum.csv");
        WriteWav(wavPath, audio);
        WriteSpectrumCsv(csvPath, audio, 6000f, 5f);
        Check(File.Exists(wavPath) && new FileInfo(wavPath).Length > 1000,
            $"wrote program stage sequence WAV artifact ({wavPath})");
        Check(File.Exists(csvPath) && new FileInfo(csvPath).Length > 1000,
            $"wrote program stage sequence spectrum CSV artifact ({csvPath})");
        Console.WriteLine($"[program-audio] artifacts:\n  {wavPath}\n  {csvPath}");
    }

    // =============================================================================================
    // 12. TP5/TP6: six-step and corner-fold must sound without a carrier (never a fake 4 kHz).
    // =============================================================================================
    private static void TestSixStepAndFoldRenderWithoutCarrier() {
        VvvfAudioProfile profile = CleanPatternProfile();
        ModulationPattern sixStep = ModulationReference.BuildSixStep();
        Check(sixStep.Kind == ModulationKind.SixStep, "reference six-step pattern has Kind=SixStep");
        Check(!sixStep.CarrierApplicable, "reference six-step pattern reports no triangular carrier");
        Check(sixStep.PulsesPerCycle == 1 && sixStep.EdgesPerLegPerCycle == 2,
            $"six-step counts: 1 pulse / 2 edges per leg per cycle "
            + $"(pulses={sixStep.PulsesPerCycle}, edges={sixStep.EdgesPerLegPerCycle})");

        MotorSynthControl sixStepControl = Control(
            rpm: 3000f, load: 0.7f, electricalHz: 100f, driving: true, slip: 0f,
            carrier: 0f, modulation: MotorModulationMode.SixStep,
            stateAuthority: true, programActive: true, carrierAvailable: false,
            programStatus: DriveProgramStatus.Loaded, acousticMapId: "ref_a_sixstep",
            modulationKind: ModulationKind.SixStep, pattern: sixStep, phaseAnchored: true,
            pulseNumber: 1, edgesPerLegHz: 200f, actualFundamentalV: 470f, voltageDemandV: 470f,
            patternLock: PatternLockState.PhaseAnchored);
        var sixStepSynth = new VvvfMotorSynth(SampleRate, profile);
        float[] sixStepAudio = RenderMono(sixStepSynth, sixStepControl, 2.0f, 0.5f);
        bool sixStepFinite = true;
        foreach (float sample in sixStepAudio) {
            if (!float.IsFinite(sample)) {
                sixStepFinite = false;
            }
        }
        float sixStepPeak = Peak(sixStepAudio);
        float sixStepRms = MeasureRms(sixStepAudio);
        Check(sixStepSynth.TargetCarrierHz == 0f,
            $"six-step targets 0 Hz carrier (actual={sixStepSynth.TargetCarrierHz:G4})");
        Check(MathF.Abs(sixStepSynth.SmoothedCarrierHz) <= 1e-3f,
            $"six-step smoothed carrier stays 0 Hz, never 4000 (actual={sixStepSynth.SmoothedCarrierHz:G4})");
        Check(sixStepFinite, "six-step renders only finite samples");
        Check(sixStepPeak <= 0.6f + 1e-6f, $"six-step respects the limiter (peak={sixStepPeak:G4})");
        Check(sixStepRms > 0.02f, $"six-step is clearly audible despite CarrierAvailable=false (rms={sixStepRms:G4})");
        Check(sixStepSynth.PatternIdInUse == sixStep.PatternId,
            $"six-step synth reports the pattern in use (actual='{sixStepSynth.PatternIdInUse}')");
        Check(sixStepSynth.PatternHarmonicCount >= 6,
            $"six-step pattern family has >=6 harmonic slots (actual={sixStepSynth.PatternHarmonicCount})");
        Check(sixStepSynth.LastAppliedFoldAngleRad == 0f, "six-step reports no fold angle");
        Console.WriteLine($"[program-audio] six-step: rms={sixStepRms:G4} peak={sixStepPeak:G4} "
                          + $"harmonics={sixStepSynth.PatternHarmonicCount}");

        ModulationPattern fold = ModulationReference.BuildCornerFold(MathF.PI / 6f, 0f, 17);
        Check(fold.Kind == ModulationKind.CornerFold, "reference corner-fold pattern has Kind=CornerFold");
        const float foldBeta = 0.4f;
        MotorSynthControl foldControl = Control(
            rpm: 2400f, load: 0.7f, electricalHz: 95f, driving: true, slip: 0f,
            carrier: 0f, modulation: MotorModulationMode.CornerFold,
            stateAuthority: true, programActive: true, carrierAvailable: false,
            programStatus: DriveProgramStatus.Loaded, acousticMapId: "ref_a_fold",
            modulationKind: ModulationKind.CornerFold, pattern: fold, phaseAnchored: true,
            foldAngleRad: foldBeta, pulseNumber: fold.PulsesPerCycle, patternLock: PatternLockState.PhaseAnchored);
        var foldSynth = new VvvfMotorSynth(SampleRate, profile);
        float[] foldAudio = RenderMono(foldSynth, foldControl, 2.0f, 0.5f);
        Check(foldSynth.TargetCarrierHz == 0f, "corner-fold targets 0 Hz carrier (no triangular carrier)");
        Check(Peak(foldAudio) <= 0.6f + 1e-6f, $"corner-fold respects the limiter (peak={Peak(foldAudio):G4})");
        Check(MeasureRms(foldAudio) > 0.02f,
            $"corner-fold is clearly audible despite CarrierAvailable=false (rms={MeasureRms(foldAudio):G4})");
        CheckNear(foldSynth.LastAppliedFoldAngleRad, foldBeta, 1e-4f,
            "corner-fold reports the applied fold angle");
        Check(foldSynth.PatternIdInUse == fold.PatternId,
            $"corner-fold synth reports the pattern in use (actual='{foldSynth.PatternIdInUse}')");
        Check(foldSynth.PatternHarmonicCount >= 5,
            $"corner-fold pattern family has >=5 harmonic slots (actual={foldSynth.PatternHarmonicCount})");

        // Fixture without physical authority: a pattern still never falls back to the 4000 Hz audition carrier.
        var fixture = new VvvfMotorSynth(SampleRate, profile);
        fixture.SetControl(Control(rpm: 3000f, load: 0.7f, electricalHz: 100f, driving: true,
            carrier: 4000f, modulation: MotorModulationMode.SixStep, stateAuthority: false,
            carrierAvailable: false, modulationKind: ModulationKind.SixStep, pattern: sixStep));
        Check(fixture.TargetCarrierHz == 0f,
            $"pattern six-step fixture targets 0 Hz even with a stale 4000 Hz in the control "
            + $"(actual={fixture.TargetCarrierHz:G4})");
    }

    // =============================================================================================
    // 13. LEGACY-ONLY regression: this pins the old legacy_spectral recipe (waveform + f_e/6fe
    //     expectations). The new force_response_v1 path is intentionally NOT judged by these main-peak
    //     rules; see --vvvf-acoustic-force-tests (independent segment DFT / Maxwell products / modes).
    // =============================================================================================
    private static void TestSixStepHarmonicFamily() {
        VvvfAudioProfile profile = CleanPatternProfile();
        ModulationPattern sixStep = ModulationReference.BuildSixStep();
        const float fe = 100f;
        MotorSynthControl control = Control(
            rpm: 3000f, load: 0.8f, electricalHz: fe, driving: true, slip: 0f,
            carrier: 0f, modulation: MotorModulationMode.SixStep,
            stateAuthority: true, programActive: true, carrierAvailable: false,
            programStatus: DriveProgramStatus.Loaded, acousticMapId: "ref_a_sixstep",
            modulationKind: ModulationKind.SixStep, pattern: sixStep, phaseAnchored: true,
            pulseNumber: 1, patternLock: PatternLockState.PhaseAnchored);
        var synth = new VvvfMotorSynth(SampleRate, profile);
        float[] audio = RenderMono(synth, control, 2.0f, 0.8f);

        double h6 = GoertzelMagnitude(audio, 6f * fe);
        double h12 = GoertzelMagnitude(audio, 12f * fe);
        double h18 = GoertzelMagnitude(audio, 18f * fe);
        double h24 = GoertzelMagnitude(audio, 24f * fe);
        double h1 = GoertzelMagnitude(audio, fe);
        double h2 = GoertzelMagnitude(audio, 2f * fe);
        double h3 = GoertzelMagnitude(audio, 3f * fe);
        double h5 = GoertzelMagnitude(audio, 5f * fe);
        double h7 = GoertzelMagnitude(audio, 7f * fe);
        double off = GoertzelMagnitude(audio, 5.5f * fe);

        Check(h6 > 0.01, $"six-step acoustic 6·f_e={6f * fe} Hz is present (mag={h6:G4})");
        Check(h6 > h12 && h12 > h18 && h18 > h24,
            $"six-step force-wave orders decrease with order (6={h6:G4}, 12={h12:G4}, 18={h18:G4}, 24={h24:G4})");
        double ratio12 = h12 / Math.Max(h6, 1e-9);
        double ratio18 = h18 / Math.Max(h6, 1e-9);
        Check(h1 > 0.6 * h6,
            $"six-step waveform fundamental (f_e) is the dominant low-pitch component "
            + $"(1={h1:G4}, 6={h6:G4})");
        Check(h5 > 0.08 * h6 && h7 > 0.04 * h6,
            $"six-step switched waveform keeps odd line-voltage harmonics (5={h5:G4}, 7={h7:G4}, 6={h6:G4})");
        Check(ratio12 > 0.2 && ratio12 < 0.8,
            $"six-step 12th/6th force-wave ratio is present (~0.49) (actual={ratio12:G4})");
        Check(ratio18 > 0.1 && ratio18 < 0.6,
            $"six-step 18th/6th force-wave ratio is present (~0.33) (actual={ratio18:G4})");
        Check(h2 < 0.03 * h6 && h3 < 0.03 * h6,
            $"six-step has no 2/3 × f_e hum (2={h2:G4}, 3={h3:G4}, 6={h6:G4})");
        Check(h6 > 2.5 * Math.Max(off, 1e-9),
            $"six-step 6th force-wave order dominates the non-integer 5.5·f_e bin (6fe={h6:G4}, off={off:G4})");
        double peakFrequency = DominantFrequencyHz(audio);
        Check(MathF.Abs((float)(peakFrequency - fe)) <= 20f,
            $"six-step spectral peak sits at the switched-waveform fundamental f_e, not only at 6·f_e "
            + $"(peak={peakFrequency:G1} Hz, fe={fe} Hz, 6fe={6f * fe} Hz)");
        Console.WriteLine($"[program-audio] six-step spectrum: H(6fe)={h6:G4} H(12fe)={h12:G4} "
                          + $"H(18fe)={h18:G4} H(24fe)={h24:G4} H(fe)={h1:G4} H(5fe)={h5:G4} "
                          + $"peak={peakFrequency:G1}Hz");
    }

    // =============================================================================================
    // 14. Fold angle changes the acoustic force-wave spectrum continuously (not a fixed EQ switch)
    //     and beta->0 converges to the six-step terminal.
    // =============================================================================================
    private static void TestFoldAngleSpectralChange() {
        VvvfAudioProfile profile = CleanPatternProfile();
        ModulationPattern fold = ModulationReference.BuildCornerFold(MathF.PI / 6f, 0f, 17);
        const float fe = 100f;

        (double R12, double R18, double R24) RatiosAt(float beta) {
            var synth = new VvvfMotorSynth(SampleRate, profile);
            MotorSynthControl control = Control(
                rpm: 2200f, load: 0.8f, electricalHz: fe, driving: true, slip: 0f,
                carrier: 0f, modulation: MotorModulationMode.CornerFold,
                stateAuthority: true, programActive: true, carrierAvailable: false,
                programStatus: DriveProgramStatus.Loaded, acousticMapId: "ref_a_fold",
                modulationKind: ModulationKind.CornerFold, pattern: fold, phaseAnchored: false,
                foldAngleRad: beta, pulseNumber: fold.PulsesPerCycle);
            float[] audio = RenderMono(synth, control, 2.0f, 0.8f);
            double h6 = Math.Max(GoertzelMagnitude(audio, 6f * fe), 1e-9);
            return (GoertzelMagnitude(audio, 12f * fe) / h6,
                    GoertzelMagnitude(audio, 18f * fe) / h6,
                    GoertzelMagnitude(audio, 24f * fe) / h6);
        }

        // Predicted acoustic pair ratio (before the synth's per-order rolloff) from the fold table.
        double PredictedPairRatio(float beta, int acousticOrder) {
            double PairAmp(int voltageOrder) {
                for (int i = 0; i < fold.HarmonicOrders.Length; i++) {
                    if (fold.HarmonicOrders[i] == voltageOrder) {
                        return Math.Max(0f, fold.HarmonicAmplitudeAt(i, beta));
                    }
                }
                return 0.0;
            }
            // The synth maps a voltage harmonic pair to one acoustic force wave using the geometric
            // mean of the pair amplitudes (phase difference handled separately).
            double basePair = Math.Sqrt(PairAmp(5) * PairAmp(7));
            if (basePair <= 1e-9) {
                return 0.0;
            }
            double pair = Math.Sqrt(PairAmp(acousticOrder - 1) * PairAmp(acousticOrder + 1));
            return pair / basePair;
        }

        (double R12, double R18, double R24) wide = RatiosAt(0.45f);
        (double R12, double R18, double R24) mid = RatiosAt(0.25f);
        (double R12, double R18, double R24) narrow = RatiosAt(0.05f);

        Check(MathF.Abs((float)(wide.R12 - narrow.R12)) > 0.02f,
            $"fold angle beta=0.45 vs 0.05 changes the 12/6 force-wave ratio "
            + $"(wide={wide.R12:G4}, narrow={narrow.R12:G4})");
        Check(MathF.Abs((float)(wide.R18 - narrow.R18)) > 0.01f,
            $"fold angle beta=0.45 vs 0.05 changes the 18/6 force-wave ratio "
            + $"(wide={wide.R18:G4}, narrow={narrow.R18:G4})");

        // The measured force-wave ratios must follow the fold table's continuous pair amplitudes (the
        // synth interpolates HarmonicAmplitudeAt(beta)); this proves the spectrum morphs with beta
        // instead of switching between fixed EQ banks.
        double predictedR12 = PredictedPairRatio(0.25f, 12) / 1.08; // 12th rolloff factor
        double predictedR18 = PredictedPairRatio(0.25f, 18) / 1.16;
        Check(MathF.Abs((float)(mid.R12 - predictedR12)) < 0.12f,
            $"fold 12/6 ratio follows the interpolated pair amplitudes at beta=0.25 "
            + $"(measured={mid.R12:G4}, predicted={predictedR12:G4})");
        Check(MathF.Abs((float)(mid.R18 - predictedR18)) < 0.10f,
            $"fold 18/6 ratio follows the interpolated pair amplitudes at beta=0.25 "
            + $"(measured={mid.R18:G4}, predicted={predictedR18:G4})");

        // Continuity: an infinitesimal beta change must not step the spectrum (no EQ-style switch).
        (double R12, double R18, double R24) epsilon = RatiosAt(0.2502f);
        Check(MathF.Abs((float)(epsilon.R12 - mid.R12)) < 0.02f
              && MathF.Abs((float)(epsilon.R18 - mid.R18)) < 0.02f,
            $"fold spectrum changes continuously with beta (beta 0.250 vs 0.2502: "
            + $"r12 {mid.R12:G4}->{epsilon.R12:G4}, r18 {mid.R18:G4}->{epsilon.R18:G4})");
        Console.WriteLine($"[program-audio] fold spectrum: r12 {wide.R12:G4}/{mid.R12:G4}/{narrow.R12:G4}, "
                          + $"r18 {wide.R18:G4}/{mid.R18:G4}/{narrow.R18:G4}, "
                          + $"predicted r12={predictedR12:G4} r18={predictedR18:G4}");

        // beta -> 0 must converge to the same six-step terminal spectrum (same acoustic mapping).
        (double R12, double R18, double R24) zero = RatiosAt(0.001f);
        var sixStepSynth = new VvvfMotorSynth(SampleRate, profile);
        ModulationPattern sixStep = ModulationReference.BuildSixStep();
        MotorSynthControl sixStepControl = Control(
            rpm: 2200f, load: 0.8f, electricalHz: fe, driving: true, slip: 0f,
            carrier: 0f, modulation: MotorModulationMode.SixStep,
            stateAuthority: true, programActive: true, carrierAvailable: false,
            programStatus: DriveProgramStatus.Loaded, acousticMapId: "ref_a_sixstep",
            modulationKind: ModulationKind.SixStep, pattern: sixStep, phaseAnchored: true,
            pulseNumber: 1, patternLock: PatternLockState.PhaseAnchored);
        float[] sixStepAudio = RenderMono(sixStepSynth, sixStepControl, 2.0f, 0.8f);
        double s6 = Math.Max(GoertzelMagnitude(sixStepAudio, 6f * fe), 1e-9);
        double s12 = GoertzelMagnitude(sixStepAudio, 12f * fe) / s6;
        double s18 = GoertzelMagnitude(sixStepAudio, 18f * fe) / s6;
        Check(MathF.Abs((float)(zero.R12 - s12)) < 0.08f,
            $"fold beta->0 converges to the six-step 12/6 ratio (fold={zero.R12:G4}, sixstep={s12:G4})");
        Check(MathF.Abs((float)(zero.R18 - s18)) < 0.06f,
            $"fold beta->0 converges to the six-step 18/6 ratio (fold={zero.R18:G4}, sixstep={s18:G4})");
    }

    // =============================================================================================
    // 14b. Reference async maps: force maps keep the old carrier-dominance contract; the B video
    // maps are a real PWM line voltage now, so their fundamental and 2fc±fe switching family are
    // the expected lines (the fc carrier cancels in a three-phase line-to-line voltage).
    // =============================================================================================
    private static void TestReferenceAsyncCarrierDominance() {
        VvvfAudioProfile profile = VvvfAudioProfile.Default;

        (string Map, string Label, float Fe, float Carrier, float Rpm)[] forceCases = {
            ("ref_a_async300", "A async300", 20f, 300f, 600f),
        };
        foreach ((string map, string label, float fe, float carrier, float rpm) in forceCases) {
            MotorSynthControl control = Control(
                rpm: rpm, load: 0.8f, electricalHz: fe, driving: true, slip: 0.05f,
                carrier: carrier, modulation: MotorModulationMode.AsynchronousCurve,
                stateAuthority: true, programActive: true, carrierAvailable: true,
                programStatus: DriveProgramStatus.Loaded, acousticMapId: map,
                modulationKind: ModulationKind.AsynchronousPwm,
                pattern: ModulationReference.BuildAsynchronousPwm());
            var synth = new VvvfMotorSynth(SampleRate, profile);
            float[] audio = RenderMono(synth, control, 3.0f, 0.8f);

            double hCarrier = GoertzelMagnitude(audio, carrier);
            double h1 = GoertzelMagnitude(audio, fe);
            double h2 = GoertzelMagnitude(audio, 2f * fe);
            double h3 = GoertzelMagnitude(audio, 3f * fe);
            double h6 = GoertzelMagnitude(audio, 6f * fe);
            double h12 = GoertzelMagnitude(audio, 12f * fe);
            double low = h1 + h2 + h3;

            Check(hCarrier >= 10.0 * Math.Max(low, 1e-9),
                $"{label}: carrier energy exceeds 1x+2x+3x by >= 20 dB "
                + $"(carrier={hCarrier:G4}, low={low:G4})");
            Check(h1 < 0.25 * hCarrier,
                $"{label}: the 1st-order line is not a main tone (1x={h1:G4} vs carrier={hCarrier:G4})");
            Check(hCarrier > 1.2 * Math.Max(h6, 1e-9),
                $"{label}: carrier is the dominant tone over the 6th force-wave order "
                + $"(carrier={hCarrier:G4}, 6fe={h6:G4})");
            Check(h6 > 0.05 * hCarrier && h12 > 0.02 * hCarrier,
                $"{label}: 6/12 force-wave orders are still present under the carrier "
                + $"(6fe={h6:G4}, 12fe={h12:G4}, carrier={hCarrier:G4})");
            double peakFrequency = DominantFrequencyHz(audio);
            Check(MathF.Abs((float)(peakFrequency - carrier)) <= 40f,
                $"{label}: spectral peak is the switching carrier, not a low-order hum "
                + $"(peak={peakFrequency:G1} Hz, carrier={carrier} Hz)");
            Console.WriteLine($"[program-audio] {label}: carrier={hCarrier:G4} 1x={h1:G5} 2x={h2:G5} "
                              + $"3x={h3:G5} 6fe={h6:G4} 12fe={h12:G4} peak={peakFrequency:G1}Hz");
        }

        (string Label, float Fe, float Carrier, float Rpm)[] pwmCases = {
            ("B async500", 40f, 500f, 1200f),
            ("B async500 crawl (f_e≈7.6 Hz)", 7.6f, 500f, 220f),
        };
        foreach ((string label, float fe, float carrier, float rpm) in pwmCases) {
            MotorSynthControl control = Control(
                rpm: rpm, load: 0.8f, electricalHz: fe, driving: true, slip: 0.05f,
                carrier: carrier, modulation: MotorModulationMode.AsynchronousCurve,
                stateAuthority: true, programActive: true, carrierAvailable: true,
                programStatus: DriveProgramStatus.Loaded, acousticMapId: "ref_b_async500",
                modulationKind: ModulationKind.AsynchronousPwm,
                pattern: ModulationReference.BuildAsynchronousPwm());
            var synth = new VvvfMotorSynth(SampleRate, profile);
            float[] audio = RenderMono(synth, control, 3.0f, 0.8f);

            double h1 = GoertzelMagnitude(audio, fe);
            double hFc = GoertzelMagnitude(audio, carrier);
            double hLower = GoertzelMagnitude(audio, 2f * carrier - fe);
            double hUpper = GoertzelMagnitude(audio, 2f * carrier + fe);
            double hSwitch = Math.Max(hLower, hUpper);

            Check(h1 > 8.0 * Math.Max(hFc, 1e-9),
                $"{label}: the line-voltage fundamental dominates the cancelled fc carrier "
                + $"(1x={h1:G4}, fc={hFc:G4})");
            Check(hSwitch > 0.0 && hFc < 0.25 * hSwitch,
                $"{label}: the audible switching family sits at 2fc±fe, not fc "
                + $"(2fc-fe={hLower:G4}, 2fc+fe={hUpper:G4}, fc={hFc:G4})");
            Check(hSwitch > 1e-4,
                $"{label}: the 2fc±fe switching family is above the noise floor (h={hSwitch:G4})");
            double peakFrequency = DominantFrequencyHz(audio);
            Check(MathF.Abs((float)(peakFrequency - fe)) <= 4f,
                $"{label}: spectral peak follows the electrical fundamental, not the control rate "
                + $"(peak={peakFrequency:G1} Hz, fe={fe} Hz)");
            Console.WriteLine($"[program-audio] {label}: 1x={h1:G4} fc={hFc:G5} "
                              + $"2fc-fe={hLower:G5} 2fc+fe={hUpper:G5} peak={peakFrequency:G1}Hz");
        }
    }

    // =============================================================================================
    // 15. Synchronous PWM: carrier q·f_e phase-locked to the shared electrical phase.
    // =============================================================================================
    private static void TestSynchronousCarrierPhaseLock() {
        VvvfAudioProfile profile = CleanPatternProfile();
        ModulationPattern sync5 = ModulationReference.BuildSynchronousPwm(5);
        Check(sync5.Kind == ModulationKind.SynchronousPwm, "reference sync5 pattern has Kind=SynchronousPwm");
        Check(sync5.PulseNumberNominal == 5 && sync5.CarrierApplicable,
            $"sync5 pattern declares 5 pulses and a carrier (pulse={sync5.PulseNumberNominal})");
        const float fe = 60f;
        const float carrier = 5f * fe; // 300 Hz
        MotorSynthControl control = Control(
            rpm: 1800f, load: 0.8f, electricalHz: fe, driving: true, slip: 0f,
            carrier: carrier, modulation: MotorModulationMode.SynchronousPwm,
            stateAuthority: true, programActive: true, carrierAvailable: true,
            programStatus: DriveProgramStatus.Loaded, acousticMapId: "ref_a_sync5",
            modulationKind: ModulationKind.SynchronousPwm, pattern: sync5, phaseAnchored: true,
            pulseNumber: 5, edgesPerLegHz: 600f, patternLock: PatternLockState.PhaseAnchored,
            relation: MotorCarrierRelation.Synchronous, syncState: SynchronizationState.Locked);

        var synth = new VvvfMotorSynth(SampleRate, profile);
        float[] audio = RenderMono(synth, control, 2.0f, 0.8f);
        CheckNear(synth.TargetCarrierHz, carrier, 1e-3f, "sync5 target carrier is exactly 5 × f_e");
        CheckNear(synth.SmoothedCarrierHz, carrier, 0.5f,
            $"sync5 smoothed carrier follows the phase-locked 5 × f_e (actual={synth.SmoothedCarrierHz:F2})");
        Check(synth.PatternIdInUse == sync5.PatternId,
            $"sync5 synth reports the pattern in use (actual='{synth.PatternIdInUse}')");

        double hCarrier = GoertzelMagnitude(audio, carrier);
        double hSideMinus = GoertzelMagnitude(audio, carrier - fe);
        double hSidePlus = GoertzelMagnitude(audio, carrier + fe);
        double offHalf = GoertzelMagnitude(audio, carrier + 0.5f * fe);
        double hFundamental = GoertzelMagnitude(audio, fe);
        double h6 = GoertzelMagnitude(audio, 6f * fe);
        double h12 = GoertzelMagnitude(audio, 12f * fe);
        Check(hCarrier > 0.004, $"sync5 carrier f_c={carrier} Hz is audible (mag={hCarrier:G4})");
        Check(hSideMinus > 1.5 * Math.Max(offHalf, 1e-9),
            $"sync5 lower sideband f_c-f_e is phase-coherent (side={hSideMinus:G4}, off={offHalf:G4})");
        Check(hSidePlus > 1.5 * Math.Max(offHalf, 1e-9),
            $"sync5 upper sideband f_c+f_e is phase-coherent (side={hSidePlus:G4}, off={offHalf:G4})");
        Check(hFundamental < 0.25 * hCarrier,
            $"sync5 has no low-order 1×f_e main tone under the carrier "
            + $"(1x={hFundamental:G4}, carrier={hCarrier:G4})");
        Check(h6 > 0.05 * hCarrier && h12 > 0.02 * hCarrier,
            $"sync5 keeps the 6/12 force-wave structure under the carrier "
            + $"(6fe={h6:G4}, 12fe={h12:G4}, carrier={hCarrier:G4})");
        Check(hCarrier > 1.5 * Math.Max(h12, 1e-9),
            $"sync5 carrier dominates the 12th force-wave order (carrier={hCarrier:G4}, 12fe={h12:G4})");

        // Shared phase drives the output: same settings, anchor 0 vs π -> same spectrum, shifted waveform.
        MotorSynthControl anchoredZero = control with { ElectricalPhaseRad = 0f };
        MotorSynthControl anchoredPi = control with { ElectricalPhaseRad = MathF.PI };
        var zeroSynth = new VvvfMotorSynth(SampleRate, profile);
        var piSynth = new VvvfMotorSynth(SampleRate, profile);
        float[] zeroAudio = RenderInterleaved(zeroSynth, anchoredZero, 1.2f, 0.6f, out _);
        float[] piAudio = RenderInterleaved(piSynth, anchoredPi, 1.2f, 0.6f, out _);
        float phaseDifference = RmsDifference(zeroAudio, piAudio);
        Check(phaseDifference > 0.01f,
            $"shared electrical phase drives the output (phase 0 vs π rmsDifference={phaseDifference:G4})");
        Check(piSynth.PhaseAnchorCorrections > 0,
            $"an anchored phase offset produces bounded corrections (count={piSynth.PhaseAnchorCorrections})");
        Check(zeroSynth.PhaseAnchorCorrections == 0,
            $"an already-aligned phase needs no correction (count={zeroSynth.PhaseAnchorCorrections})");

        // Without PhaseAnchored the shared phase is ignored (free-running audition phase).
        var freeZero = new VvvfMotorSynth(SampleRate, profile);
        var freePi = new VvvfMotorSynth(SampleRate, profile);
        float[] freeZeroAudio = RenderInterleaved(freeZero,
            control with { ElectricalPhaseRad = 0f, PhaseAnchored = false }, 0.2f, 0.6f, out _);
        float[] freePiAudio = RenderInterleaved(freePi,
            control with { ElectricalPhaseRad = MathF.PI, PhaseAnchored = false }, 0.2f, 0.6f, out _);
        Check(RmsDifference(freeZeroAudio, freePiAudio) == 0f,
            "without PhaseAnchored the shared phase does not affect the free-running synth");
        Console.WriteLine($"[program-audio] sync5: H(fc)={hCarrier:G4} H(fc-fe)={hSideMinus:G4} "
                          + $"H(fc+fe)={hSidePlus:G4} anchorCorrections={piSynth.PhaseAnchorCorrections}");
    }

    // =============================================================================================
    // 16. Block-size independence for pattern rendering (phase-locked sync5 and six-step).
    // =============================================================================================
    private static void TestSynchronousBlockSizeIndependence() {
        VvvfAudioProfile profile = CleanPatternProfile();
        ModulationPattern sync5 = ModulationReference.BuildSynchronousPwm(5);
        MotorSynthControl syncControl = Control(
            rpm: 1800f, load: 0.8f, electricalHz: 60f, driving: true, slip: 0f,
            carrier: 300f, modulation: MotorModulationMode.SynchronousPwm,
            stateAuthority: true, programActive: true, carrierAvailable: true,
            programStatus: DriveProgramStatus.Loaded, acousticMapId: "ref_a_sync5",
            modulationKind: ModulationKind.SynchronousPwm, pattern: sync5, phaseAnchored: true,
            pulseNumber: 5, patternLock: PatternLockState.PhaseAnchored,
            relation: MotorCarrierRelation.Synchronous, syncState: SynchronizationState.Locked);

        float[] chunk128 = RenderChunked(syncControl, profile, 1.0f, 128);
        float[] chunk512 = RenderChunked(syncControl, profile, 1.0f, 512);
        float[] chunk1024 = RenderChunked(syncControl, profile, 1.0f, 1024);
        float diff512 = MaxDifference(chunk128, chunk512);
        float diff1024 = MaxDifference(chunk128, chunk1024);
        Check(diff512 <= 1e-6f,
            $"sync5 rendering is identical for 128-frame and 512-frame blocks (maxDiff={diff512:G4})");
        Check(diff1024 <= 1e-6f,
            $"sync5 rendering is identical for 128-frame and 1024-frame blocks (maxDiff={diff1024:G4})");

        ModulationPattern sixStep = ModulationReference.BuildSixStep();
        MotorSynthControl sixControl = Control(
            rpm: 3000f, load: 0.8f, electricalHz: 100f, driving: true, slip: 0f,
            carrier: 0f, modulation: MotorModulationMode.SixStep,
            stateAuthority: true, programActive: true, carrierAvailable: false,
            programStatus: DriveProgramStatus.Loaded, acousticMapId: "ref_a_sixstep",
            modulationKind: ModulationKind.SixStep, pattern: sixStep, phaseAnchored: true,
            pulseNumber: 1, patternLock: PatternLockState.PhaseAnchored);
        float[] six128 = RenderChunked(sixControl, profile, 1.0f, 128);
        float[] six512 = RenderChunked(sixControl, profile, 1.0f, 512);
        Check(MaxDifference(six128, six512) <= 1e-6f,
            "six-step rendering is identical for 128-frame and 512-frame blocks");
    }

    // =============================================================================================
    // 17. Program B carrier step: 500 -> 175 Hz appears in the first block (no exponential slew).
    // =============================================================================================
    private static void TestCarrierStepVisibility() {
        VvvfAudioProfile profile = VvvfAudioProfile.Default;
        ModulationPattern asyncPattern = ModulationReference.BuildAsynchronousPwm();
        MotorSynthControl settle = Control(
            rpm: 900f, load: 0.7f, electricalHz: 30f, driving: true, slip: 0.08f,
            carrier: 500f, modulation: MotorModulationMode.AsynchronousCurve,
            stateAuthority: true, programActive: true, carrierAvailable: true,
            programStatus: DriveProgramStatus.Loaded, acousticMapId: "ref_b_async500",
            modulationKind: ModulationKind.AsynchronousPwm, pattern: asyncPattern);
        MotorSynthControl jump = settle with {
            CarrierFrequencyHz = 175f,
            AcousticMapId = "ref_b_jump",
            CarrierStep = true,
        };
        var stepSynth = new VvvfMotorSynth(SampleRate, profile);
        var block = new float[BlockSamples];
        stepSynth.SetControl(settle);
        for (int i = 0; i < 60; i++) {
            stepSynth.Render(block);
        }
        CheckNear(stepSynth.SmoothedCarrierHz, 500f, 1f, "carrier settles at 500 Hz before the intentional jump");
        float steadyStep = MaxSampleStep(block);

        stepSynth.SetControl(jump);
        stepSynth.Render(block);
        CheckNear(stepSynth.TargetCarrierHz, 175f, 1e-3f, "step target is 175 Hz");
        CheckNear(stepSynth.SmoothedCarrierHz, 175f, 0.5f,
            $"CarrierStep applies 500->175 Hz in the first block (actual={stepSynth.SmoothedCarrierHz:F2})");
        Check(stepSynth.CarrierStepAppliedCount >= 1,
            $"CarrierStepAppliedCount records the jump (actual={stepSynth.CarrierStepAppliedCount})");
        stepSynth.Render(block);
        Check(stepSynth.CarrierStepAppliedCount == 1,
            $"the step is counted once, not per sample/block (actual={stepSynth.CarrierStepAppliedCount})");
        float jumpStep = MaxSampleStep(block);
        bool jumpFinite = true;
        foreach (float sample in block) {
            if (!float.IsFinite(sample) || MathF.Abs(sample) > 0.6f + 1e-6f) {
                jumpFinite = false;
            }
        }
        Check(jumpFinite, "carrier step output remains finite and inside the limiter");
        Check(jumpStep <= MathF.Max(2f * steadyStep, 0.2f),
            $"carrier step stays phase-continuous (maxStep={jumpStep:G4}, steady={steadyStep:G4})");

        // Without CarrierStep the same change is slew-limited (old behaviour stays available).
        var slewSynth = new VvvfMotorSynth(SampleRate, profile);
        slewSynth.SetControl(settle);
        for (int i = 0; i < 60; i++) {
            slewSynth.Render(block);
        }
        slewSynth.SetControl(jump with { CarrierStep = false });
        slewSynth.Render(block);
        Check(slewSynth.SmoothedCarrierHz > 350f,
            $"without CarrierStep the carrier is still slew-limited after one block "
            + $"(actual={slewSynth.SmoothedCarrierHz:F2})");
        Console.WriteLine($"[program-audio] carrier step: stepSynth={(175f):F1}Hz "
                          + $"slewSynth={slewSynth.SmoothedCarrierHz:F1}Hz steadyMaxStep={steadyStep:G4} "
                          + $"jumpMaxStep={jumpStep:G4}");
    }

    // =============================================================================================
    // 18. Pattern change crossfades without Reset: bounded sample step, no NaN, id updates.
    // =============================================================================================
    private static void TestPatternSwitchContinuity() {
        VvvfAudioProfile profile = CleanPatternProfile();
        ModulationPattern sixStep = ModulationReference.BuildSixStep();
        ModulationPattern fold = ModulationReference.BuildCornerFold(MathF.PI / 6f, 0f, 17);
        MotorSynthControl sixControl = Control(
            rpm: 3000f, load: 0.8f, electricalHz: 100f, driving: true, slip: 0f,
            carrier: 0f, modulation: MotorModulationMode.SixStep,
            stateAuthority: true, programActive: true, carrierAvailable: false,
            programStatus: DriveProgramStatus.Loaded, acousticMapId: "ref_a_sixstep",
            modulationKind: ModulationKind.SixStep, pattern: sixStep, phaseAnchored: true,
            pulseNumber: 1, patternLock: PatternLockState.PhaseAnchored);
        MotorSynthControl foldControl = sixControl with {
            AcousticMapId = "ref_a_fold",
            ModulationKind = ModulationKind.CornerFold,
            Pattern = fold,
            FoldAngleRad = 0.3f,
        };
        var synth = new VvvfMotorSynth(SampleRate, profile);
        float[] baseline = RenderInterleaved(synth, sixControl, 0.5f, 0.6f, out _);
        float baselineStep = MaxSampleStep(baseline);
        Check(synth.PatternIdInUse == sixStep.PatternId, "pattern switch: six-step pattern active before the switch");

        float[] switched = RenderInterleaved(synth, foldControl, 0f, 0.8f, out float switchPeak);
        float switchStep = MaxSampleStep(switched);
        bool finite = true;
        foreach (float sample in switched) {
            if (!float.IsFinite(sample)) {
                finite = false;
            }
        }
        Check(finite, "pattern switch keeps every rendered sample finite");
        Check(switchPeak <= 0.6f + 1e-6f, $"pattern switch stays inside the limiter (peak={switchPeak:G4})");
        Check(switchStep <= MathF.Max(4f * baselineStep, 0.6f),
            $"pattern switch stays free of a full-scale click (maxStep={switchStep:G4}, "
            + $"steady={baselineStep:G4})");
        Check(synth.PatternIdInUse == fold.PatternId,
            $"pattern switch updates the pattern in use (actual='{synth.PatternIdInUse}')");
        CheckNear(synth.ActiveAcousticMapId, "ref_a_fold", 0f,
            "pattern switch also applies the stage acoustic map");
        Console.WriteLine($"[program-audio] pattern switch: steadyMaxStep={baselineStep:G4} "
                          + $"switchMaxStep={switchStep:G4}");
    }

    // =============================================================================================
    // 19. Hostile pattern controls stay finite and inside the limiter.
    // =============================================================================================
    private static void TestPatternHostileControls() {
        VvvfAudioProfile profile = VvvfAudioProfile.Default;
        ModulationPattern sixStep = ModulationReference.BuildSixStep();
        ModulationPattern fold = ModulationReference.BuildCornerFold(MathF.PI / 6f, 0f, 17);
        ModulationPattern sync5 = ModulationReference.BuildSynchronousPwm(5);
        var synth = new VvvfMotorSynth(SampleRate, profile);
        var buffer = new float[BlockSamples];
        bool finite = true;
        float peak = 0f;
        bool threw = false;
        try {
            for (int block = 0; block < 96; block++) {
                MotorSynthControl hostile = (block % 10) switch {
                    0 => Control(rpm: 3000f, load: 0.8f, electricalHz: 100f, driving: true,
                        carrier: 0f, modulation: MotorModulationMode.SixStep, stateAuthority: true,
                        carrierAvailable: false, modulationKind: ModulationKind.SixStep,
                        pattern: sixStep, phaseAnchored: true, electricalPhaseRad: float.NaN,
                        foldAngleRad: float.NaN, pulseNumber: int.MaxValue,
                        edgesPerLegHz: float.NaN),
                    1 => Control(rpm: float.NaN, load: float.NaN, electricalHz: float.NaN, driving: true,
                        carrier: float.NaN, modulation: MotorModulationMode.CornerFold,
                        stateAuthority: true, carrierAvailable: false,
                        modulationKind: ModulationKind.CornerFold, pattern: fold,
                        phaseAnchored: true, foldAngleRad: float.PositiveInfinity, pulseNumber: -5),
                    2 => Control(rpm: 1800f, load: 1f, electricalHz: 60f, driving: true,
                        carrier: 300f, modulation: MotorModulationMode.SynchronousPwm,
                        stateAuthority: true, carrierAvailable: true,
                        modulationKind: ModulationKind.SynchronousPwm, pattern: sync5,
                        phaseAnchored: true, electricalPhaseRad: 1e9f, pulseNumber: 5),
                    3 => Control(rpm: 1000f, load: 0.5f, electricalHz: 40f, driving: true,
                        carrier: 4000f, modulation: MotorModulationMode.SixStep,
                        modulationKind: (ModulationKind)200, pattern: null),
                    4 => Control(rpm: 1000f, load: 0.5f, electricalHz: 40f, driving: true,
                        carrier: 500f, modulation: MotorModulationMode.AsynchronousCurve,
                        stateAuthority: true, carrierAvailable: true,
                        modulationKind: ModulationKind.AsynchronousPwm,
                        pattern: ModulationReference.BuildAsynchronousPwm(),
                        carrierStep: true, audioTransition: float.NaN),
                    5 => Control(rpm: 3000f, load: 0.8f, electricalHz: 100f, driving: true,
                        carrier: 0f, modulation: MotorModulationMode.CornerFold,
                        stateAuthority: true, carrierAvailable: false,
                        modulationKind: ModulationKind.CornerFold, pattern: fold,
                        phaseAnchored: true, foldAngleRad: -1f),
                    6 => Control(rpm: -2500f, load: 0.6f, regenerating: true, electricalHz: 80f,
                        carrier: 0f, modulation: MotorModulationMode.SixStep,
                        stateAuthority: true, carrierAvailable: false,
                        modulationKind: ModulationKind.SixStep, pattern: sixStep,
                        phaseAnchored: true, electricalPhaseRad: -7f),
                    7 => Control(rpm: 0f, load: 0f, enabled: false, excitation: true,
                        stateAuthority: true, carrierAvailable: false,
                        modulationKind: ModulationKind.SixStep, pattern: sixStep),
                    8 => Control(rpm: 2000f, load: 0.9f, electricalHz: 70f, driving: true,
                        carrier: 350f, modulation: MotorModulationMode.SynchronousPwm,
                        stateAuthority: true, carrierAvailable: true,
                        modulationKind: ModulationKind.SynchronousPwm, pattern: sync5,
                        phaseAnchored: true, electricalPhaseRad: 2f, pulseNumber: 2000),
                    _ => Control(rpm: 1500f, load: 0.7f, electricalHz: 50f, driving: true,
                        carrier: 0f, modulation: MotorModulationMode.SixStep,
                        stateAuthority: true, carrierAvailable: false,
                        modulationKind: ModulationKind.SixStep, pattern: sixStep),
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
        } catch (Exception exception) {
            threw = true;
            Console.WriteLine($"[program-audio] hostile pattern control threw: "
                              + $"{exception.GetType().Name}: {exception.Message}");
        }

        Check(!threw, "hostile pattern controls never throw from SetControl/Render");
        Check(finite, "hostile pattern controls keep every rendered sample finite");
        Check(peak <= 0.6f + 1e-6f, $"hostile pattern controls respect the limiter (peak={peak:G6})");
        Check(peak > 0.01f, $"hostile pattern sequence still produced audible output (peak={peak:G6})");

        synth.Reset();
        float[] recovered = RenderMono(synth, Control(rpm: 3000f, load: 0.8f, electricalHz: 100f,
            driving: true, carrier: 0f, modulation: MotorModulationMode.SixStep,
            stateAuthority: true, carrierAvailable: false, modulationKind: ModulationKind.SixStep,
            pattern: sixStep, phaseAnchored: true, pulseNumber: 1), 1.0f, 0.3f);
        Check(Peak(recovered) > 0.02f && Peak(recovered) <= 0.6f,
            $"pattern synth recovers after hostile input and Reset (peak={Peak(recovered):G4})");
    }

    // =============================================================================================
    // 20. Pattern rendering (six-step/fold/sync) does not allocate managed memory.
    // =============================================================================================
    private static void TestPatternRenderAllocationFree() {
        VvvfAudioProfile profile = VvvfAudioProfile.Default;
        ModulationPattern sixStep = ModulationReference.BuildSixStep();
        ModulationPattern fold = ModulationReference.BuildCornerFold(MathF.PI / 6f, 0f, 17);
        ModulationPattern sync5 = ModulationReference.BuildSynchronousPwm(5);
        ModulationPattern asyncPattern = ModulationReference.BuildAsynchronousPwm();
        MotorSynthControl[] sequence = {
            Control(rpm: 3000f, load: 0.8f, electricalHz: 100f, driving: true,
                carrier: 0f, modulation: MotorModulationMode.SixStep, stateAuthority: true,
                carrierAvailable: false, acousticMapId: "ref_a_sixstep",
                modulationKind: ModulationKind.SixStep, pattern: sixStep, phaseAnchored: true,
                pulseNumber: 1, patternLock: PatternLockState.PhaseAnchored),
            Control(rpm: 2400f, load: 0.8f, electricalHz: 95f, driving: true,
                carrier: 0f, modulation: MotorModulationMode.CornerFold, stateAuthority: true,
                carrierAvailable: false, acousticMapId: "ref_a_fold",
                modulationKind: ModulationKind.CornerFold, pattern: fold, phaseAnchored: true,
                foldAngleRad: 0.3f, pulseNumber: fold.PulsesPerCycle,
                patternLock: PatternLockState.PhaseAnchored),
            Control(rpm: 1800f, load: 0.8f, electricalHz: 60f, driving: true,
                carrier: 300f, modulation: MotorModulationMode.SynchronousPwm, stateAuthority: true,
                carrierAvailable: true, acousticMapId: "ref_a_sync5",
                modulationKind: ModulationKind.SynchronousPwm, pattern: sync5, phaseAnchored: true,
                pulseNumber: 5, patternLock: PatternLockState.PhaseAnchored),
            Control(rpm: 900f, load: 0.7f, electricalHz: 30f, driving: true,
                carrier: 500f, modulation: MotorModulationMode.AsynchronousCurve, stateAuthority: true,
                carrierAvailable: true, acousticMapId: "ref_b_async500",
                modulationKind: ModulationKind.AsynchronousPwm, pattern: asyncPattern,
                carrierStep: true),
        };

        var synth = new VvvfMotorSynth(SampleRate, profile);
        var buffer = new float[BlockSamples];
        for (int block = 0; block < 16; block++) {
            synth.SetControl(sequence[block % sequence.Length]);
            synth.Render(buffer);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int block = 0; block < 64; block++) {
            synth.SetControl(sequence[block % sequence.Length]);
            synth.Render(buffer);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Check(allocated <= 64,
            $"pattern SetControl/Render does not allocate managed memory (allocated={allocated} bytes)");
    }

    // =============================================================================================
    // Control + rendering helpers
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
        float voltage = 400f,
        bool stateAuthority = false,
        bool programActive = false,
        bool carrierAvailable = true,
        string? acousticMapId = null,
        float audioTransition = 0f,
        DriveProgramStatus programStatus = DriveProgramStatus.Legacy,
        MotorCarrierRelation relation = MotorCarrierRelation.NotApplicable,
        SynchronizationState syncState = SynchronizationState.NotApplicable,
        ElectricOperatingMode mode = ElectricOperatingMode.Motoring,
        ElectricPowerRegion region = ElectricPowerRegion.ConstantFlux,
        TractionTransitionKind transition = TractionTransitionKind.None,
        float transitionProgress = 0f,
        float requestedPulseRatio = 0f,
        float resolvedPulseRatio = 0f,
        bool carrierLimited = false,
        ModulationKind modulationKind = ModulationKind.LegacyCarrier,
        ModulationPattern? pattern = null,
        float electricalPhaseRad = 0f,
        bool phaseAnchored = false,
        float foldAngleRad = 0f,
        int pulseNumber = 0,
        float edgesPerLegHz = 0f,
        bool carrierStep = false,
        float actualFundamentalV = 0f,
        float voltageDemandV = 0f,
        PatternLockState patternLock = PatternLockState.NotApplicable) =>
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
            ProgramStatus = programStatus,
            StageId = acousticMapId,
            AcousticMapId = acousticMapId,
            StageIndex = programActive ? 1 : 0,
            ProgramActive = programActive,
            StateAuthority = stateAuthority,
            CarrierAvailable = carrierAvailable,
            CarrierRelation = relation,
            SynchronizationState = syncState,
            CarrierLimited = carrierLimited,
            RequestedCarrierHz = carrier,
            RequestedPulseRatio = requestedPulseRatio,
            ResolvedPulseRatio = resolvedPulseRatio,
            OperatingMode = mode,
            PowerRegion = region,
            TransitionKind = transition,
            TransitionProgress = transitionProgress,
            AudioTransitionSeconds = audioTransition,
            ModulationKind = modulationKind,
            Pattern = pattern,
            ElectricalPhaseRad = electricalPhaseRad,
            PhaseAnchored = phaseAnchored,
            FoldAngleRad = foldAngleRad,
            PulseNumber = pulseNumber,
            EdgesPerLegHz = edgesPerLegHz,
            CarrierStep = carrierStep,
            ActualFundamentalV = actualFundamentalV,
            VoltageDemandV = voltageDemandV,
            PatternLock = patternLock,
        };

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

    private static float[] RenderInterleaved(
        IMotorSynth synth,
        in MotorSynthControl control,
        float warmupSeconds,
        float seconds,
        out float peak) {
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

        peak = 0f;
        int totalFrames = result.Length / 2;
        int written = 0;
        while (written < totalFrames) {
            int frames = Math.Min(BlockFrames, totalFrames - written);
            synth.Render(block.AsSpan(0, frames * 2));
            Array.Copy(block, 0, result, written * 2, frames * 2);
            for (int i = 0; i < frames * 2; i++) {
                peak = MathF.Max(peak, MathF.Abs(block[i]));
            }
            written += frames;
        }
        return result;
    }

    private static float Peak(ReadOnlySpan<float> samples) {
        float peak = 0f;
        foreach (float sample in samples) {
            peak = MathF.Max(peak, MathF.Abs(sample));
        }
        return peak;
    }

    /// <summary>Largest absolute difference between consecutive interleaved samples (click detector).</summary>
    private static float MaxSampleStep(ReadOnlySpan<float> interleavedStereo) {
        float maxStep = 0f;
        for (int i = 2; i < interleavedStereo.Length; i++) {
            maxStep = MathF.Max(maxStep, MathF.Abs(interleavedStereo[i] - interleavedStereo[i - 2]));
        }
        return maxStep;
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

    /// <summary>RMS of the sample-wise difference between two equally long interleaved buffers.</summary>
    private static float RmsDifference(ReadOnlySpan<float> a, ReadOnlySpan<float> b) {
        int count = Math.Min(a.Length, b.Length);
        if (count == 0) {
            return 0f;
        }
        double sum = 0.0;
        for (int i = 0; i < count; i++) {
            double delta = a[i] - b[i];
            sum += delta * delta;
        }
        return (float)Math.Sqrt(sum / count);
    }

    /// <summary>Largest absolute sample-wise difference between two interleaved buffers.</summary>
    private static float MaxDifference(ReadOnlySpan<float> a, ReadOnlySpan<float> b) {
        int count = Math.Min(a.Length, b.Length);
        float max = 0f;
        for (int i = 0; i < count; i++) {
            max = MathF.Max(max, MathF.Abs(a[i] - b[i]));
        }
        return max;
    }

    /// <summary>
    /// Profile with the noise layers switched off (texture/carrier noise/resonances/slip sidebands) so the
    /// spectral assertions see the pattern harmonic family only. Timbre banks keep the default maps.
    /// </summary>
    private static VvvfAudioProfile CleanPatternProfile() => VvvfAudioProfile.Default with {
        Harmonics = VvvfAudioProfile.Default.Harmonics with { SlipSidebandWeight = 0f },
        CarrierBand = VvvfAudioProfile.Default.CarrierBand with { NoiseWeight = 0f },
        Texture = VvvfAudioProfile.Default.Texture with { NoiseGain = 0f },
        Resonances = Array.Empty<VvvfResonanceSettings>(),
    };

    /// <summary>Render a fresh synth with one control snapshot using fixed render-block sizes.</summary>
    private static float[] RenderChunked(
        in MotorSynthControl control,
        VvvfAudioProfile profile,
        float seconds,
        int chunkFrames) {
        var synth = new VvvfMotorSynth(SampleRate, profile);
        synth.SetControl(control);
        int totalFrames = (int)(seconds * SampleRate);
        var result = new float[totalFrames * 2];
        var buffer = new float[chunkFrames * 2];
        int written = 0;
        while (written < totalFrames) {
            int frames = Math.Min(chunkFrames, totalFrames - written);
            synth.Render(buffer.AsSpan(0, frames * 2));
            Array.Copy(buffer, 0, result, written * 2, frames * 2);
            written += frames;
        }
        return result;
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

    /// <summary>Energy ratio of the carrier/high band (3–5.5 kHz) over the total 20 Hz–6 kHz band.</summary>
    private static double HighBandRatio(ReadOnlySpan<float> samples) {
        double[] magnitude = FftMagnitude(samples, FftSize);
        double binHz = (double)SampleRate / (magnitude.Length * 2);
        double high = 0.0;
        double total = 0.0;
        for (int i = 1; i < magnitude.Length; i++) {
            double frequency = i * binHz;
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

    /// <summary>Frequency of the strongest non-DC FFT bin (peak-frequency evidence).</summary>
    private static double DominantFrequencyHz(ReadOnlySpan<float> samples) {
        double[] magnitude = FftMagnitude(samples, FftSize);
        int best = 1;
        for (int i = 2; i < magnitude.Length; i++) {
            if (magnitude[i] > magnitude[best]) {
                best = i;
            }
        }
        return (double)best * SampleRate / FftSize;
    }

    private static float[] MonoFromInterleaved(float[] interleaved) {
        int frames = interleaved.Length / 2;
        var mono = new float[frames];
        for (int frame = 0; frame < frames; frame++) {
            mono[frame] = (interleaved[frame * 2] + interleaved[frame * 2 + 1]) * 0.5f;
        }
        return mono;
    }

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
    // Profile / stage-map comparison helpers
    // =============================================================================================

    private static void CheckStageMapsEqual(
        IReadOnlyDictionary<string, VvvfAcousticMapSettings> actual,
        IReadOnlyDictionary<string, VvvfAcousticMapSettings> expected,
        string label) {
        bool equal = actual.Count == expected.Count;
        string? firstDifference = null;
        if (equal) {
            foreach (KeyValuePair<string, VvvfAcousticMapSettings> entry in expected) {
                if (!actual.TryGetValue(entry.Key, out VvvfAcousticMapSettings? map)) {
                    equal = false;
                    firstDifference = $"missing id '{entry.Key}'";
                    break;
                }
                if (!AcousticMapEqual(map, entry.Value)) {
                    equal = false;
                    firstDifference = $"map '{entry.Key}' differs";
                    break;
                }
            }
        } else {
            firstDifference = $"count {actual.Count} vs {expected.Count}";
        }
        Check(equal, $"{label}{(equal ? "" : $" ({firstDifference})")}");
    }

    private static bool AcousticMapEqual(VvvfAcousticMapSettings a, VvvfAcousticMapSettings b) =>
        a.Id == b.Id
        && NearlyEqual(a.TransitionSeconds, b.TransitionSeconds)
        && OrdersEqual(a.ElectromagneticOrders, b.ElectromagneticOrders)
        && WeightsEqual(a.Weights, b.Weights)
        && NearlyEqual(a.SlipSidebandWeight, b.SlipSidebandWeight)
        && NearlyEqual(a.CarrierSidebandWeight, b.CarrierSidebandWeight)
        && NearlyEqual(a.CarrierNoiseWeight, b.CarrierNoiseWeight)
        && NearlyEqual(a.TextureGain, b.TextureGain)
        && WeightsEqual(a.ResonanceGains, b.ResonanceGains)
        && NearlyEqual(a.DriveGain, b.DriveGain)
        && NearlyEqual(a.CoastGain, b.CoastGain)
        && NearlyEqual(a.RegenGain, b.RegenGain)
        && NearlyEqual(a.OrderFamilyGain, b.OrderFamilyGain)
        && a.Backend == b.Backend
        && NearlyEqual(a.PwmInverterGain, b.PwmInverterGain)
        && NearlyEqual(a.PwmActuatorGain, b.PwmActuatorGain);

    /// <summary>
    /// Audible-tuning contract of a reference-program map: induction-motor force-wave order family
    /// (no low-order main tone), carrier-led mix (or no carrier at all for six-step/fold), and the
    /// order_family_gain mix parameter set.
    /// </summary>
    private static bool CheckReferenceMapTuning(
        string id,
        VvvfAcousticMapSettings map,
        ref bool acousticOk,
        ref bool carrierOk,
        ref bool mixOk,
        ref string? issue) {
        bool isPatternMap = id.EndsWith("sixstep", StringComparison.Ordinal)
                            || id.EndsWith("fold", StringComparison.Ordinal);
        bool acoustic = map.ElectromagneticOrders.Count >= 3
                        && ContainsOrder(map.ElectromagneticOrders, 6);
        float weightSum = 0f;
        for (int i = 0; i < map.Weights.Count; i++) {
            weightSum += map.Weights[i];
        }
        int highOrderCount = 0;
        if (acoustic && weightSum > 0f) {
            for (int i = 0; i < map.ElectromagneticOrders.Count; i++) {
                int order = map.ElectromagneticOrders[i];
                float fraction = map.Weights[i] / weightSum;
                if (order < 6) {
                    if (fraction > 0.03f) {
                        acoustic = false;
                    }
                } else {
                    highOrderCount++;
                }
            }
            if (highOrderCount < 3) {
                acoustic = false;
            }
        } else {
            acoustic = false;
        }
        if (!acoustic) {
            acousticOk = false;
            issue ??= id;
        }

        bool carrier = isPatternMap
            ? map.CarrierSidebandWeight >= 0f && map.CarrierSidebandWeight <= 0.1f
              && map.CarrierNoiseWeight >= 0f && map.CarrierNoiseWeight <= 0.02f
            : map.CarrierSidebandWeight >= 0.7f
              && map.CarrierNoiseWeight >= 0f && map.CarrierNoiseWeight <= 0.05f
              && map.TextureGain >= 0.2f && map.TextureGain <= 0.45f;
        if (!carrier) {
            carrierOk = false;
            issue ??= id;
        }

        bool mix = map.HasOrderFamilyGain
                   && map.OrderFamilyGain >= 0.3f && map.OrderFamilyGain <= 0.4f;
        if (!mix) {
            mixOk = false;
            issue ??= id;
        }
        return acoustic && carrier && mix;
    }

    private static bool NearlyEqual(float a, float b) => MathF.Abs(a - b) <= 1e-5f;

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

    private static bool ContainsOrder(IReadOnlyList<int> orders, int order) {
        for (int i = 0; i < orders.Count; i++) {
            if (orders[i] == order) {
                return true;
            }
        }
        return false;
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

    // =============================================================================================
    // Artifact directory / repo root
    // =============================================================================================

    private static string ResolveArtifactDirectory(out string source) {
        string? overridden = Environment.GetEnvironmentVariable("BUSDRIVER_VVVF_PROGRAM_ARTIFACT_DIR");
        if (!string.IsNullOrWhiteSpace(overridden)) {
            source = "BUSDRIVER_VVVF_PROGRAM_ARTIFACT_DIR";
            return overridden.Trim();
        }
        string? repoRoot = FindRepoRoot();
        if (repoRoot != null) {
            source = "repo/artifacts";
            return Path.Combine(repoRoot, "artifacts", "vvvf-program-audio");
        }
        source = "build-output fallback";
        return Path.Combine(AppContext.BaseDirectory, "vvvf-program-audio");
    }

    private static string? FindRepoRoot() {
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
        Console.WriteLine($"VvvfProgramAudioTests CHECK FAILED: {message}");
    }

    private static void CheckNear(float actual, float expected, float tolerance, string message) {
        Check(MathF.Abs(actual - expected) <= tolerance,
            $"{message} (actual={actual:G9}, expected={expected:G9}, tol={tolerance:G3})");
    }

    private static void CheckNear(string? actual, string expected, float tolerance, string message) {
        _ = tolerance;
        Check(string.Equals(actual, expected, StringComparison.Ordinal),
            $"{message} (actual='{actual}', expected='{expected}')");
    }

    // =============================================================================================
    // Minimal in-memory VFS for loader tests (never touches the real filesystem)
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
}
