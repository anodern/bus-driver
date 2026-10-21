using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs.units;

namespace BusDriver.Core.fs;

/// <summary>
/// Resolves camera units (e.g. <c>camera.front1</c>) from <c>def/camera/*.sii</c> when they are
/// not embedded in the same SII file as <see cref="DriveableVehicleData"/>.
/// </summary>
public static class SiiCameraUnitResolver {
    static Dictionary<string, Unit>? _unitsByName;
    static bool _indexAttempted;

    public static T? TryGet<T>(string? unitName) where T : Unit {
        if (string.IsNullOrWhiteSpace(unitName)) {
            return null;
        }

        unitName = unitName.Trim().Trim('"');
        EnsureIndex();
        if (_unitsByName == null || !_unitsByName.TryGetValue(unitName, out Unit unit)) {
            return null;
        }

        return unit as T;
    }

    public static void EnsureIndex() {
        if (_indexAttempted) {
            return;
        }

        _indexAttempted = true;
        _unitsByName = new Dictionary<string, Unit>();

        const string prefix = "def/camera";
        var files = new List<string>(GamePaths.Vfs.EnumerateFiles(prefix, "*.sii"));
        if (files.Count == 0) {
            CoreLog.Warn("[SiiCamera] def/camera/*.sii not found under mounted game data");
            return;
        }

        foreach (string file in files) {
            try {
                var doc = new SiiNunit(file, GameUnitFactory.Instance);
                foreach (KeyValuePair<string, Unit> entry in doc.unitMap) {
                    _unitsByName[entry.Key] = entry.Value;
                }
            } catch (System.Exception e) {
                CoreLog.Warn($"[SiiCamera] failed to index '{file}': {e.Message}");
            }
        }

        CoreLog.Info($"[SiiCamera] indexed {_unitsByName.Count} camera units from {prefix}");
    }

    /// <summary>Clears cached index (tests / hot reload).</summary>
    public static void ResetIndex() {
        _unitsByName = null;
        _indexAttempted = false;
    }
}
