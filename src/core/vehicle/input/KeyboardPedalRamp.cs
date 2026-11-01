using System;
using System.Collections.Generic;

namespace BusDriver.Core.Vehicle.Input;

/// <summary>Pedal axes handled by <see cref="KeyboardPedalRamp"/>.</summary>
public enum PedalAxis {
    Throttle = 0,
    Brake = 1,
    Clutch = 2,
}

/// <summary>
/// Travel limits and slew rates for one pedal axis of <see cref="KeyboardPedalRamp"/>.
///
/// <para>All rates are in normalized pedal travel per second, so a rate of 1 travels from
/// released (0) to fully pressed (1) in one second.</para>
/// </summary>
public readonly struct KeyboardPedalTuning {
    public KeyboardPedalTuning(
        float pressRate,
        float releaseRate,
        float regularTravelLimit,
        float boostTravelLimit,
        float boostRateMultiplier) {
        PressRate = Math.Max(pressRate, 0.01f);
        ReleaseRate = Math.Max(releaseRate, 0.01f);
        RegularTravelLimit = Math.Clamp(regularTravelLimit, 0f, 1f);
        BoostTravelLimit = Math.Clamp(Math.Max(boostTravelLimit, RegularTravelLimit), 0f, 1f);
        BoostRateMultiplier = Math.Max(boostRateMultiplier, 1f);
    }

    /// <summary>Travel per second while the pedal key is held.</summary>
    public float PressRate { get; }

    /// <summary>Travel per second while the pedal key is released (pedal returns to rest).</summary>
    public float ReleaseRate { get; }

    /// <summary>Maximum travel while only the pedal key is held; kept below 1 so a key press is not a full slam.</summary>
    public float RegularTravelLimit { get; }

    /// <summary>Maximum travel while the boost modifier is also held.</summary>
    public float BoostTravelLimit { get; }

    /// <summary>Press-rate multiplier applied while the boost modifier is held.</summary>
    public float BoostRateMultiplier { get; }
}

/// <summary>
/// Turns the digital keyboard pedal keys into analog-looking pedal travel.
///
/// <para>A bus pedal is not a switch: holding W/S/Tab slowly moves the pedal, and releasing it
/// releases the pedal slowly. Keyboard driving must imitate that, otherwise every key press is a
/// full-throttle launch or an emergency brake.</para>
///
/// <para>The regular travel limit keeps a plain key press below full travel — enough for normal
/// driving, not enough to slam the brakes. Holding the boost modifier (Shift by default) ramps
/// faster and allows 100% travel for the rare case where full power or a real panic stop is
/// wanted. Gamepad triggers / wheels keep their real analog value via
/// <see cref="TrackAnalog"/>, so this class never degrades analog hardware.</para>
///
/// <para>Pure logic (no Godot dependency) so it can run in headless tests and the smoke tool.</para>
/// </summary>
public sealed class KeyboardPedalRamp {
    /// <summary>Number of pedal axes the ramp tracks.</summary>
    public const int AxisCount = 3;

    private readonly KeyboardPedalTuning[] _tuning;
    private readonly float[] _value = new float[AxisCount];

    /// <summary>Creates a ramp with one tuning entry per <see cref="PedalAxis"/>.</summary>
    public KeyboardPedalRamp(IReadOnlyList<KeyboardPedalTuning> tuning) {
        ArgumentNullException.ThrowIfNull(tuning);
        if (tuning.Count != AxisCount) {
            throw new ArgumentException($"Expected {AxisCount} pedal tunings, got {tuning.Count}.", nameof(tuning));
        }
        _tuning = new KeyboardPedalTuning[AxisCount];
        for (int i = 0; i < AxisCount; i++) {
            _tuning[i] = tuning[i];
        }
    }

    /// <summary>
    /// Default feel: throttle eases in and out; the brake builds pressure a little faster but stops at
    /// 65% (a key tap is never a panic stop); the clutch is stamped down quickly and released slowly
    /// so a manual launch can slip the clutch, and reaches full disengagement at 90%.
    /// Normal driving never reaches 100%.
    /// </summary>
    public static KeyboardPedalRamp CreateDefault() => new(new[] {
        new KeyboardPedalTuning(0.85f, 2.6f, 0.80f, 1.0f, 2.5f), // throttle
        new KeyboardPedalTuning(1.10f, 2.8f, 0.65f, 1.0f, 2.5f), // brake
        new KeyboardPedalTuning(2.40f, 1.30f, 0.90f, 1.0f, 2.5f), // clutch
    });

    /// <summary>Tuning of one axis.</summary>
    public KeyboardPedalTuning Tuning(PedalAxis axis) => _tuning[(int)axis];

    /// <summary>Current pedal travel of one axis in [0, 1].</summary>
    public float Value(PedalAxis axis) => _value[(int)axis];

    /// <summary>
    /// Advances one digital pedal axis by <paramref name="deltaSeconds"/> and returns the new travel.
    ///
    /// <para>The value can never jump: it moves at most <c>rate * deltaSeconds</c> towards the
    /// target, where the target is 0 when released, <see cref="KeyboardPedalTuning.RegularTravelLimit"/>
    /// when held, or <see cref="KeyboardPedalTuning.BoostTravelLimit"/> while boosting.</para>
    /// </summary>
    public float Step(PedalAxis axis, bool pressed, bool boost, float deltaSeconds) {
        int index = (int)axis;
        float current = _value[index];
        if (deltaSeconds <= 0f) {
            return current;
        }

        KeyboardPedalTuning tuning = _tuning[index];
        float target = pressed
            ? (boost ? tuning.BoostTravelLimit : tuning.RegularTravelLimit)
            : 0f;

        bool growing = target > current;
        float rate;
        if (!growing) {
            // Releasing the key, or dropping back from the boost limit, uses the release rate.
            rate = tuning.ReleaseRate;
        } else {
            rate = tuning.PressRate * (boost && pressed ? tuning.BoostRateMultiplier : 1f);
        }

        float step = rate * deltaSeconds;
        float next = current < target ? MathF.Min(current + step, target) : MathF.Max(current - step, target);
        _value[index] = Math.Clamp(next, 0f, 1f);
        return _value[index];
    }

    /// <summary>
    /// Follows an analog device (gamepad trigger, wheel pedal) directly: the ramp is bypassed and the
    /// current travel becomes <paramref name="rawValue"/> clamped to [0, 1].
    /// </summary>
    public void TrackAnalog(PedalAxis axis, float rawValue) {
        _value[(int)axis] = Math.Clamp(rawValue, 0f, 1f);
    }

    /// <summary>Releases every pedal immediately (console opened, vehicle reset, input disabled).</summary>
    public void Reset() => Array.Clear(_value, 0, _value.Length);
}
