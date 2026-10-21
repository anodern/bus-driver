using System.Collections.Generic;

namespace BusDriver.Core.fs.units {
    public class Mission: Unit {
        public override string ClassName => "mission";

        /// <summary>控制器类名（bus_lane_mission_ctrl / prison_mission_ctrl）；原版据此选择任务控制器。</summary>
        public string controller_type = "";
        public string short_desc = "";
        public string long_desc = "";
        public string map_name = "";
        public int time_limit;
        public int bonus_time_limit;

        /// <summary>显式声明的 sun_idx 元素数（SII 中 `sun_idx: N`）。</summary>
        public int sun_idx;
        public int[] sun_idxs = [];
        /// <summary>显式声明的 sky_idx 元素数（SII 中 `sky_idx: N`）。</summary>
        public int sky_idx;
        public int[] sky_idxs = [];
        public int tier;
        public int rank;
        public int overlay_offset_x;
        public int overlay_offset_y;
        public string vehicle_data = "";
        public string bus_number = "";
        public string time_table_name = "";
        public int bus_stop_camera;
        public string[] bus_stop_cameras = [];
        public int entering_passenger;
        public int[] entering_passengers = [];
        public int max_leaving_passenger;
        public int[] max_leaving_passengers = [];
        public int driving_time;
        public int[] driving_times = [];
        public int bus_stop_time;
        public int[] bus_stop_times = [];
        public int icon;
        public string[] icons = [];
        public int passenger;
        public string[] passengers = [];

        public override void Init(Dictionary<string, Unit> unit) {
            LoadAll();
        }

        /// <summary>
        /// Reads every route field. Archived SII stores the arrays as an explicit count line
        /// (<c>driving_times: 5</c>) followed by indexed entries (<c>driving_times[0]: 6</c>);
        /// <see cref="Unit.GetDeclaredCount"/> exposes the count and <see cref="Unit.GetIntArray"/>
        /// the entries, so both are kept instead of one overwriting the other.
        /// </summary>
        public void LoadAll() {
            if (rawData == null) {
                return;
            }

            controller_type = GetOptionalString("controller_type") ?? "";
            short_desc = GetOptionalString("short_desc") ?? "";
            long_desc = GetOptionalString("long_desc") ?? "";
            map_name = GetOptionalString("map_name") ?? "";
            time_limit = GetOptionalInt("time_limit") ?? 0;
            bonus_time_limit = GetOptionalInt("bonus_time_limit") ?? 0;

            sun_idxs = GetIntArray("sun_idx");
            sun_idx = CountOrLength("sun_idx", sun_idxs.Length);
            sky_idxs = GetIntArray("sky_idx");
            sky_idx = CountOrLength("sky_idx", sky_idxs.Length);

            tier = GetOptionalInt("tier") ?? 0;
            rank = GetOptionalInt("rank") ?? 0;
            overlay_offset_x = GetOptionalInt("overlay_offset_x") ?? 0;
            overlay_offset_y = GetOptionalInt("overlay_offset_y") ?? 0;
            vehicle_data = GetOptionalString("vehicle_data") ?? "";
            bus_number = GetOptionalString("bus_number") ?? "";
            time_table_name = GetOptionalString("time_table_name") ?? "";

            bus_stop_cameras = GetStringArray("bus_stop_cameras");
            bus_stop_camera = CountOrLength("bus_stop_cameras", bus_stop_cameras.Length);

            entering_passengers = GetIntArray("entering_passengers");
            entering_passenger = CountOrLength("entering_passengers", entering_passengers.Length);

            max_leaving_passengers = GetIntArray("max_leaving_passengers");
            max_leaving_passenger = CountOrLength("max_leaving_passengers", max_leaving_passengers.Length);

            driving_times = GetIntArray("driving_times");
            driving_time = CountOrLength("driving_times", driving_times.Length);

            bus_stop_times = GetIntArray("bus_stop_times");
            bus_stop_time = CountOrLength("bus_stop_times", bus_stop_times.Length);

            icons = GetStringArray("icons");
            icon = CountOrLength("icons", icons.Length);

            passengers = GetStringArray("passengers");
            passenger = CountOrLength("passengers", passengers.Length);
        }

        int CountOrLength(string key, int arrayLength) {
            int declared = GetDeclaredCount(key);
            return declared >= 0 ? declared : arrayLength;
        }
    }
}
