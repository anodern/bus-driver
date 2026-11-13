using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BusDriver.Core.fs;
using BusDriver.Core.fs.units;
using BusDriver.Core.Vfs;

namespace BusDriver.Core.Game;

/// <summary>
/// Assembles a playable bus route from the game data without guessing by proximity. The association
/// chain is the one recovered from the original game data (airport1, 5/5 stops):
/// <c>route.time_table_name</c> → <c>bus_line_data_table.data_table[i]</c> (unit name pointer) →
/// <c>bus_line_data.node_index</c> = <c>BusStop.stopID</c> → BusStop origin → <c>BusStop.nodeIndex</c>
/// → MBD node. All reads go through the VFS; every failure throws <see cref="MissionDataException"/>
/// with the mission, field and concrete reason (no silent zero-fill, no default vehicle/world origin).
/// </summary>
public static class RouteAssembler {
    const float RadToDeg = 180f / MathF.PI;

    /// <summary>Convenience production entry point: load catalog, resolve id, load map, assemble.</summary>
    public static RouteDefinition LoadRoute(string missionId, IVirtualFileSystem vfs = null) {
        IVirtualFileSystem fs = vfs ?? GamePaths.Vfs;
        MissionCatalog catalog = MissionCatalogLoader.LoadCatalog(fs);
        MissionCatalogEntry entry = MissionCatalogLoader.FindEntry(catalog, missionId);

        if (string.IsNullOrEmpty(entry.MapPath)) {
            throw new MissionDataException(entry.MissionId, "map_name", $"任务缺少 map_name（来源 '{entry.RoutePath}'）");
        }
        if (!fs.Exists(entry.MapPath)) {
            throw new MissionDataException(entry.MissionId, "map_name", $"地图资源缺失: '{entry.MapPath}' 在 VFS 中不存在");
        }

        MbdFile map;
        try {
            map = new MbdFile(entry.MapPath);
        } catch (Exception ex) {
            throw new MissionDataException(entry.MissionId, "map_name", $"地图读取失败 '{entry.MapPath}': {ex.Message}", ex);
        }
        return Assemble(entry, fs, map);
    }

