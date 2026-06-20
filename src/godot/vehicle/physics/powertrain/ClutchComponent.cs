using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Clutch model. Engagement is reduced by the clutch pedal, during gear shifts, and at very low
/// road speed (launch slip) so a heavy vehicle can pull away from rest without stalling.
/// </summary>
public sealed class ClutchComponent : PowertrainComponent {
    /// <summary>Engagement lock factor [0..1]; 1 == fully locked.</summary>
    public float Engagement { get; private set; } = 1f;

    public ClutchComponent() {
        Name = "Clutch";
    }

    /// <summary>
    /// Computes the current engagement.
    /// </summary>
    public void Update(
        float clutchInput,
        bool isShifting,
        float drivetrainRpm,
        float forwardSpeed,
        float engineRpm,
        float idleRpm,
        float throttle) {
        if (isShifting) {
            Engagement = 0f;
            return;
        }

        float pedal = 1f - Mathf.Clamp(clutchInput, 0f, 1f);

        // Fully engaged once rolling — avoids partial slip during turns and cruise (NWH-style).
        if (engineRpm > idleRpm * 1.05f && (Mathf.Abs(forwardSpeed) > 2f || drivetrainRpm > idleRpm * 1.8f)) {
            Engagement = pedal;
            return;
        }

        // Launch slip only near rest: below ~1.4x idle the clutch slips for a smooth take-off.
        float launchRef = Mathf.Max(idleRpm * 1.4f, 1f);
        float launch = Mathf.Clamp(drivetrainRpm / launchRef, 0f, 1f);
        float launchEngagement = Mathf.Lerp(0.55f + 0.35f * Mathf.Clamp(throttle, 0f, 1f), 1f, launch);

        Engagement = pedal * launchEngagement;
    }
}
