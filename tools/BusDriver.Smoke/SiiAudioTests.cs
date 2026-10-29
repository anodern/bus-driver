using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BusDriver.Core.Audio;
using BusDriver.Core.Vfs;

namespace BusDriver.Smoke;

/// <summary>
/// Headless acceptance tests for the legacy SII sound-group → runtime audio-profile compiler
/// (<see cref="SiiVehicleAudioProfileBuilder"/>, docs/vehicle-audio-p0.md).
///
/// <para>Pure C#/no Godot: verifies the four-layer mapping (idle/low/high/tick), the SII rpm/pitch
/// windows, the original gain-law modes, door/horn samples, VFS availability marking and the
/// null/skip fallback rules used by VehicleLoader when a vehicle has no usable sdata_ext group.</para>
///
/// <para>Prints <c>SiiAudioTests: N checks, M failures</c> plus PASS/FAIL; returns 0/1.</para>
/// </summary>
internal static class SiiAudioTests {
    static int _checks;
    static int _failures;

    public static int Run() {
        _checks = 0;
        _failures = 0;

        TestMapsFourLayersAndSamples();
        TestFrequencySanitization();
        TestSkipAndNullRules();

        Console.WriteLine($"SiiAudioTests: {_checks} checks, {_failures} failures");
        if (_failures == 0) {
            Console.WriteLine("SiiAudioTests PASS");
            return 0;
        }

        Console.WriteLine("SiiAudioTests FAIL");
        return 1;
    }

    // -------------------------------------------------------------------------------------------
    // Full XMQ-like group: four engine layers + door + horn; all samples exist in a temp VFS.
    // -------------------------------------------------------------------------------------------
    static void TestMapsFourLayersAndSamples() {
        string root = NewTempRoot();
        try {
            string[] samples = {
                "sound/test/idle.ogg",
                "sound/test/low.ogg",
                "sound/test/high.ogg",
                "sound/test/tick.ogg",
                "sound/test/door_open.ogg",
                "sound/test/door_close.ogg",
                "sound/test/horn.ogg",
            };
            foreach (string path in samples) {
                WriteFile(root, path);
            }

            SiiVehicleSoundDefinition definition = MakeDefinition();
            CompiledVehicleAudioProfile? profile =
                SiiVehicleAudioProfileBuilder.Build(definition, new DirectoryFs(root), out string message);

            bool ok = profile != null
                      && profile.ProfileId == "sii:sound.test.ext"
                      && profile.Fidelity == "sii"
                      && profile.Engine.Layers.Count == 4
                      && profile.Samples.Count == 7
                      && profile.Samples.All(sample => sample.Available)
                      && profile.Samples.Any(sample => sample.Id == "sii_horn" && sample.VfsPath == "sound/test/horn.ogg")
                      && profile.Door.OpenSampleId == "sii_door_open"
                      && profile.Door.CloseSampleId == "sii_door_close"
                      && profile.Horn.SampleId == "sii_horn"
                      && !profile.Engine.NormalizeLayerGains
                      && Math.Abs(profile.Engine.RpmScale - 1f) < 1e-6f
                      && profile.Engine.Layers.All(layer => Math.Abs(layer.GainDb
                          - SiiVehicleAudioProfileBuilder.LayerBaseGainDb) < 1e-6f)
                      && Math.Abs(profile.Engine.IdleRpmReference - 100f) < 1e-6f
                      && Math.Abs(profile.Engine.MaxRpmReference - 3200f) < 1e-6f;

            CompiledEngineAudioLayer? idle = profile?.Engine.Layers.FirstOrDefault(layer => layer.Id == "idle");
            CompiledEngineAudioLayer? low = profile?.Engine.Layers.FirstOrDefault(layer => layer.Id == "combustion_low");
            CompiledEngineAudioLayer? high = profile?.Engine.Layers.FirstOrDefault(layer => layer.Id == "combustion_high");
            CompiledEngineAudioLayer? tick = profile?.Engine.Layers.FirstOrDefault(layer => layer.Id == "mechanical_tick");

            ok &= idle is { Kind: EngineAudioLayerKind.Idle, MinRpm: 100f, MaxRpm: 500f,
                               PitchMode: EngineAudioPitchMode.Natural, GainMode: EngineAudioGainMode.RpmFadeOut };
            ok &= idle != null && Math.Abs(idle.MinPitch - 0.78f) < 1e-6f && Math.Abs(idle.MaxPitch - 1.65f) < 1e-6f;
            ok &= low is { Kind: EngineAudioLayerKind.Combustion, MinRpm: 500f, MaxRpm: 2200f,
                              PitchMode: EngineAudioPitchMode.RpmMapped, GainMode: EngineAudioGainMode.Constant };
            ok &= high is { Kind: EngineAudioLayerKind.Combustion, MinRpm: 1600f, MaxRpm: 3200f,
                               GainMode: EngineAudioGainMode.RpmLoadMix };
            ok &= high != null && Math.Abs(high.GainRpmWeight - 1.3f) < 1e-6f
                                 && Math.Abs(high.GainLoadWeight - 0.5f) < 1e-6f;
            ok &= tick is { Kind: EngineAudioLayerKind.Mechanical, MinRpm: 3500f, MaxRpm: 4000f,
                               GainMode: EngineAudioGainMode.RpmLoadMix };
            ok &= tick != null && Math.Abs(tick.GainRpmWeight - 1.0f) < 1e-6f
                                 && Math.Abs(tick.GainLoadWeight - 0.3f) < 1e-6f
                                 && Math.Abs(tick.MinPitch - 1.0f) < 1e-6f
                                 && Math.Abs(tick.MaxPitch - 1.0f) < 1e-6f;

            Check("maps-four-layers", ok,
                $"profile={profile?.ProfileId} layers={profile?.Engine.Layers.Count} samples={profile?.Samples.Count} "
                + $"available={profile?.Samples.Count(sample => sample.Available)} msg='{message}'");

            CompiledVehicleAudioProfile? nullVfs =
                SiiVehicleAudioProfileBuilder.Build(definition, null, out _);
            Check("null-vfs-marks-missing",
                nullVfs != null && nullVfs.Samples.Count > 0
                && nullVfs.Samples.All(sample => !sample.Available
                    && sample.MissingReason.Length > 0),
                $"samples={nullVfs?.Samples.Count} missing="
                + $"{nullVfs?.Samples.Count(sample => !sample.Available)}");
        } finally {
            DeleteRoot(root);
        }
    }

