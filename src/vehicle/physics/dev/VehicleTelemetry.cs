using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Deterministic telemetry recorder for the headless vehicle dynamics acceptance suite
/// (<see cref="VehicleDynamicsTestScene"/>).
///
/// <para>Every physics frame it captures the live read-only telemetry published by
/// <see cref="VehicleController"/> plus the per-wheel state of every <see cref="WheelController"/>.
/// The scene uses the same samples for its assertions and attaches a <see cref="TestResult"/> per
/// manoeuvre. When the process finishes the recorded run can be exported for offline analysis:</para>
/// <list type="bullet">
/// <item><c>BUSDRIVER_DYNAMICS_JSON=&lt;path&gt;</c> — full JSON: run header, per-test summary and
/// every sample (the intended artefact for tuning regressions).</item>
/// <item><c>BUSDRIVER_DYNAMICS_CSV=&lt;path&gt;</c> — optional flat CSV of all samples, handy for
/// plotting speed / slip / load traces.</item>
/// </list>
/// Relative paths resolve against the process working directory (the project root when Godot is
/// started with <c>--path .</c>). Export failures are reported but do not change the test verdict.
/// </summary>
public sealed class VehicleTelemetry {
    /// <summary>One physics-frame snapshot of the vehicle and all of its wheels.</summary>
    public sealed class VehicleSample {
        public int TestIndex;
        public float Time;
        public float TestTime;
        public Vector3 Position;
        public Vector3 LinearVelocity;
        public Vector3 AngularVelocity;
        public float SpeedKmh;
        public float ForwardSpeed;
        public float YawRate;
        public float LongitudinalAcceleration;
        public float LateralAcceleration;
        public float RollAngleDegrees;
        public float PitchAngleDegrees;
        public float Steer;
        public float SteerAngleDegrees;
        public float Throttle;
        public float Brake;
        public float Clutch;
        public float Handbrake;
        public float EngineRpm;
        public int Gear;
        public int GroundedWheelCount;
        public bool AbsActive;
        public bool TractionControlActive;
        public bool RetarderActive;
        public bool EngineBrakeActive;
        public int RetarderLevel;
        public bool ParkingBrakeEngaged;
        public float[] WheelLoad = [];
        public float[] WheelForwardSlip = [];
        public float[] WheelSidewaysSlip = [];
        public float[] WheelAngularVelocity = [];
        public bool[] WheelGrounded = [];
    }

    /// <summary>Verdict and measured values of one manoeuvre; printed and exported by the scene.</summary>
    public sealed class TestResult {
        public int Index;
        public string Id = string.Empty;
        public string Name = string.Empty;
        public bool Passed = true;
        public int Frames;
        public float Duration;

        /// <summary>Ordered <c>key=value</c> measurements (formatted, invariant culture).</summary>
        public readonly List<KeyValuePair<string, string>> Actuals = [];

        public readonly List<string> Failures = [];

        public void Fail(string reason) {
            Passed = false;
            Failures.Add(reason);
        }

        public void Actual(string key, string value) {
            Actuals.Add(new KeyValuePair<string, string>(key, value));
        }

        public void Actual(string key, float value, string format = "F3") {
            Actual(key, value.ToString(format, CultureInfo.InvariantCulture));
        }

        public void Actual(string key, int value) {
            Actual(key, value.ToString(CultureInfo.InvariantCulture));
        }

        public void Actual(string key, bool value) {
            Actual(key, value ? "true" : "false");
        }
    }

    private readonly VehicleController _vehicle;
    private readonly int _physicsTicksPerSecond;
    private readonly string[] _wheelNames;
    private readonly List<VehicleSample> _samples = [];
    private readonly List<TestResult> _results = [];
    private TestResult? _current;
    private float _time;
    private float _currentStartTime;

    public VehicleTelemetry(VehicleController vehicle, int physicsTicksPerSecond) {
        _vehicle = vehicle;
        _physicsTicksPerSecond = Math.Max(physicsTicksPerSecond, 1);

        IReadOnlyList<WheelController> wheels = vehicle.GetWheels();
        _wheelNames = new string[wheels.Count];
        for (int i = 0; i < wheels.Count; i++) {
            _wheelNames[i] = wheels[i].Name.ToString();
        }
    }

    public float Dt => 1f / _physicsTicksPerSecond;
    public int SampleCount => _samples.Count;
    public IReadOnlyList<VehicleSample> Samples => _samples;
    public IReadOnlyList<TestResult> Results => _results;

    /// <summary>Opens a new test segment; samples recorded from now on carry this index.</summary>
    public TestResult BeginTest(int index, string id, string name) {
        var result = new TestResult { Index = index, Id = id, Name = name };
        _results.Add(result);
        _current = result;
        _currentStartTime = _time;
        return result;
    }

