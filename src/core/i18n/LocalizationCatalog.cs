using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace BusDriver.Core.I18n;

/// <summary>
/// In-memory localization catalog: <c>locale → key → text</c> loaded from the
/// project's <c>i18n/ui/&lt;locale&gt;.csv</c> files. Lookup chain is
/// <c>locale → en_us → fallback → key</c>; <c>@@token@@</c> references are
/// resolved exact-first, then case-insensitively, then left untouched.
/// Engine-independent: the Godot autoload (<c>L10n</c>) feeds it through
/// <see cref="LoadCsvText"/> after reading <c>res://</c> files with FileAccess.
/// </summary>
public sealed class LocalizationCatalog {
    static readonly Regex s_inlineToken = new("@@([^@\r\n]+)@@", RegexOptions.Compiled);
    static readonly IReadOnlyDictionary<string, string> s_empty = new Dictionary<string, string>(0);

    readonly Dictionary<string, Dictionary<string, string>> _byLocale = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, Dictionary<string, string>> _byLocaleCaseInsensitive = new(StringComparer.OrdinalIgnoreCase);
    readonly List<string> _localeOrder = new();

    /// <summary>Locales with at least a loaded CSV, in load order.</summary>
    public IReadOnlyList<string> Locales => _localeOrder;

    /// <summary>Number of loaded locales.</summary>
    public int LocaleCount => _localeOrder.Count;

    /// <summary>True when a CSV for <paramref name="locale"/> has been loaded.</summary>
    public bool HasLocale(string? locale) {
        return _byLocale.ContainsKey(UiLocales.Normalize(locale));
    }

    /// <summary>
    /// Loads every <c>&lt;locale&gt;.csv</c> in <paramref name="directory"/>
    /// (top level only). Missing directories / unreadable files are reported as
    /// warnings instead of throwing.
    /// </summary>
    public static LocalizationCatalog LoadFromDirectory(string directory, ICollection<string>? warnings = null) {
        var catalog = new LocalizationCatalog();
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (!Directory.Exists(directory)) {
            warnings?.Add($"localization directory not found: {directory}");
            return catalog;
        }

        var files = Directory.GetFiles(directory, "*.csv", SearchOption.TopDirectoryOnly);
        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        foreach (var file in files) {
            string name = Path.GetFileNameWithoutExtension(file);
            if (name.Length == 0 || name[0] == '_' || name[0] == '.') {
                continue;
            }

            string locale = UiLocales.Normalize(name);
            if (locale.Length == 0) {
                continue;
            }

            if (!I18nCsv.TryReadFile(file, out string text, out string? error)) {
                warnings?.Add($"{Path.GetFileName(file)}: {error}");
                continue;
            }

            catalog.LoadCsvText(locale, text, warnings);
        }

        return catalog;
    }

    /// <summary>
    /// Merges one CSV blob into the catalog for <paramref name="locale"/>.
    /// Duplicate keys keep the last value and are reported as warnings.
    /// Returns the number of unique keys for that locale.
    /// </summary>
    public int LoadCsvText(string locale, string csvText, ICollection<string>? warnings = null) {
        string normalized = UiLocales.Normalize(locale);
        ArgumentException.ThrowIfNullOrWhiteSpace(normalized);
        var dictionary = GetOrCreate(normalized);
        var rows = I18nCsv.Parse(csvText, warnings);
        foreach (var row in rows) {
            if (dictionary.ContainsKey(row.Key)) {
                warnings?.Add($"duplicate key '{row.Key}' in locale '{normalized}' (later value wins)");
            }

            dictionary[row.Key] = row.Text;
        }

        RebuildCaseInsensitiveIndex(normalized);
        return dictionary.Count;
    }

    /// <summary>Number of keys for <paramref name="locale"/> (0 when the locale is unknown).</summary>
    public int KeyCount(string? locale) {
        return _byLocale.TryGetValue(UiLocales.Normalize(locale), out var dictionary) ? dictionary.Count : 0;
    }

