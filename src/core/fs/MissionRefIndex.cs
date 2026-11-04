using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using BusDriver.Core;

namespace BusDriver.Core.fs;

/// <summary>
/// Read-only index over <c>def/mission/*.sii</c>: mission ids (file stems such as <c>airport1</c>)
/// and the <c>bus_line_data.node_index</c> values each mission references.
///
/// <para>Used by the BusStop dialog ("Used in:") and the MissionModel dialog ("Valid for these
/// missions"). The shipped mission files are a <c>bus_line_data_table</c> with a list of
/// <c>bus_line_data</c> units, each carrying one <c>node_index</c>. Engine-free, VFS-only.</para>
/// </summary>
public static class MissionRefIndex {
    static string[] _missionIds = [];
    static Dictionary<uint, List<string>> _byNode = new();
    static bool _loaded;

    /// <summary>All mission ids sorted case-insensitively (file stems of <c>def/mission/*.sii</c>).</summary>
    public static IReadOnlyList<string> MissionIds {
        get {
            EnsureLoaded();
            return _missionIds;
        }
    }

    public static void EnsureLoaded() {
        if (_loaded) {
            return;
        }
        _loaded = true;

        try {
            var ids = new List<string>();
            var byNode = new Dictionary<uint, List<string>>();

            foreach (string path in GamePaths.Vfs.EnumerateFiles("/def/mission", "*.sii")) {
                string normalized = GamePaths.NormalizeRelativePath(path);
                string id = Path.GetFileNameWithoutExtension(normalized);
                if (id.Length == 0) {
                    continue;
                }
                ids.Add(id);
                AddNodeIndexes(byNode, id, ReadAllText(normalized));
            }

            ids.Sort(StringComparer.OrdinalIgnoreCase);
            _missionIds = ids.ToArray();
            _byNode = byNode;
        } catch (Exception e) {
            CoreLog.Warn($"def/mission scan failed: {e.Message}");
        }
    }

    /// <summary>Mission ids whose <c>bus_line_data</c> references <paramref name="nodeIndex"/>.</summary>
    public static IReadOnlyList<string> MissionsUsingNode(uint nodeIndex) {
        EnsureLoaded();
        return _byNode.TryGetValue(nodeIndex, out List<string> list) ? list : Array.Empty<string>();
    }

    static void AddNodeIndexes(Dictionary<uint, List<string>> byNode, string missionId, string text) {
        const string marker = "node_index";
        int search = 0;
        while (true) {
            int index = text.IndexOf(marker, search, StringComparison.OrdinalIgnoreCase);
            if (index < 0) {
                return;
            }
            search = index + marker.Length;
            int colon = text.IndexOf(':', search);
            if (colon < 0) {
                return;
            }
            int start = colon + 1;
            int end = start;
            while (end < text.Length && (char.IsDigit(text[end]) || text[end] == ' ' || text[end] == '\t')) {
                end++;
            }
            string number = text[start..end].Trim();
            if (uint.TryParse(number, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint nodeIndex)) {
                if (!byNode.TryGetValue(nodeIndex, out List<string> list)) {
                    list = new List<string>();
                    byNode[nodeIndex] = list;
                }
                if (!list.Contains(missionId)) {
                    list.Add(missionId);
                }
            }
        }
    }

    static string ReadAllText(string path) {
        try {
            using Stream stream = GamePaths.Vfs.OpenRead(path);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        } catch (Exception e) {
            CoreLog.Warn($"mission read failed ({path}): {e.Message}");
            return "";
        }
    }
}
