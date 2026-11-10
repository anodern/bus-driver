using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace BusDriver.Core.I18n;

public enum I18nIssueSeverity {
    Info,
    Warning,
    Error,
}

/// <summary>One finding of <see cref="I18nValidator"/>.</summary>
public sealed class I18nIssue {
    public I18nIssue(I18nIssueSeverity severity, string code, string message, string? locale = null, string? key = null, string? file = null) {
        Severity = severity;
        Code = code;
        Message = message;
        Locale = locale;
        Key = key;
        File = file;
    }

    public I18nIssueSeverity Severity { get; }

    public string Code { get; }

    public string Message { get; }

    public string? Locale { get; }

    public string? Key { get; }

    public string? File { get; }

    public override string ToString() {
        var scope = new StringBuilder();
        if (!string.IsNullOrEmpty(Locale)) {
            scope.Append(Locale);
        }

        if (!string.IsNullOrEmpty(Key)) {
            if (scope.Length != 0) {
                scope.Append('/');
            }

            scope.Append(Key);
        }

        string prefix = scope.Length != 0 ? "(" + scope + ") " : string.Empty;
        return $"[{Severity}] {prefix}{Code}: {Message}";
    }
}

/// <summary>Result of validating an <c>i18n/</c> tree (report object, JSON-friendly fields).</summary>
public sealed class I18nValidationReport {
    public string UiDirectory { get; internal set; } = string.Empty;

    public string BusStopDirectory { get; internal set; } = string.Empty;

    public int UiFileCount { get; internal set; }

    public int BusStopFileCount { get; internal set; }

    public List<I18nIssue> Issues { get; } = new();

    /// <summary>Per-locale unique key counts for <c>i18n/ui</c>.</summary>
    public Dictionary<string, int> UiKeyCounts { get; } = new(StringComparer.Ordinal);

    /// <summary>Per-locale unique key counts for <c>i18n/bus_stops</c>.</summary>
    public Dictionary<string, int> BusStopKeyCounts { get; } = new(StringComparer.Ordinal);

    /// <summary>Keys missing relative to en_us, per locale (ui).</summary>
    public Dictionary<string, List<string>> MissingUiKeys { get; } = new(StringComparer.Ordinal);

    /// <summary>Keys missing relative to en_us, per locale (bus_stops).</summary>
    public Dictionary<string, List<string>> MissingBusStopKeys { get; } = new(StringComparer.Ordinal);

    /// <summary><c>@@token@@</c> names referenced by game UI files but not present in the CSV catalog.</summary>
    public List<string> UnresolvedTokenReferences { get; } = new();

    public int ErrorCount => Issues.Count(static issue => issue.Severity == I18nIssueSeverity.Error);

    public int WarningCount => Issues.Count(static issue => issue.Severity == I18nIssueSeverity.Warning);

    public bool HasErrors => ErrorCount != 0;

    internal void Add(I18nIssueSeverity severity, string code, string message, string? locale = null, string? key = null, string? file = null) {
        Issues.Add(new I18nIssue(severity, code, message, locale, key, file));
    }

    /// <summary>Human-readable multi-line summary (counts, missing keys, capped issue list).</summary>
    public string Format(int maxIssues = 80) {
        var builder = new StringBuilder();
        builder.AppendLine("i18n validation");
        builder.AppendLine($"  ui dir       : {UiDirectory} ({UiFileCount} csv)");
        if (BusStopDirectory.Length != 0) {
            builder.AppendLine($"  bus_stops dir: {BusStopDirectory} ({BusStopFileCount} csv)");
        }

        builder.AppendLine($"  ui keys      : {FormatCounts(UiKeyCounts)}");
        if (BusStopKeyCounts.Count != 0) {
            builder.AppendLine($"  bus_stop keys: {FormatCounts(BusStopKeyCounts)}");
        }

        var missing = MissingUiKeys.Where(static pair => pair.Value.Count != 0)
            .Select(static pair => $"{pair.Key} -{pair.Value.Count}")
            .ToList();
        if (missing.Count != 0) {
            builder.AppendLine($"  missing vs en_us: {string.Join(", ", missing)}");
        }

        builder.AppendLine($"  errors={ErrorCount} warnings={WarningCount}");
        int shown = 0;
        foreach (var issue in Issues.OrderByDescending(static issue => issue.Severity)) {
            if (shown >= maxIssues) {
                break;
            }

            builder.AppendLine("  " + issue);
            shown++;
        }

        if (Issues.Count > shown) {
            builder.AppendLine($"  ... {Issues.Count - shown} more issue(s)");
        }

        return builder.ToString().TrimEnd();
    }

