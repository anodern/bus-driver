using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs.units;
using BusDriver.Core.Vfs;

namespace BusDriver.Core.fs;

/// <summary>
/// Resolves legacy <c>sound_group_data</c> units (e.g. <c>sound.xmq.ext</c>) referenced by
/// <c>driveable_vehicle_data.sdata_ext</c> / <c>sdata_int</c>.
///
/// <para>The sound definitions live in separate files under <c>def/vehicle/sound/*.sii</c>, so the
/// vehicle document's own unit map cannot resolve them. This index mirrors
/// <see cref="SiiCameraUnitResolver"/>: parse each file once with <see cref="GameUnitFactory"/> and
/// keep the resulting units by SII unit name. Parsing a single file is required because nested
/// references such as <c>idle: .idle</c> are relative to that document and every file reuses the
/// same relative names.</para>
/// </summary>
public static class SiiSoundGroupResolver {
    private const string SoundDefPrefix = "def/vehicle/sound";

    private static Dictionary<string, Unit>? _unitsByName;
    private static bool _indexAttempted;
    private static IVirtualFileSystem? _indexedVfs;

    /// <summary>Looks up one sound unit by SII name (quotes/whitespace tolerated).</summary>
    public static T? TryGet<T>(string? unitName) where T : Unit {
        if (string.IsNullOrWhiteSpace(unitName)) {
            return null;
        }

        string name = unitName.Trim().Trim('"');
        EnsureIndex();
        if (_unitsByName == null || !_unitsByName.TryGetValue(name, out Unit unit)) {
            return null;
        }
        return unit as T;
    }

    /// <summary>Builds the sound-definition index for the currently mounted VFS (once per mount).</summary>
    public static void EnsureIndex() {
        IVirtualFileSystem vfs = GamePaths.Vfs;
        if (_indexAttempted && ReferenceEquals(_indexedVfs, vfs)) {
            return;
        }

        _indexAttempted = true;
        _indexedVfs = vfs;
        _unitsByName = new Dictionary<string, Unit>();

        List<string> files;
        try {
            files = new List<string>(vfs.EnumerateFiles(SoundDefPrefix, "*.sii"));
        } catch (Exception e) {
            CoreLog.Warn($"[SiiSound] failed to enumerate '{SoundDefPrefix}': {e.Message}");
            return;
        }

        if (files.Count == 0) {
            CoreLog.Warn($"[SiiSound] {SoundDefPrefix}/*.sii not found under mounted game data");
            return;
        }

        foreach (string file in files) {
            try {
                var doc = new SiiNunit(file, GameUnitFactory.Instance);
                foreach (KeyValuePair<string, Unit> entry in doc.unitMap) {
                    _unitsByName[entry.Key] = entry.Value;
                }
            } catch (Exception e) {
                CoreLog.Warn($"[SiiSound] failed to index '{file}': {e.Message}");
            }
        }

        CoreLog.Info($"[SiiSound] indexed {_unitsByName.Count} sound units from {SoundDefPrefix} ({files.Count} files)");
    }

    /// <summary>Clears the cached index (tests / VFS remount / hot reload).</summary>
    public static void ResetIndex() {
        _unitsByName = null;
        _indexAttempted = false;
        _indexedVfs = null;
    }
}
