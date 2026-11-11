using System;
using System.Collections.Generic;
using System.IO;
using BusDriver.Core.I18n;
using Godot;

namespace BusDriver;

/// <summary>
/// Godot autoload for user-interface localization (M0 i18n).
///
/// <para><b>Data.</b> Reads <c>res://i18n/ui/&lt;locale&gt;.csv</c> (required) and
/// <c>res://i18n/bus_stops/&lt;locale&gt;.csv</c> (optional) into the engine-independent
/// <see cref="LocalizationCatalog"/>, then mirrors every locale into a Godot
/// <see cref="Translation"/> so <see cref="TranslationServer"/> and
/// <c>tr()</c> in scenes keep working. The CSVs are products of
/// <c>dotnet run --project tools/BusDriver.Smoke -- --ui-i18n-extract i18n</c>.</para>
///
/// <para><b>Lookup.</b> <see cref="BusDriver.UI.UiL10n"/> is the null-safe consumer façade:
/// it reaches this node through <see cref="Instance"/> and falls back to English literals when
/// the autoload is missing or not <see cref="Ready"/>. The current locale comes from the
/// <c>g_lang</c> cvar (default <c>en_us</c>); <see cref="SetLocale"/> writes it back through
/// <see cref="DebugConsole"/> and raises <see cref="LocaleChanged"/>.</para>
///
/// <para><b>Missing data.</b> When <c>i18n/</c> is absent <see cref="Ready"/> stays false and
/// every lookup falls back to <c>en_us</c>/the caller fallback/the key; nothing throws.</para>
/// </summary>
public sealed partial class L10n : Node {
    /// <summary>Resource directory of the per-locale UI CSVs.</summary>
    public const string DataRootDefault = "res://i18n";

    /// <summary>Resource directory of the per-locale UI CSVs.</summary>
    public const string UiCsvDirectory = DataRootDefault + "/ui";

    /// <summary>Resource directory of the per-locale bus stop CSVs (optional, extracted from the base data).</summary>
    public const string BusStopCsvDirectory = DataRootDefault + "/bus_stops";

    /// <summary>Console cvar holding the selected language (<c>g_lang</c>, original game variable).</summary>
    public const string LocaleCvar = "g_lang";

    /// <summary>Environment variable overriding the localization directory (absolute path; optional).</summary>
    public const string DataRootOverrideVariable = "BUS_DRIVER_I18N";

    /// <summary>Environment variable enabling pseudo-localization (<c>BUSDRIVER_UI_PSEUDO=1</c>, dev-only).</summary>
    public const string PseudoLocalizationVariable = "BUSDRIVER_UI_PSEUDO";

    /// <summary>Directory the CSVs were actually loaded from (<see cref="DataRootDefault"/> unless overridden).</summary>
    public static string DataRoot { get; private set; } = DataRootDefault;

    /// <summary>
    /// True when <c>BUSDRIVER_UI_PSEUDO=1</c> was set at startup; <see cref="Tr"/> and
    /// <see cref="ResolveInlineTokens"/> then return pseudo-localized text. Never persisted to the
    /// <c>g_lang</c> cvar and off by default.
    /// </summary>
    public static bool PseudoLocalizationEnabled { get; private set; }

    static readonly LocalizationCatalog s_catalog = new();
    static readonly List<Translation> s_translations = new();
    static string s_locale = UiLocales.Default;

    /// <summary>The running autoload singleton (null before <c>_EnterTree</c> / after <c>_ExitTree</c>).</summary>
    public static L10n? Instance { get; private set; }

    /// <summary>
    /// True once the CSV catalog is loaded and at least <c>en_us</c> has keys. Intentionally hides
    /// <see cref="Node.Ready"/> (the Godot <c>ready</c> signal) for the UI consumer contract.
    /// </summary>
    public new bool Ready { get; private set; }

    /// <summary>Current UI locale id (<c>en_us</c>, <c>zh_cn</c>, …).</summary>
    public string Locale => s_locale;

    /// <summary>The 12 shipped locales, <c>en_us</c> first (language menu order).</summary>
    public IReadOnlyList<string> SupportedLocales => UiLocales.All;

    /// <summary>The loaded catalog (exposed for tools/tests; may be empty when data is missing).</summary>
    public static LocalizationCatalog Catalog => s_catalog;

    /// <summary>Raised after the locale actually changed (not raised during startup restore).</summary>
    public event Action? LocaleChanged;

    public override void _EnterTree() {
        Instance ??= this;
    }

    public override void _ExitTree() {
        ClearTranslations();
        Ready = false;
        if (ReferenceEquals(Instance, this)) {
            Instance = null;
        }
    }