    /// <summary>
    /// Assembles a route from an already loaded map. <paramref name="vfs"/> may be a test VFS; in that
    /// case <paramref name="map"/> must be supplied by the caller (real map loading uses GamePaths.Vfs).
    /// </summary>
    public static RouteDefinition Assemble(MissionCatalogEntry entry, IVirtualFileSystem vfs, MbdFile map) {
        if (entry == null) {
            throw new ArgumentNullException(nameof(entry));
        }
        IVirtualFileSystem fs = vfs ?? GamePaths.Vfs;
        string missionId = string.IsNullOrEmpty(entry.MissionId) ? "<unnamed>" : entry.MissionId;

        if (entry.ControllerKind is not (MissionControllerKind.BusLane or MissionControllerKind.Prison)) {
            throw new MissionDataException(missionId, "controller_type",
                $"不支持的任务控制器类型 '{entry.ControllerType}'（仅支持 {MissionControllerTypes.BusLane} 与 {MissionControllerTypes.Prison}；未知类型不装配）");
        }
        bool prison = entry.ControllerKind == MissionControllerKind.Prison;
        if (map == null) {
            throw new MissionDataException(missionId, "map_name", "未提供已解析的 MBD 地图数据");
        }

        Mission mission = LoadMissionUnit(entry, fs);

        string timeTablePath = MissionCatalogLoader.NormalizePath(mission.time_table_name);
        SiiNunit timetable = LoadSiiDocument(fs, timeTablePath, missionId, "time_table_name", "时刻表");

        BusLineDataTable table = timetable.unitMap.Values.OfType<BusLineDataTable>().FirstOrDefault();
        if (table == null) {
            throw new MissionDataException(missionId, "data_table", $"时刻表 '{timeTablePath}' 中没有 bus_line_data_table 单元");
        }
        string[] pointers = table.dataTable ?? [];
        int declaredCount = table.GetDeclaredCount("data_table");
        if (declaredCount >= 0 && declaredCount != pointers.Length) {
            throw new MissionDataException(missionId, "data_table",
                $"声明计数 {declaredCount} 与实际条目数 {pointers.Length} 不一致（时刻表 '{timeTablePath}'）");
        }
        if (pointers.Length == 0) {
            throw new MissionDataException(missionId, "data_table",
                $"时刻表 '{timeTablePath}' 的 data_table 为空（声明计数 {declaredCount}）");
        }
        int stopCount = pointers.Length;

        List<StopRow> rows = ResolveTimetableRows(missionId, timeTablePath, timetable, pointers);
        Dictionary<uint, BusStopRef> busStops = IndexBusStops(missionId, map);
        ResolveStopNodes(missionId, map, rows, busStops);

        int[] drivingTimes;
        int[] busStopTimes;
        bool timetableAvailable = ResolveStopTimes(missionId, mission, stopCount, out drivingTimes, out busStopTimes,
            out string timetableUnavailableReason);
        int[] entering = ResolveStopIntArray(missionId, mission, "entering_passengers", mission.entering_passengers, stopCount, prison);
        int[] maxLeaving = ResolveStopIntArray(missionId, mission, "max_leaving_passengers", mission.max_leaving_passengers, stopCount, prison);
        string[] cameraRaw = RequireStopStringArray(missionId, mission, "bus_stop_cameras", mission.bus_stop_cameras, stopCount);
        SiiPlacement[] cameras = DecodeCameras(missionId, cameraRaw);
        string[] passengerModels = ResolvePassengerModels(missionId, mission, fs, stopCount);
        EnvironmentResolution environment = ResolveEnvironment(missionId, mission);
        VehicleResolution vehicle = ResolveVehicle(missionId, MissionCatalogLoader.Unquote(mission.vehicle_data), fs);

        RouteStopDefinition[] stops = BuildStops(missionId, map, rows, busStops, drivingTimes, busStopTimes,
            timetableAvailable, entering, maxLeaving, cameraRaw, cameras, passengerModels);
        RouteSpawnPose spawn = BuildSpawn(stops);
        (List<uint> questIndexes, List<Vec3> questPositions) = ResolveQuestPoints(missionId, map, mission);

        return new RouteDefinition {
            MissionId = missionId,
            MissionUnitName = mission.UnitName,
            RoutePath = entry.RoutePath,
            ControllerType = MissionCatalogLoader.Unquote(mission.controller_type),
            ControllerKind = entry.ControllerKind,
            ShortDesc = MissionCatalogLoader.Unquote(mission.short_desc),
            LongDesc = MissionCatalogLoader.Unquote(mission.long_desc),
            BusNumber = MissionCatalogLoader.Unquote(mission.bus_number),
            Tier = mission.tier,
            Rank = mission.rank,
            TimeLimit = mission.time_limit,
            BonusTimeLimit = mission.bonus_time_limit,
            MapName = MissionCatalogLoader.Unquote(mission.map_name),
            MapPath = string.IsNullOrEmpty(entry.MapPath) ? "/map/" + MissionCatalogLoader.Unquote(mission.map_name) + ".mbd" : entry.MapPath,
            VehicleUnitName = MissionCatalogLoader.Unquote(mission.vehicle_data),
            VehicleDataUnitName = vehicle.UnitName,
            VehicleSiiPath = vehicle.SiiPath,
            VehicleUnitNameMatchedCaseInsensitively = vehicle.MatchedCaseInsensitively,
            VehicleModelPath = vehicle.ModelPath,
            VehicleCollisionPath = vehicle.CollisionPath,
            VehicleCapacitySitting = vehicle.CapacitySitting,
            VehicleCapacityStanding = vehicle.CapacityStanding,
            TimeTablePath = timeTablePath,
            TimetableAvailable = timetableAvailable,
            TimetableUnavailableReason = timetableUnavailableReason,
            SunIndices = environment.SunIndices,
            SkyIndices = environment.SkyIndices,
            Suns = environment.Suns,
            Skies = environment.Skies,
            Icons = ResolveIcons(mission),
            PassengerModels = passengerModels,
            Stops = stops,
            Spawn = spawn,
            QuestNodeIndexes = questIndexes,
            QuestPointPositions = questPositions,
        };
    }