    /// <summary>Closes the current test segment with the measured frame count/duration.</summary>
    public void EndTest(int frames) {
        if (_current == null) {
            return;
        }
        _current.Frames = frames;
        _current.Duration = frames * Dt;
        _current = null;
    }

    /// <summary>Samples the vehicle once (call after every physics frame).</summary>
    public VehicleSample Record() {
        _time += Dt;
        int testIndex = _current?.Index ?? 0;
        float testTime = _current == null ? 0f : _time - _currentStartTime;
        VehicleSample sample = Capture(testIndex, testTime);
        _samples.Add(sample);
        return sample;
    }

    private VehicleSample Capture(int testIndex, float testTime) {
        VehicleController vehicle = _vehicle;
        IReadOnlyList<WheelController> wheels = vehicle.GetWheels();
        int wheelCount = wheels.Count;

        Powertrain? powertrain = vehicle.Powertrain;
        var sample = new VehicleSample {
            TestIndex = testIndex,
            Time = _time,
            TestTime = testTime,
            Position = vehicle.GlobalPosition,
            LinearVelocity = vehicle.LinearVelocity,
            AngularVelocity = vehicle.AngularVelocity,
            SpeedKmh = vehicle.SpeedKmh,
            ForwardSpeed = vehicle.ForwardSpeed,
            YawRate = vehicle.YawRate,
            LongitudinalAcceleration = vehicle.LongitudinalAcceleration,
            LateralAcceleration = vehicle.LateralAcceleration,
            RollAngleDegrees = vehicle.RollAngleDegrees,
            PitchAngleDegrees = vehicle.PitchAngleDegrees,
            Steer = vehicle.Steering.CurrentSteer,
            SteerAngleDegrees = wheelCount > 0 ? wheels[0].SteerAngle : 0f,
            Throttle = vehicle.Input.Throttle,
            Brake = vehicle.Input.Brake,
            Clutch = vehicle.Input.Clutch,
            Handbrake = vehicle.Input.Handbrake,
            EngineRpm = powertrain?.EngineRpm ?? 0f,
            Gear = powertrain?.Gear ?? 0,
            GroundedWheelCount = vehicle.GroundedWheelCount,
            AbsActive = vehicle.Aids.AbsActive,
            TractionControlActive = vehicle.Aids.TractionControlActive,
            RetarderActive = vehicle.Aids.RetarderActive,
            EngineBrakeActive = vehicle.Aids.EngineBrakeActive,
            RetarderLevel = vehicle.Aids.RetarderLevel,
            ParkingBrakeEngaged = vehicle.Aids.ParkingBrakeEngaged,
            WheelLoad = new float[wheelCount],
            WheelForwardSlip = new float[wheelCount],
            WheelSidewaysSlip = new float[wheelCount],
            WheelAngularVelocity = new float[wheelCount],
            WheelGrounded = new bool[wheelCount],
        };

        for (int i = 0; i < wheelCount; i++) {
            WheelController wheel = wheels[i];
            sample.WheelLoad[i] = wheel.Load;
            sample.WheelForwardSlip[i] = wheel.ForwardSlip;
            sample.WheelSidewaysSlip[i] = wheel.SidewaysSlip;
            sample.WheelAngularVelocity[i] = wheel.AngularVelocity;
            sample.WheelGrounded[i] = wheel.IsGrounded;
        }

        return sample;
    }

    /// <summary>Writes the JSON/CSV artefacts requested through the environment variables.</summary>
    public void WriteReports() {
        string? jsonPath = System.Environment.GetEnvironmentVariable("BUSDRIVER_DYNAMICS_JSON");
        if (!string.IsNullOrWhiteSpace(jsonPath)) {
            WriteJson(jsonPath);
        }

        string? csvPath = System.Environment.GetEnvironmentVariable("BUSDRIVER_DYNAMICS_CSV");
        if (!string.IsNullOrWhiteSpace(csvPath)) {
            WriteCsv(csvPath);
        }
    }

