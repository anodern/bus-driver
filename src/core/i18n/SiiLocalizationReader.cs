using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using BusDriver.Core.Vfs;

namespace BusDriver.Core.I18n;

/// <summary>
/// Raw localization strings extracted from one locale's SII def files
/// (<c>script/&lt;locale&gt;/local.def</c> and its <c>extdefs</c> includes).
/// Values keep their original markup (<c>&lt;br&gt;</c>, <c>&lt;align …&gt;</c>,
/// <c>&lt;font …&gt;</c>, <c>\r</c>/<c>\0</c> colour markers); use
/// <see cref="SiiLocalizationReader.ToPlainText"/> for CSV-ready text.
/// </summary>
public sealed class LocaleStrings {
    internal LocaleStrings(
        string locale,
        string declaredEncoding,
        string decodedWith,
        Dictionary<string, string> ui,
        Dictionary<string, string> busStops,
        Dictionary<string, string> other,
        List<string> warnings,
        List<string> sources,
        int duplicateOverrides) {
        Locale = locale;
        DeclaredEncoding = declaredEncoding;
        DecodedWith = decodedWith;
        Ui = ui;
        BusStops = busStops;
        Other = other;
        Warnings = warnings;
        Sources = sources;
        DuplicateOverrides = duplicateOverrides;
    }

    public string Locale { get; }

    /// <summary>Value of the SII <c>encoding:</c> field, e.g. <c>cp1252</c> / <c>bdmu</c>.</summary>
    public string DeclaredEncoding { get; }

    /// <summary>Encoding actually used to decode the file (utf-8 / cp1252 / bdmu / cp936 / …).</summary>
    public string DecodedWith { get; }

    /// <summary>UI keys from the locale's <c>local.def</c> (raw markup preserved).</summary>
    public IReadOnlyDictionary<string, string> Ui { get; }

    /// <summary>Bus stop keys from <c>local_bus_stop.def</c> (raw markup preserved).</summary>
    public IReadOnlyDictionary<string, string> BusStops { get; }

    /// <summary>Non-translation look tokens (<c>local_common.def</c> colours etc.).</summary>
    public IReadOnlyDictionary<string, string> Other { get; }

    public IReadOnlyList<string> Warnings { get; }

    /// <summary>Game-relative paths of every file that contributed strings.</summary>
    public IReadOnlyList<string> Sources { get; }

    /// <summary>How many times a key was redefined (later definition wins).</summary>
    public int DuplicateOverrides { get; }

    public int UiKeyCount => Ui.Count;

    public int BusStopKeyCount => BusStops.Count;
}

/// <summary>
/// Engine-independent reader for the original game localizations. All access
/// goes through <see cref="IVirtualFileSystem"/> (never direct file reads) so
/// <c>base.scs</c> archives and mods work exactly like the game does.
/// </summary>
public static class SiiLocalizationReader {
    /// <summary>Guards against pathological <c>extdefs</c> cycles.</summary>
    public const int MaxIncludeDepth = 8;