    public override void _Ready() {
        Instance = this;
        PseudoLocalizationEnabled = ReadPseudoLocalizationFlag();

        var warnings = new List<string>();
        DataRoot = ResolveDataRoot(out string? dataRootWarning);
        if (dataRootWarning != null) {
            warnings.Add(dataRootWarning);
        }

        bool uiDirectoryLoaded = LoadCsvDirectory(DataRoot + "/ui", required: true, warnings);
        LoadCsvDirectory(DataRoot + "/bus_stops", required: false, warnings);
        foreach (var warning in warnings) {
            GD.PushWarning($"[L10n] {warning}");
        }

        if (!uiDirectoryLoaded || s_catalog.KeyCount(UiLocales.Default) == 0) {
            Ready = false;
            s_locale = UiLocales.Default;
            GD.PushWarning("[L10n] no localization data under res://i18n; Tr() falls back to the key.");
            return;
        }

        Ready = true;
        BuildTranslations();

        string configured = ReadConfiguredLocale() ?? UiLocales.Default;
        ApplyLocale(configured, persist: false, notify: false);
        GD.Print($"[L10n] data={DataRoot} locales={s_catalog.LocaleCount} " +
                 $"en_us_keys={s_catalog.KeyCount(UiLocales.Default)} locale={s_locale} " +
                 $"pseudo={(PseudoLocalizationEnabled ? "on" : "off")}");
    }

    /// <summary>
    /// Resolves the localization directory: <c>BUS_DRIVER_I18N</c> (absolute path) when it exists,
    /// otherwise the project's <c>res://i18n</c>. Dev-only escape hatch so translators can point
    /// the game at a working copy; no VFS mount is involved.
    /// </summary>
    static string ResolveDataRoot(out string? warning) {
        warning = null;
        string dataRoot = DataRootDefault;
        string? overrideRoot = null;
        try {
            overrideRoot = System.Environment.GetEnvironmentVariable(DataRootOverrideVariable);
        } catch (Exception ex) {
            warning = $"cannot read {DataRootOverrideVariable}: {ex.Message}";
            return dataRoot;
        }

        if (string.IsNullOrWhiteSpace(overrideRoot)) {
            return dataRoot;
        }

        string normalized = overrideRoot.Trim().Replace('\\', '/').TrimEnd('/');
        if (normalized.Length != 0 && DirAccess.DirExistsAbsolute(normalized)) {
            return normalized;
        }

        warning = $"{DataRootOverrideVariable}='{overrideRoot}' is not a directory; using {dataRoot}";
        return dataRoot;
    }

    /// <summary>
    /// Resolves a localization key with the chain <c>current locale → en_us → fallback → key</c>.
    /// Returns <paramref name="fallback"/> (then the key) while the catalog is unavailable.
    /// With <c>BUSDRIVER_UI_PSEUDO=1</c> the result is pseudo-localized.
    /// </summary>
    public string Tr(string key, string? fallback = null) {
        return PseudoLocalizationEnabled
            ? PseudoLocalizer.Transform(s_catalog.Get(s_locale, key, fallback))
            : s_catalog.Get(s_locale, key, fallback);
    }

    /// <summary>
    /// Resolves a bus stop name from the bus-stop catalog (<c>ui_bus_stop&lt;stopId&gt;</c>, with a
    /// zero-padded two-digit retry for ids &lt; 100 because the retail data ships both forms).
    /// Falls back to <paramref name="fallback"/> (then the generated key).
    /// </summary>
    public string TrBusStop(uint stopId, string? fallback = null) {
        string key = "ui_bus_stop" + stopId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string? text = TryResolveBusStop(key);
        if (text == null && stopId < 100) {
            string paddedKey = "ui_bus_stop" + stopId.ToString("00", System.Globalization.CultureInfo.InvariantCulture);
            text = TryResolveBusStop(paddedKey);
        }

        text ??= fallback ?? key;
        return PseudoLocalizationEnabled ? PseudoLocalizer.Transform(text) : text;
    }

    static string? TryResolveBusStop(string key) {
        if (s_catalog.TryGet(s_locale, key, out string text) && text.Length != 0) {
            return text;
        }

        if (s_catalog.TryGet(UiLocales.Default, key, out text) && text.Length != 0) {
            return text;
        }

        return null;
    }

    /// <summary>
    /// Resolves <c>@@token@@</c> references inside data-driven strings (mission names, bus stop
    /// names, route briefings). Exact match wins over case-insensitive; unknown tokens are kept.
    /// With <c>BUSDRIVER_UI_PSEUDO=1</c> the resolved text is pseudo-localized.
    /// </summary>
    public string ResolveInlineTokens(string raw) {
        string resolved = s_catalog.ResolveInlineTokens(s_locale, raw);
        return PseudoLocalizationEnabled ? PseudoLocalizer.Transform(resolved) : resolved;
    }

