using BusDriver.Core;
using BusDriver.Core.fs;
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

        /// <summary>Rolling radius in metres from SII; 0 when absent or unset.</summary>
        [UnitValue("wheel_radius")]
        public float wheelRadius;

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

        /// <summary>
        /// Exterior sound group (<c>sound_group_data</c>) referenced by <c>sdata_ext</c>. Usually
        /// defined in a separate <c>def/vehicle/sound/*.sii</c> document, hence the external
        /// <see cref="SiiSoundGroupResolver"/> fallback in <see cref="Init"/>.
        /// </summary>
        [UnitValue("sdata_ext")]
        public SoundGroupData sdataExt;

        /// <summary>Interior sound group (<c>sdata_int</c>); normally an empty group in the data.</summary>
        [UnitValue("sdata_int")]
        public SoundGroupData sdataInt;

        [UnitValue("door_open")]
        public string doorOpen;

        [UnitValue("door_close")]
        public string doorClose;

        [UnitValue("wipers")]
        public string wipers;

        [UnitValue("camera_behind")]
        public ActorBehindCamera cameraBehind;

        [UnitValue("camera_orbit")]
        public ActorBehindCamera cameraOrbit;

        [UnitValue("camera_front")]
        public ActorBehindCamera cameraFront;

        [UnitValue("camera_door")]
        public ActorBehindCamera camera_door;

        [UnitValue("camera_start")]
        public ActorBehindCamera camera_start;

        [UnitValue("camera_driver")]
        public ActorDriverCamera camera_driver;

        [UnitValue("camera_cabin")]
        public ActorBehindCamera camera_cabin;

        [UnitValue("capacity_sitting")]
        public int capacitySitting;

        [UnitValue("capacity_standing")]
        public int capacityStanding;

        public override void Init(Dictionary<string, Unit> unit) {
            //throw new NotImplementedException();

            model = SiiPath(rawData["model"]);
            animatedModel = SiiPath(rawData["animated_model"]);
            collision = SiiPath(rawData["collision"]);
            fwheelModel = SiiPath(rawData["fwheel_model"]);
            rwheelModel = SiiPath(rawData["rwheel_model"]);

            wheelMass = rawData.HasKey("wheel_mass") ? rawData["wheel_mass"].AsFloat : 0f;
            wheelRadius = rawData.HasKey("wheel_radius") ? rawData["wheel_radius"].AsFloat : 0f;

            chasisData = Resolve<ChasisData>("chasis_data", unit);
            wheelData = Resolve<WheelData>("wheel_data", unit);
            engineData = Resolve<EngineData>("engine_data", unit);
            transmissionData = Resolve<TransmissionData>("transmission_data", unit);
            brakesData = Resolve<BrakesData>("brakes_data", unit);
            // Sound groups live in def/vehicle/sound/*.sii, outside the driveable document. Resolve
            // in-document references first, then fall back to the cross-file sound-unit index.
            sdataExt = Resolve<SoundGroupData>("sdata_ext", unit)
                       ?? ResolveExternalSoundGroup("sdata_ext");
            sdataInt = Resolve<SoundGroupData>("sdata_int", unit)
                       ?? ResolveExternalSoundGroup("sdata_int");

            // Optional named animations: normalize the path form consistently with model/animated_model,
            // and tolerate vehicles that omit any of them.
            doorOpen = SiiOptionalPath("door_open");
            doorClose = SiiOptionalPath("door_close");
            wipers = SiiOptionalPath("wipers");

            cameraBehind = Resolve<ActorBehindCamera>("camera_behind", unit);
            cameraOrbit = Resolve<ActorBehindCamera>("camera_orbit", unit);
            cameraFront = Resolve<ActorBehindCamera>("camera_front", unit);
            camera_door = Resolve<ActorBehindCamera>("camera_door", unit);
            camera_start = Resolve<ActorBehindCamera>("camera_start", unit);
            camera_driver = Resolve<ActorDriverCamera>("camera_driver", unit);
            camera_cabin = Resolve<ActorBehindCamera>("camera_cabin", unit);

            capacitySitting = rawData["capacity_sitting"].AsInt;
            capacityStanding = rawData["capacity_standing"].AsInt;
        }

        /// <summary>
        /// Resolves a referenced nested unit by name from the unit map. Returns null when the key is
        /// absent or the referenced unit cannot be found / is the wrong type (defensive: never throws).
        /// </summary>
        private T Resolve<T>(string key, Dictionary<string, Unit> unit) where T : Unit {
            if (rawData == null || !rawData.HasKey(key)) {
                return null;
            }
            string name = rawData[key];
            if (string.IsNullOrWhiteSpace(name)) {
                return null;
            }
            name = name.Trim().Trim('"');
            if (unit != null && unit.TryGetValue(name, out Unit u)) {
                return u as T;
            }

            if (typeof(T) == typeof(ActorBehindCamera) || typeof(T) == typeof(ActorDriverCamera)) {
                return SiiCameraUnitResolver.TryGet<T>(name);
            }

            return null;
        }

        /// <summary>
        /// Resolves a <c>sound_group_data</c> reference from the cross-file definition index. The
        /// driveable SII only names the unit; the group itself is defined under
        /// <c>def/vehicle/sound/*.sii</c>.
        /// </summary>
        private SoundGroupData ResolveExternalSoundGroup(string key) {
            if (rawData == null || !rawData.HasKey(key)) {
                return null;
            }
            string name = rawData[key];
            if (string.IsNullOrWhiteSpace(name)) {
                return null;
            }
            return SiiSoundGroupResolver.TryGet<SoundGroupData>(name);
        }

        static string SiiPath(string value) {
            if (string.IsNullOrWhiteSpace(value)) {
                return value;
            }
            return GamePaths.NormalizeRelativePath(value);
        }

        /// <summary>Optional SII path: returns null when the key is absent or blank (never throws).</summary>
        string SiiOptionalPath(string key) {
            if (rawData == null || !rawData.HasKey(key)) {
                return null;
            }
            return SiiPath(rawData[key]);
        }
    }
}
