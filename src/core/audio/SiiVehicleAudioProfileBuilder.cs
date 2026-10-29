using System;
using System.Collections.Generic;
using BusDriver.Core.Vfs;

namespace BusDriver.Core.Audio;

/// <summary>
/// One legacy SII sound sample. <see cref="VfsPath"/> is already normalized for
/// <see cref="IVirtualFileSystem"/> (game-relative, no leading slash).
/// </summary>
public sealed class SiiAudioSampleDefinition {
    public string VfsPath { get; init; } = "";
    public bool Looped { get; init; } = true;
    public float GainDb { get; init; }
}

/// <summary>
/// One engine loop from a legacy <c>sound_group_data</c> (<c>idle</c>/<c>low_freq</c>/
/// <c>high_freq</c>/<c>tick</c>) with its SII rpm window and pitch (playback-rate) window.
/// </summary>
public sealed class SiiEngineLayerDefinition {
    /// <summary>Compiled layer id ("idle", "combustion_low", "combustion_high", "mechanical_tick").</summary>
    public string Id { get; init; } = "";
    public EngineAudioLayerKind Kind { get; init; }
    public SiiAudioSampleDefinition? Sample { get; init; }
    public float MinRpm { get; init; }
    public float MaxRpm { get; init; }
    /// <summary>SII <c>min_frequency</c> = lower playback-rate multiplier (pitch).</summary>
    public float MinFrequency { get; init; } = 1f;
    /// <summary>SII <c>max_frequency</c> = upper playback-rate multiplier (pitch).</summary>
    public float MaxFrequency { get; init; } = 1f;
    public EngineAudioPitchMode PitchMode { get; init; } = EngineAudioPitchMode.RpmMapped;
    public EngineAudioGainMode GainMode { get; init; } = EngineAudioGainMode.Constant;
    public float GainRpmWeight { get; init; }
    public float GainLoadWeight { get; init; }
}

/// <summary>
/// Plain-data projection of one vehicle's <c>sound_group_data</c>. The SII unit reader in
/// <c>src/vehicle/audio/</c> fills this; <see cref="SiiVehicleAudioProfileBuilder"/> is pure C# so
/// the mapping is testable without Godot.
/// </summary>
public sealed class SiiVehicleSoundDefinition {
    /// <summary>SII group name, e.g. <c>sound.xmq.ext</c>.</summary>
    public string GroupUnit { get; init; } = "";
    /// <summary>Definition document, e.g. <c>def/vehicle/sound/xmq-ext.sii</c> (diagnostics only).</summary>
    public string SourceFile { get; init; } = "";
    public IReadOnlyList<SiiEngineLayerDefinition> EngineLayers { get; init; } =
        Array.Empty<SiiEngineLayerDefinition>();
    public SiiAudioSampleDefinition? DoorOpen { get; init; }
    public SiiAudioSampleDefinition? DoorClose { get; init; }
    public SiiAudioSampleDefinition? Horn { get; init; }
}

/// <summary>
/// Compiles a legacy SII vehicle sound group into the runtime <see cref="CompiledVehicleAudioProfile"/>
/// used by the vehicle audio controller.
///
/// <para><b>Mapping</b> (kept identical to the built-in <c>default_diesel</c> parity profile where the
/// original code hard-codes behavior; SII only supplies the sample, rpm window and frequency window):</para>
/// <list type="bullet">
/// <item><description><c>idle</c>: Idle + <c>RpmFadeOut</c> gain + <c>Natural</c> pitch (the original
/// engine never writes the idle layer pitch).</description></item>
/// <item><description><c>low_freq</c>: Combustion + <c>Constant</c> gain, pitch mapped by rpm window.</description></item>
/// <item><description><c>high_freq</c>: Combustion + <c>RpmLoadMix</c> (1.3 rpm / 0.5 load), pitch mapped.</description></item>
/// <item><description><c>tick</c>: Mechanical + <c>RpmLoadMix</c> (1.0 rpm / 0.3 load), pitch mapped.</description></item>
/// </list>
/// <para>All four layers share the original per-layer base gain (0.330 linear / -9.63 dB); the SII
/// data has no independent layer gain. Door/horn samples come from the same group.</para>
/// </summary>
public static class SiiVehicleAudioProfileBuilder {
    /// <summary>Original per-layer base gain (0.330 linear amplitude) used by the four engine layers.</summary>
    public const float LayerBaseGainDb = -9.63f;

    private const float DefaultResponseSeconds = 0.01f;
    private const float DefaultAudibleThreshold = 0.02f;
    private const float DefaultHornMaxHoldSeconds = 8f;

