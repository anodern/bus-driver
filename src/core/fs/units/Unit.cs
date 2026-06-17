using SimpleJSON;
using System;
using System.Collections.Generic;

namespace BusDriver.Core.fs.units {
    public abstract class Unit: IUnit {
        public virtual string ClassName => throw new Exception("ClassName undefined");
        public virtual string UnitName { get; set; }

        public JSONObject rawData;

        public string this[string name] {
            get {
                return rawData[name];
            }
        }

        public override string ToString() {
            return ClassName + ":" + UnitName;
        }

        public abstract void Init(Dictionary<string, Unit> unit);

        public string GetString(string key) {
            
            return rawData[key];
        }

        public int GetInt(string key) {
            
            return rawData[key].AsInt;
        }

        public List<string> GetStringList<T>(string key) {

            return rawData[key].AsStringList;
        }
    }
}
