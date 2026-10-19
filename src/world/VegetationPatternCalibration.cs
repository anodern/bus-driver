using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using BusDriver.Core;
using BusDriver.Core.world;
using Godot;

namespace BusDriver.World;

/// <summary>
/// Optional calibration hook for the vegetation pattern: the shipped game keeps its 625-point table
/// inside the executable, while the port recreates the distribution by default. For positional parity
/// work a plain-text file with the exact table can be supplied at startup:
///
/// <code>
/// BUSDRIVER_VEG_PATTERN_FILE=D:\path\to\pattern-625.txt
/// </code>
///
/// File format: one point per line, <c>x z</c> (unit square, whitespace separated; <c>#</c> starts a
/// comment). Values are retained verbatim, so using the original table gives original positions.
/// The override is local-only / debugging equipment: the table is not stored in the repository.
/// </summary>
public static class VegetationPatternCalibration {
    public const string PatternFileEnvVar = "BUSDRIVER_VEG_PATTERN_FILE";

    static bool _configured;

    /// <summary>Loads <see cref="PatternFileEnvVar"/> when set and installs it as the active pattern.</summary>
    public static void EnsureConfigured() {
        if (_configured) {
            return;
        }

        _configured = true;
        string path = OS.GetEnvironment(PatternFileEnvVar).Trim();
        if (path.Length == 0) {
            return;
        }

        try {
            var points = new List<Vec2>(625);
            foreach (string rawLine in File.ReadLines(path)) {
                string line = rawLine.Trim();
                int comment = line.IndexOf('#');
                if (comment >= 0) {
                    line = line[..comment].Trim();
                }

                if (line.Length == 0) {
                    continue;
                }

                string[] parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2
                    || !float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x)
                    || !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float z)) {
                    GD.PushWarning($"VegetationPatternCalibration: bad line in '{path}': {rawLine}");
                    continue;
                }

                points.Add(new Vec2(x, z));
            }

            if (points.Count == 0) {
                GD.PushWarning($"VegetationPatternCalibration: '{path}' contains no points; keeping the recreated pattern.");
                return;
            }

            VegetationPattern.SetActive(new VegetationPattern(points));
            GD.Print($"VegetationPatternCalibration: active pattern from '{path}' ({points.Count} points)");
        } catch (Exception e) {
            GD.PushWarning($"VegetationPatternCalibration: failed to load '{path}': {e.Message}; " +
                           "keeping the recreated pattern.");
        }
    }
}
