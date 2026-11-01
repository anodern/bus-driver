using System;
using BusDriver.Core.Vehicle.Powertrain;

namespace BusDriver.Core.Audio;

/// <summary>
/// Video-reference PWM audition backends.
///
/// <para><b>reference_pwm_line</b> renders the actual line-to-line switching waveform: for a
/// synchronous pattern it samples the pattern's leg states at the electrical angle; for asynchronous
/// PWM it compares three sinusoidal references against an independently running triangular carrier.
/// The switching waveform is oversampled, low-passed and DC-blocked before it reaches the output.
/// This is a waveform audition, not a motor-force model.</para>
///
/// <para><b>reference_pwm_actuator</b> adds a separate rotary/drive layer fitted to the public video
/// reference. It is deliberately independent of the inverter layer so an "Off" stage can silence the
/// inverter while the rotary layer continues. It is not a vendor algorithm.</para>
///
/// <para>All phase state is advanced by the audio sample clock. The electrical phase is corrected at
/// control-block boundaries against the timestamped physical snapshot; the carrier phase is free
/// running so a carrier step never clears the motor phase.</para>
/// </summary>
public sealed class VvvfPwmLineSynth {
    const float TwoPi = 2f * MathF.PI;
    const int Channels = 2;

    readonly int _sampleRate;
    readonly VvvfPwmLineSettings _settings;

    // Electrical phase (free running, bounded correction at control boundaries).
    double _electricalPhase;
    double _carrierPhase;
    double _actuatorPhase;
    float _audioTime;
    float _controlTime = -1f;
    float _electricalHz;
    float _appliedElectricalHz;
    float _targetCarrierHz;
    float _appliedCarrierHz;
    bool _controlValid;
    bool _patternAnchored;
    ModulationPattern? _pattern;
    bool _actuatorEnabled;

    // Smoothed per-layer gains (a map's Off transition must not click).
    float _inverterGain;
    float _actuatorGainTarget;
    float _actuatorGain;
    bool _gainsInitialized;

    // Output conditioners.
    float _filterStateL;
    float _dcStateL;
    float _dcCoeff;
    float _filterCoeff;
    float _actuatorFilterL;
    float _actuatorFilterCoeff;
    float _gainCoeff;
    float _modulation;