    static Mission LoadMissionUnit(MissionCatalogEntry entry, IVirtualFileSystem fs) {
        string path = MissionCatalogLoader.NormalizePath(entry.RoutePath);
        if (path.Length == 0) {
            throw new MissionDataException(entry.MissionId, "route_path", "任务条目缺少 route 路径");
        }
        if (!fs.Exists(path)) {
            throw new MissionDataException(entry.MissionId, "route_path", $"任务文件缺失: '{path}' 在 VFS 中不存在");
        }

        SiiNunit sii;
        try {
            sii = new SiiNunit(path, CoreUnitFactory.Instance, fs);
        } catch (MissionDataException) {
            throw;
        } catch (Exception ex) {
            throw new MissionDataException(entry.MissionId, "route_path", $"任务文件解析失败 '{path}': {ex.Message}", ex);
        }

        List<Mission> missions = sii.unitMap.Values.OfType<Mission>().ToList();
        if (missions.Count == 0) {
            throw new MissionDataException(entry.MissionId, "mission", $"'{path}' 中不存在 mission 单元");
        }
        if (missions.Count > 1) {
            throw new MissionDataException(entry.MissionId, "mission", $"'{path}' 中包含 {missions.Count} 个 mission 单元");
        }

        Mission mission = missions[0];
        if (!string.IsNullOrEmpty(entry.UnitName)
            && !string.Equals(mission.UnitName, entry.UnitName, StringComparison.OrdinalIgnoreCase)) {
            throw new MissionDataException(entry.MissionId, "mission",
                $"任务单元名不匹配: 目录条目为 '{entry.UnitName}'，'{path}' 中为 '{mission.UnitName}'");
        }
        return mission;
    }

    static SiiNunit LoadSiiDocument(IVirtualFileSystem fs, string path, string missionId, string field, string label) {
        if (string.IsNullOrEmpty(path)) {
            throw new MissionDataException(missionId, field, $"{label}路径为空");
        }
        if (!fs.Exists(path)) {
            throw new MissionDataException(missionId, field, $"{label}资源缺失: '{path}' 在 VFS 中不存在");
        }
        try {
            return new SiiNunit(path, CoreUnitFactory.Instance, fs);
        } catch (MissionDataException) {
            throw;
        } catch (Exception ex) {
            throw new MissionDataException(missionId, field, $"{label}解析失败 '{path}': {ex.Message}", ex);
        }
    }

    static List<StopRow> ResolveTimetableRows(string missionId, string timeTablePath, SiiNunit timetable, string[] pointers) {
        var rows = new List<StopRow>(pointers.Length);
        for (int i = 0; i < pointers.Length; i++) {
            string pointer = MissionCatalogLoader.Unquote(pointers[i]);
            if (pointer.Length == 0) {
                throw new MissionDataException(missionId, $"data_table[{i}]", $"站点指针为空（时刻表 '{timeTablePath}'）");
            }
            if (!timetable.unitMap.TryGetValue(pointer, out Unit unit)) {
                throw new MissionDataException(missionId, $"data_table[{i}]",
                    $"引用无法解析: '{pointer}'（时刻表 '{timeTablePath}' 中不存在该单元）");
            }
            if (unit is not BusLineData lineData) {
                throw new MissionDataException(missionId, $"data_table[{i}]",
                    $"引用单元 '{pointer}' 的类型为 '{unit.ClassName}'，期望 'bus_line_data'");
            }
            if (!lineData.HasNodeIndex) {
                throw new MissionDataException(missionId, $"data_table[{i}].node_index",
                    $"单元 '{pointer}' 缺少 node_index 或值非法（{lineData.nodeIndex}）");
            }
            rows.Add(new StopRow {
                Order = i,
                Pointer = pointer,
                StopId = (uint)lineData.nodeIndex,
            });
        }
        return rows;
    }

    static Dictionary<uint, BusStopRef> IndexBusStops(string missionId, MbdFile map) {
        var byStopId = new Dictionary<uint, BusStopRef>();
        for (int i = 0; i < map.origins.Length; i++) {
            if (map.origins[i] is not MbdFile.BusStop stop) {
                continue;
            }
            if (byStopId.TryGetValue(stop.stopID, out BusStopRef existing)) {
                throw new MissionDataException(missionId, "BusStop.stopID",
                    $"MBD 中 stopID {stop.stopID} 重复（origin {existing.OriginIndex} 与 {i}）");
            }
            byStopId[stop.stopID] = new BusStopRef((uint)i, stop);
        }
        return byStopId;
    }

    static void ResolveStopNodes(string missionId, MbdFile map, List<StopRow> rows, Dictionary<uint, BusStopRef> busStops) {
        foreach (StopRow row in rows) {
            if (!busStops.TryGetValue(row.StopId, out BusStopRef hit)) {
                throw new MissionDataException(missionId, $"data_table[{row.Order}].node_index",
                    $"BusStop 数据中不存在 stopID={row.StopId}（时刻表指针 '{row.Pointer}'；bus_line_data.node_index 的语义是 BusStop.stopID，不是 MBD 节点索引）");
            }
            if (hit.Stop.nodeIndex >= map.nodes.Length) {
                throw new MissionDataException(missionId, $"BusStop[{hit.OriginIndex}].nodeIndex",
                    $"节点索引 {hit.Stop.nodeIndex} 越界（MBD 节点数组长度 {map.nodes.Length}，nodeCount {map.nodeCount}，stopID={hit.Stop.stopID}）");
            }
            row.OriginIndex = hit.OriginIndex;
            row.Stop = hit.Stop;
            row.MbdNode = map.nodes[hit.Stop.nodeIndex];
        }
    }

