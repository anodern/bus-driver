using System.Collections.Generic;

namespace BusDriver.Core.fs.units {
    public class SoundGroupData: Unit {
        public override string ClassName => "sound_group_data";

        [UnitValue("idle")]
        public SoundEngineData Idle { get; set; }

        [UnitValue("tick")]
        public SoundEngineData Tick { get; set; }

        [UnitValue("low_freq")]
        public SoundEngineData LowFreq { get; set; }

        [UnitValue("high_freq")]
        public SoundEngineData HighFreq { get; set; }

        [UnitValue("air_brake")]
        public SoundData[] AirBrake { get; set; }

        [UnitValue("horn")]
        public SoundData Horn { get; set; }

        [UnitValue("change_gear")]
        public SoundData ChangeGear { get; set; }

        [UnitValue("crash_metal")]
        public SoundData[] CrashMetal { get; set; }

        [UnitValue("crash_soft")]
        public SoundData[] CrashSoft { get; set; }

        [UnitValue("crash_scratch")]
        public SoundData[] CrashScratch { get; set; }

        [UnitValue("passenger_scream")]
        public SoundData[] PassengerScream { get; set; }

        [UnitValue("door_open")]
        public SoundData DoorOpen { get; set; }

        [UnitValue("door_close")]
        public SoundData DoorClose { get; set; }

        [UnitValue("exit_request")]
        public SoundData ExitRequest { get; set; }

        [UnitValue("money")]
        public SoundData Money { get; set; }

        [UnitValue("minus_bonus")]
        public SoundData MinusBonus { get; set; }

        [UnitValue("plus_bonus")]
        public SoundData PlusBonus { get; set; }

        [UnitValue("passenger_happy")]
        public SoundData PassengerHappy { get; set; }

        [UnitValue("passenger_unhappy")]
        public SoundData PassengerUnhappy { get; set; }

        [UnitValue("passenger_enter")]
        public SoundData PassengerEnter { get; set; }

        [UnitValue("next_stop")]
        public SoundData NextStop { get; set; }

        [UnitValue("current_stop")]
        public SoundData CurrentStop { get; set; }

        [UnitValue("reverse")]
        public SoundData Reverse { get; set; }

        [UnitValue("blinker")]
        public SoundData Blinker { get; set; }

        public override void Init(Dictionary<string, Unit> unit) {

        }
    }
}
