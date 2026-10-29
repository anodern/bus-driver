using System;
using System.Collections.Generic;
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

    /// <summary>
    /// Traction-program load results already logged, keyed by profile id + resolved program id +
    /// status, so binding several vehicles to the same profile prints one line per profile (§8.2:
    /// bounded logging, not one line per vehicle).
    /// </summary>
    static readonly HashSet<string> LoggedTractionPrograms = new(StringComparer.Ordinal);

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
        LoggedTractionPrograms.Clear();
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
    /// Resolves, loads and compiles the optional traction program (TP1/TP2) for an
    /// <see cref="ElectrifiedPowertrainPreset"/> and attaches it to the preset.
    ///
    /// <para>The program id comes from the profile (<see cref="ElectrifiedPowertrainPreset.DriveProgramId"/>)
    /// and may be replaced/disabled by <c>BUSDRIVER_DRIVE_PROGRAM</c> for A/B development runs
    /// (<see cref="TractionProgramLoader.ResolveProgramId"/>). The JSON is read through
    /// <see cref="GamePaths.Vfs"/> — never the physical file system — at
    /// <c>powertrain/drive_programs/&lt;id&gt;.json</c>, so a mod/base layer can override it and a
    /// changed VFS file takes effect on the next vehicle build without recompiling C#.</para>
    ///
    /// <para><b>Failure policy (§7.3/§8.1)</b>: never fails the vehicle load. No configured program
    /// leaves <see cref="DriveProgramStatus.Legacy"/>; one that cannot be read/validated/compiled is
    /// published as <see cref="DriveProgramStatus.InvalidFallback"/> with the one-shot message, and the
    /// vehicle keeps the verified legacy fixed/synchronous/segmented carrier path.</para>
    /// </summary>
    /// <param name="profile">Runtime preset to attach the compiled program/status to (must be non-null).</param>
    /// <param name="statusLine">One-line human-readable result for logs/tests.</param>
    /// <returns>True when a program was loaded (status <see cref="DriveProgramStatus.Loaded"/>).</returns>
    public static bool TryAttachTractionProgram(ElectrifiedPowertrainPreset profile, out string statusLine) =>
        TryAttachTractionProgram(profile, null, out statusLine);

    /// <summary>
    /// Same as <see cref="TryAttachTractionProgram(ElectrifiedPowertrainPreset, out string)"/> and also
    /// copies the loaded reference/status into <paramref name="definition"/> (when supplied) so the
    /// engine-independent definition a caller already holds (catalog binding, tool/test) observes the
    /// same program. <see cref="ElectrifiedPowertrainPreset.ToDefinition"/> copies the fields from the
    /// preset, so the per-vehicle adapter keeps them either way.
    /// </summary>
    public static bool TryAttachTractionProgram(
        ElectrifiedPowertrainPreset? profile,
        ElectricPowertrainDefinition? definition,
        out string statusLine) {
        statusLine = "";
        if (profile == null) {
            statusLine = "no profile: legacy carrier path";
            return false;
        }

        string configured = (profile.DriveProgramId ?? "").Trim();

        // Hardware constraints (carrier range, base frequency, pole pairs) come from the motor the
        // program must run on, never from the program file itself.
        TractionProgramHardwareLimits limits = definition != null
            ? TractionProgramHardwareLimits.FromInduction(definition.Motor?.Induction)
            : TractionProgramHardwareLimits.FromInduction(profile.ToDefinition().Motor?.Induction);

        string? overrideValue =
            System.Environment.GetEnvironmentVariable(TractionProgramLoader.ProgramOverrideEnvVariable);
        string resolvedId = TractionProgramLoader.ResolveProgramId(configured, overrideValue,
            out bool disabled, out string overrideNote);

        CompiledTractionProgram? program = TractionProgramLoader.Load(GamePaths.Vfs, resolvedId,
            in limits, out DriveProgramStatus status, out string message);

        // Defensive: the loader contract is "Loaded xor null", never trust a half-attached program.
        if (program == null && status == DriveProgramStatus.Loaded) {
            status = DriveProgramStatus.InvalidFallback;
            message = "traction program loader reported Loaded but returned no compiled program";
        }
        if (program != null) {
            status = DriveProgramStatus.Loaded;
        }

        profile.TractionProgram = program;
        profile.TractionProgramStatus = status;
        profile.TractionProgramStatusMessage = message ?? "";

        if (definition != null) {
            SyncTractionProgramToDefinition(profile, definition);
        }

        string revision = program != null ? $"rev 0x{program.Revision:X8}" : "rev -";
        string stageInfo = program != null
            ? $"{program.StageCount} stage(s), {program.Branches.Length} branch(es)"
            : "legacy carrier path";
        statusLine = status switch {
            DriveProgramStatus.Loaded =>
                $"drive program '{program!.Id}' Loaded ({revision}, {stageInfo}) from '/{TractionProgramLoader.VfsPathFor(program.Id)}'" +
                (string.IsNullOrEmpty(overrideNote) ? "" : $" [{overrideNote}]"),
            DriveProgramStatus.InvalidFallback =>
                $"drive program '{resolvedId}' InvalidFallback: {message}" +
                (string.IsNullOrEmpty(overrideNote) ? "" : $" [{overrideNote}]"),
            _ => string.IsNullOrEmpty(overrideNote)
                ? "drive program: none configured (legacy carrier path)"
                : $"drive program: legacy carrier path [{overrideNote}]",
        };

        // One line per (profile, resolved program, status): never one line per spawned vehicle.
        string logKey = $"{profile.ProfileId}|{configured}|{resolvedId}|{status}";
        if (LoggedTractionPrograms.Add(logKey)) {
            string logLine = $"{LogPrefix} '{profile.ProfileId}': {statusLine}";
            if (status == DriveProgramStatus.InvalidFallback) {
                GD.PushWarning(logLine);
            } else {
                GD.Print(logLine);
            }
        }

        return program != null;
    }

    /// <summary>
    /// Copies the resolved program id and the loader-attached program reference/status from a preset
    /// into an engine-independent definition (null-safe). Called after the program is attached so the
    /// catalog's own definition and the per-vehicle <c>ToDefinition()</c> copy agree.
    /// </summary>
    public static void SyncTractionProgramToDefinition(
        ElectrifiedPowertrainPreset profile,
        ElectricPowertrainDefinition definition) {
        if (profile == null || definition == null) {
            return;
        }

        definition.Motor ??= new ElectricMotorDefinition();
        definition.Motor.Induction ??= new InductionMotorDefinition();
        definition.Motor.Induction.DriveProgram = profile.DriveProgramId ?? "";
        definition.TractionProgram = profile.TractionProgram;
        definition.TractionProgramStatus = profile.TractionProgramStatus;
        definition.TractionProgramStatusMessage = profile.TractionProgramStatusMessage ?? "";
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

        // Optional traction program (TP1/TP2). A configuration *id* error was already rejected by
        // Validate; a program that merely fails to load downgrades to InvalidFallback + legacy path and
        // must never abort the vehicle load. The binding definition is updated too so catalog/tool
        // consumers see the same program as the per-vehicle adapter.
        TryAttachTractionProgram(profile, binding.Definition, out _);

        displayName = string.IsNullOrWhiteSpace(binding.DisplayName) ? null : binding.DisplayName;
        source = $"/{CatalogPath}:{binding.Id}";
        return true;
    }
}