    /// <summary>
    /// Builds a profile from one SII sound group. Returns null (with a diagnostic) when there is no
    /// group or no usable engine loop; the caller then keeps the built-in default fallback.
    /// Never throws; malformed layers are skipped with a note in <paramref name="message"/>.
    /// </summary>
    public static CompiledVehicleAudioProfile? Build(
        SiiVehicleSoundDefinition? definition,
        IVirtualFileSystem? vfs,
        out string message) {
        if (definition == null) {
            message = "no SII sound group";
            return null;
        }

        var samples = new List<CompiledAudioSample>();
        var layers = new List<CompiledEngineAudioLayer>();
        var skipped = new List<string>();

        foreach (SiiEngineLayerDefinition layer in definition.EngineLayers) {
            if (layer == null || layer.Sample == null || string.IsNullOrWhiteSpace(layer.Sample.VfsPath)) {
                skipped.Add("empty sample");
                continue;
            }
            if (!(layer.MaxRpm > layer.MinRpm) || !float.IsFinite(layer.MaxRpm)
                || !float.IsFinite(layer.MinRpm) || layer.MinRpm < 0f) {
                skipped.Add($"{layer.Id}: invalid rpm window {layer.MinRpm}..{layer.MaxRpm}");
                continue;
            }

            string sampleId = "sii_engine_" + (string.IsNullOrWhiteSpace(layer.Id) ? layers.Count.ToString() : layer.Id);
            samples.Add(new CompiledAudioSample {
                Id = sampleId,
                VfsPath = layer.Sample.VfsPath,
                Looped = layer.Sample.Looped,
                GainDb = layer.Sample.GainDb,
                Available = true,
            });

            layers.Add(new CompiledEngineAudioLayer {
                Id = string.IsNullOrWhiteSpace(layer.Id) ? sampleId : layer.Id,
                Kind = layer.Kind,
                SampleId = sampleId,
                MinRpm = layer.MinRpm,
                MaxRpm = layer.MaxRpm,
                MinPitch = SanitizeFrequency(layer.MinFrequency, layer.MaxFrequency, out float maxFrequency),
                MaxPitch = maxFrequency,
                PitchMode = layer.PitchMode,
                GainMode = layer.GainMode,
                GainDb = LayerBaseGainDb,
                GainRpmWeight = layer.GainRpmWeight,
                GainLoadWeight = layer.GainLoadWeight,
                LoadSensitivity = 0f,
                ResponseSeconds = DefaultResponseSeconds,
                AudibleThreshold = DefaultAudibleThreshold,
            });
        }

        if (layers.Count == 0) {
            message = $"SII sound group '{definition.GroupUnit}' has no usable engine loops"
                      + (skipped.Count > 0 ? $" ({string.Join("; ", skipped)})" : "");
            return null;
        }

        string doorOpenId = AddBodySample(samples, "sii_door_open", definition.DoorOpen, looped: false);
        string doorCloseId = AddBodySample(samples, "sii_door_close", definition.DoorClose, looped: false);
        string hornId = AddBodySample(samples, "sii_horn", definition.Horn, looped: true);

        SiiEngineLayerDefinition? idle = FindLayer(definition, "idle");
        SiiEngineLayerDefinition? high = FindLayer(definition, "combustion_high");

        var profile = new CompiledVehicleAudioProfile {
            SchemaVersion = VehicleAudioProfile.CurrentSchemaVersion,
            ProfileId = "sii:" + (string.IsNullOrWhiteSpace(definition.GroupUnit) ? "vehicle" : definition.GroupUnit),
            Fidelity = "sii",
            Samples = VehicleAudioProfile.MarkAvailability(samples, vfs),
            Engine = new CompiledEngineAudioProfile {
                IdleRpmReference = idle is { MinRpm: > 0f } ? idle.MinRpm : 600f,
                MaxRpmReference = high is { MaxRpm: > 0f } ? high.MaxRpm : 2200f,
                DragTorqueReferenceNm = 300f,
                ExhaustBrakeReferenceNm = 420f,
                NormalizeLayerGains = false,
                RpmScale = 1f,
                RpmSlewUpPerSecond = 800f,
                RpmSlewDownPerSecond = 400f,
                LoadSlewUpPerSecond = 1.7f,
                LoadSlewDownPerSecond = 1.8f,
                UseThrottleLoad = true,
                Layers = layers,
            },
            Door = new CompiledDoorAudioProfile {
                OpenSampleId = doorOpenId,
                CloseSampleId = doorCloseId,
                GainDb = 0f,
            },
            Horn = new CompiledHornAudioProfile {
                SampleId = hornId,
                GainDb = 0f,
                MaxHoldSeconds = DefaultHornMaxHoldSeconds,
            },
            Mix = new CompiledMixProfile {
                MasterGainDb = 0f,
                EngineGainDb = 0f,
                LayerFadeSeconds = 0.12f,
            },
            AllowGenericEngineFallback = false,
        };

        message = $"loaded SII sound group '{definition.GroupUnit}'"
                  + (string.IsNullOrWhiteSpace(definition.SourceFile) ? "" : $" from '{definition.SourceFile}'")
                  + $" ({layers.Count} engine layer(s), {profile.Samples.Count} sample(s))"
                  + (skipped.Count > 0 ? $"; skipped {string.Join("; ", skipped)}" : "");
        return profile;
    }

    private static string AddBodySample(
        List<CompiledAudioSample> samples,
        string id,
        SiiAudioSampleDefinition? definition,
        bool looped) {
        if (definition == null || string.IsNullOrWhiteSpace(definition.VfsPath)) {
            return "";
        }
        samples.Add(new CompiledAudioSample {
            Id = id,
            VfsPath = definition.VfsPath,
            Looped = looped,
            GainDb = definition.GainDb,
            Available = true,
        });
        return id;
    }

    private static SiiEngineLayerDefinition? FindLayer(SiiVehicleSoundDefinition definition, string id) {
        foreach (SiiEngineLayerDefinition layer in definition.EngineLayers) {
            if (layer != null && string.Equals(layer.Id, id, StringComparison.Ordinal)) {
                return layer;
            }
        }
        return null;
    }

    /// <summary>
    /// Sanitizes the SII frequency window. Invalid/absent values fall back to 1.0 (natural pitch);
    /// a reversed window is swapped. Returns the lower bound and outputs the upper bound.
    /// </summary>
    private static float SanitizeFrequency(float min, float max, out float maxOut) {
        bool minValid = float.IsFinite(min) && min > 0f;
        bool maxValid = float.IsFinite(max) && max > 0f;
        if (!minValid && !maxValid) {
            maxOut = 1f;
            return 1f;
        }
        if (!minValid) {
            min = max;
        }
        if (!maxValid) {
            max = min;
        }
        if (max < min) {
            (min, max) = (max, min);
        }
        maxOut = max;
        return min;
    }
}