    static string FormatCounts(Dictionary<string, int> counts) {
        return string.Join(", ", UiLocales.All.Select(locale => $"{locale}={counts.GetValueOrDefault(locale)}"));
    }
}

/// <summary>
/// Validates the extracted <c>i18n/</c> tree: all 12 locales present, BOM-less
/// UTF-8, RFC 4180 structure, duplicate/empty entries, <c>{N}</c> placeholder
/// parity against en_us, missing / orphan keys, and <c>@@token@@</c>
/// resolvability. Missing translations are warnings (M0 allows them); broken
/// files, duplicate keys and placeholder mismatches are errors.
/// </summary>
public static class I18nValidator {
    static readonly Regex s_placeholder = new(@"\{(\d+)\}", RegexOptions.Compiled);
    static readonly Regex s_percentPlaceholder = new(@"%\d", RegexOptions.Compiled);
    static readonly Regex s_inlineToken = new("@@([^@\r\n]+)@@", RegexOptions.Compiled);

    /// <summary>
    /// Look/colour tokens that live in <c>local_common.def</c> (UiPalette) rather
    /// than in the translation CSV, plus the SII <c>encoding</c> metadata key.
    /// </summary>
    static readonly HashSet<string> s_lookTokens = new(StringComparer.OrdinalIgnoreCase) {
        "encoding",
        "hud_front_clr",
        "hud_barrel_clr",
        "hud_emo_clr",
        "hud_back_clr",
        "hud_font_clr",
        "hud_barrel_font_clr",
        "hud_bar_clr",
        "hud_progress_clr",
        "menu_clr",
        "menu_font_clr",
        "menu_but_clr_n",
        "menu_but_clr_n2",
        "menu_but_clr_s",
    };

    /// <summary>
    /// Validates <paramref name="i18nDirectory"/> (which either contains
    /// <c>ui/</c> + <c>bus_stops/</c> or is the <c>ui/</c> directory itself).
    /// <paramref name="tokenReferences"/> is the optional list of
    /// <c>@@token@@</c> names scanned from <c>base/ui/*.sii</c>.
    /// </summary>
    public static I18nValidationReport ValidateDirectory(string i18nDirectory, IReadOnlyCollection<string>? tokenReferences = null) {
        ArgumentException.ThrowIfNullOrWhiteSpace(i18nDirectory);
        var report = new I18nValidationReport();

        string uiDirectory = Path.Combine(i18nDirectory, "ui");
        if (!Directory.Exists(uiDirectory)) {
            uiDirectory = i18nDirectory;
        }

        report.UiDirectory = uiDirectory;
        var uiCatalog = LoadAndCheckDirectory(uiDirectory, "ui", report, out int uiFileCount);
        report.UiFileCount = uiFileCount;

        LocalizationCatalog? busStopCatalog = null;
        string busStopDirectory = Path.Combine(i18nDirectory, "bus_stops");
        if (Directory.Exists(busStopDirectory)) {
            report.BusStopDirectory = busStopDirectory;
            busStopCatalog = LoadAndCheckDirectory(busStopDirectory, "bus_stops", report, out int busStopFileCount);
            report.BusStopFileCount = busStopFileCount;
        } else {
            report.Add(I18nIssueSeverity.Warning, "optional-directory-missing", "bus_stops CSV directory not found (skipped)", file: busStopDirectory);
        }

        ValidateCatalog(uiCatalog, "ui", report, report.UiKeyCounts, report.MissingUiKeys);
        if (busStopCatalog != null) {
            ValidateCatalog(busStopCatalog, "bus_stops", report, report.BusStopKeyCounts, report.MissingBusStopKeys);
        }

        if (tokenReferences != null) {
            ValidateTokenReferences(uiCatalog, tokenReferences, report);
        }

        ValidateInlineTokens(uiCatalog, report);
        return report;
    }

