using System;
using System.Collections.Generic;
using Godot;

namespace BusDriver.UI;

/// <summary>
/// Null-safe façade over the <see cref="BusDriver.L10n"/> autoload (docs/ui-development-plan.md §6,
/// M0). The UI must be able to boot before localization is ready (and even in a build where the
/// autoload is missing), so every member here tolerates a missing/unready instance and falls back to
/// the English literal the caller passes in.
///
/// <para>Contract of the autoload (owned by the i18n task, src/autoload/L10n.cs):
/// <c>static L10n? Instance</c>, <c>bool Ready</c>, <c>string Locale</c>,
/// <c>IReadOnlyList&lt;string&gt; SupportedLocales</c>,
/// <c>string Tr(string key, string? fallback = null)</c>,
/// <c>string ResolveInlineTokens(string raw)</c>, <c>void SetLocale(string locale)</c>,
/// <c>bool TrySetLocale(string? locale)</c>, <c>event Action LocaleChanged</c>.</para>
/// </summary>
public static class UiL10n {
    /// <summary>True when the L10n autoload exists and finished loading its catalogs.</summary>
    public static bool Ready => L10n.Instance?.Ready == true;

    /// <summary>Active locale code, or an empty string when localization is not ready.</summary>
    public static string Locale => L10n.Instance?.Locale ?? string.Empty;

    /// <summary>Supported locale codes, or an empty list when localization is not ready.</summary>
    public static IReadOnlyList<string> SupportedLocales =>
        L10n.Instance?.SupportedLocales ?? Array.Empty<string>();

    /// <summary>
    /// Translates <paramref name="key"/>, returning <paramref name="fallback"/> (then the key itself)
    /// when the autoload is missing, not ready, or has no entry. Inline <c>@@token@@</c> resolution
    /// from the autoload is applied when available.
    /// </summary>
    public static string Tr(string key, string? fallback = null) {
        if (string.IsNullOrEmpty(key)) {
            return fallback ?? string.Empty;
        }

        L10n? l10n = L10n.Instance;
        if (l10n != null) {
            try {
                string formatted = l10n.Tr(key, fallback);
                if (!string.IsNullOrEmpty(formatted)) {
                    return formatted;
                }
            } catch (Exception e) {
                GD.PushWarning($"[ui] UiL10n.Tr('{key}') failed: {e.Message}");
            }
        }

        string text = string.IsNullOrEmpty(fallback) ? key : fallback!;
        return ResolveInlineTokens(text);
    }

    /// <summary>Resolves original game-data inline tokens (e.g. <c>@@company@@</c>) when possible.</summary>
    public static string ResolveInlineTokens(string raw) {
        if (string.IsNullOrEmpty(raw)) {
            return raw ?? string.Empty;
        }
        L10n? l10n = L10n.Instance;
        if (l10n == null) {
            return raw;
        }
        try {
            string resolved = l10n.ResolveInlineTokens(raw);
            return string.IsNullOrEmpty(resolved) ? raw : resolved;
        } catch (Exception e) {
            GD.PushWarning($"[ui] UiL10n.ResolveInlineTokens failed: {e.Message}");
            return raw;
        }
    }

    /// <summary>Switches locale if the autoload is ready; returns true when the call was forwarded.</summary>
    public static bool SetLocale(string locale) {
        L10n? l10n = L10n.Instance;
        if (l10n == null || !l10n.Ready || string.IsNullOrEmpty(locale)) {
            return false;
        }
        try {
            return l10n.TrySetLocale(locale);
        } catch (Exception e) {
            GD.PushWarning($"[ui] UiL10n.SetLocale('{locale}') failed: {e.Message}");
            return false;
        }
    }

    /// <summary>Subscribes to locale changes; no-op when the autoload is absent. Pair with <see cref="RemoveListener"/>.</summary>
    public static void AddListener(Action handler) {
        L10n? l10n = L10n.Instance;
        if (l10n == null || handler == null) {
            return;
        }
        try {
            l10n.LocaleChanged += handler;
        } catch (Exception e) {
            GD.PushWarning($"[ui] UiL10n.AddListener failed: {e.Message}");
        }
    }

    /// <summary>Unsubscribes a handler previously added with <see cref="AddListener"/>.</summary>
    public static void RemoveListener(Action handler) {
        L10n? l10n = L10n.Instance;
        if (l10n == null || handler == null) {
            return;
        }
        try {
            l10n.LocaleChanged -= handler;
        } catch (Exception e) {
            GD.PushWarning($"[ui] UiL10n.RemoveListener failed: {e.Message}");
        }
    }
}