    static readonly Regex s_encodingField = new("encoding\\s*:\\s*\"([^\"]+)\"", RegexOptions.IgnoreCase);
    static readonly Regex s_extdefsLine = new("^extdefs\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase);
    static readonly Regex s_keyValueLine = new("^([A-Za-z0-9_.\\-]+)\\s*:\\s*(.*)$");
    static readonly Regex s_fontBlock = new("<font\\b[^>]*>.*?</font>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    static readonly Regex s_alignOpen = new("<align\\s+([^<>]*)>", RegexOptions.IgnoreCase);
    static readonly Regex s_knownTag = new("</?(?:align|font|color|br)\\b[^>]*>", RegexOptions.IgnoreCase);
    static readonly Regex s_br = new("<br\\s*/?>", RegexOptions.IgnoreCase);

    static SiiLocalizationReader() {
        try {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        } catch {
            // Provider already registered (Godot/GameBootstrap or tools Program.cs).
        }
    }

    /// <summary>Game-relative path of a locale's UI def file.</summary>
    public static string LocalDefPath(string? locale) {
        return "script/" + UiLocales.Normalize(locale) + "/local.def";
    }

    /// <summary>True when the mounted VFS provides the locale's <c>local.def</c>.</summary>
    public static bool IsAvailable(string? locale) {
        return IsAvailable(GamePaths.Vfs, locale);
    }

    public static bool IsAvailable(IVirtualFileSystem? vfs, string? locale) {
        return vfs != null && locale != null && vfs.Exists(LocalDefPath(locale));
    }

    /// <summary>Reads one locale through the globally mounted VFS.</summary>
    public static LocaleStrings Read(string? locale) {
        return Read(GamePaths.Vfs, locale);
    }

    /// <summary>Reads one locale through an explicit VFS (tests / tools).</summary>
    public static LocaleStrings Read(IVirtualFileSystem? vfs, string? locale) {
        string normalized = UiLocales.Normalize(locale);
        var sink = new Sink(normalized);
        if (vfs == null) {
            sink.Warnings.Add("no VFS mounted (call GamePaths.MountGameData first)");
            return sink.Build();
        }

        if (normalized.Length == 0) {
            sink.Warnings.Add("empty locale id");
            return sink.Build();
        }

        ParseFile(vfs, LocalDefPath(normalized), Category.Ui, sink, new HashSet<string>(StringComparer.OrdinalIgnoreCase), 0);
        if (sink.Sources.Count == 0) {
            sink.Warnings.Add($"missing localization file: {LocalDefPath(normalized)}");
        }

        return sink.Build();
    }

    static void ParseFile(IVirtualFileSystem vfs, string gamePath, Category inheritedCategory, Sink sink, HashSet<string> visited, int depth) {
        string normalizedPath = NormalizeGamePath(gamePath);
        if (depth > MaxIncludeDepth) {
            sink.Warnings.Add($"extdefs nesting deeper than {MaxIncludeDepth} at '{normalizedPath}'");
            return;
        }

        if (!visited.Add(normalizedPath)) {
            return; // cycle or diamond include: strings already merged
        }

        if (!vfs.Exists(normalizedPath)) {
            sink.Warnings.Add($"missing localization file: {normalizedPath}");
            return;
        }

        string text;
        string decodedWith;
        bool asciiOnly;
        try {
            using var stream = vfs.OpenRead(normalizedPath);
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            byte[] bytes = buffer.ToArray();
            asciiOnly = IsAscii(bytes);
            text = Decode(bytes, out decodedWith);
        } catch (Exception exception) {
            sink.Warnings.Add($"failed to read '{normalizedPath}': {exception.Message}");
            return;
        }

        sink.Sources.Add(normalizedPath);
        if (sink.Sources.Count == 1) {
            sink.DecodedWith = decodedWith;
            sink.DeclaredEncoding = FindDeclaredEncoding(text);
        } else if (decodedWith != sink.DecodedWith
                   && !asciiOnly
                   && MapDeclaredEncoding(decodedWith) != MapDeclaredEncoding(sink.DecodedWith)) {
            // ASCII-only includes decode identically in every codepage; aliases such as
            // cp936/bdmu map to the same codepage and are not real mismatches either.
            sink.Warnings.Add($"'{normalizedPath}' decoded as {decodedWith} (root file is {sink.DecodedWith})");
        }

        Category category = ClassifyCategory(normalizedPath, inheritedCategory);
        var includes = new List<string>();
        ParseDefText(text, normalizedPath, category, sink, includes);
        foreach (string include in includes) {
            string includePath = ResolveIncludePath(normalizedPath, include);
            ParseFile(vfs, includePath, category, sink, visited, depth + 1);
        }
    }

    static Category ClassifyCategory(string gamePath, Category inherited) {
        string fileName = gamePath[(gamePath.LastIndexOf('/') + 1)..];
        if (fileName.StartsWith("local_bus_stop", StringComparison.OrdinalIgnoreCase)) {
            return Category.BusStop;
        }

        if (string.Equals(fileName, "local_common.def", StringComparison.OrdinalIgnoreCase)) {
            return Category.Other;
        }

        return inherited;
    }

    static void ParseDefText(string text, string sourcePath, Category category, Sink sink, List<string> includes) {
        bool inBlock = false;
        string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (int lineIndex = 0; lineIndex < lines.Length; lineIndex++) {
            string trimmed = lines[lineIndex].Trim();
            if (trimmed.Length == 0 || trimmed[0] == '#') {
                continue;
            }

            if (trimmed.StartsWith("extdefs", StringComparison.OrdinalIgnoreCase)) {
                var match = s_extdefsLine.Match(trimmed);
                if (match.Success) {
                    includes.Add(match.Groups[1].Value);
                } else {
                    sink.Warnings.Add($"{sourcePath}:{lineIndex + 1}: malformed extdefs directive");
                }

                continue;
            }

            if (!inBlock) {
                if (trimmed.StartsWith("def ", StringComparison.OrdinalIgnoreCase)) {
                    inBlock = true;
                }

                continue;
            }

            if (trimmed == "}") {
                inBlock = false;
                continue;
            }

            var keyMatch = s_keyValueLine.Match(trimmed);
            if (!keyMatch.Success) {
                sink.Warnings.Add($"{sourcePath}:{lineIndex + 1}: unrecognized line '{Truncate(trimmed)}'");
                continue;
            }

            string key = keyMatch.Groups[1].Value;
            string rest = keyMatch.Groups[2].Value;
            bool quoted = rest.Length != 0 && rest[0] == '"';
            string value;
            if (quoted) {
                if (!TryParseQuotedValue(rest, out value, out string trailing)) {
                    sink.Warnings.Add($"{sourcePath}:{lineIndex + 1}: unterminated string for key '{key}'");
                    // Legacy game data ships `i_bslash: "\"` (an unescaped literal backslash):
                    // tolerate a trailing quote as the closing delimiter instead of dropping it.
                    string raw = rest.Length > 0 ? rest[1..] : string.Empty;
                    value = raw.Length >= 2 && raw.EndsWith('"') ? raw[..^1] : raw;
                } else if (trailing.TrimStart().Length != 0 && !trailing.TrimStart().StartsWith('#')) {
                    sink.Warnings.Add($"{sourcePath}:{lineIndex + 1}: unexpected trailing text after value for key '{key}'");
                }
            } else {
                int commentIndex = rest.IndexOf('#');
                value = (commentIndex >= 0 ? rest[..commentIndex] : rest).Trim();
            }

            if (key.Equals("encoding", StringComparison.OrdinalIgnoreCase)) {
                continue; // file metadata, not a translation
            }

            sink.Add(quoted ? category : Category.Other, key, value, sourcePath);
        }
    }

    static bool TryParseQuotedValue(string rest, out string value, out string trailing) {
        value = string.Empty;
        trailing = string.Empty;
        if (rest.Length == 0 || rest[0] != '"') {
            return false;
        }

        var builder = new StringBuilder();
        int index = 1;
        while (index < rest.Length) {
            char c = rest[index];
            if (c == '\\' && index + 1 < rest.Length && rest[index + 1] == '"') {
                builder.Append('"');
                index += 2;
                continue;
            }

            if (c == '"') {
                value = builder.ToString();
                trailing = rest[(index + 1)..];
                return true;
            }

            builder.Append(c);
            index++;
        }

        return false;
    }

    static string FindDeclaredEncoding(string text) {
        var match = s_encodingField.Match(text);
        return match.Success ? match.Groups[1].Value.Trim() : string.Empty;
    }

    static string FindDeclaredEncodingLatin1(byte[] bytes) {
        return FindDeclaredEncoding(Encoding.Latin1.GetString(bytes));
    }

    /// <summary>
    /// Decodes a localization file: strict UTF-8 first, then the SII-declared
    /// legacy encoding (<c>cp1252</c>/<c>cp1250</c>/<c>cp1251</c>/<c>bdmu</c> →
    /// codepage 936), then a cp936 guess, then cp1252 lossy. The original game
    /// ships cp1252/cp1250/cp1251/GBK files, not UTF-8 — only ASCII-only files
    /// (en_us/en_gb) decode as UTF-8 as a side effect.
    /// </summary>
    public static string Decode(byte[] bytes, out string encodingLabel) {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length == 0) {
            encodingLabel = "empty";
            return string.Empty;
        }

        if (TryDecodeStrict(new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true), bytes, out string text)) {
            // ASCII-only files (en_us/en_gb roots, shared includes) decode identically anywhere.
            encodingLabel = IsAscii(bytes) ? "ascii" : "utf-8";
            return text;
        }

        string declared = FindDeclaredEncodingLatin1(bytes);
        int codePage = MapDeclaredEncoding(declared);
        if (codePage != 0) {
            try {
                var encoding = Encoding.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
                if (TryDecodeStrict(encoding, bytes, out text)) {
                    encodingLabel = declared;
                    return text;
                }
            } catch (ArgumentException) {
                // Unknown codepage on this platform: fall through.
            }
        }

        try {
            var gbk = Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            if (TryDecodeStrict(gbk, bytes, out text)) {
                encodingLabel = "cp936";
                return text;
            }
        } catch (ArgumentException) {
            // codepage 936 unavailable: fall through.
        }

        encodingLabel = "cp1252-lossy";
        return Encoding.GetEncoding(1252).GetString(bytes);
    }

