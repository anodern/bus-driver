using SimpleJSON;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace BusDriver.Core.fs.units {
    public abstract class Unit: IUnit {
        /// <summary>
        /// Companion key suffix that holds the explicit element count declared by SII lines such as
        /// <c>driving_times: 5</c>. <see cref="SiiNunit"/> stores the elements themselves as a
        /// <see cref="JSONArray"/> under the bare key and preserves the declared count here, so a
        /// caller can validate count-vs-entries instead of one silently overwriting the other.
        /// </summary>
        public const string DeclaredCountSuffix = ".__count";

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

        /// <summary>True when the parsed SII body contains the key (scalar, array or count).</summary>
        public bool HasKey(string key) {
            return rawData != null && rawData.HasKey(key);
        }

        /// <summary>Raw textual value of a scalar key (SII quotes are not stripped); null when absent.</summary>
        public string? GetOptionalString(string key) {
            return HasKey(key) ? rawData[key].Value : null;
        }

        /// <summary>Integer value of a scalar key; null when absent or not an integer.</summary>
        public int? GetOptionalInt(string key) {
            if (HasKey(key) && TryParseInt(rawData[key], out int value)) {
                return value;
            }
            return null;
        }

        /// <summary>
        /// Explicit count declared by an SII line like <c>name: 5</c>; falls back to the parsed array
        /// length when no separate count line exists. Returns -1 when the key is absent.
        /// </summary>
        public int GetDeclaredCount(string key) {
            if (rawData == null) {
                return -1;
            }
            if (rawData.HasKey(key + DeclaredCountSuffix) && TryParseInt(rawData[key + DeclaredCountSuffix], out int declared)) {
                return declared;
            }
            if (rawData[key] is JSONArray array) {
                return array.Count;
            }
            if (rawData.HasKey(key) && TryParseInt(rawData[key], out int scalar)) {
                return scalar;
            }
            return -1;
        }

        /// <summary>Parsed array under <paramref name="key"/>, or null when the key is absent or scalar.</summary>
        public JSONArray GetArray(string key) {
            if (rawData == null) {
                return null;
            }
            return rawData[key] as JSONArray;
        }

        /// <summary>String elements of the given array; empty when absent.</summary>
        public string[] GetStringArray(string key) {
            var array = GetArray(key);
            if (array == null) {
                return Array.Empty<string>();
            }
            var result = new string[array.Count];
            for (int i = 0; i < result.Length; i++) {
                result[i] = array[i].Value;
            }
            return result;
        }

        /// <summary>
        /// Integer elements of the given array; empty when absent. Throws <see cref="InvalidDataException"/>
        /// with the unit name, key and element index when an element is not an integer, so callers can
        /// report invalid data instead of silently substituting 0.
        /// </summary>
        public int[] GetIntArray(string key) {
            var array = GetArray(key);
            if (array == null) {
                return Array.Empty<int>();
            }
            var result = new int[array.Count];
            for (int i = 0; i < result.Length; i++) {
                if (!TryParseInt(array[i], out result[i])) {
                    throw new InvalidDataException(
                        $"{ClassName} '{UnitName}' 字段 {key}[{i}] 不是整数: '{array[i].Value}'");
                }
            }
            return result;
        }

        static bool TryParseInt(JSONNode node, out int value) {
            if (node != null && int.TryParse(node.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) {
                return true;
            }
            value = 0;
            return false;
        }
    }
}
