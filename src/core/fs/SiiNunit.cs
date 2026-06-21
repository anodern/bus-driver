using BusDriver.Core;
using BusDriver.Core.fs.units;
using SimpleJSON;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UI = BusDriver.Core.fs.units.UI;

namespace BusDriver.Core.fs {
    public class SiiNunit {
        public Dictionary<string, Unit> unitMap;
        public Dictionary<string, Unit> root;
        public Unit baseUnit;

        public SiiNunit(string path) {
            unitMap = new Dictionary<string, Unit>();
            var fullPath = File.Exists(path) ? path : GamePaths.CombineBase(path);
            StreamReader sr = new(fullPath);
            string temp = sr.ReadLine();
            if (temp.Contains("SiiNunit")) {
                if (!temp.Contains("{")) {
                    temp=sr.ReadLine();
                    if (!temp.Contains("{")) {
                        throw new Exception("不是有效的SiiNunit");
                    }
                }
            } else {
                throw new Exception("不是有效的SiiNunit");
            }

            bool exit = false;
            while (!sr.EndOfStream) {
                int t;
                StringBuilder sbName = new StringBuilder();

                while ((t = sr.Read()) != '{') {
                    if (sr.EndOfStream) { 
                        exit=true; 
                        break; 
                    }
                    sbName.Append((char)t);
                }
                if (exit) {
                    break;
                }

                string cName = sbName.ToString().Replace("\n", "").Replace("\r", "");

                string detail = null;
                if (t == '{') {
                    //开始unit
                    StringBuilder sb = new();
                    while ((t = sr.Read()) != '}') {
                        if (sr.EndOfStream) { 
                            exit=true; 
                            break; 
                        }
                        sb.Append((char)t);
                    }
                    if (exit) {
                        break;
                    }
                    detail = sb.ToString();
                    // 正则去除注释 #xxxx
                }

                int ind = cName.LastIndexOf(':');
                string className = cName[..ind].Trim();

                Unit a = GetEmptyUnit(className);
                a.UnitName = cName.Substring(ind + 1, cName.Length - ind - 1).Trim().Trim('"');
                a.rawData = GetKeyValues(detail);
                unitMap.Add(a.UnitName, a);
            }

            sr.Close();
            try {
                LinkNodes();
            } catch (Exception e) { 
                System.Diagnostics.Debug.WriteLine(e.Message);
                throw; 
            }
        }

        private Unit GetEmptyUnit(string className) {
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
                case "actor_cockpit_camera": a = new ActorCockpitCamera(); break;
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
            };
            return a;
        }

        private void LinkNodes() {
            foreach (KeyValuePair<string, Unit> kvp in unitMap) {
                try {
                    kvp.Value.Init(unitMap);
                } catch (Exception e) {
                    throw e;
                }
            }

            root = new Dictionary<string, Unit>();
            foreach (KeyValuePair<string, Unit> kvp in unitMap) {
                if (!kvp.Value.rawData.HasKey("my_parent")) {
                    root.Add(kvp.Key, kvp.Value);
                } else {
                    string na = kvp.Value.rawData["my_parent"];
                    if (na.Equals("null")) {
                        root.Add(kvp.Key, kvp.Value);
                    }
                }
            }
        }

        private JSONObject GetKeyValues(string total) {
            if (string.IsNullOrEmpty(total)) {
                return null;
            }
            string[] ts = total.Split('\n');
            string temp;
            JSONObject keys = new();
            for (int i = 0; i<ts.Length; i++) {
                temp=ts[i];
                if (temp.Contains("#")) {
                    int index = temp.IndexOf('#');
                    if (index==0) {
                        continue;
                    }
                    temp=temp.Substring(0, index);
                    if (temp.Length<1) {
                        continue; //去注释
                    }
                }

                if (temp.Contains(":")) {
                    //属性行
                    int index = temp.IndexOf(':');
                    string keyName = temp[..index].Trim();
                    string value = temp.Substring(index + 1, temp.Length - index - 1).Trim();

                    // Aggregate indexed array entries (e.g. "a[0]: 1.0") into a JSON array under "a".
                    int bracket = keyName.IndexOf('[');
                    if (bracket > 0 && keyName.EndsWith("]")) {
                        string arrName = keyName[..bracket];
                        string idxStr = keyName.Substring(bracket + 1, keyName.Length - bracket - 2);
                        if (int.TryParse(idxStr, out int arrIdx) && arrIdx >= 0) {
                            if (keys[arrName] is not JSONArray) {
                                keys[arrName] = new JSONArray();
                            }
                            keys[arrName][arrIdx] = value;
                            continue;
                        }
                    }

                    keys[keyName] = value;
                }
            }
            return keys;
        }
    }

}