    /// <summary>
    /// Resolves the per-stop driving/dwell time arrays. The shipped data contains bus-lane routes
    /// with <c>driving_times: 0</c> and <c>bus_stop_times: 0</c> (city3r); the original game runs
    /// those routes without a segment countdown instead of refusing them, so this is not an error.
    /// A partially specified pair, or a per-stop count that disagrees with the stop count, is still fatal.
    /// </summary>
    static bool ResolveStopTimes(string missionId, Mission mission, int stopCount,
        out int[] drivingTimes, out int[] busStopTimes, out string unavailableReason) {
        drivingTimes = mission.driving_times ?? [];
        busStopTimes = mission.bus_stop_times ?? [];
        int drivingDeclared = mission.GetDeclaredCount("driving_times");
        int stopDeclared = mission.GetDeclaredCount("bus_stop_times");
        bool drivingAbsent = drivingTimes.Length == 0;
        bool stopAbsent = busStopTimes.Length == 0;

        if (drivingAbsent && stopAbsent) {
            if (drivingDeclared > 0 || stopDeclared > 0) {
                throw new MissionDataException(missionId, "driving_times",
                    $"声明计数 driving_times={drivingDeclared}、bus_stop_times={stopDeclared}，但两个数组都没有条目；" +
                    "数据不完整，不能当作“缺时间线路”处理");
            }
            unavailableReason =
                "任务未提供 driving_times/bus_stop_times（声明计数 0、条目 0）；原版对缺时间的线路不进行分段倒计时";
            return false;
        }
        if (drivingAbsent || stopAbsent) {
            throw new MissionDataException(missionId, drivingAbsent ? "driving_times" : "bus_stop_times",
                $"driving_times 条目 {drivingTimes.Length} 与 bus_stop_times 条目 {busStopTimes.Length} 不匹配；" +
                "两者必须同时完整（每站一项）或同时缺省（不进行倒计时）");
        }

        // Present arrays must be complete: declared count (when written) and actual count == stop count.
        RequireStopIntArray(missionId, mission, "driving_times", drivingTimes, stopCount);
        RequireStopIntArray(missionId, mission, "bus_stop_times", busStopTimes, stopCount);
        unavailableReason = "";
        return true;
    }

    static int[] RequireStopIntArray(string missionId, Mission mission, string field, int[] values, int stopCount) {
        values ??= [];
        int declared = mission.GetDeclaredCount(field);
        if (declared >= 0 && declared != values.Length) {
            throw new MissionDataException(missionId, field,
                $"声明计数 {declared} 与实际条目数 {values.Length} 不一致；该字段必须每站一项");
        }
        if (values.Length != stopCount) {
            throw new MissionDataException(missionId, field,
                $"条目数 {values.Length} 与站数 {stopCount} 不一致（声明计数 {declared}）；该字段必须每站一项，不做补齐或回退");
        }
        return values;
    }

    /// <summary>
    /// Resolves a per-stop int array. Bus-lane routes must specify every stop (the shipped 39 routes do).
    /// The three shipped prison routes are the documented exception: they carry a single boarding count
    /// (<c>prison1/3/4</c> have <c>entering_passengers</c> 1 entry, <c>max_leaving_passengers</c> 0 entries)
    /// while the timetable has 13/11/8 stops. The original prison controller is a separate class with its
    /// own mission code, so the per-stop arrays are not required to be complete there. Missing entries are
    /// padded with 0 (no boarding / no alighting at that stop) rather than guessed from other stops; the
    /// declared count must still agree with the actual entry count. This is an inference from the shipped
    /// data, not from disassembly — see docs/scoring-development-plan.md §6.5.
    /// </summary>
    static int[] ResolveStopIntArray(string missionId, Mission mission, string field, int[] values, int stopCount, bool allowShort) {
        values ??= [];
        int declared = mission.GetDeclaredCount(field);
        if (declared >= 0 && declared != values.Length) {
            throw new MissionDataException(missionId, field,
                $"声明计数 {declared} 与实际条目数 {values.Length} 不一致；该字段必须每站一项");
        }
        if (values.Length == stopCount) {
            return values;
        }
        if (allowShort && values.Length < stopCount) {
            var padded = new int[stopCount];
            Array.Copy(values, padded, values.Length);
            return padded;
        }
        throw new MissionDataException(missionId, field,
            $"条目数 {values.Length} 与站数 {stopCount} 不一致（声明计数 {declared}）；该字段必须每站一项，不做补齐或回退");
    }

