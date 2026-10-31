using System;
using System.IO;
using System.Text;
using BusDriver.Core;
using BusDriver.Core.Vehicle.Powertrain;
using BusDriver.Core.Vehicle.Transmission;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Loads the physical transmission catalog (<c>config/transmission/catalog.json</c>) through the VFS
/// and resolves the definition for a vehicle. Follows the same failure policy as
/// <see cref="PowertrainProfileCatalogLoader"/>: a missing catalog is normal (legacy vehicles keep
/// their migration path), an invalid catalog is a loud error, and an unsupported combination is
/// reported instead of silently falling back to another mechanism.
/// </summary>
public static class TransmissionCatalogLoader {
    public const string CatalogPath = "transmission/catalog.json";
    const string LogPrefix = "[TransmissionCatalog]";

    static TransmissionCatalog? _catalog;
    static bool _loadAttempted;
    static string _lastError = "";
    static string _sourceDescription = "not loaded";

    public static TransmissionCatalog? Catalog {
        get {
            EnsureLoaded();
            return _catalog;
        }
    }

    public static string SourceDescription {
        get {
            EnsureLoaded();
            return _sourceDescription;
        }
    }

    public static string LastError {
        get {
            EnsureLoaded();
            return _lastError;
        }
    }

    public static void Reload() {
        _catalog = null;
        _loadAttempted = false;
        _lastError = "";
        _sourceDescription = "not loaded";
        EnsureLoaded();
    }

    public static void EnsureLoaded() {
        if (_loadAttempted) {
            return;
        }
        _loadAttempted = true;
        if (!GamePaths.Vfs.Exists(CatalogPath)) {
            _sourceDescription = $"no catalog at '/{CatalogPath}'";
            GD.Print($"{LogPrefix} {_sourceDescription}");
            return;
        }
        string text;
        try {
            using Stream stream = GamePaths.Vfs.OpenRead(CatalogPath);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            text = reader.ReadToEnd();
        } catch (Exception e) {
            _lastError = $"cannot read '/{CatalogPath}': {e.Message}";
            _sourceDescription = _lastError;
            GD.PushError($"{LogPrefix} {_lastError}");
            return;
        }
        TransmissionCatalog catalog = TransmissionCatalog.Parse(text);
        if (!catalog.IsValid) {
            _lastError = string.Join(" | ", catalog.Errors);
            _sourceDescription = $"invalid '/{CatalogPath}': {_lastError}";
            GD.PushError($"{LogPrefix} {_sourceDescription}");
            return;
        }
        _catalog = catalog;
        _sourceDescription = $"/{CatalogPath} ({catalog.Definitions.Count} definition(s), " +
                             $"{catalog.Bindings.Count} binding(s))";
        GD.Print($"{LogPrefix} loaded {_sourceDescription}");
    }

    /// <summary>
    /// Resolves the definition for a vehicle. <paramref name="definition"/> is null when the catalog
    /// is absent (no binding is invented); a configuration error is logged and also returns null.
    /// </summary>
    public static bool TryResolve(
        PowertrainKind kind,
        string? siiPath,
        string? unitName,
        out TransmissionDefinition? definition,
        out string source,
        out string error) {
        EnsureLoaded();
        definition = null;
        source = "none";
        error = "";
        if (_catalog == null) {
            error = _lastError;
            return _lastError.Length == 0;
        }
        string normalizedPath = GamePaths.NormalizeRelativePath(siiPath ?? "");
        string stem = Path.GetFileNameWithoutExtension(normalizedPath);
        bool resolved = _catalog.TryResolve(kind, normalizedPath, unitName, stem,
            out TransmissionDefinition resolvedDefinition, out source);
        if (!resolved) {
            error = _catalog.Errors.Count > 0
                ? string.Join(" | ", _catalog.Errors)
                : $"no '{kind}' transmission binding for {normalizedPath}";
            GD.PushError($"{LogPrefix} {error}");
            return false;
        }
        definition = resolvedDefinition;
        GD.Print($"{LogPrefix} {kind} -> {definition.Id} " +
                 $"({TransmissionKindIds.ToId(definition.Kind)}) source={source}");
        return true;
    }

    /// <summary>
    /// Explicit debug override <c>BUSDRIVER_TRANSMISSION=at|amt|dct|cvt|single_speed</c>. Returns
    /// null when unset/unknown; unknown values are logged (never silently ignored).
    /// </summary>
    public static TransmissionKind? ResolveOverride() {
        string raw = System.Environment.GetEnvironmentVariable("BUSDRIVER_TRANSMISSION") ?? "";
        if (string.IsNullOrWhiteSpace(raw)) {
            return null;
        }
        if (!TransmissionKindIds.TryParse(raw, out TransmissionKind kind)) {
            GD.PushError($"{LogPrefix} unknown BUSDRIVER_TRANSMISSION='{raw}' " +
                         "(expected at|amt|dct|cvt|single_speed)");
            return null;
        }
        GD.Print($"{LogPrefix} explicit override {raw} -> {TransmissionKindIds.ToId(kind)}");
        return kind;
    }

    /// <summary>
    /// Resolves the catalog definition for a vehicle with the explicit override applied. Returns null
    /// when no physical definition should be used (legacy migration), logging the reason.
    /// </summary>
    public static TransmissionDefinition? ResolveForVehicle(
        PowertrainKind kind,
        string? siiPath,
        string? unitName,
        out string source) {
        source = "none";
        TransmissionKind? overrideKind = ResolveOverride();
        if (overrideKind != null) {
            if (Catalog == null && !TryResolve(kind, siiPath, unitName, out _, out _, out _)) {
                return null;
            }
            if (Catalog != null) {
                if (Catalog.TryFindByKind(overrideKind.Value, out TransmissionDefinition definition)) {
                    if (!TransmissionCatalog.IsKindCompatible(kind, definition.Kind, out string reason)) {
                        GD.PushError($"{LogPrefix} override rejected: {reason}");
                        return null;
                    }
                    source = "env_override";
                    GD.Print($"{LogPrefix} {kind} override -> {definition.Id}");
                    return definition;
                }
                GD.PushError($"{LogPrefix} override {overrideKind} has no catalog definition");
            }
            return null;
        }
        if (!TryResolve(kind, siiPath, unitName, out TransmissionDefinition? resolved, out source,
                out string error)) {
            if (error.Length > 0) {
                GD.PushError($"{LogPrefix} {error}");
            }
            return null;
        }
        return resolved;
    }
}
