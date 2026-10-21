using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BusDriver.Core.fs;
using BusDriver.Core.fs.units;
using BusDriver.Core.Vfs;

namespace BusDriver.Core.Game;

/// <summary>
/// Reads the mission catalog from the game data. Everything goes through <see cref="GamePaths.Vfs"/>
/// (or an injected VFS for headless tests); no file is read from the source tree or from base/ directly.
/// </summary>
public static class MissionCatalogLoader {
    public const string RouteDirectory = "def/route";
    const string MissionUnitPrefix = "mission.";

    /// <summary>Scans <c>def/route/*.sii</c> and returns every mission that parsed cleanly.</summary>
    /// <exception cref="MissionDataException">The route directory itself is missing or empty.</exception>
    public static MissionCatalog LoadCatalog(IVirtualFileSystem vfs = null) {
        IVirtualFileSystem fs = vfs ?? GamePaths.Vfs;
        var catalog = new MissionCatalog();

        List<string> routePaths;
        try {
            routePaths = fs.EnumerateFiles(RouteDirectory, "*.sii")
                .Select(GamePaths.NormalizeRelativePath)
                .Where(p => p.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
        } catch (Exception ex) {
            throw new MissionDataException("<catalog>", "route_directory", $"枚举 VFS 目录 '{RouteDirectory}' 失败: {ex.Message}", ex);
        }

        if (routePaths.Count == 0) {
            throw new MissionDataException("<catalog>", "route_directory", $"VFS 目录 '{RouteDirectory}' 下没有任何任务 .sii 文件");
        }

        foreach (string path in routePaths) {
            try {
                catalog.AddEntry(ParseRouteFile(path, fs));
            } catch (MissionDataException ex) {
                catalog.AddError(path, ex.Message);
            } catch (Exception ex) {
                catalog.AddError(path, $"{path}: {ex.Message}");
            }
        }
        return catalog;
    }

    /// <summary>Loads the whole catalog and resolves a single mission id (see <see cref="FindEntry"/>).</summary>
    public static MissionCatalogEntry LoadEntry(string missionId, IVirtualFileSystem vfs = null) {
        return FindEntry(LoadCatalog(vfs), missionId);
    }

    /// <summary>
    /// Resolves a mission id. Ids may be the short id (airport1), the unit name (mission.airport1),
    /// the route file name (airport1.sii) or the full route path. Exactly one match is required.
    /// </summary>
    public static MissionCatalogEntry FindEntry(MissionCatalog catalog, string missionId) {
        if (catalog == null) {
            throw new ArgumentNullException(nameof(catalog));
        }
        if (string.IsNullOrWhiteSpace(missionId)) {
            throw new MissionDataException("<catalog>", "mission_id", "未指定任务 ID");
        }

        string wanted = missionId.Trim();
        List<MissionCatalogEntry> matches = catalog.Entries.Where(e => Matches(e, wanted)).ToList();
        if (matches.Count == 1) {
            return matches[0];
        }
        if (matches.Count > 1) {
            string list = string.Join(", ", matches.Select(m => $"{m.MissionId} ({m.RoutePath})"));
            throw new MissionDataException(wanted, "mission_id", $"任务 ID 命中 {matches.Count} 个条目: {list}");
        }

        string available = string.Join(", ", catalog.Entries.Take(12).Select(e => e.MissionId));
        string errorHint = catalog.Errors.Count > 0
            ? $"；另有 {catalog.Errors.Count} 个任务文件解析失败（例如 {catalog.Errors[0].RoutePath}: {catalog.Errors[0].Message}）"
            : "";
        throw new MissionDataException(wanted, "mission_id",
            $"未找到任务 '{wanted}'（目录 {catalog.RouteDirectory} 下有效任务 {catalog.Entries.Count} 个；可用 ID: {available}）{errorHint}");
    }

    static bool Matches(MissionCatalogEntry entry, string wanted) {
        return string.Equals(entry.MissionId, wanted, StringComparison.OrdinalIgnoreCase)
            || string.Equals(entry.UnitName, wanted, StringComparison.OrdinalIgnoreCase)
            || string.Equals(Path.GetFileName(entry.RoutePath), wanted, StringComparison.OrdinalIgnoreCase)
            || string.Equals(Path.GetFileNameWithoutExtension(entry.RoutePath), wanted, StringComparison.OrdinalIgnoreCase)
            || string.Equals(entry.RoutePath, GamePaths.NormalizeRelativePath(wanted), StringComparison.OrdinalIgnoreCase);
    }

    static MissionCatalogEntry ParseRouteFile(string path, IVirtualFileSystem fs) {
        string fileStem = Path.GetFileNameWithoutExtension(path);
        SiiNunit sii = new(path, CoreUnitFactory.Instance, fs);
        List<Mission> missions = sii.unitMap.Values.OfType<Mission>().ToList();
        if (missions.Count == 0) {
            throw new MissionDataException(fileStem, "mission", $"'{path}' 中不存在 mission 单元");
        }
        if (missions.Count > 1) {
            string names = string.Join(", ", missions.Select(m => m.UnitName));
            throw new MissionDataException(fileStem, "mission", $"'{path}' 中包含 {missions.Count} 个 mission 单元（{names}），无法确定任务");
        }

        Mission mission = missions[0];
        string missionId = DeriveMissionId(mission.UnitName, fileStem);
        var entry = new MissionCatalogEntry {
            MissionId = missionId,
            UnitName = mission.UnitName,
            RoutePath = path,
            ControllerType = Unquote(mission.controller_type),
            MapName = Unquote(mission.map_name),
            VehicleUnitName = Unquote(mission.vehicle_data),
            TimeTablePath = NormalizePath(mission.time_table_name),
            TimeLimit = mission.time_limit,
            BonusTimeLimit = mission.bonus_time_limit,
            Tier = mission.tier,
            Rank = mission.rank,
            OverlayOffsetX = mission.overlay_offset_x,
            OverlayOffsetY = mission.overlay_offset_y,
            BusNumber = Unquote(mission.bus_number),
            ShortDesc = Unquote(mission.short_desc),
            LongDesc = Unquote(mission.long_desc),
            Icons = ResolveIcons(mission),
        };
        entry.ControllerKind = MissionControllerTypes.Parse(entry.ControllerType);

        RequireField(missionId, "controller_type", entry.ControllerType, path);
        RequireField(missionId, "map_name", entry.MapName, path);
        RequireField(missionId, "vehicle_data", entry.VehicleUnitName, path);
        RequireField(missionId, "time_table_name", entry.TimeTablePath, path);

        entry.MapPath = "/map/" + entry.MapName + ".mbd";
        entry.MapExists = fs.Exists(entry.MapPath);
        if (!entry.MapExists) {
            throw new MissionDataException(missionId, "map_name",
                $"地图资源缺失: '{entry.MapPath}' 在 VFS 中不存在（map_name='{entry.MapName}'，来源 '{path}'）");
        }

        if (!fs.Exists(entry.TimeTablePath)) {
            throw new MissionDataException(missionId, "time_table_name",
                $"时刻表资源缺失: '{entry.TimeTablePath}' 在 VFS 中不存在（来源 '{path}'）");
        }

        return entry;
    }

    static string[] ResolveIcons(Mission mission) {
        string[] raw = mission.icons ?? [];
        var result = new string[raw.Length];
        for (int i = 0; i < raw.Length; i++) {
            result[i] = Unquote(raw[i]);
        }
        return result;
    }

    static void RequireField(string missionId, string field, string value, string path) {
        if (string.IsNullOrEmpty(value)) {
            throw new MissionDataException(missionId, field, $"任务缺少 {field}（来源 '{path}'）");
        }
    }

    /// <summary>mission.airport1 → airport1; falls back to the route file stem.</summary>
    public static string DeriveMissionId(string unitName, string fallbackId) {
        string unit = (unitName ?? "").Trim();
        if (unit.StartsWith(MissionUnitPrefix, StringComparison.OrdinalIgnoreCase)) {
            string id = unit[MissionUnitPrefix.Length..].Trim();
            if (id.Length > 0) {
                return id;
            }
        }
        return (unit.Length > 0) ? unit : fallbackId;
    }

    /// <summary>Trims whitespace and one pair of surrounding double quotes (SII strings keep their quotes).</summary>
    public static string Unquote(string raw) {
        if (string.IsNullOrEmpty(raw)) {
            return "";
        }
        string value = raw.Trim();
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"') {
            value = value[1..^1];
        }
        return value.Trim();
    }

    /// <summary>Unquotes a SII path/unit value and normalises it to a game-relative VFS key.</summary>
    public static string NormalizePath(string raw) {
        return GamePaths.NormalizeRelativePath(Unquote(raw));
    }
}
