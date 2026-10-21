using UI = BusDriver.Core.fs.units.UI;

namespace BusDriver.Core.fs.units {
    /// <summary>
    /// Full runtime unit factory: every SII unit class the game assembly knows about.
    /// <para>
    /// This file is intentionally Godot-side only (it references camera/UI units) and is excluded
    /// from the headless smoke project. Headless tools use <see cref="CoreUnitFactory"/> instead and
    /// pass <see cref="Instance"/> explicitly when loading runtime vehicle data.
    /// </para>
    /// </summary>
    public sealed class GameUnitFactory : IUnitFactory {
        public static readonly GameUnitFactory Instance = new();

        public Unit Create(string className) {
            Unit a;
            switch (className) {
                case "ui::window": a = new UI.Window(); break;
                case "ui::group": a = new UI.Group(); break;
                case "ui::text_common": a = new UI.TextCommon(); break;
                case "ui::text": a = new UI.Text(); break;
                case "ui::frame_common": a = new UI.FrameCommon(); break;
                case "ui::button": a = new UI.Button(); break;
                case "ui::button_common": a = new UI.ButtonCommon(); break;
                case "ui_blinking_button": a = new UiBlinkingButton(); break;
                case "main_menu": a = new MainMenu(); break;
                case "loading": a = new Loading(); break;
                case "intro_menu": a = new IntroMenu(); break;
                case "bug_report_hdl": a = new BugReport(); break;
                case "options_menu": a = new OptionsMenu(); break;
                case "shared_menu": a = new SharedMenu(); break;
                case "mission_selection": a = new MissionSelection(); break;
                case "mission": a = new Mission(); break;
                case "high_score_data_table": a = new HighScoreDataTable(); break;
                case "high_score_data": a = new HighScoreData(); break;
                case "actor_behind_camera": a = new ActorBehindCamera(); break;
                case "actor_driver_camera": a = new ActorDriverCamera(); break;
                case "city_data": a = new CityData(); break;
                case "menu_scene_data": a = new MenuSceneData(); break;
                case "driver_recorder": a = new DriverRecorder(); break;
                case "driver_recorder_entry": a = new DriverRecorderEntry(); break;
                case "bus_line_data_table": a = new BusLineDataTable(); break;
                case "bus_line_data": a = new BusLineData(); break;
                case "brakes_data": a = new BrakesData(); break;
                case "chasis_data": a = new ChasisData(); break;
                case "engine_data": a = new EngineData(); break;
                case "transmission_data": a = new TransmissionData(); break;
                case "sound_group_data": a = new SoundGroupData(); break;
                case "sound_data": a = new SoundData(); break;
                case "sound_engine_data": a = new SoundEngineData(); break;
                case "wheel_data": a = new WheelData(); break;
                case "pacejka_data": a = new PacejkaData(); break;
                case "advert_msg": a = new AdvertMsg(); break;
                case "ui::consolehdl": a = new UI.Consolehdl(); break;
                case "ui::logview": a = new UI.Logview(); break;
                case "ui::historyline": a = new UI.Historyline(); break;
                case "ui::tooltip": a = new UI.Tooltip(); break;
                case "ui::inputline_common": a = new UI.InputlineCommon(); break;
                case "game_hud": a = new GameHud(); break;
                case "ui::portal": a = new UI.Portal(); break;
                case "ui_kbd_button": a = new UiKbdButton(); break;
                case "ui_gauge": a = new UiGauge(); break;
                case "ui_map": a = new UiMap(); break;
                case "ui_map_overlay": a = new UiMapOverlay(); break;
                case "ui_pip": a = new UiPip(); break;
                case "editor_help_hdl": a = new EditorHelpHdl(); break;
                case "ui::droplist_common": a = new UI.DroplistCommon(); break;
                case "ui::list_common": a = new UI.ListCommon(); break;
                case "editor_hud_hdl": a = new EditorHudHdl(); break;
                case "ui_no_focus_button": a = new UiNoFocusButton(); break;
                case "maudiohdl": a = new Maudiohdl(); break;
                case "driveable_vehicle_data": a = new DriveableVehicleData(); break;
                default:
                    System.Diagnostics.Debug.WriteLine("未知类：" + className);
                    a = new CommonUnit();
                    break;
            }
            return a;
        }
    }
}
