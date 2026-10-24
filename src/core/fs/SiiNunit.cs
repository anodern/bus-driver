using BusDriver.Core;
using BusDriver.Core.fs.units;
using BusDriver.Core.Vfs;
using SimpleJSON;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace BusDriver.Core.fs {
    public class SiiNunit {
        public Dictionary<string, Unit> unitMap;
        public Dictionary<string, Unit> root;
        public Unit baseUnit;

        /// <summary>
        /// Unit class → instance mapping used while parsing. The one-argument constructor uses
        /// <see cref="CoreUnitFactory"/> so this parser stays usable in the engine-independent
        /// (headless) layer; runtime callers that need the Godot-coupled units pass
        /// <c>GameUnitFactory.Instance</c> explicitly.
        /// </summary>
        public readonly IUnitFactory UnitFactory;

        public SiiNunit(string path) : this(path, CoreUnitFactory.Instance) {
        }

        public SiiNunit(string path, IUnitFactory unitFactory) : this(path, unitFactory, null) {
        }

        /// <summary>
        /// Parses a SII document through <paramref name="vfs"/> (defaults to <see cref="GamePaths.Vfs"/>).
        /// The explicit VFS overload exists for headless tests that do not mount game data.
        /// </summary>
        public SiiNunit(string path, IUnitFactory unitFactory, IVirtualFileSystem vfs) {
            UnitFactory = unitFactory ?? CoreUnitFactory.Instance;
            unitMap = new Dictionary<string, Unit>();
            var normalized = GamePaths.NormalizeRelativePath(path);
            using StreamReader sr = new((vfs ?? GamePaths.Vfs).OpenRead(normalized));
            Parse(sr);
        }

        SiiNunit(IUnitFactory unitFactory) {
            UnitFactory = unitFactory ?? CoreUnitFactory.Instance;
            unitMap = new Dictionary<string, Unit>();
        }

        /// <summary>
        /// Parses an in-memory SII document. Save files (high scores) are user data outside the game
        /// VFS, so they are read from text and parsed with the same SII grammar and unit factory as
        /// game documents. The text must still start with a <c>SiiNunit</c> header.
        /// </summary>
        public static SiiNunit ParseText(string text, IUnitFactory unitFactory) {
            var document = new SiiNunit(unitFactory);
            using StringReader reader = new(text);
            document.Parse(reader);
            return document;
        }

        void Parse(TextReader sr) {
            string temp = sr.ReadLine() ?? "";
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
            while (sr.Peek() >= 0) {
                int t;
                StringBuilder sbName = new StringBuilder();

                while ((t = sr.Read()) != '{') {
                    if (sr.Peek() < 0) { 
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
                        if (sr.Peek() < 0) { 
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

                Unit a = UnitFactory.Create(className);
                a.UnitName = cName.Substring(ind + 1, cName.Length - ind - 1).Trim().Trim('"');
                a.rawData = GetKeyValues(detail);
                unitMap.Add(a.UnitName, a);
            }

            try {
                LinkNodes();
            } catch (Exception e) { 
                System.Diagnostics.Debug.WriteLine(e.Message);
                throw; 
            }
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
                    if (keyName.Length == 0) {
                        continue;
                    }

                    // "name: N" is the explicit element count for a following "name[i]" / "name[]"
                    // block. Preserve it under name+DeclaredCountSuffix instead of letting the array
                    // overwrite it (or the count overwrite a previously built array).
                    int bracket = keyName.IndexOf('[');
                    if (bracket > 0 && keyName.EndsWith("]")) {
                        string arrName = keyName[..bracket].Trim();
                        string idxStr = keyName.Substring(bracket + 1, keyName.Length - bracket - 2).Trim();
                        PromoteDeclaredCount(keys, arrName);
                        if (keys[arrName] is not JSONArray) {
                            keys[arrName] = new JSONArray();
                        }
                        if (idxStr.Length == 0) {
                            // "name[]:" entries are sequential (order is the declaration order).
                            keys[arrName].Add(value);
                            continue;
                        }
                        if (int.TryParse(idxStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int arrIdx) && arrIdx >= 0) {
                            keys[arrName][arrIdx] = value;
                            continue;
                        }
                        // Unrecognised index syntax: keep the raw key so nothing is silently dropped.
                        keys[keyName] = value;
                        continue;
                    }

                    if (keys[keyName] is JSONArray) {
                        PromoteDeclaredCount(keys, keyName);
                        keys[keyName + Unit.DeclaredCountSuffix] = value;
                        continue;
                    }

                    keys[keyName] = value;
                }
            }
            return keys;
        }

        /// <summary>
        /// Moves a scalar <c>name: N</c> already stored under <paramref name="key"/> to
        /// <c>name+DeclaredCountSuffix</c> before the array form of the same key replaces it.
        /// </summary>
        static void PromoteDeclaredCount(JSONObject keys, string key) {
            if (keys[key] is JSONArray || !keys.HasKey(key)) {
                return;
            }
            if (!keys.HasKey(key + Unit.DeclaredCountSuffix)) {
                keys[key + Unit.DeclaredCountSuffix] = keys[key];
            }
        }
    }

}