    // -------------------------------------------------------------------------------------------
    // Invalid/absent SII frequency windows fall back to natural (1.0) and reversed windows swap.
    // -------------------------------------------------------------------------------------------
    static void TestFrequencySanitization() {
        var definition = new SiiVehicleSoundDefinition {
            GroupUnit = "sound.freq.ext",
            EngineLayers = new[] {
                Layer("idle", EngineAudioLayerKind.Idle, "a.ogg", 100f, 500f, 0f, 0f,
                    EngineAudioPitchMode.Natural, EngineAudioGainMode.RpmFadeOut),
                Layer("combustion_low", EngineAudioLayerKind.Combustion, "b.ogg", 500f, 2200f, 1.5f, 0.5f,
                    EngineAudioPitchMode.RpmMapped, EngineAudioGainMode.Constant),
            },
        };

        CompiledVehicleAudioProfile? profile =
            SiiVehicleAudioProfileBuilder.Build(definition, null, out string message);
        CompiledEngineAudioLayer? idle = profile?.Engine.Layers.FirstOrDefault(layer => layer.Id == "idle");
        CompiledEngineAudioLayer? low = profile?.Engine.Layers.FirstOrDefault(layer => layer.Id == "combustion_low");

        Check("frequency-sanitize",
            profile != null && idle != null && low != null
            && Math.Abs(idle.MinPitch - 1f) < 1e-6f && Math.Abs(idle.MaxPitch - 1f) < 1e-6f
            && Math.Abs(low.MinPitch - 0.5f) < 1e-6f && Math.Abs(low.MaxPitch - 1.5f) < 1e-6f,
            $"idlePitch={idle?.MinPitch}..{idle?.MaxPitch} lowPitch={low?.MinPitch}..{low?.MaxPitch} msg='{message}'");
    }

