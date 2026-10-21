using System;

namespace BusDriver.Core.Game;

/// <summary>
/// Engine-independent mission/route data error. The message names the mission, the SII field (or
/// the derived MBD field) and the concrete reason, so the smoke runner can print an actionable
/// failure and return a non-zero exit code instead of falling back to defaults.
/// </summary>
public sealed class MissionDataException : Exception {
    public string MissionId { get; }
    public string Field { get; }
    public string Detail { get; }

    public MissionDataException(string missionId, string field, string detail)
        : base($"任务 '{missionId}' 字段 '{field}': {detail}") {
        MissionId = missionId;
        Field = field;
        Detail = detail;
    }

    public MissionDataException(string missionId, string field, string detail, Exception inner)
        : base($"任务 '{missionId}' 字段 '{field}': {detail}", inner) {
        MissionId = missionId;
        Field = field;
        Detail = detail;
    }
}
