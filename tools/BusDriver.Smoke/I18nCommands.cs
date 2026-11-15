using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using BusDriver.Core;
using BusDriver.Core.I18n;

namespace BusDriver.Smoke;

/// <summary>
/// Smoke commands for the M0 i18n pipeline (docs/ui-development-plan.md §4.6):
/// <c>--ui-i18n-extract [outDir]</c> extracts the original <c>local.def</c> translations into the
/// project CSV format, and <c>--i18n-tests [dir]</c> validates the checked-in CSV set plus the
/// core i18n APIs (CSV round-trip, fallback chain, <c>@@token@@</c> resolution, UTF-8 and
/// placeholder rules).
/// </summary>
internal static class I18nCommands {
    static readonly Regex s_placeholder = new(@"\{(\d+)\}", RegexOptions.Compiled);
    static readonly Regex s_legacyPlaceholder = new(@"%(\d+)", RegexOptions.Compiled);
    static readonly Regex s_inlineTokenRef = new("@@([^@\r\n]+)@@", RegexOptions.Compiled);

    /// <summary>Retail bus-stop string keys (<c>ui_bus_stop5</c>, <c>ui_bus_stop05</c>, <c>ui_bus_stop560</c>).</summary>
    static readonly Regex s_busStopKey = new(@"^ui_bus_stop\d+$", RegexOptions.Compiled);

    /// <summary>Look/colour tokens resolved by UiPalette (local_common.def), not by the CSV catalog.</summary>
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

    /// <summary>Unique UI keys per locale expected from the shipped Bus Driver data (docs/ui-development-plan.md §4.1).</summary>
    static readonly Dictionary<string, int> s_expectedUiKeys = new(StringComparer.Ordinal) {
        ["en_us"] = 408,
        ["cs_cz"] = 344,
        ["de_de"] = 408,
        ["en_gb"] = 389,
        ["es_es"] = 408,
        ["fr_fr"] = 408,
        ["hu_hu"] = 344,
        ["it_it"] = 408,
        ["nl_nl"] = 408,
        ["pl_pl"] = 344,
        ["ru_ru"] = 344,
        ["zh_cn"] = 411,
    };

    /// <summary>Unique bus stop keys per locale (9 locales inherit the en_us extdefs file).</summary>
    static readonly Dictionary<string, int> s_expectedBusStopKeys = new(StringComparer.Ordinal) {
        ["en_us"] = 273,
        ["cs_cz"] = 273,
        ["de_de"] = 273,
        // en_gb ships its own local_bus_stop.def (260 keys) but its local.def extdefs the
        // en_us one, so the game actually shows 273 bus-stop strings for en_gb as well.
        ["en_gb"] = 273,
        ["es_es"] = 273,
        ["fr_fr"] = 273,
        ["hu_hu"] = 273,
        ["it_it"] = 273,
        ["nl_nl"] = 273,
        ["pl_pl"] = 273,
        ["ru_ru"] = 273,
        ["zh_cn"] = 271,
    };

    // ---------------------------------------------------------------- extract

    public static int RunExtract(string outDirectory) {
        string root = Path.GetFullPath(string.IsNullOrWhiteSpace(outDirectory) ? "i18n" : outDirectory);
        try {
            GamePaths.MountGameData();
        } catch (Exception ex) {
            Console.Error.WriteLine($"[i18n] mount failed: {ex.Message}");
            return 1;
        }

        if (!GamePaths.ValidateBase(out string baseError)) {
            Console.Error.WriteLine($"[i18n] base not mounted ({baseError}); provide base/ or BUS_DRIVER_BASE.");
            return 1;
        }

        string uiDirectory = Path.Combine(root, "ui");
        string busStopDirectory = Path.Combine(root, "bus_stops");
        string rawDirectory = Path.Combine(root, "_raw");
        string reportDirectory = Path.Combine(root, "_reports");
        Directory.CreateDirectory(uiDirectory);
        Directory.CreateDirectory(busStopDirectory);
        Directory.CreateDirectory(rawDirectory);
        Directory.CreateDirectory(reportDirectory);

        // Project-owned strings live in i18n/_extra/<locale>.csv and are merged over the strings
        // extracted from the retail local.def files, so re-running the extractor never drops M1+
        // keys. Only en_us is required (it is the fallback language); other locales are optional.
        string extraDirectory = Path.Combine(root, "_extra");
        var projectKeyCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var projectBusKeyCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var projectOverrides = new List<string>();
        var warnings = new List<string>();
        var extracted = new Dictionary<string, LocaleStrings>(StringComparer.Ordinal);
        bool extractOk = true;
        foreach (string locale in UiLocales.All) {
            if (!SiiLocalizationReader.IsAvailable(locale)) {
                warnings.Add($"{locale}: script/{locale}/local.def not found in base data");
                extractOk = false;
                continue;
            }

            LocaleStrings strings;
            try {
                strings = SiiLocalizationReader.Read(locale);
            } catch (Exception ex) {
                warnings.Add($"{locale}: read failed: {ex.Message}");
                extractOk = false;
                continue;
            }

            var extras = ReadExtraCsv(extraDirectory, locale, warnings);
            var mergedUi = new Dictionary<string, string>(strings.Ui, StringComparer.Ordinal);
            var mergedBusStops = new Dictionary<string, string>(strings.BusStops, StringComparer.Ordinal);
            int uiExtraCount = 0;
            int busExtraCount = 0;
            foreach (var pair in extras) {
                // Bus-stop names have their own CSV; project keys shaped ui_bus_stop<id> are routed
                // there so ui/<locale>.csv keeps only UI strings.
                bool isBusStop = s_busStopKey.IsMatch(pair.Key);
                var target = isBusStop ? mergedBusStops : mergedUi;
                if (target.ContainsKey(pair.Key)) {
                    projectOverrides.Add($"{locale}:{pair.Key}");
                    warnings.Add($"{locale}: project key '{pair.Key}' in _extra overrides extracted base string");
                }

                target[pair.Key] = pair.Value;
                if (isBusStop) {
                    busExtraCount++;
                } else {
                    uiExtraCount++;
                }
            }

            projectKeyCounts[locale] = uiExtraCount;
            projectBusKeyCounts[locale] = busExtraCount;

            var merged = new LocaleStrings(
                strings.Locale,
                strings.DeclaredEncoding,
                strings.DecodedWith,
                mergedUi,
                mergedBusStops,
                new Dictionary<string, string>(strings.Other, StringComparer.Ordinal),
                new List<string>(strings.Warnings),
                new List<string>(strings.Sources),
                strings.DuplicateOverrides);
            extracted[locale] = merged;
            WriteCsv(Path.Combine(uiDirectory, locale + ".csv"), merged.Ui, plainText: true);
            WriteCsv(Path.Combine(busStopDirectory, locale + ".csv"), merged.BusStops, plainText: true);

            var raw = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in merged.Ui) {
                raw[pair.Key] = pair.Value;
            }

            foreach (var pair in merged.BusStops) {
                raw[pair.Key] = pair.Value;
            }

            WriteCsv(Path.Combine(rawDirectory, locale + ".csv"), raw, plainText: false);
            foreach (string warning in merged.Warnings) {
                warnings.Add($"{locale}: {warning}");
            }

            Console.WriteLine($"[i18n] {locale} ui={merged.UiKeyCount} bus_stops={merged.BusStopKeyCount} " +
                              $"extra_ui={uiExtraCount} extra_bus={busExtraCount} duplicates={merged.DuplicateOverrides} " +
                              $"encoding={merged.DeclaredEncoding} (decoded {merged.DecodedWith})");
        }