    static LocalizationCatalog LoadAndCheckDirectory(string directory, string label, I18nValidationReport report, out int fileCount) {
        fileCount = 0;
        var catalog = new LocalizationCatalog();
        if (!Directory.Exists(directory)) {
            report.Add(I18nIssueSeverity.Error, "missing-directory", $"{label} CSV directory not found: {directory}", file: directory);
            return catalog;
        }

        string[] files = Directory.GetFiles(directory, "*.csv", SearchOption.TopDirectoryOnly);
        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        var foundLocales = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in files) {
            string name = Path.GetFileNameWithoutExtension(file);
            if (name.Length == 0 || name[0] == '_' || name[0] == '.') {
                continue;
            }

            fileCount++;
            string locale = UiLocales.Normalize(name);
            foundLocales.Add(locale);
            string fileName = Path.GetFileName(file);
            if (!UiLocales.IsSupported(locale)) {
                report.Add(I18nIssueSeverity.Warning, "unexpected-file", "CSV for an unsupported locale was found", locale, file: fileName);
            }

            byte[] bytes;
            try {
                bytes = File.ReadAllBytes(file);
            } catch (Exception exception) {
                report.Add(I18nIssueSeverity.Error, "read-failed", exception.Message, locale, file: fileName);
                continue;
            }

            if (I18nCsv.HasUtf8Bom(bytes)) {
                report.Add(I18nIssueSeverity.Warning, "utf8-bom", "CSV starts with a UTF-8 BOM (expected BOM-less UTF-8)", locale, file: fileName);
            }

            if (!I18nCsv.TryReadFile(file, out string text, out string? readError)) {
                report.Add(I18nIssueSeverity.Error, "invalid-utf8", readError ?? "unreadable", locale, file: fileName);
                continue;
            }

            string firstLine = FirstContentLine(text);
            if (!string.Equals(firstLine, I18nCsv.HeaderLine, StringComparison.Ordinal)) {
                report.Add(I18nIssueSeverity.Error, "bad-header", $"expected header '{I18nCsv.HeaderLine}', found '{Truncate(firstLine)}'", locale, file: fileName);
            }

            var parseWarnings = new List<string>();
            var rows = I18nCsv.Parse(text, parseWarnings);
            foreach (string warning in parseWarnings) {
                report.Add(I18nIssueSeverity.Warning, "csv-parse", warning, locale, file: fileName);
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows) {
                if (!seen.Add(row.Key)) {
                    report.Add(I18nIssueSeverity.Error, "duplicate-key", "duplicate key inside the CSV file", locale, row.Key, fileName);
                }

                if (row.Text.Length == 0) {
                    report.Add(I18nIssueSeverity.Warning, "empty-value", "empty text (falls back at runtime)", locale, row.Key, fileName);
                }
            }

            catalog.LoadCsvText(locale, text);
        }

        foreach (string expected in UiLocales.All) {
            if (!foundLocales.Contains(expected)) {
                report.Add(I18nIssueSeverity.Error, "missing-locale-file", $"missing CSV for locale '{expected}'", expected, file: Path.Combine(directory, expected + ".csv"));
            }
        }