    static bool IsAscii(byte[] bytes) {
        foreach (byte value in bytes) {
            if (value >= 0x80) {
                return false;
            }
        }

        return true;
    }

    static bool TryDecodeStrict(Encoding encoding, byte[] bytes, out string text) {
        try {
            text = encoding.GetString(bytes);
            return true;
        } catch (DecoderFallbackException) {
            text = string.Empty;
            return false;
        }
    }

    static int MapDeclaredEncoding(string declared) {
        return UiLocales.Normalize(declared) switch {
            "utf-8" or "utf8" => 65001,
            "cp1252" or "windows-1252" or "1252" => 1252,
            "cp1250" or "windows-1250" or "1250" => 1250,
            "cp1251" or "windows-1251" or "1251" => 1251,
            "bdmu" or "gbk" or "cp936" or "936" => 936,
            _ => 0,
        };
    }

    /// <summary>
    /// Converts an SII display value to plain text for the CSV catalog:
    /// <c>&lt;br&gt;</c> → newline, <c>&lt;align TEXT&gt;</c> → TEXT (the Chinese
    /// translations put their payload in the opening tag), decorative
    /// <c>&lt;font …&gt;X&lt;/font&gt;</c> glyph runs are dropped, colour markers
    /// (<c>\r</c>, <c>\0</c>) and remaining known tags are removed.
    /// </summary>
    public static string ToPlainText(string? raw) {
        if (string.IsNullOrEmpty(raw)) {
            return string.Empty;
        }

        string text = raw!;
        text = s_br.Replace(text, "\n");
        text = s_fontBlock.Replace(text, string.Empty);
        text = s_alignOpen.Replace(text, match => {
            string payload = match.Groups[1].Value.Trim();
            return IsAlignmentKeyword(payload) ? string.Empty : payload;
        });
        text = s_knownTag.Replace(text, string.Empty);
        text = text.Replace("\\r", string.Empty).Replace("\\0", string.Empty).Replace("\\n", "\n");
        text = text.Replace("&amp;", "&").Replace("&lt;", "<").Replace("&gt;", ">").Replace("&quot;", "\"").Replace("&nbsp;", " ");
        return text;
    }

