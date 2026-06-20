using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Gearbox with automatic or manual shifting. Gear index convention:
///   -1 = reverse, 0 = neutral, 1..N = forward gears.
/// </summary>
public sealed class TransmissionComponent : PowertrainComponent {
    private readonly TransmissionPreset _preset;
    private float _shiftTimer;
    private float _postShiftBan;

    public int Gear { get; private set; }

    public bool IsShifting => _shiftTimer > 0f;

    public TransmissionComponent(TransmissionPreset preset) {
        _preset = preset ?? new TransmissionPreset();
        Gear = 1;
        Name = "Transmission";
    }

    /// <summary>Current gear ratio (signed; reverse is negative).</summary>
    public float CurrentRatio {
        get {
            if (Gear > 0 && Gear <= _preset.ForwardGearCount) {
                return _preset.ForwardGearRatios[Gear - 1];
            }
            if (Gear < 0) {
                return -_preset.ReverseGearRatio;
            }
            return 0f;
        }
    }

    /// <summary>Total ratio from engine to wheels (gear * final drive).</summary>
    public float TotalRatio => CurrentRatio * _preset.FinalDriveRatio;

    public float Efficiency => _preset.Efficiency;

    public void RequestShiftUp() {
        if (IsShifting || _postShiftBan > 0f) {
            return;
        }
        if (Gear < _preset.ForwardGearCount) {
            SetGear(Gear + 1);
        }
    }

    public void RequestShiftDown() {
        if (IsShifting) {
            return;
        }
        if (Gear > -1) {
            SetGear(Gear - 1);
        }
    }

    private void SetGear(int gear) {
        gear = Mathf.Clamp(gear, -1, _preset.ForwardGearCount);
        if (gear != Gear) {
            Gear = gear;
            _shiftTimer = _preset.ShiftTime;
            _postShiftBan = _preset.PostShiftBan;
        }
    }

    /// <summary>
    /// Advances shift timers and performs automatic shifts when enabled.
    /// </summary>
    /// <param name="shiftRpm">
    /// RPM used for shift decisions — should be the minimum of wheel-spin and road-speed RPM so
    /// wheelspin during hard turns does not trigger upshifts.
    /// </param>
    public void Update(float shiftRpm, float forwardSpeed, float throttle, bool manualUp, bool manualDown, float dt) {
        if (_shiftTimer > 0f) {
            _shiftTimer -= dt;
            if (_shiftTimer < 0f) {
                _shiftTimer = 0f;
            }
        }
        if (_postShiftBan > 0f) {
            _postShiftBan -= dt;
            if (_postShiftBan < 0f) {
                _postShiftBan = 0f;
            }
        }

        if (manualUp) {
            RequestShiftUp();
        }
        if (manualDown) {
            RequestShiftDown();
        }

        if (!_preset.Automatic || IsShifting || _postShiftBan > 0f) {
            return;
        }

        // Auto-engage first gear from neutral when throttle is applied moving forward.
        if (Gear == 0 && throttle > 0.05f && forwardSpeed > -0.5f) {
            SetGear(1);
            return;
        }

        if (Gear > 0) {
            float absSpeed = Mathf.Abs(forwardSpeed);
            if (shiftRpm > _preset.UpshiftRpm
                && Gear < _preset.ForwardGearCount
                && absSpeed > _preset.MinUpshiftSpeed
                && throttle > 0.05f) {
                SetGear(Gear + 1);
            } else if (shiftRpm < _preset.DownshiftRpm && Gear > 1) {
                SetGear(Gear - 1);
            }
        }
    }
}
