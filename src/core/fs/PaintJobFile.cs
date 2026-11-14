using System;
using System.Globalization;

namespace BusDriver.Core.fs;

/// <summary>
/// A vehicle paint-job accessory unit (<c>def/vehicle/truck/&lt;truck&gt;/paint_job/*.sii</c>).
///
/// <para>The unit is plain text SII — the same grammar as Bus Driver's <c>.mat</c> files — and only the
/// fields the runtime needs are surfaced: <c>base_color</c> (the body colour the paint material
/// multiplies into its albedo mask) and <c>stock</c> (true for the factory paint shipped with the
/// truck model). The list/array fields of the full accessory schema are not interpreted here.</para>
/// </summary>
public sealed class PaintJobFile {
    /// <summary>Game-relative path this instance was read from.</summary>
    public string PaintJobPath { get; }

    /// <summary><c>base_color : (r, g, b)</c>, or <c>null</c> when the unit omits it.</summary>
    public Vec3? BaseColor { get; }

    /// <summary><c>stock : true</c> marks the factory paint of the model.</summary>
    public bool Stock { get; }

    PaintJobFile(string paintJobPath, Vec3? baseColor, bool stock) {
        PaintJobPath = paintJobPath;
        BaseColor = baseColor;
        Stock = stock;
    }

    /// <summary>
    /// Loads a paint-job unit through the mounted VFS. Returns <c>null</c> when the file is absent or the
    /// <c>base_color</c> entry is missing/malformed — callers keep the default (white) paint.
    /// </summary>
    public static PaintJobFile? TryLoad(string paintJobPath) {
        if (string.IsNullOrWhiteSpace(paintJobPath)) {
            return null;
        }

        string normalized = GamePaths.NormalizeRelativePath(paintJobPath);
        if (!FsIO.Exists(normalized)) {
            return null;
        }

        DefReader reader;
        try {
            reader = new DefReader(normalized);
        } catch (Exception) {
            return null;
        }

        Vec3? baseColor = reader.keys.TryGetValue("base_color", out string? raw) && TryParseVector(raw, out Vec3 parsed)
            ? parsed
            : null;
        bool stock = reader.keys.TryGetValue("stock", out string? stockRaw)
            && bool.TryParse(stockRaw.Trim(), out bool parsedStock)
            && parsedStock;
        return new PaintJobFile(normalized, baseColor, stock);
    }

    /// <summary>Parses a SII vector literal such as <c>(0.3659, 0.3463, 0.3053)</c>.</summary>
    public static bool TryParseVector(string? text, out Vec3 value) {
        value = Vec3.Zero;
        if (string.IsNullOrWhiteSpace(text)) {
            return false;
        }

        string trimmed = text.Trim();
        if (trimmed.StartsWith('(')) {
            trimmed = trimmed[1..];
        }
        if (trimmed.EndsWith(')')) {
            trimmed = trimmed[..^1];
        }

        string[] parts = trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 3) {
            return false;
        }

        if (!float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x)
            || !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y)
            || !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float z)) {
            return false;
        }

        value = new Vec3(x, y, z);
        return true;
    }
}
