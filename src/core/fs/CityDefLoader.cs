using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using BusDriver.Core;

namespace BusDriver.Core.fs;

/// <summary>One <c>city_data</c> entry from <c>def/city/*.sii</c>.</summary>
public sealed class CityDefEntry {
    /// <summary>Token id (file stem, e.g. <c>part6</c>) stored in the MBD <c>City</c> origin.</summary>
    public string Id = "";

    /// <summary>Human readable name (<c>city_name</c>, e.g. <c>Part6</c>).</summary>
    public string DisplayName = "";

    /// <summary>Token value of <see cref="Id"/> (MBD <c>City.cityName</c>).</summary>
    public ulong TokenValue;
}

/// <summary>
/// Lists the cities of the shipped game for the City Item Properties dialog. The MBD <c>City</c>
/// origin (type <c>0x0B</c>) stores a token (<see cref="MbdFile.City.cityName"/>); the editor needs
/// the matching <c>def/city/*.sii</c> display names. Engine-free, VFS-only.
/// </summary>
public static class CityDefLoader {
    static CityDefEntry[] _cities = [];
    static bool _loaded;

    public static IReadOnlyList<CityDefEntry> Cities {
        get {
            EnsureLoaded();
            return _cities;
        }
    }

    public static void EnsureLoaded() {
        if (_loaded) {
            return;
        }
        _loaded = true;

        try {
            var list = new List<CityDefEntry>();
            foreach (string path in GamePaths.Vfs.EnumerateFiles("/def/city", "*.sii")) {
                string normalized = GamePaths.NormalizeRelativePath(path);
                string text = ReadAllText(normalized);
                if (text.Length == 0) {
                    continue;
                }

                string id = ExtractId(text, normalized);
                string display = ExtractDisplayName(text);
                if (id.Length == 0 && display.Length == 0) {
                    continue;
                }
                if (id.Length == 0) {
                    id = Path.GetFileNameWithoutExtension(normalized).ToLowerInvariant();
                }
                list.Add(new CityDefEntry {
                    Id = id,
                    DisplayName = display.Length > 0 ? display : id,
                    TokenValue = Token.StringToToken(id),
                });
            }

            list.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase));
            _cities = list.ToArray();
        } catch (Exception e) {
            CoreLog.Warn($"city.def scan failed: {e.Message}");
        }
    }

    /// <summary>Finds a catalog entry by token; false when the map references a city outside the catalog.</summary>
    public static bool TryGetByToken(ulong token, out CityDefEntry entry) {
        EnsureLoaded();
        foreach (CityDefEntry candidate in _cities) {
            if (candidate.TokenValue == token) {
                entry = candidate;
                return true;
            }
        }
        entry = null!;
        return false;
    }

    static string ExtractId(string text, string path) {
        const string marker = "city_data:";
        int index = text.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index < 0) {
            return "";
        }
        int end = index + marker.Length;
        int lineEnd = text.IndexOf('\n', end);
        string line = (lineEnd < 0 ? text[end..] : text[end..lineEnd]).Trim();
        int dot = line.IndexOf('.');
        return (dot >= 0 && dot + 1 < line.Length ? line[(dot + 1)..] : line).Trim().ToLowerInvariant();
    }

    static string ExtractDisplayName(string text) {
        const string marker = "city_name:";
        int index = text.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index < 0) {
            return "";
        }
        int quote = text.IndexOf('"', index + marker.Length);
        if (quote < 0) {
            return "";
        }
        int close = text.IndexOf('"', quote + 1);
        return close > quote ? text[(quote + 1)..close].Trim() : "";
    }

    static string ReadAllText(string path) {
        try {
            using Stream stream = GamePaths.Vfs.OpenRead(path);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        } catch (Exception e) {
            CoreLog.Warn($"city read failed ({path}): {e.Message}");
            return "";
        }
    }
}