    /// <summary>All keys of a locale (empty when the locale is unknown).</summary>
    public IEnumerable<string> Keys(string? locale) {
        return _byLocale.TryGetValue(UiLocales.Normalize(locale), out var dictionary)
            ? dictionary.Keys
            : Array.Empty<string>();
    }

    /// <summary>Read-only key → text view for a locale, suitable for building a Godot Translation.</summary>
    public IReadOnlyDictionary<string, string> Entries(string? locale) {
        return _byLocale.TryGetValue(UiLocales.Normalize(locale), out var dictionary) ? dictionary : s_empty;
    }

    /// <summary>Exact lookup in one locale only (no fallback).</summary>
    public bool TryGet(string? locale, string key, out string text) {
        text = string.Empty;
        if (string.IsNullOrEmpty(key)) {
            return false;
        }

        return _byLocale.TryGetValue(UiLocales.Normalize(locale), out var dictionary)
            && dictionary.TryGetValue(key, out text!);
    }

    /// <summary>
    /// Resolves a key with the fallback chain <c>locale → en_us → fallback → key</c>.
    /// Empty translations count as missing (an empty text would blank the UI).
    /// </summary>
    public string Get(string? locale, string key, string? fallback = null) {
        if (string.IsNullOrEmpty(key)) {
            return fallback ?? string.Empty;
        }

        if (TryGet(locale, key, out string text) && text.Length != 0) {
            return text;
        }

        if (TryGet(UiLocales.Default, key, out text) && text.Length != 0) {
            return text;
        }

        return string.IsNullOrEmpty(fallback) ? key : fallback!;
    }

    /// <summary>
    /// Resolves <c>@@token@@</c> references embedded in data-driven strings
    /// (mission names, bus stop names, route briefings). Exact match wins over
    /// case-insensitive; unknown tokens are preserved verbatim.
    /// </summary>
    public string ResolveInlineTokens(string? locale, string? raw) {
        if (string.IsNullOrEmpty(raw)) {
            return raw ?? string.Empty;
        }

        string text = raw!;
        if (text.IndexOf("@@", StringComparison.Ordinal) < 0) {
            return text;
        }

        return s_inlineToken.Replace(text, match => {
            string token = match.Groups[1].Value;
            return TryResolveToken(locale, token, out string value) ? value : match.Value;
        });
    }

    /// <summary>Resolves a single <c>@@token@@</c> name (without delimiters).</summary>
    public bool TryResolveToken(string? locale, string token, out string value) {
        value = string.Empty;
        if (string.IsNullOrWhiteSpace(token)) {
            return false;
        }

        string normalized = UiLocales.Normalize(locale);
        if (normalized.Length != 0 && TryGetExactOrCaseInsensitive(normalized, token, out value)) {
            return true;
        }

        return !string.Equals(normalized, UiLocales.Default, StringComparison.OrdinalIgnoreCase)
            && TryGetExactOrCaseInsensitive(UiLocales.Default, token, out value);
    }

    bool TryGetExactOrCaseInsensitive(string locale, string key, out string value) {
        value = string.Empty;
        if (!_byLocale.TryGetValue(locale, out var dictionary)) {
            return false;
        }

        if (dictionary.TryGetValue(key, out value!)) {
            return true;
        }

        return _byLocaleCaseInsensitive.TryGetValue(locale, out var loose) && loose.TryGetValue(key, out value!);
    }

    Dictionary<string, string> GetOrCreate(string normalizedLocale) {
        if (_byLocale.TryGetValue(normalizedLocale, out var dictionary)) {
            return dictionary;
        }

        dictionary = new Dictionary<string, string>(StringComparer.Ordinal);
        _byLocale[normalizedLocale] = dictionary;
        _byLocaleCaseInsensitive[normalizedLocale] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        _localeOrder.Add(normalizedLocale);
        return dictionary;
    }

    void RebuildCaseInsensitiveIndex(string locale) {
        var source = _byLocale[locale];
        var target = _byLocaleCaseInsensitive[locale];
        target.Clear();
        foreach (var pair in source) {
            // First key wins for case-insensitive token resolution; exact lookups always win above.
            target.TryAdd(pair.Key, pair.Value);
        }
    }
}