    private void WriteJson(string rawPath) {
        try {
            string path = System.IO.Path.GetFullPath(rawPath);
            string? directory = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) {
                Directory.CreateDirectory(directory);
            }

            using FileStream stream = File.Create(path);
            using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false });

            writer.WriteStartObject();
            writer.WriteString("scene", "VehicleDynamicsTest");
            writer.WriteString("generatedAt", DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture));
            writer.WriteNumber("physicsTicksPerSecond", _physicsTicksPerSecond);
            writer.WriteString("preset", _vehicle.Preset?.DisplayName ?? "unknown");
            writer.WriteNumber("massKg", _vehicle.Preset?.Mass ?? _vehicle.Mass);
            writer.WriteBoolean("passed", AllPassed());
            writer.WriteNumber("sampleCount", _samples.Count);
            writer.WriteStartArray("wheelNames");
            foreach (string wheelName in _wheelNames) {
                writer.WriteStringValue(wheelName);
            }
            writer.WriteEndArray();

            writer.WriteStartArray("tests");
            foreach (TestResult result in _results) {
                writer.WriteStartObject();
                writer.WriteNumber("index", result.Index);
                writer.WriteString("id", result.Id);
                writer.WriteString("name", result.Name);
                writer.WriteBoolean("passed", result.Passed);
                writer.WriteNumber("frames", result.Frames);
                writer.WriteNumber("durationSeconds", result.Duration);
                writer.WriteStartObject("metrics");
                foreach (KeyValuePair<string, string> actual in result.Actuals) {
                    writer.WriteString(actual.Key, actual.Value);
                }
                writer.WriteEndObject();
                writer.WriteStartArray("failures");
                foreach (string failure in result.Failures) {
                    writer.WriteStringValue(failure);
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WriteStartArray("samples");
            foreach (VehicleSample sample in _samples) {
                WriteSample(writer, sample);
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.Flush();

            GD.Print($"VehicleTelemetry: wrote {_samples.Count} samples / {_results.Count} tests to {path}");
        } catch (Exception e) {
            GD.PrintErr($"VehicleTelemetry: JSON export to '{rawPath}' failed: {e.Message}");
        }
    }

    private void WriteCsv(string rawPath) {
        try {
            string path = System.IO.Path.GetFullPath(rawPath);
            string? directory = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) {
                Directory.CreateDirectory(directory);
            }

            using var writer = new StreamWriter(path, false, new UTF8Encoding(false));
            var header = new StringBuilder();
            header.Append("test,t,test_t,pos_x,pos_y,pos_z,vel_x,vel_y,vel_z,");
            header.Append("angvel_x,angvel_y,angvel_z,speed_kmh,forward_speed,yaw_rate,");
            header.Append("long_accel,lat_accel,roll_deg,pitch_deg,steer,steer_angle_deg,");
            header.Append("throttle,brake,clutch,handbrake,rpm,gear,grounded,");
            header.Append("abs,tcs,retarder_active,engine_brake,retarder_level,parking_brake");
            for (int i = 0; i < _wheelNames.Length; i++) {
                string wheel = SanitizeColumn(_wheelNames[i]);
                header.Append($",{wheel}_load,{wheel}_slip_long,{wheel}_slip_side,"
                              + $"{wheel}_angular_velocity,{wheel}_grounded");
            }
            writer.WriteLine(header.ToString());

            var line = new StringBuilder(1024);
            foreach (VehicleSample sample in _samples) {
                line.Clear();
                line.Append(sample.TestIndex).Append(',');
                line.Append(CsvFloat(sample.Time)).Append(',');
                line.Append(CsvFloat(sample.TestTime)).Append(',');
                AppendVector(line, sample.Position);
                AppendVector(line, sample.LinearVelocity);
                AppendVector(line, sample.AngularVelocity);
                line.Append(CsvFloat(sample.SpeedKmh)).Append(',');
                line.Append(CsvFloat(sample.ForwardSpeed)).Append(',');
                line.Append(CsvFloat(sample.YawRate)).Append(',');
                line.Append(CsvFloat(sample.LongitudinalAcceleration)).Append(',');
                line.Append(CsvFloat(sample.LateralAcceleration)).Append(',');
                line.Append(CsvFloat(sample.RollAngleDegrees)).Append(',');
                line.Append(CsvFloat(sample.PitchAngleDegrees)).Append(',');
                line.Append(CsvFloat(sample.Steer)).Append(',');
                line.Append(CsvFloat(sample.SteerAngleDegrees)).Append(',');
                line.Append(CsvFloat(sample.Throttle)).Append(',');
                line.Append(CsvFloat(sample.Brake)).Append(',');
                line.Append(CsvFloat(sample.Clutch)).Append(',');
                line.Append(CsvFloat(sample.Handbrake)).Append(',');
                line.Append(CsvFloat(sample.EngineRpm)).Append(',');
                line.Append(sample.Gear).Append(',');
                line.Append(sample.GroundedWheelCount).Append(',');
                line.Append(sample.AbsActive ? '1' : '0').Append(',');
                line.Append(sample.TractionControlActive ? '1' : '0').Append(',');
                line.Append(sample.RetarderActive ? '1' : '0').Append(',');
                line.Append(sample.EngineBrakeActive ? '1' : '0').Append(',');
                line.Append(sample.RetarderLevel).Append(',');
                line.Append(sample.ParkingBrakeEngaged ? '1' : '0');
                for (int i = 0; i < _wheelNames.Length; i++) {
                    line.Append(',').Append(CsvFloat(sample.WheelLoad[i]));
                    line.Append(',').Append(CsvFloat(sample.WheelForwardSlip[i]));
                    line.Append(',').Append(CsvFloat(sample.WheelSidewaysSlip[i]));
                    line.Append(',').Append(CsvFloat(sample.WheelAngularVelocity[i]));
                    line.Append(',').Append(sample.WheelGrounded[i] ? '1' : '0');
                }
                writer.WriteLine(line.ToString());
            }

            GD.Print($"VehicleTelemetry: wrote {_samples.Count} samples to {path} (CSV)");
        } catch (Exception e) {
            GD.PrintErr($"VehicleTelemetry: CSV export to '{rawPath}' failed: {e.Message}");
        }
    }

    private bool AllPassed() {
        if (_results.Count == 0) {
            return false;
        }
        foreach (TestResult result in _results) {
            if (!result.Passed) {
                return false;
            }
        }
        return true;
    }

    private static void WriteSample(Utf8JsonWriter writer, VehicleSample sample) {
        writer.WriteStartObject();
        writer.WriteNumber("test", sample.TestIndex);
        WriteNumber(writer, "t", sample.Time);
        WriteNumber(writer, "testT", sample.TestTime);
        WriteVector(writer, "pos", sample.Position);
        WriteVector(writer, "vel", sample.LinearVelocity);
        WriteVector(writer, "angVel", sample.AngularVelocity);
        WriteNumber(writer, "speedKmh", sample.SpeedKmh);
        WriteNumber(writer, "forwardSpeed", sample.ForwardSpeed);
        WriteNumber(writer, "yawRate", sample.YawRate);
        WriteNumber(writer, "longAccel", sample.LongitudinalAcceleration);
        WriteNumber(writer, "latAccel", sample.LateralAcceleration);
        WriteNumber(writer, "rollDeg", sample.RollAngleDegrees);
        WriteNumber(writer, "pitchDeg", sample.PitchAngleDegrees);
        WriteNumber(writer, "steer", sample.Steer);
        WriteNumber(writer, "steerAngleDeg", sample.SteerAngleDegrees);
        WriteNumber(writer, "throttle", sample.Throttle);
        WriteNumber(writer, "brake", sample.Brake);
        WriteNumber(writer, "clutch", sample.Clutch);
        WriteNumber(writer, "handbrake", sample.Handbrake);
        WriteNumber(writer, "rpm", sample.EngineRpm);
        writer.WriteNumber("gear", sample.Gear);
        writer.WriteNumber("grounded", sample.GroundedWheelCount);
        writer.WriteBoolean("abs", sample.AbsActive);
        writer.WriteBoolean("tcs", sample.TractionControlActive);
        writer.WriteBoolean("retarderActive", sample.RetarderActive);
        writer.WriteBoolean("engineBrake", sample.EngineBrakeActive);
        writer.WriteNumber("retarderLevel", sample.RetarderLevel);
        writer.WriteBoolean("parkingBrake", sample.ParkingBrakeEngaged);

        writer.WriteStartArray("wheels");
        for (int i = 0; i < sample.WheelLoad.Length; i++) {
            writer.WriteStartObject();
            WriteNumber(writer, "load", sample.WheelLoad[i]);
            WriteNumber(writer, "slipLong", sample.WheelForwardSlip[i]);
            WriteNumber(writer, "slipSide", sample.WheelSidewaysSlip[i]);
            WriteNumber(writer, "angularVelocity", sample.WheelAngularVelocity[i]);
            writer.WriteBoolean("grounded", sample.WheelGrounded[i]);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteVector(Utf8JsonWriter writer, string name, Vector3 value) {
        writer.WriteStartArray(name);
        WriteValue(writer, value.X);
        WriteValue(writer, value.Y);
        WriteValue(writer, value.Z);
        writer.WriteEndArray();
    }

    private static void WriteNumber(Utf8JsonWriter writer, string name, float value) {
        if (float.IsFinite(value)) {
            writer.WriteNumber(name, value);
        } else {
            // NaN/Infinity cannot be encoded as JSON numbers; null keeps the file valid and the
            // test verdict already flags the non-finite value.
            writer.WriteNull(name);
        }
    }

    private static void WriteValue(Utf8JsonWriter writer, float value) {
        if (float.IsFinite(value)) {
            writer.WriteNumberValue(value);
        } else {
            writer.WriteNullValue();
        }
    }

    private static string CsvFloat(float value) {
        return float.IsFinite(value) ? value.ToString("R", CultureInfo.InvariantCulture) : "nan";
    }

    private static void AppendVector(StringBuilder builder, Vector3 value) {
        builder.Append(CsvFloat(value.X)).Append(',');
        builder.Append(CsvFloat(value.Y)).Append(',');
        builder.Append(CsvFloat(value.Z)).Append(',');
    }

    private static string SanitizeColumn(string name) {
        var builder = new StringBuilder(name.Length);
        foreach (char c in name) {
            builder.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : '_');
        }
        return builder.ToString();
    }
}
