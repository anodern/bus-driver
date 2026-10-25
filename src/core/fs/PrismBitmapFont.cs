using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace BusDriver.Core.fs;

/// <summary>One glyph rectangle from a Prism3D <c>.font</c> file (8×9 bitmap font in the original).</summary>
public readonly struct PrismGlyph {
    public PrismGlyph(int x, int y, int width, int height, int offsetX, int offsetY, int advance) {
        X = x;
        Y = y;
        Width = width;
        Height = height;
        OffsetX = offsetX;
        OffsetY = offsetY;
        Advance = advance;
    }

    public int X { get; }
    public int Y { get; }
    public int Width { get; }
    public int Height { get; }
    public int OffsetX { get; }
    public int OffsetY { get; }
    public int Advance { get; }
}

/// <summary>
/// Parser for the original Prism3D <c>.font</c> bitmap font format:
/// <code>
/// vert_span:9
/// line_spacing:0
/// image:/system/font/default.mat
/// $000, 0, 0, 8, 9, 0, 0, 8
/// ...
/// </code>
/// The Godot layer converts this into a runtime <c>FontFile</c> using the material's DDS texture.
/// Returns null when the font file is unavailable (no mounted game data), letting the UI fall back
/// to the engine default font.
/// </summary>
public sealed class PrismBitmapFont {
    static readonly Regex GlyphLine = new(
        "^\\$(\\d+)\\s*,\\s*(-?\\d+)\\s*,\\s*(-?\\d+)\\s*,\\s*(-?\\d+)\\s*,\\s*(-?\\d+)\\s*,\\s*(-?\\d+)\\s*,\\s*(-?\\d+)\\s*,\\s*(-?\\d+)\\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    PrismBitmapFont() { }

    public int VertSpan { get; private set; } = 9;
    public int LineSpacing { get; private set; }
    public string MaterialPath { get; private set; } = "/system/font/default.mat";
    public Dictionary<int, PrismGlyph> Glyphs { get; } = new();

    public static PrismBitmapFont? Load(string path = "/system/font/default.font") {
        if (!GamePaths.Vfs.Exists(path)) {
            return null;
        }

        string text;
        try {
            using Stream stream = GamePaths.Vfs.OpenRead(path);
            using var reader = new StreamReader(stream);
            text = reader.ReadToEnd();
        } catch (Exception e) {
            CoreLog.Warn($"[console] failed to read bitmap font '{path}': {e.Message}");
            return null;
        }

        var font = new PrismBitmapFont();
        foreach (string rawLine in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')) {
            string line = rawLine.Trim();
            if (line.Length == 0) {
                continue;
            }
            int comment = line.IndexOf('#');
            if (comment >= 0) {
                line = line[..comment].Trim();
            }
            if (line.Length == 0) {
                continue;
            }

            if (line.StartsWith("vert_span:", StringComparison.OrdinalIgnoreCase)) {
                if (int.TryParse(line["vert_span:".Length..].Trim(), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out int span)) {
                    font.VertSpan = span;
                }
                continue;
            }
            if (line.StartsWith("line_spacing:", StringComparison.OrdinalIgnoreCase)) {
                if (int.TryParse(line["line_spacing:".Length..].Trim(), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out int spacing)) {
                    font.LineSpacing = spacing;
                }
                continue;
            }
            if (line.StartsWith("image:", StringComparison.OrdinalIgnoreCase)) {
                font.MaterialPath = line["image:".Length..].Trim();
                continue;
            }

            Match match = GlyphLine.Match(line);
            if (!match.Success) {
                continue;
            }
            int code = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            font.Glyphs[code] = new PrismGlyph(
                int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture),
                int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture),
                int.Parse(match.Groups[4].Value, CultureInfo.InvariantCulture),
                int.Parse(match.Groups[5].Value, CultureInfo.InvariantCulture),
                int.Parse(match.Groups[6].Value, CultureInfo.InvariantCulture),
                int.Parse(match.Groups[7].Value, CultureInfo.InvariantCulture),
                int.Parse(match.Groups[8].Value, CultureInfo.InvariantCulture));
        }

        if (font.Glyphs.Count == 0) {
            return null;
        }
        return font;
    }
}
