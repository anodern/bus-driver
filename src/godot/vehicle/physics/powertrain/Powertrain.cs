using System.Collections.Generic;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Coordinates the powertrain chain Engine -> Clutch -> Transmission -> (per-axle) Differential -> Wheels.
/// Engine RPM is derived from the driven-wheel speeds through the gearing (a robust, single-pass
/// solve), then drive torque flows back out to the wheels split by power bias and differential type.
/// </summary>
public sealed class Powertrain {
    public readonly EngineComponent Engine;
    public readonly ClutchComponent Clutch;
    public readonly TransmissionComponent Transmission;

    private readonly List<DifferentialComponent> _axleDiffs = new();
    private readonly List<float> _axleBias = new();
    private float _totalBias;
    private float _avgWheelRadius = 0.52f;

    public Powertrain(VehiclePreset preset, List<VehicleAxle> axles) {
        Engine = new EngineComponent(preset.Engine ?? new EnginePreset());
        Clutch = new ClutchComponent();
        Transmission = new TransmissionComponent(preset.Transmission ?? new TransmissionPreset());

        float radiusSum = 0f;
        int radiusCount = 0;
        foreach (VehicleAxle axle in axles) {
            if (!axle.Preset.IsPowered) {
                continue;
            }
            var diff = new DifferentialComponent(
                new WheelComponent(axle.Left),
                new WheelComponent(axle.Right),
                axle.Preset.Differential);
            _axleDiffs.Add(diff);
            _axleBias.Add(Mathf.Max(axle.Preset.PowerBias, 0f));
            _totalBias += Mathf.Max(axle.Preset.PowerBias, 0f);
            radiusSum += axle.Left.Radius + axle.Right.Radius;
            radiusCount += 2;
        }
        if (_totalBias <= 0f) {
            _totalBias = 1f;
        }
        if (radiusCount > 0) {
            _avgWheelRadius = radiusSum / radiusCount;
        }
    }

    public float EngineRpm => Engine.Rpm;
    public int Gear => Transmission.Gear;
    public float ClutchEngagement => Clutch.Engagement;
    public bool HasDrivenAxles => _axleDiffs.Count > 0;

    /// <summary>Runs the powertrain for one physics step, writing motor torque to the driven wheels.</summary>
    public void Update(float throttle, float clutchInput, bool shiftUp, bool shiftDown, float forwardSpeed, float dt) {
        // Average driven-wheel angular velocity, weighted by power bias.
        float drivetrainW = 0f;
        for (int i = 0; i < _axleDiffs.Count; i++) {
            drivetrainW += _axleDiffs[i].AverageAngularVelocity * _axleBias[i];
        }
        drivetrainW /= _totalBias;

        float totalRatio = Transmission.TotalRatio;
        float wheelSpinRpm = Mathf.Abs(drivetrainW * totalRatio) * 60f / Mathf.Tau;

        // Road-speed RPM: prevents upshifts when wheels spin but the vehicle barely moves (hard turn / burnout).
        float roadOmega = _avgWheelRadius > 1e-4f ? Mathf.Abs(forwardSpeed) / _avgWheelRadius : 0f;
        float roadSpeedRpm = Mathf.Abs(roadOmega * totalRatio) * 60f / Mathf.Tau;
        float shiftRpm = Mathf.Min(wheelSpinRpm, roadSpeedRpm);

        Transmission.Update(shiftRpm, forwardSpeed, throttle, shiftUp, shiftDown, dt);

        totalRatio = Transmission.TotalRatio;
        wheelSpinRpm = Mathf.Abs(drivetrainW * totalRatio) * 60f / Mathf.Tau;

        Clutch.Update(clutchInput, Transmission.IsShifting, wheelSpinRpm, forwardSpeed, Engine.Rpm, Engine.IdleRpm, throttle);
        Engine.Update(throttle, wheelSpinRpm, Clutch.Engagement, dt);

        float wheelTorque = Engine.OutputTorque * totalRatio * Transmission.Efficiency * Clutch.Engagement;

        bool neutral = Transmission.Gear == 0 || Mathf.Abs(totalRatio) < 1e-4f;
        for (int i = 0; i < _axleDiffs.Count; i++) {
            if (neutral) {
                _axleDiffs[i].OutputA.ApplyMotorTorque(0f);
                _axleDiffs[i].OutputB.ApplyMotorTorque(0f);
            } else {
                float axleTorque = wheelTorque * (_axleBias[i] / _totalBias);
                _axleDiffs[i].Distribute(axleTorque);
            }
        }
    }
}
