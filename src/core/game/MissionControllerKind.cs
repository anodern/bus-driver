namespace BusDriver.Core.Game;

/// <summary>任务控制器类型。原版按 route SII 的 controller_type 选择控制器。</summary>
public enum MissionControllerKind {
    Unknown = 0,
    BusLane = 1,
    Prison = 2,
}

public static class MissionControllerTypes {
    public const string BusLane = "bus_lane_mission_ctrl";
    public const string Prison = "prison_mission_ctrl";

    public static MissionControllerKind Parse(string controllerType) {
        string value = (controllerType ?? "").Trim();
        if (string.Equals(value, BusLane, System.StringComparison.Ordinal)) {
            return MissionControllerKind.BusLane;
        }
        if (string.Equals(value, Prison, System.StringComparison.Ordinal)) {
            return MissionControllerKind.Prison;
        }
        return MissionControllerKind.Unknown;
    }

    public static string ToText(MissionControllerKind kind) => kind switch {
        MissionControllerKind.BusLane => BusLane,
        MissionControllerKind.Prison => Prison,
        _ => "unknown",
    };
}