        if (!File.Exists(Path.Combine(extraDirectory, UiLocales.Default + ".csv"))) {
            warnings.Add($"_extra/{UiLocales.Default}.csv not found; project-owned keys were not merged");
        }

        // Round-trip the written CSVs into a catalog: coverage is measured from the checked-in
        // product, not from the parser's internal dictionaries.
        var catalog = new LocalizationCatalog();
        var loadWarnings = new List<string>();
        foreach (string locale in UiLocales.All) {
            string uiFile = Path.Combine(uiDirectory, locale + ".csv");
            if (File.Exists(uiFile)) {
                if (I18nCsv.TryReadFile(uiFile, out string uiText, out string? uiError)) {
                    catalog.LoadCsvText(locale, uiText, loadWarnings);
                } else {
                    warnings.Add($"{locale}: written ui CSV unreadable: {uiError}");
                }
            }

            string busFile = Path.Combine(busStopDirectory, locale + ".csv");
            if (File.Exists(busFile)) {
                if (I18nCsv.TryReadFile(busFile, out string busText, out string? busError)) {
                    catalog.LoadCsvText(locale, busText, loadWarnings);
                } else {
                    warnings.Add($"{locale}: written bus_stops CSV unreadable: {busError}");
                }
            }
        }

        warnings.AddRange(loadWarnings);

        var tokenFiles = new List<string>();
        var tokenRefs = new List<string>();
        if (baseMounted()) {
            tokenRefs = CollectTokenReferences(out tokenFiles);
        }

        string coverage = BuildCoverageReport(root, catalog, extracted, tokenRefs, tokenFiles, warnings,
            projectKeyCounts, projectBusKeyCounts, projectOverrides).ReplaceLineEndings("\n");
        File.WriteAllText(Path.Combine(reportDirectory, "coverage.txt"), coverage, new UTF8Encoding(false));

        Console.WriteLine($"[i18n] wrote {root} (ui, bus_stops, _raw, _reports/coverage.txt)");
        extracted.TryGetValue(UiLocales.Default, out var enUsStrings);
        projectKeyCounts.TryGetValue(UiLocales.Default, out int enUsProjectKeys);
        projectBusKeyCounts.TryGetValue(UiLocales.Default, out int enUsProjectBusKeys);
        Console.WriteLine($"[i18n] locales={extracted.Count} en_us_ui={enUsStrings?.UiKeyCount ?? 0} " +
                          $"en_us_bus_stops={enUsStrings?.BusStopKeyCount ?? 0} project_keys={enUsProjectKeys} " +
                          $"project_bus_keys={enUsProjectBusKeys} " +
                          $"token_refs={tokenRefs.Count} warnings={warnings.Count}");
        foreach (string warning in warnings.Take(30)) {
            Console.WriteLine($"[i18n] warning: {warning}");
        }

        if (warnings.Count > 30) {
            Console.WriteLine($"[i18n] warning: … {warnings.Count - 30} more warnings in _reports/coverage.txt");
        }

