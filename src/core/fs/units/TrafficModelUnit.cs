using System;
using System.Collections.Generic;
using System.Globalization;

namespace BusDriver.Core.fs.units {
    /// <summary>
    /// <c>traffic_model</c> unit — the ambient AI traffic car definition in
    /// <c>/vehicle/ai/&lt;name&gt;/!desc.sii</c>. Verified against all 19 shipped files:
    ///
    /// <code>
    /// SiiNunit { traffic_model: _nameless._ {
    ///     low_model_desc: "/vehicle/ai/mustang/lod.pmd"
    ///     allowed_count: 1            # optional, only on some models
    ///     speed: 40.0
    ///     speed_class: 4
    ///     wheel_f: "6"
    ///     wheel_r: "6"
    /// } }
    /// </code>
    ///
    /// <para><b>What the data does and does not contain.</b> There is no mass, no collision box, no
    /// wheel position and no high-detail model in the unit — those live in the model files
    /// (<c>lod.pmc</c>/<c>&lt;name&gt;.pmc</c> boxes, PMD/PMG geometry) or must fall back to project
    /// defaults. <c>wheel_f</c>/<c>wheel_r</c> are <b>wheel model indices</b> (e.g. <c>"8"</c>,
    /// <c>"8r"</c>), i.e. <c>/vehicle/wheel/&lt;idx&gt;/wheel.pmd</c>, not positions: the original game
    /// reuses a small shared wheel library and the per-car axle placement is not in SII. The traffic
    /// asset library therefore reports axle positions as unknown and supplies conservative defaults.</para>
    ///
    /// <para>Like every unit, <see cref="Init"/> runs during <c>SiiNunit</c> parsing; missing keys leave
    /// the field at its default instead of throwing — a malformed car must not abort the whole map load.
    /// </para>
    /// </summary>
    public class TrafficModelUnit : Unit {
        public override string ClassName => "traffic_model";

        /// <summary>
        /// Low-detail model descriptor exactly as authored (<c>/vehicle/ai/&lt;dir&gt;/lod.pmd</c>) after
        /// normalization. This is the only model path the SII carries; the high model file next to it
        /// (<c>&lt;dir&gt;.pmd</c>) is derived by convention in the traffic asset library.
        /// </summary>
        public string LowModelDescriptor = "";

        /// <summary>Desired traffic speed, in metres per second (matches SII <c>speed</c>; e.g. 40.0).</summary>
        public float Speed;

        /// <summary>Speed class 1..4 (slower..faster); used for lane/speed selection only.</summary>
        public int SpeedClass;

        /// <summary>Wheel model index for the front axle (e.g. <c>"1"</c>), not a position.</summary>
        public string WheelFrontModel = "";

        /// <summary>Wheel model index for the rear axle (e.g. <c>"8r"</c>).</summary>
        public string WheelRearModel = "";

        /// <summary>Optional spawn-count limit (<c>allowed_count</c>); 0 when the key is absent.</summary>
        public int AllowedCount;

        /// <summary>True when the SII actually declared <c>allowed_count</c>.</summary>
        public bool HasAllowedCount;

        public override void Init(Dictionary<string, Unit> unit) {
            LowModelDescriptor = NormalizePath(Unquote(GetOptionalString("low_model_desc")));
            Speed = ParseFloat(GetOptionalString("speed"));
            SpeedClass = GetOptionalInt("speed_class") ?? 0;
            WheelFrontModel = Unquote(GetOptionalString("wheel_f"));
            WheelRearModel = Unquote(GetOptionalString("wheel_r"));

            int? allowed = GetOptionalInt("allowed_count");
            HasAllowedCount = allowed.HasValue;
            AllowedCount = allowed ?? 0;
        }

        /// <summary>Removes the SII value quotes and surrounding whitespace.</summary>
        public static string Unquote(string? raw) {
            if (string.IsNullOrEmpty(raw)) {
                return "";
            }

            string text = raw.Trim();
            if (text.Length >= 2 && text[0] == '"' && text[^1] == '"') {
                text = text[1..^1];
            }

            return text.Trim();
        }

        /// <summary>Invariant-culture float parse that does not throw on empty/garbage SII values.</summary>
        public static float ParseFloat(string? raw) {
            string text = Unquote(raw);
            if (text.Length == 0) {
                return 0f;
            }

            if (float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value)) {
                return value;
            }

            return float.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value) ? value : 0f;
        }

        static string NormalizePath(string path) {
            return string.IsNullOrEmpty(path) ? "" : GamePaths.NormalizeRelativePath(path);
        }
    }
}