    /// <summary>Reads <c>BUSDRIVER_UI_PSEUDO</c>; accepts <c>1</c>/<c>true</c>/<c>yes</c>.</summary>
    static bool ReadPseudoLocalizationFlag() {
        try {
            string? value = System.Environment.GetEnvironmentVariable(PseudoLocalizationVariable);
            if (string.IsNullOrWhiteSpace(value)) {
                return false;
            }

            value = value.Trim();
            return value == "1" ||
                   value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                   value.Equals("yes", StringComparison.OrdinalIgnoreCase);
        } catch (Exception ex) {
            GD.PushWarning($"[L10n] cannot read {PseudoLocalizationVariable}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Switches the UI language: updates <see cref="TranslationServer"/>, writes the <c>g_lang</c>
    /// cvar, saves the console config and raises <see cref="LocaleChanged"/>. Unknown locale ids
    /// fall back to <c>en_us</c>.
    /// </summary>
    public void SetLocale(string locale) {
        ApplyLocale(locale, persist: true, notify: true);
    }

    /// <summary>Like <see cref="SetLocale"/> but rejects unsupported ids instead of falling back.</summary>
    public bool TrySetLocale(string? locale) {
        string normalized = UiLocales.Normalize(locale);
        if (!UiLocales.IsSupported(normalized)) {
            GD.PushWarning($"[L10n] unsupported locale '{locale ?? "<null>"}'");
            return false;
        }

        ApplyLocale(normalized, persist: true, notify: true);
        return true;
    }

    void ApplyLocale(string? locale, bool persist, bool notify) {
        string normalized = UiLocales.Normalize(locale);
        if (!UiLocales.IsSupported(normalized)) {
            normalized = UiLocales.Default;
        }

        s_locale = normalized;
        try {
            TranslationServer.SetLocale(UiLocales.ToGodotLocale(normalized));
        } catch (Exception ex) {
            GD.PushWarning($"[L10n] cannot apply Godot locale '{normalized}': {ex.Message}");
        }

        if (persist) {
            WriteConfiguredLocale(normalized);
        }

        if (notify) {
            LocaleChanged?.Invoke();
        }
    }

    /// <summary>Loads every <c>&lt;locale&gt;.csv</c> below a <c>res://</c> directory into the catalog.</summary>
    static bool LoadCsvDirectory(string directory, bool required, ICollection<string> warnings) {
        if (!DirAccess.DirExistsAbsolute(directory)) {
            warnings.Add($"directory not found: {directory}");
            return !required;
        }

        string[] files;
        try {
            files = DirAccess.GetFilesAt(directory);
        } catch (Exception ex) {
            warnings.Add($"cannot list {directory}: {ex.Message}");
            return false;
        }

        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        bool ok = true;
        foreach (string fileName in files) {
            if (!fileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)) {
                continue;
            }

            string locale = UiLocales.Normalize(Path.GetFileNameWithoutExtension(fileName));
            if (locale.Length == 0) {
                continue;
            }

            if (!UiLocales.IsSupported(locale)) {
                warnings.Add($"skipped unsupported locale file: {fileName}");
                continue;
            }

            string path = $"{directory}/{fileName}";
            using var file = Godot.FileAccess.Open(path, Godot.FileAccess.ModeFlags.Read);
            if (file == null) {
                warnings.Add($"cannot open {path}");
                ok = false;
                continue;
            }

            int keyCount = s_catalog.LoadCsvText(locale, file.GetAsText(), warnings);
            if (keyCount == 0) {
                warnings.Add($"{fileName}: no keys parsed");
            }
        }

        return ok;
    }

    /// <summary>Mirrors the catalog into Godot <see cref="Translation"/> resources.</summary>
    static void BuildTranslations() {
        ClearTranslations();
        foreach (string locale in UiLocales.All) {
            var entries = s_catalog.Entries(locale);
            if (entries.Count == 0) {
                continue;
            }

            var translation = new Translation { Locale = UiLocales.ToGodotLocale(locale) };
            foreach (var pair in entries) {
                translation.AddMessage(pair.Key, pair.Value);
            }

            TranslationServer.AddTranslation(translation);
            s_translations.Add(translation);
        }
    }

    static void ClearTranslations() {
        foreach (var translation in s_translations) {
            if (GodotObject.IsInstanceValid(translation)) {
                TranslationServer.RemoveTranslation(translation);
            }
        }

        s_translations.Clear();
    }

    static string? ReadConfiguredLocale() {
        try {
            var session = DebugConsole.Instance?.Session;
            if (session == null) {
                return null;
            }

            string value = session.Cvars.GetString(LocaleCvar);
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        } catch (Exception ex) {
            GD.PushWarning($"[L10n] cannot read {LocaleCvar}: {ex.Message}");
            return null;
        }
    }

    static void WriteConfiguredLocale(string locale) {
        try {
            var session = DebugConsole.Instance?.Session;
            if (session == null) {
                return;
            }

            if (!session.Cvars.SetString(LocaleCvar, locale, out string error)) {
                GD.PushWarning($"[L10n] cannot set {LocaleCvar}: {error}");
                return;
            }

            if (!session.SaveConfig()) {
                GD.PushWarning($"[L10n] cannot save config for {LocaleCvar}={locale}");
            }
        } catch (Exception ex) {
            GD.PushWarning($"[L10n] cannot write {LocaleCvar}: {ex.Message}");
        }
    }
}