    // -------------------------------------------------------------------------------------------
    // Null definition / no usable loops => null (VehicleLoader keeps the built-in default).
    // -------------------------------------------------------------------------------------------
    static void TestSkipAndNullRules() {
        Check("null-definition",
            SiiVehicleAudioProfileBuilder.Build(null, null, out string nullMessage) == null
            && nullMessage.Length > 0,
            $"msg='{nullMessage}'");

        var onlyBody = new SiiVehicleSoundDefinition {
            GroupUnit = "sound.body.ext",
            EngineLayers = Array.Empty<SiiEngineLayerDefinition>(),
            Horn = new SiiAudioSampleDefinition { VfsPath = "sound/test/horn.ogg" },
        };
        Check("no-engine-loops",
            SiiVehicleAudioProfileBuilder.Build(onlyBody, null, out string bodyMessage) == null
            && bodyMessage.Contains("no usable engine loops", StringComparison.OrdinalIgnoreCase),
            $"msg='{bodyMessage}'");

        var oneValidOneInvalid = new SiiVehicleSoundDefinition {
            GroupUnit = "sound.mixed.ext",
            EngineLayers = new[] {
                Layer("idle", EngineAudioLayerKind.Idle, "sound/test/idle.ogg", 100f, 500f, 0.78f, 1.65f,
                    EngineAudioPitchMode.Natural, EngineAudioGainMode.RpmFadeOut),
                Layer("combustion_low", EngineAudioLayerKind.Combustion, "sound/test/low.ogg", 900f, 900f, 0.5f, 1.5f,
                    EngineAudioPitchMode.RpmMapped, EngineAudioGainMode.Constant),
            },
        };
        CompiledVehicleAudioProfile? mixed =
            SiiVehicleAudioProfileBuilder.Build(oneValidOneInvalid, null, out string mixedMessage);
        Check("skip-invalid-layer",
            mixed != null && mixed.Engine.Layers.Count == 1
            && mixed.Engine.Layers[0].Id == "idle"
            && mixedMessage.Contains("invalid rpm window", StringComparison.OrdinalIgnoreCase),
            $"layers={mixed?.Engine.Layers.Count} msg='{mixedMessage}'");
    }

    // -------------------------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------------------------

    static SiiVehicleSoundDefinition MakeDefinition() => new() {
        GroupUnit = "sound.test.ext",
        SourceFile = "def/vehicle/sound/test-ext.sii",
        EngineLayers = new[] {
            Layer("idle", EngineAudioLayerKind.Idle, "sound/test/idle.ogg", 100f, 500f, 0.78f, 1.65f,
                EngineAudioPitchMode.Natural, EngineAudioGainMode.RpmFadeOut),
            Layer("combustion_low", EngineAudioLayerKind.Combustion, "sound/test/low.ogg", 500f, 2200f, 0.5f, 1.5f,
                EngineAudioPitchMode.RpmMapped, EngineAudioGainMode.Constant),
            Layer("combustion_high", EngineAudioLayerKind.Combustion, "sound/test/high.ogg", 1600f, 3200f, 0.5f, 1.8f,
                EngineAudioPitchMode.RpmMapped, EngineAudioGainMode.RpmLoadMix, 1.3f, 0.5f),
            Layer("mechanical_tick", EngineAudioLayerKind.Mechanical, "sound/test/tick.ogg", 3500f, 4000f, 1.0f, 1.0f,
                EngineAudioPitchMode.RpmMapped, EngineAudioGainMode.RpmLoadMix, 1.0f, 0.3f),
        },
        DoorOpen = new SiiAudioSampleDefinition { VfsPath = "sound/test/door_open.ogg", Looped = false },
        DoorClose = new SiiAudioSampleDefinition { VfsPath = "sound/test/door_close.ogg", Looped = false },
        Horn = new SiiAudioSampleDefinition { VfsPath = "sound/test/horn.ogg", Looped = true },
    };

    static SiiEngineLayerDefinition Layer(
        string id,
        EngineAudioLayerKind kind,
        string path,
        float minRpm,
        float maxRpm,
        float minFrequency,
        float maxFrequency,
        EngineAudioPitchMode pitchMode,
        EngineAudioGainMode gainMode,
        float rpmWeight = 0f,
        float loadWeight = 0f) => new() {
            Id = id,
            Kind = kind,
            Sample = new SiiAudioSampleDefinition { VfsPath = path, Looped = true },
            MinRpm = minRpm,
            MaxRpm = maxRpm,
            MinFrequency = minFrequency,
            MaxFrequency = maxFrequency,
            PitchMode = pitchMode,
            GainMode = gainMode,
            GainRpmWeight = rpmWeight,
            GainLoadWeight = loadWeight,
        };

    static void Check(string name, bool ok, string detail) {
        _checks++;
        if (!ok) {
            _failures++;
        }
        Console.WriteLine($"[SII-AUDIO] {name} actual={{ {detail} }} {(ok ? "PASS" : "FAIL")}");
    }

    static string NewTempRoot() {
        string root = Path.Combine(Path.GetTempPath(), "busdriver_sii_audio_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    static void WriteFile(string root, string gameRelativePath) {
        string physical = Path.Combine(root, gameRelativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(physical) ?? root);
        File.WriteAllBytes(physical, new byte[] { 0x4F, 0x67, 0x67, 0x53, 0, 0, 0, 0 });
    }

    static void DeleteRoot(string root) {
        try {
            if (Directory.Exists(root)) {
                Directory.Delete(root, true);
            }
        } catch {
            // best-effort temp cleanup
        }
    }
}
