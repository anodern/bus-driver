using System;
using BusDriver.ConsoleHosts;
using BusDriver.UI.Pause;
using BusDriver.UI.Results;
using Godot;

namespace BusDriver.UI.VehicleSelect;

/// <summary>
/// Open-service for the vehicle-selection window. The console command only knows
/// <see cref="IVehicleSelectionLauncher"/>; this class validates the active host and the modal state,
/// then creates/focuses the <see cref="VehicleSelectionOverlay"/>.
///
/// <para>Opening is refused (with a console-ready reason) when there is no vehicle host or another
/// modal window owns the input (pause menu, result, high scores). Re-opening an already visible
/// window focuses it instead of saving the pause state twice or stacking locks.</para>
/// </summary>
public sealed class VehicleSelectionService : IVehicleSelectionLauncher {
    /// <summary>Shared service instance used by the console when no fake launcher is injected.</summary>
    public static VehicleSelectionService Instance { get; } = new();

    VehicleSelectionOverlay? _overlay;

    /// <summary>True while the window is actually visible.</summary>
    public bool IsOpen => _overlay != null && GodotObject.IsInstanceValid(_overlay) && _overlay.IsOpen;

    /// <summary>Live overlay (null before the first open / after the scene tree exits).</summary>
    public VehicleSelectionOverlay? Overlay => _overlay;

    /// <inheritdoc />
    public bool TryOpen(IVehicleConsoleHost host, out string message) {
        message = "";
        if (host == null) {
            message = "vehicle: no active vehicle host";
            return false;
        }

        if (IsOpen) {
            _overlay!.FocusWindow();
            message = "vehicle: vehicle selection window is already open";
            return true;
        }

        if (AnotherModalIsOpen(out string modal)) {
            message = $"vehicle: cannot open vehicle selection while {modal} is open";
            return false;
        }

        SceneTree? tree = Engine.GetMainLoop() as SceneTree;
        if (tree?.Root == null) {
            message = "vehicle: no live scene tree for the selection window";
            return false;
        }

        _overlay = VehicleSelectionOverlay.Ensure(tree);
        if (_overlay == null) {
            message = "vehicle: vehicle selection UI could not be created";
            return false;
        }
        if (!_overlay.Open(host, out message)) {
            return false;
        }
        message = "vehicle: opened the vehicle selection window (Esc closes it; vehicle list keeps the text list)";
        return true;
    }

    static bool AnotherModalIsOpen(out string label) {
        label = "";
        try {
            if (PauseMenuOverlay.Instance != null && GodotObject.IsInstanceValid(PauseMenuOverlay.Instance) &&
                PauseMenuOverlay.Instance.IsOpen) {
                label = "the pause menu";
                return true;
            }
            if (ResultOverlay.Instance != null && GodotObject.IsInstanceValid(ResultOverlay.Instance) &&
                ResultOverlay.Instance.IsOpen) {
                label = "the result screen";
                return true;
            }
            if (HighScoreOverlay.Instance != null && GodotObject.IsInstanceValid(HighScoreOverlay.Instance) &&
                HighScoreOverlay.Instance.IsOpen) {
                label = "the high-score board";
                return true;
            }
        } catch (Exception) {
            // A disposed overlay mid-teardown is not a modal.
        }
        return false;
    }
}
