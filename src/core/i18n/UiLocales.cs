using System;
using System.Collections.Generic;

namespace BusDriver.Core.I18n;

/// <summary>
/// The 12 localizations of Bus Driver (2007) and their mapping between the
/// project's <c>g_lang</c> cvar values, the <c>i18n/ui/&lt;locale&gt;.csv</c>
/// file names and Godot's <c>TranslationServer</c> locale ids.
/// Engine-independent (no Godot references): the Godot-side formatting is done
/// through <see cref="ToGodotLocale"/>.
/// </summary>
public static class UiLocales {
    /// <summary>Default / fallback locale. Godot and the CSV fallback chain use it.</summary>
    public const string Default = "en_us";

    static readonly string[] s_locales = {
        "en_us",
        "cs_cz",
        "de_de",
        "en_gb",
        "es_es",
        "fr_fr",
        "hu_hu",
        "it_it",
        "nl_nl",
        "pl_pl",
        "ru_ru",
        "zh_cn",
    };

    static readonly Dictionary<string, string> s_displayNames = new(StringComparer.OrdinalIgnoreCase) {
        ["en_us"] = "English (US)",
        ["cs_cz"] = "Čeština",
        ["de_de"] = "Deutsch",
        ["en_gb"] = "English (UK)",
        ["es_es"] = "Español",
        ["fr_fr"] = "Français",
        ["hu_hu"] = "Magyar",
        ["it_it"] = "Italiano",
        ["nl_nl"] = "Nederlands",
        ["pl_pl"] = "Polski",
        ["ru_ru"] = "Русский",
        ["zh_cn"] = "中文（简体）",
    };

    /// <summary>Supported locales, <c>en_us</c> first (menu order).</summary>
    public static IReadOnlyList<string> All { get; } = Array.AsReadOnly(s_locales);

    /// <summary>Normalizes a locale id: trim, lower-case, '-' to '_' (e.g. "EN-US" → "en_us").</summary>
    public static string Normalize(string? locale) {
        if (string.IsNullOrWhiteSpace(locale)) {
            return string.Empty;
        }

        return locale.Trim().Replace('-', '_').ToLowerInvariant();
    }

    /// <summary>True if <paramref name="locale"/> (case-insensitive, any separator) is one of the 12 shipped locales.</summary>
    public static bool IsSupported(string? locale) {
        var normalized = Normalize(locale);
        return normalized.Length != 0 && s_displayNames.ContainsKey(normalized);
    }

    /// <summary>Localized display name for the language menu; unknown locales return their own id.</summary>
    public static string DisplayName(string? locale) {
        var normalized = Normalize(locale);
        if (normalized.Length != 0 && s_displayNames.TryGetValue(normalized, out var name)) {
            return name;
        }

        return string.IsNullOrWhiteSpace(locale) ? Default : locale.Trim();
    }

    /// <summary>
    /// Converts a project locale id (<c>zh_cn</c>) to the Godot locale id
    /// (<c>zh_CN</c>) accepted by <see cref="Godot.TranslationServer"/>.
    /// </summary>
    public static string ToGodotLocale(string? locale) {
        var normalized = Normalize(locale);
        if (normalized.Length == 0) {
            normalized = Default;
        }

        var parts = normalized.Split('_');
        if (parts.Length <= 1) {
            return normalized;
        }

        for (int i = 1; i < parts.Length; i++) {
            if (parts[i].Length != 0) {
                parts[i] = parts[i].ToUpperInvariant();
            }
        }

        return string.Join('_', parts);
    }
}
