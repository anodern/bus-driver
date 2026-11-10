using System;
using Godot;

namespace BusDriver.Game;

/// <summary>
/// Phases of the menu → route-scene transition (docs/ui-development-plan.md §5 M2). The route scene
/// publishes progress here while it assembles the mission and streams the spawn area; the UI loading
/// overlay (which lives under the scene tree root and therefore survives the scene swap) subscribes
/// to these events instead of reaching into <c>RouteDriveTestScene</c> internals.
///
/// <para>The hub deliberately carries no text: the UI maps <see cref="LoadingStage"/> to translation
/// keys so the loading screen stays localizable without the gameplay layer knowing about locales.</para>
/// </summary>
public static class LoadingProgressHub {
    /// <summary>Stages of a route launch, in the order the route scene reports them.</summary>
    public enum Stage {
        /// <summary>No launch in progress.</summary>
        Idle = 0,
        /// <summary>Reading the mission/route SII (catalog row + assembled route).</summary>
        Route = 1,
        /// <summary>Creating the world chunk manager and loading the map header.</summary>
        Map = 2,
        /// <summary>Streaming the spawn-area chunks (fraction = loaded / total).</summary>
        Chunks = 3,
        /// <summary>Spawning the player vehicle and the route stops.</summary>
        Vehicle = 4,
        /// <summary>Waiting for the spawn chunk/vehicle to settle before handing control to the player.</summary>
        Settling = 5,
        /// <summary>Everything is ready; the overlay should hide.</summary>
        Ready = 6,
        /// <summary>Launch failed (the overlay shows the message and a back action).</summary>
        Failed = 7,
    }

    /// <summary>Raised after <see cref="Progress"/> changed (stage, 0…1).</summary>
    public static event Action<Stage, float>? Changed;

    /// <summary>Raised once when the route scene finished loading and the player can drive.</summary>
    public static event Action? Completed;

    /// <summary>Raised once when the launch failed; the argument is a runtime message (already human-readable).</summary>
    public static event Action<string>? FailedEvent;

    /// <summary>Current stage (default <see cref="Stage.Idle"/>).</summary>
    public static Stage CurrentStage { get; private set; } = Stage.Idle;

    /// <summary>Current progress in 0…1 (monotonic within a launch).</summary>
    public static float Progress { get; private set; }

    /// <summary>Optional runtime detail (e.g. "3/17 chunks"); may be empty.</summary>
    public static string Detail { get; private set; } = string.Empty;

    /// <summary>True between the first <see cref="Report"/> and <see cref="Complete"/> / <see cref="Fail"/>.</summary>
    public static bool IsActive => CurrentStage is not (Stage.Idle or Stage.Ready or Stage.Failed);

    /// <summary>Resets the hub for a new launch (keeps subscribers).</summary>
    public static void Reset() {
        CurrentStage = Stage.Idle;
        Progress = 0f;
        Detail = string.Empty;
        Changed?.Invoke(CurrentStage, Progress);
    }

    /// <summary>
    /// Reports a launch stage. <paramref name="fraction"/> is clamped to 0…1 and never moves backwards,
    /// so a scene that re-reports a stage (e.g. chunk streaming every frame) cannot make the bar jump.
    /// </summary>
    public static void Report(Stage stage, float fraction, string detail = "") {
        if (stage is Stage.Idle or Stage.Ready or Stage.Failed) {
            return;
        }
        CurrentStage = stage;
        float clamped = Mathf.Clamp(fraction, 0f, 1f);
        if (clamped > Progress) {
            Progress = clamped;
        }
        // Always assign: clearing matters because vehicles/settling follow the chunk loop, and a
        // stale "3/17 chunks" string would otherwise stay on the loading screen for the launch.
        Detail = detail ?? string.Empty;
        try {
            Changed?.Invoke(CurrentStage, Progress);
        } catch (Exception e) {
            GD.PushWarning($"[loading] progress subscriber threw: {e.Message}");
        }
    }

    /// <summary>Marks the launch as complete (idempotent).</summary>
    public static void Complete() {
        if (CurrentStage is Stage.Ready or Stage.Failed) {
            // Never turn a failure into "ready": the overlay keeps the error until the player retries.
            return;
        }
        CurrentStage = Stage.Ready;
        Progress = 1f;
        Detail = string.Empty;
        try {
            Completed?.Invoke();
        } catch (Exception e) {
            GD.PushWarning($"[loading] completion subscriber threw: {e.Message}");
        }
    }

    /// <summary>Marks the launch as failed with a runtime message (idempotent per message).</summary>
    public static void Fail(string message) {
        CurrentStage = Stage.Failed;
        Detail = message ?? string.Empty;
        try {
            FailedEvent?.Invoke(Detail);
        } catch (Exception e) {
            GD.PushWarning($"[loading] failure subscriber threw: {e.Message}");
        }
    }
}