        return catalog;
    }

    static void ValidateCatalog(
        LocalizationCatalog catalog,
        string label,
        I18nValidationReport report,
        Dictionary<string, int> keyCounts,
        Dictionary<string, List<string>> missingKeys) {
        foreach (string locale in UiLocales.All) {
            keyCounts[locale] = catalog.KeyCount(locale);
        }

        var enUs = catalog.Entries(UiLocales.Default);
        var enUsPlaceholders = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        foreach (var pair in enUs) {
            enUsPlaceholders[pair.Key] = Placeholders(pair.Value);
        }

        foreach (string locale in UiLocales.All) {
            int count = catalog.KeyCount(locale);
            if (count == 0) {
                report.Add(I18nIssueSeverity.Error, "empty-locale", $"{label} locale has no loadable keys", locale);
                missingKeys[locale] = new List<string>();
                continue;
            }

            if (string.Equals(locale, UiLocales.Default, StringComparison.OrdinalIgnoreCase)) {
                continue;
            }

            var entries = catalog.Entries(locale);
            var missing = new List<string>();
            foreach (var enPair in enUs) {
                if (!entries.TryGetValue(enPair.Key, out string text)) {
                    missing.Add(enPair.Key);
                    report.Add(I18nIssueSeverity.Warning, "missing-key-vs-en_us", "key missing relative to en_us (runtime falls back to en_us)", locale, enPair.Key);
                    continue;
                }

                var expected = enUsPlaceholders[enPair.Key];
                var actual = Placeholders(text);
                if (!expected.SetEquals(actual)) {
                    report.Add(
                        I18nIssueSeverity.Error,
                        "placeholder-mismatch",
                        $"placeholder set {{{string.Join(",", expected.OrderBy(static index => index))}}} differs from en_us {{{string.Join(",", actual.OrderBy(static index => index))}}}",
                        locale,
                        enPair.Key);
                }
            }

            if (missing.Count != 0) {
                missing.Sort(StringComparer.Ordinal);
                missingKeys[locale] = missing;
            }

            foreach (string key in entries.Keys) {
                if (!enUs.ContainsKey(key)) {
                    report.Add(I18nIssueSeverity.Warning, "orphan-key", "key does not exist in en_us", locale, key);
                }
            }
        }

        foreach (string locale in catalog.Locales) {
            foreach (var pair in catalog.Entries(locale)) {
                if (s_percentPlaceholder.IsMatch(pair.Value)) {
                    report.Add(I18nIssueSeverity.Warning, "percent-placeholder", "value still contains a %N placeholder (extraction should convert it to {N})", locale, pair.Key);
                }
            }
        }
    }

    static void ValidateTokenReferences(LocalizationCatalog catalog, IReadOnlyCollection<string> tokenReferences, I18nValidationReport report) {
        foreach (string token in tokenReferences.OrderBy(static value => value, StringComparer.Ordinal)) {
            if (s_lookTokens.Contains(token)) {
                continue;
            }

            if (catalog.TryResolveToken(UiLocales.Default, token, out _)) {
                continue;
            }

            report.UnresolvedTokenReferences.Add(token);
            report.Add(I18nIssueSeverity.Warning, "unresolved-token", $"@@{token}@@ is referenced by game UI but missing from the CSV catalog", UiLocales.Default, token);
        }
    }

    static void ValidateInlineTokens(LocalizationCatalog catalog, I18nValidationReport report) {
        var warned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string locale in catalog.Locales) {
            foreach (var pair in catalog.Entries(locale)) {
                foreach (Match match in s_inlineToken.Matches(pair.Value)) {
                    string token = match.Groups[1].Value;
                    if (s_lookTokens.Contains(token) || catalog.TryResolveToken(locale, token, out _)) {
                        continue;
                    }

                    if (!warned.Add(locale + "\u0000" + token)) {
                        continue;
                    }

                    report.Add(I18nIssueSeverity.Warning, "unresolved-inline-token", $"value references @@{token}@@ which is not in the catalog (kept verbatim at runtime)", locale, pair.Key);
                }
            }
        }
    }

    static HashSet<int> Placeholders(string value) {
        var result = new HashSet<int>();
        foreach (Match match in s_placeholder.Matches(value)) {
            if (int.TryParse(match.Groups[1].Value, out int index)) {
                result.Add(index);
            }
        }

        return result;
    }

    static string FirstContentLine(string text) {
        if (string.IsNullOrEmpty(text)) {
            return string.Empty;
        }

        foreach (string rawLine in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')) {
            string line = rawLine.TrimStart('\uFEFF').Trim();
            if (line.Length == 0 || line[0] == '#') {
                continue;
            }

            return line;
        }

        return string.Empty;
    }

    static string Truncate(string value) {
        return value.Length <= 80 ? value : value[..80] + "…";
    }
}
