using System;

namespace BusDriver.Core.Vehicle.Transmission;

/// <summary>
/// Turns pedal/speed/driver requests into a *target range* request. It never changes mechanical
/// state: the model's shift coordinator decides whether and how the gear change can be executed.
/// Hysteresis, kickdown, grade compensation and post-shift dwell are implemented here; the
/// physical shift itself is driven by measured element slip/capacity.
/// </summary>
public sealed class ShiftScheduler {
    public ShiftScheduleDefinition Definition = new();

    /// <summary>Last requested target range (-1 reverse, 0 neutral, 1..N forward).</summary>
    public int TargetGear { get; private set; }

    /// <summary>Set while an automatic request is being held back by the post-shift ban/dwell.</summary>
    public bool Holding { get; private set; }

    private float _banTimer;
    private float _dwellTimer;

    public void Reset(int initialGear = 1) {
        TargetGear = initialGear;
        Holding = false;
        _banTimer = 0f;
        _dwellTimer = Definition.MinGearDwellSeconds;
    }

    /// <summary>Called when a physical shift completes (starts the post-shift ban).</summary>
    public void NotifyShiftCompleted(int engagedGear) {
        TargetGear = engagedGear;
        _banTimer = Definition.PostShiftBanSeconds;
        _dwellTimer = Definition.MinGearDwellSeconds;
    }

    /// <summary>Called when the model rejects/cancels a request (direction gate, over-speed).</summary>
    public void NotifyRequestRejected(int currentGear) {
        TargetGear = currentGear;
    }

    /// <summary>
    /// Advances timers and computes the wanted range. Returns -1/0/1..N. A value equal to the
    /// engaged gear means "no change requested".
    /// </summary>
    public int Update(
        in TransmissionStepInput input,
        float shiftRpm,
        float forwardSpeed,
        float longitudinalAccel,
        int engagedGear,
        int forwardGearCount,
        bool requestAllowed) {
        float dt = MathF.Max(input.Dt, 0f);
        if (_banTimer > 0f) {
            _banTimer = MathF.Max(0f, _banTimer - dt);
        }
        if (_dwellTimer > 0f) {
            _dwellTimer = MathF.Max(0f, _dwellTimer - dt);
        }

        if (input.Direction == TransmissionDirection.Neutral) {
            TargetGear = 0;
            Holding = false;
            return 0;
        }
        if (input.Direction == TransmissionDirection.Reverse) {
            TargetGear = -1;
            Holding = false;
            return -1;
        }

        // Manual requests always set the target (the model still gates feasibility).
        if (Definition.Mode == ShiftControlMode.Manual) {
            if (input.ManualUpshift) {
                TargetGear = Math.Clamp(Math.Max(engagedGear, 1) + 1, 1, Math.Max(forwardGearCount, 1));
            } else if (input.ManualDownshift) {
                TargetGear = Math.Clamp(Math.Max(engagedGear, 2) - 1, 1, Math.Max(forwardGearCount, 1));
            } else if (engagedGear > 0) {
                TargetGear = engagedGear;
            }
            Holding = false;
            return TargetGear;
        }

        // Automatic mode: the driver's shift buttons act as a temporary override.
        if (input.ManualUpshift || input.ManualDownshift) {
            int wanted = engagedGear > 0 ? engagedGear : 1;
            wanted += input.ManualUpshift ? 1 : -1;
            wanted = Math.Clamp(wanted, 1, Math.Max(forwardGearCount, 1));
            if (wanted != engagedGear) {
                TargetGear = wanted;
                _banTimer = MathF.Max(_banTimer, 0.2f);
                Holding = true;
                return TargetGear;
            }
        }

        Holding = false;
        if (engagedGear <= 0) {
            // Neutral/park: engage first gear when the driver asks to move away.
            if (input.Throttle > 0.02f) {
                TargetGear = 1;
                return 1;
            }
            TargetGear = 0;
            return 0;
        }

        if (!requestAllowed || _banTimer > 0f || _dwellTimer > 0f) {
            Holding = _banTimer > 0f || _dwellTimer > 0f;
            TargetGear = engagedGear;
            return engagedGear;
        }

        float pedal = Math.Clamp(input.Throttle, 0f, 1f);
        float absSpeed = MathF.Abs(forwardSpeed);
        float curve = MathF.Pow(pedal, MathF.Max(Definition.ThrottleShiftCurve, 0.2f));
        float upRpm = TransmissionMath.Lerp(Definition.UpshiftRpm,
            Definition.UpshiftRpm + MathF.Max(Definition.UpshiftThrottleBoostRpm, 0f), curve);
        float downRpm = TransmissionMath.Lerp(Definition.DownshiftRpm,
            Definition.DownshiftRpm + MathF.Max(Definition.DownshiftThrottleBoostRpm, 0f), curve);

        float uphill = Math.Clamp(-longitudinalAccel, 0f, 3f);
        float downhill = Math.Clamp(longitudinalAccel, 0f, 3f);
        upRpm += uphill * Definition.GradeUpshiftPenaltyRpmPerMs2;
        upRpm -= downhill * Definition.GradeUpshiftPenaltyRpmPerMs2 * 0.5f;
        downRpm += uphill * Definition.GradeDownshiftAdvanceRpmPerMs2 * 0.5f;
        downRpm -= downhill * Definition.GradeDownshiftAdvanceRpmPerMs2 * 0.5f;
        upRpm = MathF.Max(upRpm, Definition.DownshiftRpm + Definition.UpshiftDownshiftGapRpm);

        bool kickdown = pedal > Definition.KickdownThrottle
                        && shiftRpm < Definition.KickdownDownshiftRpm
                        && engagedGear > 1;

        if (engagedGear > 1 && (shiftRpm < downRpm || kickdown)) {
            // The model verifies the target ratio's overspeed limit before executing (it owns the
            // real synchronised ratio); the schedule itself only expresses the request.
            TargetGear = engagedGear - 1;
            return TargetGear;
        }

        if (engagedGear < forwardGearCount
            && shiftRpm > upRpm
            && absSpeed > Definition.MinUpshiftSpeedMs
            && pedal > 0.05f) {
            TargetGear = engagedGear + 1;
            return TargetGear;
        }

        TargetGear = engagedGear;
        return engagedGear;
    }
}
