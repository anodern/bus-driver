using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace BusDriver.Smoke;

/// <summary>
/// Exports complete reference-program A/B comparisons: legacy_spectral and force_response_v1 rendered
/// from the same real controller trajectory, plus a scalar-RMS matched force WAV. Per-model artifacts
/// (WAV, spectrum CSV, timeline CSV, waveform/flux) are produced by the existing preview runner.
/// </summary>
internal static class VvvfAcousticComparison {
    static readonly string[] Programs = {
        "reference_multisync_fold",
        "reference_async_curve_onepulse",
    };

    public static int Run() {
        string root = Path.Combine(RepoRoot(), "artifacts", "vvvf-acoustic", "compare");
        Directory.CreateDirectory(root);
        int failures = 0;
        foreach (string program in Programs) {
            string directory = Path.Combine(root, program);
            Directory.CreateDirectory(directory);
            string legacyDir = Path.Combine(directory, "legacy");
            string forceDir = Path.Combine(directory, "force");
            Directory.CreateDirectory(legacyDir);
            Directory.CreateDirectory(forceDir);
            if (!RunPreview(program, "legacy", legacyDir)) {
                failures++;
                continue;
            }
            if (!RunPreview(program, "force", forceDir)) {
                failures++;
                continue;
            }

            string legacyWav = Path.Combine(legacyDir, $"vvvf_program_{program}_preview.wav");
            string forceWav = Path.Combine(forceDir, $"vvvf_program_{program}_preview.wav");
            if (!File.Exists(legacyWav) || !File.Exists(forceWav)) {
                Console.WriteLine($"[compare] missing WAV for {program}");
                failures++;
                continue;
            }

            float[] legacy = ReadWavMono(legacyWav, out int sampleRate, out int channels);
            float[] force = ReadWavMono(forceWav, out int forceRate, out int forceChannels);
            if (sampleRate != forceRate || channels != forceChannels) {
                Console.WriteLine($"[compare] WAV format mismatch for {program}");
                failures++;
                continue;
            }
            double legacyRms = Rms(legacy);
            double forceRms = Rms(force);
            double gain = forceRms > 1e-12 ? legacyRms / forceRms : 0.0;
            var matched = new float[force.Length];
            float peak = 0f;
            for (int i = 0; i < force.Length; i++) {
                matched[i] = (float)(force[i] * gain);
                peak = MathF.Max(peak, MathF.Abs(matched[i]));
            }
            string matchedPath = Path.Combine(directory, $"vvvf_program_{program}_force_matched.wav");
            WriteWav(matchedPath, matched, sampleRate, channels);
            using (var writer = new StreamWriter(Path.Combine(directory, "comparison.csv"), false,
                       new UTF8Encoding(false))) {
                writer.WriteLine("program,model,legacy_rms,force_rms,matched_gain,matched_peak,"
                                 + "legacy_wav,force_wav,matched_wav");
                writer.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{program},legacy,{legacyRms:F8},0,0,0,{legacyWav},,"));
                writer.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{program},force,{legacyRms:F8},{forceRms:F8},{gain:F8},{peak:F6},"
                    + $"{legacyWav},{forceWav},{matchedPath}"));
            }
            Console.WriteLine($"[compare] {program}: legacy rms={legacyRms:F5}, force rms={forceRms:F5}, "
                              + $"gain={gain:F3}, peak={peak:F3}");
        }
        Console.WriteLine(failures == 0 ? "VvvfAcousticComparison PASS" : "VvvfAcousticComparison FAIL");
        return failures == 0 ? 0 : 1;
    }

    static bool RunPreview(string program, string model, string directory) {
        string? oldDir = Environment.GetEnvironmentVariable("BUSDRIVER_VVVF_PROGRAM_ARTIFACT_DIR");
        string? oldModel = Environment.GetEnvironmentVariable("BUSDRIVER_ACOUSTIC_MODEL_OVERRIDE");
        try {
            Environment.SetEnvironmentVariable("BUSDRIVER_VVVF_PROGRAM_ARTIFACT_DIR", directory);
            Environment.SetEnvironmentVariable("BUSDRIVER_ACOUSTIC_MODEL_OVERRIDE", model);
            int code = VvvfProgramPreview.Run(new[] { "--vvvf-program-preview", "--program", program });
            if (code != 0) {
                Console.WriteLine($"[compare] preview failed: {program}/{model} (exit {code})");
                return false;
            }
            return true;
        } finally {
            Environment.SetEnvironmentVariable("BUSDRIVER_VVVF_PROGRAM_ARTIFACT_DIR", oldDir);
            Environment.SetEnvironmentVariable("BUSDRIVER_ACOUSTIC_MODEL_OVERRIDE", oldModel);
        }
    }

    static string RepoRoot() {
        string? root = ProgramTestSupport.FindRepoRoot();
        return root ?? Directory.GetCurrentDirectory();
    }

    static double Rms(float[] values) {
        double sum = 0;
        for (int i = 0; i < values.Length; i++) {
            sum += values[i] * (double)values[i];
        }
        return Math.Sqrt(sum / Math.Max(1, values.Length));
    }

    /// <summary>Read a PCM 16-bit WAV and return mono (interleaved L/R averaged).</summary>
    static float[] ReadWavMono(string path, out int sampleRate, out int channels) {
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream, Encoding.ASCII, leaveOpen: true);
        if (new string(reader.ReadChars(4)) != "RIFF") {
            throw new InvalidDataException("not a RIFF file");
        }
        _ = reader.ReadInt32();
        if (new string(reader.ReadChars(4)) != "WAVE") {
            throw new InvalidDataException("not a WAVE file");
        }
        sampleRate = 48000;
        channels = 2;
        short bits = 16;
        while (reader.BaseStream.Position + 8 <= reader.BaseStream.Length) {
            string chunk = new(reader.ReadChars(4));
            int size = reader.ReadInt32();
            long begin = reader.BaseStream.Position;
            if (chunk == "fmt ") {
                _ = reader.ReadInt16();
                channels = reader.ReadInt16();
                sampleRate = reader.ReadInt32();
                _ = reader.ReadInt32();
                _ = reader.ReadInt16();
                bits = reader.ReadInt16();
            } else if (chunk == "data") {
                int bytes = Math.Min(size, (int)(reader.BaseStream.Length - begin));
                int frameCount = bytes / Math.Max(1, channels * (bits / 8));
                var interleaved = new short[frameCount * channels];
                for (int i = 0; i < interleaved.Length; i++) {
                    interleaved[i] = reader.ReadInt16();
                }
                var mono = new float[frameCount];
                for (int i = 0; i < frameCount; i++) {
                    double sum = 0;
                    for (int c = 0; c < channels; c++) {
                        sum += interleaved[i * channels + c] / 32768.0;
                    }
                    mono[i] = (float)(sum / channels);
                }
                return mono;
            }
            reader.BaseStream.Position = Math.Min(reader.BaseStream.Length, begin + size);
        }
        throw new InvalidDataException("no data chunk");
    }

    static void WriteWav(string path, float[] mono, int sampleRate, int channels) {
        int frames = mono.Length;
        int dataBytes = frames * 2 * 2;
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: false);
        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + dataBytes);
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));
        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)2);
        writer.Write(sampleRate);
        writer.Write(sampleRate * 4);
        writer.Write((short)4);
        writer.Write((short)16);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(dataBytes);
        for (int i = 0; i < frames; i++) {
            float value = Math.Clamp(mono[i], -1f, 1f);
            short sample = (short)MathF.Round(value * 32767f);
            writer.Write(sample);
            writer.Write(sample);
        }
    }
}
