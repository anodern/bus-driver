using System.Collections.Generic;

namespace BusDriver.Core.fs.units {
    public class Mission: Unit {
        public override string ClassName => "mission";
        public string controller_type; //{bus_lane_mission_ctrl,prison_mission_ctrl}
        public string short_desc;
        public string long_desc;
        public string map_name;
        public int time_limit;
        public int bonus_time_limit;
        public int sun_idx;
        public int[] sun_idxs;
        public int sky_idx;
        public int[] sky_idxs;
        public int tier;
        public int rank;
        public int overlay_offset_x;
        public int overlay_offset_y;
        public string vehicle_data;
        public string bus_number;
        public string time_table_name;
        public int bus_stop_camera;
        public string[] bus_stop_cameras;
        public int entering_passenger;
        public int[] entering_passengers;
        public int max_leaving_passenger;
        public int[] max_leaving_passengers;
        public int driving_time;
        public int[] driving_times;
        public int bus_stop_time;
        public int[] bus_stop_times;
        public int icon;
        public string[] icons;
        public int passenger;
        public string[] passengers;

        public override void Init(Dictionary<string, Unit> unit) {
            short_desc = rawData["short_desc"];
            long_desc = rawData["long_desc"];
            tier = rawData["tier"].AsInt;
            rank = rawData["rank"].AsInt;
            overlay_offset_x = rawData["overlay_offset_x"].AsInt;
            overlay_offset_y = rawData["overlay_offset_y"].AsInt;
            vehicle_data = rawData["vehicle_data"];
        }

        public void LoadAll() {
            controller_type = rawData["controller_type"];
            map_name = rawData["map_name"];
            time_limit = rawData["time_limit"].AsInt;
            bonus_time_limit = rawData["bonus_time_limit"].AsInt;

            sun_idx = rawData["sun_idx"].AsInt;
            sun_idxs = new int[sun_idx];
            for (int i = 0; i < sun_idx; i++) {
                sun_idxs[i] = rawData["sun_idx[" + i + "]"].AsInt;
            }

            sky_idx = rawData["sky_idx"].AsInt;
            sky_idxs = new int[sky_idx];
            for (int i = 0; i < sky_idx; i++) {
                sky_idxs[i] = rawData["sky_idx[" + i + "]"].AsInt;
            }

            bus_number = rawData["bus_number"];
            time_table_name = rawData["time_table_name"];

            bus_stop_camera = rawData["bus_stop_cameras"].AsInt;
            bus_stop_cameras = new string[bus_stop_camera];
            for (int i = 0; i<bus_stop_camera; i++) {
                bus_stop_cameras[i] = rawData["bus_stop_cameras["+i+"]"];
            }

            entering_passenger = rawData["entering_passengers"].AsInt;
            entering_passengers = new int[entering_passenger];
            for (int i = 0; i<entering_passenger; i++) {
                entering_passengers[i] = rawData["entering_passengers["+i+"]"].AsInt;
            }

            max_leaving_passenger = rawData["max_leaving_passengers"].AsInt;
            max_leaving_passengers = new int[max_leaving_passenger];
            for (int i = 0; i<max_leaving_passenger; i++) {
                max_leaving_passengers[i] = rawData["max_leaving_passengers["+i+"]"].AsInt;
            }

            driving_time = rawData["driving_times"].AsInt;
            driving_times = new int[driving_time];
            for (int i = 0; i<driving_time; i++) {
                driving_times[i] = rawData["driving_times["+i+"]"].AsInt;
            }

            bus_stop_time = rawData["bus_stop_times"].AsInt;
            bus_stop_times = new int[bus_stop_time];
            for (int i = 0; i<bus_stop_time; i++) {
                bus_stop_times[i] = rawData["bus_stop_times["+i+"]"].AsInt;
            }

            passenger = rawData["passengers"].AsInt;
            passengers = new string[passenger];
            for (int i = 0; i<passenger; i++) {
                passengers[i] = rawData["passengers["+i+"]"];
            }
        }
    }
}