    public VvvfPwmLineSynth(int sampleRate, VvvfPwmLineSettings? settings = null) {
        if (sampleRate <= 0) {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "sample rate must be positive");
        }
        _sampleRate = sampleRate;
        _settings = settings ?? new VvvfPwmLineSettings();
        _filterCoeff = OnePole(_settings.FilterHz, sampleRate);
        _actuatorFilterCoeff = OnePole(_settings.ActuatorFilterHz, sampleRate);
        _dcCoeff = OnePole(5f, sampleRate);
        _gainCoeff = OnePole(20f, sampleRate);
    }

    /// <summary>Last applied backend (diagnostics).</summary>
    public VvvfAcousticModel Backend { get; private set; } = VvvfAcousticModel.LegacySpectral;

    /// <summary>Active inverter layer gain (post-smoothing; diagnostics).</summary>
    public float InverterGain => _inverterGain;

    /// <summary>Active actuator layer gain (post-smoothing; diagnostics).</summary>
    public float ActuatorGain => _actuatorGain;

    /// <summary>Electrical phase used by the next rendered sample (rad).</summary>
    public float ElectricalPhaseRad => (float)(_electricalPhase % TwoPi);

    /// <summary>Apply one timestamped control snapshot. Only targets/phase corrections are applied here.</summary>
    public void Update(
        in MotorSynthControl control,
        VvvfAcousticModel backend,
        float inverterGain,
        float actuatorGain) {
        Backend = backend;
        _actuatorEnabled = backend == VvvfAcousticModel.ReferencePwmActuator;

        float fe = control.ElectricalFrequencyHz;
        if (!float.IsFinite(fe) || fe <= 0f) {
            fe = MathF.Abs(control.Rpm) / 60f * MathF.Max(1, control.PolePairs);
        }
        _targetCarrierHz = float.IsFinite(control.CarrierFrequencyHz)
            ? Math.Clamp(control.CarrierFrequencyHz, 1f, 0.45f * _sampleRate)
            : 0f;

        float targetInverter = float.IsFinite(inverterGain)
            ? Math.Clamp(inverterGain, 0f, 2f)
            : 0f;
        float targetActuator = _actuatorEnabled && float.IsFinite(actuatorGain)
            ? Math.Clamp(actuatorGain, 0f, 2f)
            : 0f;
        if (!_gainsInitialized) {
            _inverterGain = targetInverter;
            _actuatorGain = targetActuator;
            _gainsInitialized = true;
        }
        _actuatorGainTarget = targetActuator;
        _targetInverterGain = targetInverter;

        _pattern = control.Pattern;
        _patternAnchored = control.PhaseAnchored;
        _electricalHz = Math.Clamp(float.IsFinite(fe) ? fe : 0f, 0f, 0.45f * _sampleRate);
        float patternRatio = float.IsFinite(control.Pattern?.FundamentalRatio ?? 0f)
            ? MathF.Abs(control.Pattern!.FundamentalRatio)
            : 0f;
        _modulation = float.IsFinite(control.ModulationIndex) && control.ModulationIndex > 0f
            ? Math.Clamp(control.ModulationIndex, 0f, 1f)
            : patternRatio;
        if (!_controlValid) {
            _appliedElectricalHz = _electricalHz;
            _appliedCarrierHz = _targetCarrierHz;
        }

        float controlTime = control.ControlTimeSeconds;
        bool hasTime = float.IsFinite(controlTime) && controlTime >= 0f;
        if (hasTime && _patternAnchored && _electricalHz > 1e-4f && _controlValid) {
            // Predicted phase at the control timestamp from the current audio-clock state.
            double predicted = _electricalPhase
                               + TwoPi * _electricalHz * (controlTime - _audioTime);
            float desired = control.ElectricalPhaseRad;
            if (!float.IsFinite(desired)) {
                desired = 0f;
            }
            float error = WrapSigned((float)predicted - desired);
            float correction = Math.Clamp(error, -0.6f, 0.6f);
            _electricalPhase -= correction;
        }
        if (hasTime) {
            _controlTime = controlTime;
        } else if (!_controlValid) {
            _controlTime = _audioTime;
        }
        _controlValid = true;
    }

    float _targetInverterGain;

    /// <summary>Render interleaved stereo. Must be called only after <see cref="Update"/>.</summary>
    public void Render(Span<float> interleavedStereo) {
        if ((interleavedStereo.Length & 1) != 0) {
            throw new ArgumentException("stereo interleaved buffer length must be even", nameof(interleavedStereo));
        }
        int frames = interleavedStereo.Length / 2;
        int oversample = Math.Clamp(_settings.Oversample, 1, 8);
        float minMod = Math.Clamp(_settings.MinModulation, 0f, 0.5f);
        float modulation = _modulation;
        float carrierStep = _appliedCarrierHz > 0f
            ? (float)(TwoPi * _appliedCarrierHz / (_sampleRate * oversample))
            : 0f;

        for (int frame = 0; frame < frames; frame++) {
            float phase = (float)(_electricalPhase % TwoPi);
            if (phase < 0f) {
                phase += TwoPi;
            }
            _inverterGain += (_targetInverterGain - _inverterGain) * _gainCoeff;
            _actuatorGain += (_actuatorGainTarget - _actuatorGain) * _gainCoeff;

            float line = 0f;
            if (_inverterGain > 1e-5f
                && (_targetCarrierHz > 0f || HasPatternSegments())) {
                line = RenderLine(phase, modulation, minMod, carrierStep, oversample);
            }

            // DC blocker then anti-alias low-pass (one-pole per stage; actuator has its own).
            float filtered = _filterStateL + _filterCoeff * (line - _filterStateL);
            _filterStateL = filtered;
            float dc = filtered - _dcStateL;
            _dcStateL += _dcCoeff * dc;

            float act = 0f;
            if (_actuatorEnabled && _actuatorGain > 1e-5f) {
                act = RenderActuator();
            }
            float sampleL = dc * _inverterGain * _settings.InverterGain
                            + act * _actuatorGain * _settings.ActuatorGain;
            float sampleR = sampleL;

            interleavedStereo[frame * 2] = sampleL;
            interleavedStereo[frame * 2 + 1] = sampleR;

            _electricalPhase += TwoPi * _appliedElectricalHz / _sampleRate;
            if (_electricalPhase >= TwoPi) {
                _electricalPhase %= TwoPi;
            }
            _carrierPhase += carrierStep;
            if (_carrierPhase >= TwoPi) {
                _carrierPhase %= TwoPi;
            }
            _audioTime += 1f / _sampleRate;
            _appliedElectricalHz += (_electricalHz - _appliedElectricalHz) * 0.002f;
            _appliedCarrierHz += (_targetCarrierHz - _appliedCarrierHz) * 0.002f;
        }
    }

    bool HasPatternSegments() => _pattern != null && _pattern.Segments.Length > 0;

    float RenderLine(float phase, float modulation, float minMod, float carrierStep, int oversample) {
        if (HasPatternSegments()) {
            // Pattern leg states are already the ideal switched waveform: no carrier sampling needed.
            return _pattern!.LineToLineVab(phase);
        }

        float m = MathF.Max(modulation, minMod);
        float sum = 0f;
        for (int s = 0; s < oversample; s++) {
            double carrierPhase = _carrierPhase + carrierStep * s;
            float frac = (float)(carrierPhase / TwoPi);
            frac -= MathF.Floor(frac);
            float triangle = 1f - 4f * MathF.Abs(frac - 0.5f);
            float subPhase = phase + (TwoPi * s / (_sampleRate * oversample)) * _appliedElectricalHz;
            float refA = m * MathF.Sin(subPhase);
            float refB = m * MathF.Sin(subPhase - (TwoPi / 3f));
            bool legA = refA > triangle;
            bool legB = refB > triangle;
            sum += (legA ? 1f : 0f) - (legB ? 1f : 0f);
        }
        return sum / oversample;
    }

    float RenderActuator() {
        float speedKph = MathF.Max(0f, _lastSpeedKph);
        float tone = MathF.Max(0f, _settings.ToneHzPerKph * speedKph);
        _actuatorPhase += TwoPi * tone / _sampleRate;
        if (_actuatorPhase >= TwoPi) {
            _actuatorPhase %= TwoPi;
        }
        float p = (float)_actuatorPhase;
        float raw = 0.55f * MathF.Sin(p)
                    + 0.22f * MathF.Sin(2f * p + 0.7f)
                    + 0.10f * MathF.Sin(3f * p + 1.3f)
                    + 0.05f * MathF.Sin(5f * p + 0.2f)
                    + 0.025f * MathF.Sin(7f * p + 2.1f);
        raw *= 0.55f + 0.45f * Math.Clamp(_lastLoad01, 0f, 1f);
        _actuatorFilterL += _actuatorFilterCoeff * (raw - _actuatorFilterL);
        return _actuatorFilterL;
    }

    float _lastSpeedKph;
    float _lastLoad01;

    /// <summary>Per-block actuator inputs (called by the owner alongside <see cref="Update"/>).</summary>
    public void SetActuatorInputs(float speedKph, float load01) {
        _lastSpeedKph = float.IsFinite(speedKph) ? MathF.Max(0f, speedKph) : 0f;
        _lastLoad01 = float.IsFinite(load01) ? Math.Clamp(load01, 0f, 1f) : 0f;
    }

    /// <summary>Clear all phase/filter state. Called on respawn/seek, never on an ordinary stage change.</summary>
    public void Reset() {
        _electricalPhase = 0.0;
        _carrierPhase = 0.0;
        _actuatorPhase = 0.0;
        _audioTime = 0f;
        _controlTime = -1f;
        _electricalHz = 0f;
        _appliedElectricalHz = 0f;
        _targetCarrierHz = 0f;
        _appliedCarrierHz = 0f;
        _controlValid = false;
        _pattern = null;
        _patternAnchored = false;
        _filterStateL = 0f;
        _dcStateL = 0f;
        _actuatorFilterL = 0f;
        _modulation = 0f;
        _inverterGain = 0f;
        _actuatorGain = 0f;
        _actuatorGainTarget = 0f;
        _targetInverterGain = 0f;
        _gainsInitialized = false;
        _lastSpeedKph = 0f;
        _lastLoad01 = 0f;
    }

    static float OnePole(float cutoffHz, int sampleRate) {
        float c = Math.Clamp(cutoffHz, 0.1f, 0.49f * sampleRate);
        return 1f - MathF.Exp(-TwoPi * c / sampleRate);
    }

    static float WrapSigned(float angle) {
        angle %= TwoPi;
        if (angle > MathF.PI) {
            angle -= TwoPi;
        } else if (angle < -MathF.PI) {
            angle += TwoPi;
        }
        return angle;
    }
}
