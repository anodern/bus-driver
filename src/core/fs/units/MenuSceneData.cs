using System.Collections.Generic;

namespace BusDriver.Core.fs.units {
    public class MenuSceneData: Unit {
        public override string ClassName => "menu_scene_data";
        public Unit windowLink;

		public List<string> feasibleBuses;
		public int sunIdx;
		public int skyIdx;
		public string recordedDriveData;
		public string cameraStartTimer;
		public string cameraEndTimer;
		public string fadeInTimer;
		public string fadeOutTimer;
		public string cameraStartPlacement;
		public string cameraEndPlacement;

		/*
	feasible_buses[]: "vehicle.generic1"
	feasible_buses[]: "vehicle.remark2"

	sun_idx: 8
	sky_idx: 8

	recorded_drive_data:	"/def/menu/fulwell/smile_record.sii"

	# FIXME: The time is unknown, yet.
	camera_start_timer:	2.0
	camera_end_timer:	12.0
	fade_in_timer:	1
	fade_out_timer:	1	
	camera_start_placement:	(-76, 44, -40) ( 0.5601;  0.0000,  0.8284,  0.0000)
	camera_end_placement:	(-50, 32.5, -36) ( 0.5601;  0.0000,  0.8284,  0.0000)
        */

		public override void Init(Dictionary<string, Unit> unit) {
            if (rawData.HasKey("window_link")) {
                unit.TryGetValue(rawData["window_link"], out windowLink);
            }
        }
    }
}