    static bool IsAlignmentKeyword(string payload) {
        return payload.Equals("center", StringComparison.OrdinalIgnoreCase)
            || payload.Equals("left", StringComparison.OrdinalIgnoreCase)
            || payload.Equals("right", StringComparison.OrdinalIgnoreCase)
            || payload.Equals("justify", StringComparison.OrdinalIgnoreCase);
    }

    static string NormalizeGamePath(string path) {
        string value = path.Trim().Replace('\\', '/');
        while (value.StartsWith('/')) {
            value = value[1..];
        }

        return value;
    }

    static string ResolveIncludePath(string currentPath, string include) {
        string reference = include.Trim().Replace('\\', '/');
        string combined;
        if (reference.StartsWith('/')) {
            combined = reference[1..];
        } else {
            int slash = currentPath.LastIndexOf('/');
            combined = slash >= 0 ? currentPath[..(slash + 1)] + reference : reference;
        }

        var parts = new List<string>();
        foreach (string part in combined.Split('/', StringSplitOptions.RemoveEmptyEntries)) {
            if (part == ".") {
                continue;
            }

            if (part == "..") {
                if (parts.Count != 0) {
                    parts.RemoveAt(parts.Count - 1);
                }

                continue;
            }

            parts.Add(part);
        }

        return string.Join('/', parts);
    }

    static string Truncate(string value) {
        return value.Length <= 80 ? value : value[..80] + "…";
    }

    enum Category {
        Ui,
        BusStop,
        Other,
    }

    sealed class Sink {
        readonly string _locale;

        public Sink(string locale) {
            _locale = locale;
        }

        public Dictionary<string, string> Ui { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, string> BusStops { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, string> Other { get; } = new(StringComparer.Ordinal);

        public List<string> Warnings { get; } = new();

        public List<string> Sources { get; } = new();

        public string DeclaredEncoding { get; set; } = string.Empty;

        public string DecodedWith { get; set; } = string.Empty;

        public int DuplicateOverrides => _duplicateKeys.Count;

        readonly List<string> _duplicateKeys = new();

        public void Add(Category category, string key, string value, string source) {
            var target = category switch {
                Category.Ui => Ui,
                Category.BusStop => BusStops,
                _ => Other,
            };
            if (target.ContainsKey(key)) {
                _duplicateKeys.Add(key);
            }

            target[key] = value;
        }

        public LocaleStrings Build() {
            if (_duplicateKeys.Count != 0) {
                Warnings.Add($"{_duplicateKeys.Count} duplicate key definition(s), later one wins: " +
                             string.Join(", ", _duplicateKeys));
            }

            return new LocaleStrings(_locale, DeclaredEncoding, DecodedWith, Ui, BusStops, Other, Warnings, Sources, DuplicateOverrides);
        }
    }
}