    static string[] RequireStopStringArray(string missionId, Mission mission, string field, string[] values, int stopCount) {
        values ??= [];
        int declared = mission.GetDeclaredCount(field);
        if (declared >= 0 && declared != values.Length) {
            throw new MissionDataException(missionId, field,
                $"声明计数 {declared} 与实际条目数 {values.Length} 不一致；该字段必须每站一项");
        }
        if (values.Length != stopCount) {
            throw new MissionDataException(missionId, field,
                $"条目数 {values.Length} 与站数 {stopCount} 不一致（声明计数 {declared}）；该字段必须每站一项，不做补齐或回退");
        }
        return values;
    }

    static SiiPlacement[] DecodeCameras(string missionId, string[] rawCameras) {
        var placements = new SiiPlacement[rawCameras.Length];
        for (int i = 0; i < rawCameras.Length; i++) {
            string raw = MissionCatalogLoader.Unquote(rawCameras[i]);
            if (!SiiPlacementText.TryParse(raw, out placements[i])) {
                throw new MissionDataException(missionId, $"bus_stop_cameras[{i}]", $"无法解析 placement: '{raw}'");
            }
        }
        return placements;
    }

    static string[] ResolvePassengerModels(string missionId, Mission mission, IVirtualFileSystem fs, int stopCount) {
        string[] raw = mission.passengers ?? [];
        var models = new string[stopCount];
        for (int i = 0; i < stopCount; i++) {
            if (i >= raw.Length) {
                // passengers is the one mission array that is not guaranteed to be one entry per
                // stop in the shipped data; a missing entry means "no passenger model", not zero.
                models[i] = "";
                continue;
            }
            string path = MissionCatalogLoader.NormalizePath(raw[i]);
            models[i] = path;
            if (path.Length > 0 && !fs.Exists(path)) {
                throw new MissionDataException(missionId, $"passengers[{i}]",
                    $"乘客模型资源缺失: '{path}' 在 VFS 中不存在");
            }
        }
        return models;
    }

    static string[] ResolveIcons(Mission mission) {
        string[] icons = mission.icons ?? [];
        var result = new string[icons.Length];
        for (int i = 0; i < icons.Length; i++) {
            result[i] = MissionCatalogLoader.Unquote(icons[i]);
        }
        return result;
    }

    static EnvironmentResolution ResolveEnvironment(string missionId, Mission mission) {
        int[] sunIndices = mission.sun_idxs ?? [];
        int[] skyIndices = mission.sky_idxs ?? [];
        if (sunIndices.Length == 0) {
            throw new MissionDataException(missionId, "sun_idx", "任务未提供 sun_idx（数组为空），无法确定太阳环境");
        }
        if (skyIndices.Length == 0) {
            throw new MissionDataException(missionId, "sky_idx", "任务未提供 sky_idx（数组为空），无法确定天空环境");
        }

        var suns = new SunDef[sunIndices.Length];
        for (int i = 0; i < sunIndices.Length; i++) {
            if (!SunSkyDatabase.TryGetSun(sunIndices[i], out suns[i])) {
                throw new MissionDataException(missionId, $"sun_idx[{i}]",
                    $"sun_data.def 中不存在索引 {sunIndices[i]}（{SunSkyDatabase.LastError}）");
            }
        }
        var skies = new SkyDef[skyIndices.Length];
        for (int i = 0; i < skyIndices.Length; i++) {
            if (!SunSkyDatabase.TryGetSky(skyIndices[i], out skies[i])) {
                throw new MissionDataException(missionId, $"sky_idx[{i}]",
                    $"sky_data.def 中不存在索引 {skyIndices[i]}（{SunSkyDatabase.LastError}）");
            }
        }
        return new EnvironmentResolution {
            SunIndices = sunIndices,
            SkyIndices = skyIndices,
            Suns = suns,
            Skies = skies,
        };
    }

