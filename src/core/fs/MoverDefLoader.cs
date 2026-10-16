using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using BusDriver.Core.Vfs;

namespace BusDriver.Core.fs;

/// <summary>
/// Reader for <c>def/world/mover.def</c> — the mover table the MBD <c>Mover</c> origin (type
/// <c>0x08</c>) indexes by its <c>moverNum</c> (<c>MbdFile.Mover</c>).
///
/// <para><b>Shipped grammar</b> (<c>base/def/world/mover.def</c>, 1334 bytes): a single
/// <c>def movers { … }</c> block with a <c>mover_count:N</c> line and one
/// <c>moverK:"&lt;pmd&gt; | &lt;pma or -&gt; | &lt;sound or -&gt; | &lt;distance coef or -&gt;"</c> line
/// per slot. Empty slots are <c>moverK:""</c>. Field separators are <c>|</c> and each field may be
/// padded with spaces.</para>
///
/// <para>Example (<c>mover7</c>): <c>"/model/misc/vehicles/heli.pmd |/model/misc/vehicles/heli_a.pma|
/// /sound/mover/heli1.ogg | 3"</c>.</para>
///
/// <para>Engine-agnostic and <see cref="GamePaths.Vfs"/>-only; parsing is tolerant (a malformed line
/// yields an incomplete slot rather than an exception).</para>
/// </summary>
public sealed class MoverDefLoader {
    /// <summary>Default game-relative path of the mover table.</summary>
    public const string DefaultPath = "/def/world/mover.def";

    /// <summary>One <c>moverN</c> slot.</summary>
    public sealed class MoverDef {
        /// <summary>Slot index (<c>moverNum</c>).</summary>
        public int Index { get; init; }

        /// <summary>Model (PMD) path, or empty when the slot is unused.</summary>
        public string PmdPath { get; init; } = "";

        /// <summary>Animation (<c>.pma</c>) path, or empty when the slot declares none.</summary>
        public string PmaPath { get; init; } = "";

        /// <summary>Sound path, or empty.</summary>
        public string SoundPath { get; init; } = "";

        /// <summary>Sound distance coefficient; 0 when the field is <c>-</c>.</summary>
        public float SoundDistance { get; init; }

        /// <summary>True when the slot names a model.</summary>
        public bool IsUsed => PmdPath.Length > 0;

        /// <summary>True when the slot names both a model and an animation.</summary>
        public bool HasAnimation => PmdPath.Length > 0 && PmaPath.Length > 0;
    }

    /// <summary>All slots of the file, indexed by slot number (index 0 = <c>mover0</c>).</summary>
    public MoverDef[] Movers { get; private set; } = Array.Empty<MoverDef>();

    /// <summary>Number of slots declared by <c>mover_count</c> (0 when absent).</summary>
    public int DeclaredCount { get; private set; }

    /// <summary>Slots whose model path is non-empty.</summary>
    public int UsedCount { get; private set; }

    /// <summary>Slots that declare both a model and an animation.</summary>
    public int AnimatedCount { get; private set; }

    /// <summary>Lines that could not be interpreted (diagnostics only).</summary>
    public readonly List<string> Warnings = new();

    /// <summary>Loads the table through <see cref="GamePaths.Vfs"/>.</summary>
    /// <exception cref="FsException">VFS read failure.</exception>
    public static MoverDefLoader Load(string path = DefaultPath) {
        string normalized = GamePaths.NormalizeRelativePath(path);
        string text;
        try {
            using Stream stream = GamePaths.Vfs.OpenRead(normalized);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            text = reader.ReadToEnd();
        } catch (Exception e) when (e is not FsException) {
            throw new FsException($"mover.def '{normalized}': read failed: {e.Message}", e);
        }

        return Parse(text, normalized);
    }

    /// <summary>Parses the table text. Never throws.</summary>
    public static MoverDefLoader Parse(string text, string sourceName = "<memory>") {
        var result = new MoverDefLoader();
        if (string.IsNullOrEmpty(text)) {
            result.Warnings.Add($"{sourceName}: empty file");
            return result;
        }

        var slots = new List<MoverDef>();
        foreach (string rawLine in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')) {
            string line = StripComment(rawLine).Trim();
            if (line.Length == 0) {
                continue;
            }

            int colon = line.IndexOf(':');
            if (colon <= 0) {
                continue;
            }

            string key = line[..colon].Trim();
            string value = line[(colon + 1)..].Trim();

            if (string.Equals(key, "mover_count", StringComparison.OrdinalIgnoreCase)) {
                if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int count)) {
                    result.DeclaredCount = count;
                } else {
                    result.Warnings.Add($"{sourceName}: mover_count '{value}' is not a number");
                }
                continue;
            }

            if (!key.StartsWith("mover", StringComparison.OrdinalIgnoreCase)) {
                continue;
            }
            if (!int.TryParse(key[5..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int index)) {
                result.Warnings.Add($"{sourceName}: unparsable slot key '{key}'");
                continue;
            }

            string body = Unquote(value);
            string[] fields = body.Split('|');
            string pmd = NormalizePath(Field(fields, 0));
            string pma = NormalizePath(Field(fields, 1));
            string sound = NormalizePath(Field(fields, 2));
            string distance = Field(fields, 3);

            float distanceValue = 0f;
            if (distance.Length > 0 && !distance.Equals("-", StringComparison.Ordinal)) {
                float.TryParse(distance, NumberStyles.Float, CultureInfo.InvariantCulture, out distanceValue);
            }

            slots.Add(new MoverDef {
                Index = index,
                PmdPath = pmd,
                PmaPath = pma,
                SoundPath = sound,
                SoundDistance = distanceValue,
            });
        }

        int maxIndex = -1;
        foreach (MoverDef slot in slots) {
            maxIndex = Math.Max(maxIndex, slot.Index);
        }

        int size = Math.Max(Math.Max(maxIndex + 1, result.DeclaredCount), 0);
        var movers = new MoverDef[size];
        for (int i = 0; i < size; i++) {
            movers[i] = new MoverDef { Index = i };
        }
        foreach (MoverDef slot in slots) {
            movers[slot.Index] = slot;
        }

        result.Movers = movers;
        foreach (MoverDef slot in movers) {
            if (slot.IsUsed) {
                result.UsedCount++;
            }
            if (slot.HasAnimation) {
                result.AnimatedCount++;
            }
        }

        if (result.DeclaredCount > 0 && result.DeclaredCount != movers.Length) {
            result.Warnings.Add(
                $"{sourceName}: mover_count={result.DeclaredCount} but {movers.Length} slots are addressable");
        }

        return result;
    }

    /// <summary>Slot by number, or null when out of range.</summary>
    public MoverDef? Get(int index) =>
        index >= 0 && index < Movers.Length ? Movers[index] : null;

    /// <summary>Resolves a <c>moverNum</c> from an MBD mover record to its table entry.</summary>
    public static MoverDef? Resolve(int moverNum, MoverDefLoader? table) =>
        table?.Get(moverNum);

    static string Field(string[] fields, int index) =>
        index >= 0 && index < fields.Length ? fields[index].Trim() : "";

    static string Unquote(string value) {
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"') {
            return value[1..^1];
        }
        return value.Trim('"');
    }

    static string NormalizePath(string value) {
        if (value.Length == 0 || value == "-") {
            return "";
        }
        return GamePaths.NormalizeRelativePath(value);
    }

    static string StripComment(string line) {
        int hash = line.IndexOf('#');
        return hash >= 0 ? line[..hash] : line;
    }
}