        return extractOk ? 0 : 1;
    }

    static bool baseMounted() {
        try {
            return GamePaths.ValidateBase(out _);
        } catch {
            return false;
        }
    }

    static void WriteCsv(string path, IReadOnlyDictionary<string, string> values, bool plainText) {
        var rows = new List<I18nCsvRow>(values.Count);
        foreach (var pair in values) {
            rows.Add(new I18nCsvRow(pair.Key, plainText ? SiiLocalizationReader.ToPlainText(pair.Value) : pair.Value));
        }

        I18nCsv.WriteFile(path, rows);
    }

    /// <summary>
    /// Reads the project-owned strings for one locale from <c>i18n/_extra/&lt;locale&gt;.csv</c>.
    /// Missing file = no project keys for that locale (only en_us is required by the extractor).
    /// </summary>
    static Dictionary<string, string> ReadExtraCsv(string extraDirectory, string locale, ICollection<string> warnings) {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        string path = Path.Combine(extraDirectory, locale + ".csv");
        if (!File.Exists(path)) {
            return values;
        }

        if (!I18nCsv.TryReadFile(path, out string text, out string? error)) {
            warnings.Add($"{locale}: _extra/{locale}.csv unreadable: {error}");
            return values;
        }

        var parseWarnings = new List<string>();
        foreach (I18nCsvRow row in I18nCsv.Parse(text, parseWarnings)) {
            if (row.Text.Length == 0) {
                warnings.Add($"{locale}: _extra/{locale}.csv has empty value for '{row.Key}'; ignored");
                continue;
            }

            if (values.ContainsKey(row.Key)) {
                warnings.Add($"{locale}: duplicate project key '{row.Key}' in _extra/{locale}.csv (later value wins)");
            }

            values[row.Key] = row.Text;
        }

        foreach (string warning in parseWarnings) {
            warnings.Add($"{locale}: _extra/{locale}.csv: {warning}");
        }

        return values;
    }

    /// <summary>
    /// Reads the "overrides=N: locale:key, …" line written by the extractor's coverage report.
    /// Those project keys replace an existing base key, so they do not raise the merged key count.
    /// Returns the overridden keys per locale (bus stop keys are matched by <see cref="s_busStopKey"/>).
    /// </summary>
    static Dictionary<string, HashSet<string>> ReadProjectOverrides(string reportPath) {
        var keys = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        if (!File.Exists(reportPath)) {
            return keys;
        }

        const string prefix = "overrides=";
        foreach (string line in File.ReadLines(reportPath)) {
            if (!line.StartsWith(prefix, StringComparison.Ordinal)) {
                continue;
            }

            int firstColon = line.IndexOf(':', prefix.Length);
            if (firstColon < 0) {
                return keys;
            }

            foreach (string entry in line[(firstColon + 1)..].Split(',',
                         StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
                int separator = entry.IndexOf(':');
                if (separator <= 0) {
                    continue;
                }
                string locale = entry[..separator].Trim();
                string key = entry[(separator + 1)..].Trim();
                if (locale.Length == 0 || key.Length == 0) {
                    continue;
                }

                if (!keys.TryGetValue(locale, out HashSet<string>? localeKeys)) {
                    localeKeys = new HashSet<string>(StringComparer.Ordinal);
                    keys[locale] = localeKeys;
                }

                localeKeys.Add(key);
            }
            return keys;
        }

        return keys;
    }

    static string BuildCoverageReport(
        string root,
        LocalizationCatalog catalog,
        IReadOnlyDictionary<string, LocaleStrings> extracted,
        IReadOnlyList<string> tokenReferences,
        IReadOnlyList<string> tokenFiles,
        IReadOnlyList<string> warnings,
        IReadOnlyDictionary<string, int> projectKeyCounts,
        IReadOnlyDictionary<string, int> projectBusKeyCounts,
        IReadOnlyList<string> projectOverrides) {
        var report = new StringBuilder();
        report.AppendLine("# Bus Driver i18n coverage");
        report.AppendLine($"# generated by: dotnet run --project tools/BusDriver.Smoke -- --ui-i18n-extract {Path.GetFileName(root.TrimEnd('/', '\\'))}");
        report.AppendLine($"# output: {root}");
        report.AppendLine($"# base: {GamePaths.BasePath}");
        report.AppendLine($"# locales: {catalog.LocaleCount}");
        report.AppendLine();

        report.AppendLine("## key counts");
        foreach (string locale in UiLocales.All) {
            extracted.TryGetValue(locale, out var strings);
            report.AppendLine($"{locale,-6} ui={strings?.UiKeyCount ?? 0,4} bus_stops={strings?.BusStopKeyCount ?? 0,4} " +
                              $"duplicates={strings?.DuplicateOverrides ?? 0} " +
                              $"encoding={strings?.DeclaredEncoding ?? "?"} decoded={strings?.DecodedWith ?? "?"}");
        }

        report.AppendLine();
        report.AppendLine("## project keys (i18n/_extra/<locale>.csv)");
        report.AppendLine("# project-owned strings merged over the extracted base strings (project value wins)");
        report.AppendLine("# bus stop keys (ui_bus_stop<id>) are routed into bus_stops/<locale>.csv");
        foreach (string locale in UiLocales.All) {
            projectKeyCounts.TryGetValue(locale, out int count);
            projectBusKeyCounts.TryGetValue(locale, out int busCount);
            extracted.TryGetValue(locale, out var mergedStrings);
            report.AppendLine($"{locale,-6} extra={count,3} merged_ui={(mergedStrings?.UiKeyCount ?? 0),4} " +
                              $"extra_bus_stops={busCount,3} merged_bus_stops={(mergedStrings?.BusStopKeyCount ?? 0),4}");
        }

        report.AppendLine($"overrides={projectOverrides.Count}" +
                          (projectOverrides.Count == 0 ? " (none)" : ": " + string.Join(", ", projectOverrides)));

        report.AppendLine();
        report.AppendLine("## missing keys vs en_us (ui)");
        extracted.TryGetValue(UiLocales.Default, out var enUs);
        var enUsUiKeys = new HashSet<string>(enUs?.Ui.Keys ?? Array.Empty<string>(), StringComparer.Ordinal);
        foreach (string locale in UiLocales.All) {
            if (locale == UiLocales.Default) {
                continue;
            }

            extracted.TryGetValue(locale, out var strings);
            var localeKeys = new HashSet<string>(strings?.Ui.Keys ?? Array.Empty<string>(), StringComparer.Ordinal);
            var missing = enUsUiKeys.Where(key => !localeKeys.Contains(key)).OrderBy(key => key, StringComparer.Ordinal).ToList();
            report.AppendLine($"{locale}: {missing.Count} missing");
            foreach (string key in missing) {
                report.AppendLine($"  {key}");
            }
        }

        report.AppendLine();
        report.AppendLine("## missing keys vs en_us (bus_stops)");
        var enUsBusKeys = new HashSet<string>(enUs?.BusStops.Keys ?? Array.Empty<string>(), StringComparer.Ordinal);
        foreach (string locale in UiLocales.All) {
            if (locale == UiLocales.Default) {
                continue;
            }

            extracted.TryGetValue(locale, out var strings);
            var localeKeys = new HashSet<string>(strings?.BusStops.Keys ?? Array.Empty<string>(), StringComparer.Ordinal);
            var missing = enUsBusKeys.Where(key => !localeKeys.Contains(key)).OrderBy(key => key, StringComparer.Ordinal).ToList();
            report.AppendLine($"{locale}: {missing.Count} missing");
            foreach (string key in missing) {
                report.AppendLine($"  {key}");
            }
        }

        report.AppendLine();
        report.AppendLine("## extraction warnings");
        if (warnings.Count == 0) {
            report.AppendLine("(none)");
        } else {
            foreach (string warning in warnings) {
                report.AppendLine(warning);
            }
        }

        report.AppendLine();
        report.AppendLine("## inline @@token@@ coverage (base/ui/*.sii)");
        report.AppendLine($"files={tokenFiles.Count} refs={tokenReferences.Count}");
        var resolved = new List<string>();
        var look = new List<string>();
        var missingKeys = new List<string>();
        foreach (string token in tokenReferences) {
            if (catalog.TryResolveToken(UiLocales.Default, token, out _)) {
                resolved.Add(token);
            } else if (s_lookTokens.Contains(token)) {
                look.Add(token);
            } else {
                missingKeys.Add(token);
            }
        }

        report.AppendLine($"resolved_keys={resolved.Count}: {string.Join(", ", resolved)}");
        report.AppendLine($"look_tokens={look.Count}: {string.Join(", ", look)}");
        report.AppendLine($"referenced_but_missing={missingKeys.Count}: {string.Join(", ", missingKeys)}");

        return report.ToString();
    }

    static List<string> CollectTokenReferences(out List<string> files) {
        var tokens = new SortedSet<string>(StringComparer.Ordinal);
        files = new List<string>();
        if (!baseMounted()) {
            return new List<string>();
        }

        IEnumerable<string> uiFiles;
        try {
            uiFiles = GamePaths.Vfs.EnumerateFiles("ui", "*.sii").ToList();
        } catch (Exception ex) {
            Console.Error.WriteLine($"[i18n] cannot enumerate base/ui: {ex.Message}");
            return new List<string>();
        }

        foreach (string path in uiFiles) {
            string text;
            try {
                using var stream = GamePaths.Vfs.OpenRead(path);
                using var reader = new StreamReader(stream, new UTF8Encoding(false, false), detectEncodingFromByteOrderMarks: true);
                text = reader.ReadToEnd();
            } catch (Exception ex) {
                Console.Error.WriteLine($"[i18n] cannot read {path}: {ex.Message}");
                continue;
            }

            files.Add(path);
            foreach (Match match in s_inlineTokenRef.Matches(text)) {
                tokens.Add(match.Groups[1].Value);
            }
        }

        return tokens.ToList();
    }

    // ------------------------------------------------------------------ tests

    public static int RunTests(string directory) {
        string root = Path.GetFullPath(string.IsNullOrWhiteSpace(directory) ? "i18n" : directory);
        string uiDirectory = Path.Combine(root, "ui");
        string busStopDirectory = Path.Combine(root, "bus_stops");

        int checks = 0;
        var failures = new List<string>();
        void Check(string name, bool condition, string? detail = null) {
            checks++;
            if (!condition) {
                failures.Add(detail == null ? name : $"{name}: {detail}");
            }
        }

        Console.WriteLine($"[i18n-test] directory={root}");

        // --- files: existence, UTF-8, header, parseability
        var uiTexts = new Dictionary<string, string>(StringComparer.Ordinal);
        var busTexts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string locale in UiLocales.All) {
            string uiFile = Path.Combine(uiDirectory, locale + ".csv");
            string busFile = Path.Combine(busStopDirectory, locale + ".csv");

            Check($"{locale}: ui CSV exists", File.Exists(uiFile), uiFile);
            Check($"{locale}: bus_stops CSV exists", File.Exists(busFile), busFile);

            bool uiUtf8 = I18nCsv.TryReadFile(uiFile, out string uiText, out string? uiError);
            Check($"{locale}: ui CSV is UTF-8 without BOM", uiUtf8 && !HasBom(uiFile), uiError ?? "BOM present");
            if (uiUtf8) {
                uiTexts[locale] = uiText;
                Check($"{locale}: ui CSV header", FirstLine(uiText) == I18nCsv.HeaderLine, FirstLine(uiText));
                var rows = I18nCsv.Parse(uiText);
                Check($"{locale}: ui CSV parses to rows", rows.Count > 0, $"rows={rows.Count}");
            }

            bool busUtf8 = I18nCsv.TryReadFile(busFile, out string busText, out string? busError);
            Check($"{locale}: bus_stops CSV is UTF-8 without BOM", busUtf8 && !HasBom(busFile), busError ?? "BOM present");
            if (busUtf8) {
                busTexts[locale] = busText;
                Check($"{locale}: bus_stops CSV header", FirstLine(busText) == I18nCsv.HeaderLine, FirstLine(busText));
            }
        }

        // --- catalog
        var catalog = new LocalizationCatalog();
        var warnings = new List<string>();
        foreach (var pair in uiTexts) {
            catalog.LoadCsvText(pair.Key, pair.Value, warnings);
        }

        foreach (var pair in busTexts) {
            catalog.LoadCsvText(pair.Key, pair.Value, warnings);
        }

        Check("catalog has 12 locales", catalog.LocaleCount == UiLocales.All.Count, $"count={catalog.LocaleCount}");
        Check("catalog en_us has keys", catalog.KeyCount("en_us") >= 500, $"count={catalog.KeyCount("en_us")}");

        // --- project-owned keys (i18n/_extra/<locale>.csv) must survive re-extraction
        string extraDirectory = Path.Combine(root, "_extra");
        var projectKeysByLocale = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        var projectBusKeysByLocale = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        var extraWarnings = new List<string>();
        foreach (string locale in UiLocales.All) {
            var extras = ReadExtraCsv(extraDirectory, locale, extraWarnings);
            var uiExtras = new Dictionary<string, string>(StringComparer.Ordinal);
            var busExtras = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in extras) {
                if (s_busStopKey.IsMatch(pair.Key)) {
                    busExtras[pair.Key] = pair.Value;
                } else {
                    uiExtras[pair.Key] = pair.Value;
                }
            }

            projectKeysByLocale[locale] = uiExtras;
            projectBusKeysByLocale[locale] = busExtras;
        }

        var extraEn = projectKeysByLocale["en_us"];
        var extraZh = projectKeysByLocale["zh_cn"];
        Check("_extra/en_us.csv exists", File.Exists(Path.Combine(extraDirectory, "en_us.csv")));
        Check("_extra/zh_cn.csv exists", File.Exists(Path.Combine(extraDirectory, "zh_cn.csv")));
        Check("_extra/en_us.csv has project keys", extraEn.Count > 0, $"count={extraEn.Count}");
        Check("_extra/zh_cn.csv covers every en_us project key", extraEn.Keys.All(extraZh.ContainsKey),
            $"en={extraEn.Count} zh={extraZh.Count}");
        Check("_extra parsing produced no warnings", extraWarnings.Count == 0, string.Join("; ", extraWarnings.Take(3)));

        // Every project key (any locale) must be present in the generated CSV of its own category.
        foreach (string locale in UiLocales.All) {
            if (uiTexts.TryGetValue(locale, out string localeUiText)) {
                var mergedLocale = I18nCsv.Parse(localeUiText)
                    .ToDictionary(row => row.Key, row => row.Text, StringComparer.Ordinal);
                var lost = projectKeysByLocale[locale]
                    .Where(pair => !mergedLocale.TryGetValue(pair.Key, out string text) || text != pair.Value)
                    .Select(pair => pair.Key).ToList();
                Check($"{locale}: every project ui key is merged into ui/{locale}.csv", lost.Count == 0,
                    string.Join(", ", lost.Take(5)));
            }

            if (projectBusKeysByLocale[locale].Count > 0 && busTexts.TryGetValue(locale, out string localeBusText)) {
                var mergedLocaleBus = I18nCsv.Parse(localeBusText)
                    .ToDictionary(row => row.Key, row => row.Text, StringComparer.Ordinal);
                var lost = projectBusKeysByLocale[locale]
                    .Where(pair => !mergedLocaleBus.TryGetValue(pair.Key, out string text) || text != pair.Value)
                    .Select(pair => pair.Key).ToList();
                Check($"{locale}: every project bus stop key is merged into bus_stops/{locale}.csv", lost.Count == 0,
                    string.Join(", ", lost.Take(5)));
            }
        }

        Check("project key ui_language resolves through catalog", catalog.TryGet("en_us", "ui_language", out string enLanguage) &&
              enLanguage == extraEn.GetValueOrDefault("ui_language"), enLanguage);

        // --- expected key counts (ui and bus stop extracted independently with a PowerShell parse;
        // project-owned keys from _extra are added on top of the retail base counts)
        // A project key may override an existing base key instead of adding a new one; the extract
        // report records those collisions, so subtract them from the expected merged count.
        Dictionary<string, HashSet<string>> overriddenProjectKeys =
            ReadProjectOverrides(Path.Combine(root, "_reports", "coverage.txt"));
        foreach (string locale in UiLocales.All) {
            HashSet<string> overridden = overriddenProjectKeys.GetValueOrDefault(locale) ??
                                         new HashSet<string>(StringComparer.Ordinal);
            int overriddenUi = overridden.Count(key => !s_busStopKey.IsMatch(key));
            int overriddenBus = overridden.Count(key => s_busStopKey.IsMatch(key));
            int expectedUi = s_expectedUiKeys[locale] + projectKeysByLocale[locale].Count - overriddenUi;
            int actualUi = CountKeys(uiTexts, locale);
            Check($"{locale}: ui key count = {expectedUi}", actualUi == expectedUi, $"actual={actualUi}");

            int expectedBus = s_expectedBusStopKeys[locale] + projectBusKeysByLocale[locale].Count - overriddenBus;
            int actualBus = CountKeys(busTexts, locale);
            Check($"{locale}: bus_stops key count = {expectedBus}", actualBus == expectedBus, $"actual={actualBus}");
        }

        // --- M5: full coverage - every locale owns every en_us ui key and bus stop key
        var enUsUiRows = ParseRows(uiTexts, UiLocales.Default);
        var enUsBusRows = ParseRows(busTexts, UiLocales.Default);
        foreach (string locale in UiLocales.All) {
            if (locale == UiLocales.Default) {
                continue;
            }

            var localeUiRows = ParseRows(uiTexts, locale);
            var missingUi = enUsUiRows.Keys.Where(key => !localeUiRows.ContainsKey(key))
                .OrderBy(key => key, StringComparer.Ordinal).ToList();
            Check($"{locale}: 0 missing ui keys vs en_us", missingUi.Count == 0,
                $"{missingUi.Count} missing: {string.Join(", ", missingUi.Take(5))}");

            var localeBusRows = ParseRows(busTexts, locale);
            var missingBus = enUsBusRows.Keys.Where(key => !localeBusRows.ContainsKey(key))
                .OrderBy(key => key, StringComparer.Ordinal).ToList();
            Check($"{locale}: 0 missing bus stop keys vs en_us", missingBus.Count == 0,
                $"{missingBus.Count} missing: {string.Join(", ", missingBus.Take(5))}");
            Console.WriteLine($"[i18n-test] {locale}: missing ui={missingUi.Count} " +
                              $"bus_stops={missingBus.Count} (ui={localeUiRows.Count} bus={localeBusRows.Count} keys)");
        }

        // --- placeholder parity and legacy %N leftovers
        var enUsPlaceholders = PlaceholderSets(uiTexts, "en_us");
        foreach (string locale in UiLocales.All) {
            if (locale == UiLocales.Default) {
                continue;
            }

            var localePlaceholders = PlaceholderSets(uiTexts, locale);
            bool parity = localePlaceholders.All(pair =>
                !enUsPlaceholders.TryGetValue(pair.Key, out var expected) || expected.SetEquals(pair.Value));
            Check($"{locale}: {{N}} placeholder sets match en_us", parity,
                $"{localePlaceholders.Count} keys checked");

            bool legacy = uiTexts.TryGetValue(locale, out string text) && HasLegacyPlaceholder(text);
            Check($"{locale}: no %N placeholders left", !legacy);
        }

        // ui_open_door_suffix is intentionally "" in 11 locales (the options menu pastes the
        // door suffix together at runtime); zh_cn instead ships the junk debug key ssssppp empty.
        var allowedEmptyKeys = new HashSet<string>(StringComparer.Ordinal) { "ui_open_door_suffix", "ssssppp" };
        var emptyKeys = new HashSet<string>(StringComparer.Ordinal);
        int emptyValues = 0;
        foreach (var pair in uiTexts) {
            foreach (var row in I18nCsv.Parse(pair.Value)) {
                if (row.Text.Length != 0) {
                    continue;
                }

                emptyValues++;
                emptyKeys.Add(row.Key);
            }
        }

        Check("only intentional empty UI values", emptyKeys.All(allowedEmptyKeys.Contains) && emptyValues <= 12,
            $"empty={emptyValues} keys={string.Join(",", emptyKeys)}");

        // --- language sanity (decode proof for legacy encodings)
        string zhQuit = catalog.Get("zh_cn", "ui_quit");
        Check("zh_cn ui_quit decodes to Chinese text", ContainsCjk(zhQuit) && !zhQuit.Contains("<font", StringComparison.Ordinal), $"'{zhQuit}'");
        Check("de_de contains non-ASCII text", uiTexts.TryGetValue("de_de", out string deText) && deText.Any(ch => ch > 0x7F));
        Check("ru_ru contains Cyrillic text", uiTexts.TryGetValue("ru_ru", out string ruText) &&
              ruText.Any(ch => ch >= '\u0400' && ch <= '\u04FF'));
        Check("zh_cn contains CJK text", uiTexts.TryGetValue("zh_cn", out string zhText) &&
              zhText.Any(ch => ch >= '\u4E00' && ch <= '\u9FFF'));

        // --- lookup and fallback chain
        Check("exact locale lookup", catalog.TryGet("en_us", "ui_back", out string enBack) && enBack.Length != 0, enBack);
        Check("missing key falls back to en_us", catalog.Get("cs_cz", "__i18n_missing_key__", null) == "__i18n_missing_key__");
        Check("fallback text used when key missing", catalog.Get("cs_cz", "__i18n_missing_key__", "FB") == "FB");
        Check("unknown locale falls back to en_us", catalog.Get("xx_yy", "ui_back") == catalog.Get("en_us", "ui_back"));

        // --- inline @@token@@ resolution
        string resolved = catalog.ResolveInlineTokens("en_us", "a @@ui_back@@ b");
        Check("@@token@@ exact match resolved", resolved == $"a {enBack} b", resolved);
        string caseInsensitive = catalog.ResolveInlineTokens("en_us", "@@UI_BACK@@");
        Check("@@token@@ case-insensitive match resolved", caseInsensitive == enBack, caseInsensitive);
        Check("unknown @@token@@ preserved", catalog.ResolveInlineTokens("en_us", "x @@no_such_token@@ y") == "x @@no_such_token@@ y");
        Check("plain text untouched by token resolver", catalog.ResolveInlineTokens("en_us", "no tokens") == "no tokens");
        Check("locale-specific token resolution", catalog.ResolveInlineTokens("zh_cn", "@@ui_back@@") == catalog.Get("zh_cn", "ui_back"));

        // --- CSV round-trip
        var probeRows = new List<I18nCsvRow> {
            new("ui_test_comma", "a,b"),
            new("ui_test_quote", "say \"hi\""),
            new("ui_test_newline", "line1\nline2"),
            new("ui_test_unicode", "中文 Ünïcode"),
            new("ui_test_spaces", "  padded  "),
        };
        string formatted = I18nCsv.Format(probeRows);
        var reparsed = I18nCsv.Parse(formatted);
        var reparsedByKey = reparsed.ToDictionary(row => row.Key, row => row.Text, StringComparer.Ordinal);
        Check("CSV round-trip preserves every row",
            probeRows.All(row => reparsedByKey.TryGetValue(row.Key, out string text) && text == row.Text));
        Check("CSV writer emits key,text header", formatted.StartsWith(I18nCsv.HeaderLine + "\n", StringComparison.Ordinal));
        Check("CSV writer sorts keys ordinally",
            reparsed.Select(row => row.Key).SequenceEqual(reparsed.Select(row => row.Key).OrderBy(key => key, StringComparer.Ordinal)));

        string reportDirectory = Path.Combine(root, "_reports");
        Directory.CreateDirectory(reportDirectory);
        string invalidUtf8 = Path.Combine(reportDirectory, "_tmp_invalid_utf8.csv");
        File.WriteAllBytes(invalidUtf8, new byte[] { 0x6B, 0x65, 0x79, 0x2C, 0x74, 0x65, 0x78, 0x74, 0x0A, 0x61, 0x2C, 0xFF, 0xFE, 0x0A });
        Check("invalid UTF-8 rejected by strict reader",
            !I18nCsv.TryReadFile(invalidUtf8, out _, out string? invalidError) && invalidError == "not valid UTF-8", invalidError);
        File.Delete(invalidUtf8);

        string bomFile = Path.Combine(reportDirectory, "_tmp_bom.csv");
        File.WriteAllBytes(bomFile, new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("key,text\nui_x,y\n")).ToArray());
        bool bomParsed = I18nCsv.TryReadFile(bomFile, out string bomText, out _) && I18nCsv.HasUtf8Bom(File.ReadAllBytes(bomFile));
        Check("BOM tolerated on read (but not written)", bomParsed && I18nCsv.Parse(bomText).Count == 1);
        File.Delete(bomFile);

        // --- UiLocales
        Check("UiLocales.All has 12 entries", UiLocales.All.Count == 12, $"count={UiLocales.All.Count}");
        Check("UiLocales en_us first", UiLocales.All[0] == UiLocales.Default);
        Check("UiLocales.IsSupported accepts all 12", UiLocales.All.All(UiLocales.IsSupported));
        Check("UiLocales.DisplayName covers all 12", UiLocales.All.All(locale => UiLocales.DisplayName(locale).Length > 0));
        Check("UiLocales.ToGodotLocale(zh_cn) = zh_CN", UiLocales.ToGodotLocale("zh_cn") == "zh_CN");

        // --- pseudo-localization (BUSDRIVER_UI_PSEUDO=1 in L10n; engine-free core transform here)
        const string pseudoSource = "Main menu — 主菜单 {0}";
        string pseudo = PseudoLocalizer.Transform(pseudoSource);
        Check("pseudo localization is bracketed",
            pseudo.StartsWith(PseudoLocalizer.OpenMarker, StringComparison.Ordinal) &&
            pseudo.EndsWith(PseudoLocalizer.CloseMarker, StringComparison.Ordinal), pseudo);
        Check("pseudo localization accents ASCII letters",
            !pseudo.Contains("Main menu", StringComparison.Ordinal) && pseudo.Any(ch => ch > 0x7F), pseudo);
        Check("pseudo localization expands ~1.35x",
            pseudo.Length >= pseudoSource.Length * 1.2 && pseudo.Length <= pseudoSource.Length * 1.8,
            $"{pseudoSource.Length} -> {pseudo.Length}");
        Check("pseudo localization keeps {N} placeholders intact",
            PseudoLocalizer.Transform("Score: {0}%").Contains("{0}", StringComparison.Ordinal));
        Check("pseudo localization keeps @@token@@ references intact",
            PseudoLocalizer.Transform("@@ui_back@@").Contains("@@ui_back@@", StringComparison.Ordinal));
        string pseudoCjk = PseudoLocalizer.Transform("主菜单");
        Check("pseudo localization brackets and repeats CJK",
            pseudoCjk.StartsWith(PseudoLocalizer.OpenMarker, StringComparison.Ordinal) &&
            pseudoCjk.EndsWith(PseudoLocalizer.CloseMarker, StringComparison.Ordinal) &&
            pseudoCjk.Length > "主菜单".Length, pseudoCjk);
        Check("pseudo localization leaves empty strings empty", PseudoLocalizer.Transform("").Length == 0);
        Check("pseudo localization keeps digits and punctuation", PseudoLocalizer.Transform("12:30").Contains("12:30", StringComparison.Ordinal));
        Console.WriteLine($"[i18n-test] pseudo sample: {pseudo}");

        // --- M5 debrief keys (7 project-owned keys with runtime placeholders)
        string[] debriefKeys = {
            "ui_debrief_passengers", "ui_debrief_punctuality", "ui_debrief_driving_bonus",
            "ui_debrief_driving_penalty", "ui_debrief_total", "ui_debrief_energy",
            "ui_debrief_energy_soc",
        };
        var missingDebrief = debriefKeys.Where(key => !enUsUiRows.ContainsKey(key)).ToList();
        Check("7 ui_debrief_* keys present in en_us", missingDebrief.Count == 0, string.Join(", ", missingDebrief));
        var zhUiRows = ParseRows(uiTexts, "zh_cn");
        Check("ui_debrief_punctuality zh has {0}-{1} and CJK",
            zhUiRows.TryGetValue("ui_debrief_punctuality", out string zhPunctuality) &&
            PlaceholderIndices(zhPunctuality).SetEquals(new[] { "0", "1" }) && ContainsCjk(zhPunctuality), zhPunctuality);
        Check("ui_debrief_passengers en_us placeholder set {0}-{1}",
            enUsUiRows.TryGetValue("ui_debrief_passengers", out string enPassengers) &&
            PlaceholderIndices(enPassengers).SetEquals(new[] { "0", "1" }), enPassengers);
        Check("ui_debrief_energy_soc placeholder set {0}-{3}",
            zhUiRows.TryGetValue("ui_debrief_energy_soc", out string zhSoc) &&
            PlaceholderIndices(zhSoc).SetEquals(new[] { "0", "1", "2", "3" }), zhSoc);
        Check("ui_debrief_energy placeholder set {0}-{2}",
            enUsUiRows.TryGetValue("ui_debrief_energy", out string enEnergy) &&
            PlaceholderIndices(enEnergy).SetEquals(new[] { "0", "1", "2" }), enEnergy);

        // --- validator
        List<string> tokenRefs = new();
        bool baseAvailable = false;
        try {
            GamePaths.MountGameData();
            baseAvailable = GamePaths.ValidateBase(out _);
            if (baseAvailable) {
                tokenRefs = CollectTokenReferences(out _);
            }
        } catch (Exception ex) {
            Console.WriteLine($"[i18n-test] base not mounted, skipping token checks: {ex.Message}");
        }

        var report = I18nValidator.ValidateDirectory(root, baseAvailable ? tokenRefs : null);
        Check("validator: no errors", !report.HasErrors,
            string.Join("; ", report.Issues.Where(issue => issue.Severity == I18nIssueSeverity.Error).Take(5)));
        Check("validator: 12 ui files", report.UiFileCount == 12, $"count={report.UiFileCount}");
        Check("validator: 12 bus_stops files", report.BusStopFileCount == 12, $"count={report.BusStopFileCount}");
        if (baseAvailable) {
            Check("base/ui token references found", tokenRefs.Count >= 40, $"refs={tokenRefs.Count}");
            // The shipped base/ui/*.sii reference keys that the retail local.def files never
            // define (options-menu labels). ui_language is now provided by i18n/_extra; the
            // remaining 7 are real coverage gaps, not causes for failure: any *new* unresolved
            // token still fails this check.
            var knownBaseGaps = new HashSet<string>(StringComparer.Ordinal) {
                "ui_clock", "ui_language_name", "ui_menu_color",
                "ui_nav_map", "ui_speedomu", "ui_transmission", "ui_view_dist",
            };
            Check("base/ui @@token@@ references resolve or are known base gaps",
                report.UnresolvedTokenReferences.All(knownBaseGaps.Contains),
                string.Join(", ", report.UnresolvedTokenReferences.Where(token => !knownBaseGaps.Contains(token))));
        } else {
            Console.WriteLine("[i18n-test] note: base data unavailable, validator ran without token references");
        }

        Console.WriteLine($"[i18n-test] validator: errors={report.ErrorCount} warnings={report.WarningCount} " +
                          $"ui_files={report.UiFileCount} bus_files={report.BusStopFileCount} " +
                          $"unresolved_tokens={report.UnresolvedTokenReferences.Count}");
        if (report.WarningCount != 0) {
            Console.WriteLine($"[i18n-test] warnings (first 5): {string.Join(" | ", report.Issues.Where(issue => issue.Severity == I18nIssueSeverity.Warning).Take(5).Select(issue => issue.ToString()))}");
        }

        if (failures.Count == 0) {
            Console.WriteLine($"I18nTest PASS ({checks} checks)");
            return 0;
        }

        Console.Error.WriteLine($"I18nTest FAIL: {failures.Count} of {checks} checks failed");
        foreach (string failure in failures.Take(40)) {
            Console.Error.WriteLine($"[i18n-test] FAIL {failure}");
        }

        if (failures.Count > 40) {
            Console.Error.WriteLine($"[i18n-test] … {failures.Count - 40} more failures");
        }

        return 1;
    }

    static bool HasBom(string path) {
        try {
            return File.Exists(path) && I18nCsv.HasUtf8Bom(File.ReadAllBytes(path));
        } catch {
            return false;
        }
    }

    static string FirstLine(string text) {
        int index = text.IndexOf('\n');
        return (index < 0 ? text : text[..index]).TrimEnd('\r');
    }

    static int CountKeys(IReadOnlyDictionary<string, string> texts, string locale) {
        return texts.TryGetValue(locale, out string text) ? I18nCsv.Parse(text).Count : -1;
    }

    static Dictionary<string, string> ParseRows(IReadOnlyDictionary<string, string> texts, string locale) {
        var rows = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!texts.TryGetValue(locale, out string text)) {
            return rows;
        }

        foreach (var row in I18nCsv.Parse(text)) {
            rows[row.Key] = row.Text;
        }

        return rows;
    }

    static HashSet<string> PlaceholderIndices(string text) {
        var indices = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in s_placeholder.Matches(text)) {
            indices.Add(match.Groups[1].Value);
        }

        return indices;
    }

    static Dictionary<string, HashSet<string>> PlaceholderSets(IReadOnlyDictionary<string, string> texts, string locale) {
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        if (!texts.TryGetValue(locale, out string text)) {
            return result;
        }

        foreach (var row in I18nCsv.Parse(text)) {
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match match in s_placeholder.Matches(row.Text)) {
                set.Add(match.Groups[1].Value);
            }

            result[row.Key] = set;
        }

        return result;
    }

    static bool HasLegacyPlaceholder(string text) {
        foreach (var row in I18nCsv.Parse(text)) {
            if (s_legacyPlaceholder.IsMatch(row.Text)) {
                return true;
            }
        }

        return false;
    }

    static bool ContainsCjk(string? text) {
        if (string.IsNullOrEmpty(text)) {
            return false;
        }

        foreach (char ch in text) {
            if (ch >= '\u4E00' && ch <= '\u9FFF') {
                return true;
            }
        }

        return false;
    }
}