    static VehicleResolution ResolveVehicle(string missionId, string requestedUnitName, IVirtualFileSystem fs) {
        if (string.IsNullOrEmpty(requestedUnitName)) {
            throw new MissionDataException(missionId, "vehicle_data", "任务缺少 vehicle_data");
        }

        List<string> files;
        try {
            files = fs.EnumerateFiles("vehicle", "*.sii")
                .Select(MissionCatalogLoader.NormalizePath)
                .Where(p => p.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
        } catch (Exception ex) {
            throw new MissionDataException(missionId, "vehicle_data", $"枚举 VFS 目录 'vehicle' 失败: {ex.Message}", ex);
        }

        var matches = new List<(string Path, string UnitName, Unit Unit)>();
        var failedFiles = new List<string>();
        foreach (string file in files) {
            try {
                var sii = new SiiNunit(file, CoreUnitFactory.Instance, fs);
                foreach (Unit unit in sii.unitMap.Values) {
                    if (string.Equals(unit.UnitName, requestedUnitName, StringComparison.OrdinalIgnoreCase)) {
                        matches.Add((file, unit.UnitName, unit));
                    }
                }
            } catch (Exception ex) {
                failedFiles.Add($"{file}: {ex.Message}");
            }
        }

        if (matches.Count == 0) {
            string failureHint = failedFiles.Count > 0 ? $"；其中 {failedFiles.Count} 个 .sii 解析失败（例如 {failedFiles[0]}）" : "";
            throw new MissionDataException(missionId, "vehicle_data",
                $"未在 VFS 'vehicle' 目录找到单元 '{requestedUnitName}'（扫描 {files.Count} 个 .sii，成功 {files.Count - failedFiles.Count}）{failureHint}");
        }
        if (matches.Count > 1) {
            string list = string.Join(", ", matches.Select(m => $"{m.Path}:{m.UnitName}"));
            throw new MissionDataException(missionId, "vehicle_data",
                $"单元 '{requestedUnitName}' 在 VFS 中命中 {matches.Count} 个文件，无法确定车辆: {list}");
        }

        var hit = matches[0];
        string className = hit.Unit.ClassName;
        if (!string.Equals(className, "driveable_vehicle_data", StringComparison.Ordinal)) {
            throw new MissionDataException(missionId, "vehicle_data",
                $"命中单元 '{hit.UnitName}'（{hit.Path}）的类型为 '{className}'，期望 'driveable_vehicle_data'");
        }

        string modelPath = MissionCatalogLoader.NormalizePath(hit.Unit.GetOptionalString("model") ?? "");
        if (modelPath.Length == 0) {
            throw new MissionDataException(missionId, "vehicle_data.model", $"车辆单元 '{hit.UnitName}' 缺少 model");
        }
        if (!fs.Exists(modelPath)) {
            throw new MissionDataException(missionId, "vehicle_data.model",
                $"车辆模型资源缺失: '{modelPath}' 在 VFS 中不存在（车辆 '{hit.UnitName}'，来源 '{hit.Path}'）");
        }

        string collisionPath = MissionCatalogLoader.NormalizePath(hit.Unit.GetOptionalString("collision") ?? "");
        if (collisionPath.Length == 0) {
            throw new MissionDataException(missionId, "vehicle_data.collision", $"车辆单元 '{hit.UnitName}' 缺少 collision");
        }
        if (!fs.Exists(collisionPath)) {
            throw new MissionDataException(missionId, "vehicle_data.collision",
                $"车辆碰撞资源缺失: '{collisionPath}' 在 VFS 中不存在（车辆 '{hit.UnitName}'，来源 '{hit.Path}'）");
        }

        bool caseInsensitive = !string.Equals(hit.UnitName, requestedUnitName, StringComparison.Ordinal);
        return new VehicleResolution {
            SiiPath = hit.Path,
            UnitName = hit.UnitName,
            MatchedCaseInsensitively = caseInsensitive,
            ModelPath = modelPath,
            CollisionPath = collisionPath,
            CapacitySitting = hit.Unit.GetOptionalInt("capacity_sitting") ?? 0,
            CapacityStanding = hit.Unit.GetOptionalInt("capacity_standing") ?? 0,
        };
    }

    static RouteStopDefinition[] BuildStops(string missionId, MbdFile map, List<StopRow> rows,
        Dictionary<uint, BusStopRef> busStops, int[] drivingTimes, int[] busStopTimes, bool timetableAvailable,
        int[] entering, int[] maxLeaving, string[] cameraRaw, SiiPlacement[] cameras, string[] passengerModels) {
        var stops = new RouteStopDefinition[rows.Count];
        int arrival = 0;
        for (int i = 0; i < rows.Count; i++) {
            StopRow row = rows[i];
            BusStopRef hit = busStops[row.StopId];
            MbdFile.BusStop busStop = hit.Stop;
            MbdNode node = map.nodes[busStop.nodeIndex];
            Vec3 forward = NormalizeDirection(node.direction);
            SiiPlacement camera = cameras[i];
            float cameraDistance = Distance(camera.Position, node.position);
            int drive = timetableAvailable ? drivingTimes[i] : -1;
            int dwell = timetableAvailable ? busStopTimes[i] : -1;
            int departure = timetableAvailable ? arrival + dwell : -1;

            string busStopDefName = "";
            BusStopDefEntry defEntry = BusStopDefLoader.GetModel(busStop.stopNum);
            if (defEntry != null) {
                busStopDefName = defEntry.Name ?? "";
            }

            stops[i] = new RouteStopDefinition {
                Order = row.Order,
                StopId = row.StopId,
                StopNum = busStop.stopNum,
                MbdNodeIndex = busStop.nodeIndex,
                BusStopOriginIndex = hit.OriginIndex,
                BusStopDefName = busStopDefName,
                Position = node.position,
                Direction = node.direction,
                Forward = forward,
                HeadingDegrees = HeadingDegrees(forward),
                PlannedDriveSeconds = drive,
                PlannedDwellSeconds = dwell,
                PlannedArrivalSeconds = timetableAvailable ? arrival : -1,
                PlannedDepartureSeconds = departure,
                EnteringPassengers = entering[i],
                MaxLeavingPassengers = maxLeaving[i],
                PassengerModelPath = passengerModels[i],
                TimetablePointer = row.Pointer,
                CameraPlacementRaw = MissionCatalogLoader.Unquote(cameraRaw[i]),
                CameraPlacement = camera,
                HasCameraPlacement = camera.HasRotation,
                CameraDistanceToStop = cameraDistance,
            };

            if (timetableAvailable && i + 1 < rows.Count) {
                arrival = departure + drivingTimes[i];
            }
        }

        // Docking heading: leg direction into the stop (previous → this), not the MBD node
        // direction. The node direction points at the platform/roadside (checked on the 35 parseable
        // bus lines: median difference to the leg direction is ~92°), so a bus aligned with it would
        // park across the road. The first stop uses the first leg so spawn and docking agree.
        for (int i = 0; i < stops.Length; i++) {
            Vec3 direction;
            if (i > 0) {
                direction = Subtract(stops[i].Position, stops[i - 1].Position);
            } else if (stops.Length > 1) {
                direction = Subtract(stops[1].Position, stops[0].Position);
            } else {
                direction = stops[i].Forward;
            }

            float length = MathF.Sqrt(direction.x * direction.x + direction.z * direction.z);
            Vec3 approach = length > 1e-4f && float.IsFinite(length)
                ? NormalizeDirection(direction)
                : stops[i].Forward;
            stops[i].ApproachForward = approach;
            stops[i].ApproachHeadingDegrees = HeadingDegrees(approach);
        }

        return stops;
    }

    static RouteSpawnPose BuildSpawn(RouteStopDefinition[] stops) {
        RouteStopDefinition first = stops[0];
        Vec3 forward = first.ApproachForward;
        string headingSource;
        if (stops.Length > 1) {
            float segmentHeading = first.ApproachHeadingDegrees;
            float difference = AngleDelta(first.HeadingDegrees, segmentHeading);
            headingSource =
                "朝向取首段（站0→站1）行车方向 " + segmentHeading.ToString("0.###", CultureInfo.InvariantCulture) +
                "°；首站 MBD node.direction 归一化朝向为 " + first.HeadingDegrees.ToString("0.###", CultureInfo.InvariantCulture) +
                "°，两者相差 " + difference.ToString("0.###", CultureInfo.InvariantCulture) +
                "°（站点 direction 指向站台/路侧，不是行车方向）";
        } else {
            headingSource = "只有 1 站，无首段方向，使用首站 MBD node.direction 归一化方向";
        }

        var spawn = new RouteSpawnPose {
            Position = first.Position,
            Forward = forward,
            HeadingDegrees = HeadingDegrees(forward),
            MbdNodeIndex = first.MbdNodeIndex,
        };

        string cameraText = first.HasCameraPlacement ? $"{first.CameraDistanceToStop:0.###} m" : "无";
        spawn.Evidence =
            "route/timetable SII 无 spawn/start/position 字段；起点位置取首站链 bus_line_data→BusStop.stopID=" +
            first.StopId + "→MBD node[" + first.MbdNodeIndex + "] 的 position；" + headingSource + "；" +
            "bus_stop_cameras[0] 解码位置距该节点 " + cameraText + "（站台电影机位，不是车辆位姿）；" +
            "未按最近站点猜测。";
        return spawn;
    }

    /// <summary>
    /// Resolves the MBD <c>quest_point_item</c> (origin 0x0D) origins that belong to this mission.
    /// Observed: the prison controller asserts a quest item ("to get the helicopter points from")
    /// during init (FUN_004e27f0), and the shipped bus1 map carries three quest points. Only the
    /// node indexes and positions are surfaced here; the helicopter pickup gameplay is not
    /// implemented (see docs/scoring-parity-report.md §8).
    /// </summary>
    static (List<uint> Indexes, List<Vec3> Positions) ResolveQuestPoints(string missionId, MbdFile map, Mission mission) {
        var indexes = new List<uint>();
        var positions = new List<Vec3>();

        string unitName = MissionCatalogLoader.Unquote(mission.UnitName);
        string shortName = unitName.StartsWith("mission.", StringComparison.OrdinalIgnoreCase)
            ? unitName["mission.".Length..]
            : unitName;

        foreach (Origin origin in map.origins) {
            if (origin is not MbdFile.QuestPoint quest) {
                continue;
            }
            string questMission = quest.missionName == 0 ? string.Empty : Token.GetString(quest.missionName);
            if (!MatchesQuestMission(questMission, missionId, unitName, shortName)) {
                continue;
            }
            foreach (uint nodeIndex in quest.nodeIndexs) {
                // Corrupt/partial map data must not fail route assembly; only skip out-of-range nodes.
                if (nodeIndex >= map.nodes.Length) {
                    continue;
                }
                indexes.Add(nodeIndex);
                positions.Add(map.nodes[(int)nodeIndex].position);
            }
        }

        return (indexes, positions);
    }

    static bool MatchesQuestMission(string questMission, string missionId, string unitName, string shortName) {
        return string.Equals(questMission, missionId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(questMission, unitName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(questMission, shortName, StringComparison.OrdinalIgnoreCase);
    }

    static bool IsValidDirection(Vec3 direction) {
        return direction.x != 0f || direction.y != 0f || direction.z != 0f;
    }

    static Vec3 NormalizeDirection(Vec3 direction) {
        float length = MathF.Sqrt(direction.x * direction.x + direction.y * direction.y + direction.z * direction.z);
        if (length <= 1e-8f || !float.IsFinite(length)) {
            return new Vec3(0f, 0f, 1f);
        }
        return new Vec3(direction.x / length, direction.y / length, direction.z / length);
    }

    /// <summary>atan2(x, z) in degrees: 0° = +Z, 90° = +X (matches the vehicle/model forward axis).</summary>
    static float HeadingDegrees(Vec3 direction) {
        return MathF.Atan2(direction.x, direction.z) * RadToDeg;
    }

    static float AngleDelta(float a, float b) {
        float delta = (a - b) % 360f;
        if (delta > 180f) {
            delta -= 360f;
        } else if (delta < -180f) {
            delta += 360f;
        }
        return MathF.Abs(delta);
    }

    static float Distance(Vec3 a, Vec3 b) {
        float dx = a.x - b.x;
        float dy = a.y - b.y;
        float dz = a.z - b.z;
        return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    static Vec3 Subtract(Vec3 a, Vec3 b) => new(a.x - b.x, a.y - b.y, a.z - b.z);

    sealed class StopRow {
        public int Order;
        public string Pointer = "";
        public uint StopId;
        public uint OriginIndex;
        public MbdFile.BusStop Stop;
        public MbdNode MbdNode;
    }

    sealed class BusStopRef {
        public uint OriginIndex;
        public MbdFile.BusStop Stop;
        public BusStopRef(uint originIndex, MbdFile.BusStop stop) {
            OriginIndex = originIndex;
            Stop = stop;
        }
    }

    sealed class EnvironmentResolution {
        public int[] SunIndices = [];
        public int[] SkyIndices = [];
        public SunDef[] Suns = [];
        public SkyDef[] Skies = [];
    }

    sealed class VehicleResolution {
        public string SiiPath = "";
        public string UnitName = "";
        public bool MatchedCaseInsensitively;
        public string ModelPath = "";
        public string CollisionPath = "";
        public int CapacitySitting;
        public int CapacityStanding;
    }
}
