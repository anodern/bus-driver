using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
namespace BusDriver.Core.fs.units {
    [UnitValue("driveable_vehicle_data")]
    public class DriveableVehicleData : Unit {
        public override string ClassName => "driveable_vehicle_data";

        [UnitValue("model")]
        public string model;

        [UnitValue("animated_model")]
        public string animatedModel;

        [UnitValue("collision")]
        public string collision;

        [UnitValue("fwheel_model")]
        public string fwheelModel;

        [UnitValue("rwheel_model")]
        public string rwheelModel;

        [UnitValue("wheel_mass")]
        public float wheelMass;

        [UnitValue("chasis_data")]
        public ChasisData chasisData;

        [UnitValue("wheel_data")]
        public WheelData wheelData;

        [UnitValue("engine_data")]
        public EngineData engineData;

        [UnitValue("transmission_data")]
        public TransmissionData transmissionData;

        [UnitValue("brakes_data")]
        public BrakesData brakesData;

        [UnitValue("sdata_ext")]
        public SoundData sdataExt;

        [UnitValue("sdata_int")]
        public SoundData sdataInt;

        [UnitValue("door_open")]
        public string doorOpen;

        [UnitValue("door_close")]
        public string doorClose;

        [UnitValue("wipers")]
        public string wipers;

        [UnitValue("camera_behind")]
        public ActorBehindCamera cameraBehind;

        [UnitValue("camera_front")]
        public ActorBehindCamera cameraFront;

        [UnitValue("camera_door")]
        public ActorBehindCamera camera_door;

        [UnitValue("camera_start")]
        public ActorBehindCamera camera_start;

        [UnitValue("camera_driver")]
        public ActorDriverCamera camera_driver;

        [UnitValue("capacity_sitting")]
        public int capacitySitting;

        [UnitValue("capacity_standing")]
        public int capacityStanding;

        public override void Init(Dictionary<string, Unit> unit) {
            //throw new NotImplementedException();

            model = rawData["model"];
            animatedModel = rawData["animated_model"];
            collision = rawData["collision"];
            fwheelModel = rawData["fwheel_model"];
            rwheelModel = rawData["rwheel_model"];

            wheelMass = rawData["wheel_mass"].AsFloat;

            //chasisData = rawData["chasis_data"];
            //wheelData = rawData["wheel_data"];
            //engineData = rawData["engine_data"];
            //transmissionData = rawData["transmission_data"];
            //brakesData = rawData["brakes_data"];
            //sdataExt = rawData["sdata_ext"];
            //sdataInt = rawData["sdata_int"];

            doorOpen = rawData["door_open"];
            doorClose = rawData["door_close"];
            wipers = rawData["wipers"];

            //camera_behind = rawData["camera_behind"];
            //camera_front = rawData["camera_front"];
            //camera_door = rawData["camera_door"];
            //camera_start = rawData["camera_start"];
            //camera_driver = rawData["camera_driver"];

            capacitySitting = rawData["capacity_sitting"].AsInt;
            capacityStanding = rawData["capacity_standing"].AsInt;
        }
    }
}
