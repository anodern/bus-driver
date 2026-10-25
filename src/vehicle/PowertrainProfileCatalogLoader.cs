using System;
using System.IO;
using System.Text;
using BusDriver.Core;
using BusDriver.Core.Vehicle.Powertrain;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Loads the **data-driven powertrain profile catalog** from the VFS and binds it to SII vehicles.
///
/// <para><b>Where the data lives.</b> The catalog is read through <see cref="GamePaths.Vfs"/> at
/// <see cref="CatalogPath"/> (<c>powertrain/profiles.json</c>), i.e. from the project configuration
/// overlay (<c>config/</c>, mounted read-only as the lowest-priority VFS layer) or from a mod/base
/// overriding that path. No direct file-system access is used for game data.</para>
///
/// <para><b>Binding.</b> A profile binds to a vehicle by game-relative SII path, SII unit name
/// (<c>vehicle.bydbus1</c>) or file stem (<c>bydbus1</c>), in that precedence order; the catalog
/// rejects ambiguous duplicate bindings. A vehicle without a binding keeps the original diesel chain,
/// which is what "compatible with the original game logic" means here: base SII files are untouched
/// and only vehicles explicitly listed in the catalog change powertrain.</para>
///
/// <para><b>Failure policy.</b> A missing catalog is normal (diesel-only install) and is logged once.
/// A malformed/invalid catalog is a loud configuration error logged once; no profile is bound (the
/// vehicle then loads diesel, and the user sees the error). A vehicle whose catalog profile cannot be
/// turned into a valid runtime preset aborts that vehicle's load — never a silent diesel fallback.</para>
/// </summary>
public static class PowertrainProfileCatalogLoader {
    /// <summary>VFS path of the profile catalog (project <c>config/powertrain/profiles.json</c>).</summary>
    public const string CatalogPath = "powertrain/profiles.json";

    const string LogPrefix = "[PowertrainProfile]";

    static PowertrainProfileCatalog? _catalog;
    static bool _loadAttempted;
    static string _lastError = "";
    static string _sourceDescription = "not loaded";

    /// <summary>Parsed catalog, or null when the catalog is absent/invalid. Triggers a lazy load.</summary>
    public static PowertrainProfileCatalog? Catalog {
        get {
            EnsureLoaded();
            return _catalog;
        }
    }

    /// <summary>Last catalog-level error ("" when the catalog is valid or simply absent).</summary>
    public static string LastError {
        get {
            EnsureLoaded();
            return _lastError;
        }
    }

    /// <summary>Human-readable source description for logs (path + profile count, or absence reason).</summary>
    public static string SourceDescription {
        get {
            EnsureLoaded();
            return _sourceDescription;
        }
    }

    /// <summary>Forces a re-read of the catalog (dev console / profile hot-reload).</summary>
    public static void Reload() {
        _catalog = null;
        _lastError = "";
        _sourceDescription = "not loaded";
        _loadAttempted = false;
        EnsureLoaded();
    }

    /// <summary>Loads the catalog once through the VFS (UTF-8, BOM tolerant). Never throws.</summary>
    public static void EnsureLoaded() {
        if (_loadAttempted) {
            return;
        }

        _loadAttempted = true;
        if (!GamePaths.Vfs.Exists(CatalogPath)) {
            _sourceDescription = $"no catalog at '/{CatalogPath}' (diesel-only data)";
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

        if (!PowertrainProfileCatalog.TryParse(text, CatalogPath, out PowertrainProfileCatalog? catalog,
                out string error) || catalog == null) {
            _lastError = error;
            _sourceDescription = $"invalid '/{CatalogPath}': {error}";
            GD.PushError($"{LogPrefix} {_sourceDescription}");
            return;
        }

        _catalog = catalog;
        _sourceDescription = $"/{CatalogPath} ({catalog.Profiles.Count} profile(s))";
        GD.Print($"{LogPrefix} loaded {_sourceDescription}");
        foreach (PowertrainProfileBinding binding in catalog.Profiles) {
            string target = !string.IsNullOrEmpty(binding.VehiclePath)
                ? binding.VehiclePath
                : !string.IsNullOrEmpty(binding.VehicleUnit)
                    ? binding.VehicleUnit
                    : binding.VehicleStem;
            GD.Print($"{LogPrefix}   '{binding.Id}' ({binding.Kind}) -> {target}" +
                     (string.IsNullOrEmpty(binding.DisplayName) ? "" : $" as '{binding.DisplayName}'"));
        }
    }

    /// <summary>
    /// Resolves the catalog binding for a vehicle. Returns true when the lookup itself succeeded;
    /// <paramref name="binding"/> is null for "no binding" (legacy diesel). A thrown result (false)
    /// means an ambiguous configuration that must be reported, not silently ignored.
    /// </summary>
    public static bool TryResolveBinding(
        string? siiPath,
        string? unitName,
        out PowertrainProfileBinding? binding,
        out string error) {
        EnsureLoaded();
        binding = null;
        error = "";

        if (_catalog == null) {
            error = _lastError;
            return _lastError.Length == 0;
        }

        string normalizedPath = GamePaths.NormalizeRelativePath(siiPath ?? "");
        string stem = Path.GetFileNameWithoutExtension(normalizedPath);
        return _catalog.TryResolve(normalizedPath, unitName, stem, out binding, out error);
    }

    /// <summary>
    /// Creates the runtime <see cref="ElectrifiedPowertrainPreset"/> for a vehicle. Returns true when
    /// a profile applies (<paramref name="profile"/> non-null) or the vehicle intentionally has none
    /// (<paramref name="profile"/> null, e.g. a diesel vehicle). Returns false with an explicit error
    /// when the catalog binding exists but cannot be applied — callers must abort the load instead of
    /// falling back to diesel.
    /// </summary>
    public static bool TryCreateProfile(
        string? siiPath,
        string? unitName,
        out ElectrifiedPowertrainPreset? profile,
        out string? displayName,
        out string source,
        out string error) {
        profile = null;
        displayName = null;
        source = "";
        error = "";

        if (!TryResolveBinding(siiPath, unitName, out PowertrainProfileBinding? binding, out error)) {
            return false;
        }

        if (binding == null) {
            return true;
        }

        if (binding.Kind == PowertrainKind.ParallelHybrid) {
            HybridDefinition? hybridDefinition = binding.Hybrid;
            if (hybridDefinition == null) {
                error = $"profile '{binding.Id}' declares ParallelHybrid but carries no hybrid definition";
                return false;
            }

            profile = HybridPowertrainPreset.FromHybridDefinition(hybridDefinition, binding.Id);
        } else if (binding.Kind == PowertrainKind.BatteryElectric) {
            profile = ElectrifiedPowertrainPreset.FromDefinition(binding.Definition, binding.Id);
        } else {
            error = $"profile '{binding.Id}' has unsupported powertrain kind {binding.Kind}";
            return false;
        }

        if (!profile.Validate(out string validationError)) {
            error = $"profile '{binding.Id}' from '/{CatalogPath}' is invalid: {validationError}";
            profile = null;
            return false;
        }

        displayName = string.IsNullOrWhiteSpace(binding.DisplayName) ? null : binding.DisplayName;
        source = $"/{CatalogPath}:{binding.Id}";
        return true;
    }
}
