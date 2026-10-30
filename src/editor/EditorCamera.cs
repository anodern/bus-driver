using BusDriver.ConsoleHosts;
using BusDriver.Core;
using BusDriver.Core.Editor;
using Godot;

namespace BusDriver.Editor;

/// <summary>
/// Top-down editor camera (E4a), matching the original editor's fixed overhead view:
///
/// <list type="bullet">
/// <item>Always looks straight down (rotation <c>(-90°, 0, 0)</c>); it <b>never rotates</b>.</item>
/// <item><b>Right-mouse drag</b> pans the view position on the XZ plane with "grab" semantics: the
///   world point under the cursor stays under the cursor.</item>
/// <item><b>Mouse wheel</b> zooms in/out; <b>PageUp / PageDown</b> raise / lower the camera. Both
///   change <c>V7</c>, the original editor's top-camera parameter stored in the 40 B MBD tail:
///   <c>cameraY = V7 × 10250 − 250</c> (0x501FD0, 15/15 shipped maps verified).</item>
/// <item>While the debug console holds the input lock the camera ignores input (typing must not pan).</item>
/// </list>
///
/// <para>The controller writes the resulting XZ + Y into the tail on save (<c>C</c>/Ctrl+S through
/// <see cref="BusDriver.Core.Editor.MbdDocument.SetEditorCamera"/>), which derives V7 again from Y.</para>
/// </summary>
public partial class EditorCamera : Camera3D {
    public const float DefaultV7 = 0.0496f;

    /// <summary>Vertices of the visible rectangle around the original 1024×768 preview FOV; kept at 60°.</summary>
    [Export] public float EditorFov = 60f;

    /// <summary>V7 change per wheel notch.</summary>
    [Export] public float WheelV7Step = 0.004f;

    /// <summary>V7 change per PageUp/PageDown press.</summary>
    [Export] public float KeyV7Step = 0.01f;

    bool _panning;
    float _v7 = DefaultV7;

    /// <summary>Original top-camera zoom/height parameter (0 = closest, 1 = farthest).</summary>
    public float V7 => _v7;

    /// <summary>World camera height derived from <see cref="V7"/> (<c>V7 × 10250 − 250</c>).</summary>
    public float CameraHeight => MbdTailBlock.CameraHeightForParam(_v7);

    /// <summary>True while the right mouse button is held (pan gesture in progress).</summary>
    public bool IsPanning => _panning;

    /// <summary>Fixed camera forward: straight down in world space.</summary>
    public Vector3 Forward => -GlobalBasis.Z;

    /// <summary>True when the camera is still looking straight down (self-test/diagnostic).</summary>
    public bool IsTopDown => Forward.Dot(Vector3.Down) > 0.999f && Mathf.Abs(GlobalBasis.Z.Y) > 0.999f;

    public override void _Ready() {
        Current = true;
        Fov = EditorFov;
        Rotation = new Vector3(-Mathf.Pi / 2f, 0f, 0f);
        ApplyHeight();
    }

    // ------------------------------------------------------------------ pose API

    /// <summary>Sets V7 (clamped to 0..1) and re-derives the camera height.</summary>
    public void SetV7(float value) {
        _v7 = Mathf.Clamp(value, 0f, 1f);
        ApplyHeight();
    }

    /// <summary>Derives V7 from a world camera height (clamped to the original range).</summary>
    public void SetV7FromHeight(float height) => SetV7(MbdTailBlock.DeriveCameraParam(height));

    /// <summary>Changes V7 by <paramref name="delta"/> (wheel/key step).</summary>
    public void AdjustV7(float delta) => SetV7(_v7 + delta);

    /// <summary>Teleports the view to a world XZ position, keeping the current zoom/height.</summary>
    public void SetTopDownXz(Vector3 position) {
        GlobalPosition = new Vector3(position.X, CameraHeight, position.Z);
    }

    /// <summary>Restores the original editor-camera state from the 40 B tail (XZ + V7).</summary>
    public void SetFromTail(Vec3 tailCamera, float tailV7) {
        _v7 = Mathf.Clamp(tailV7, 0f, 1f);
        GlobalPosition = new Vector3(tailCamera.x, CameraHeight, tailCamera.z);
    }

    /// <summary>Current world position (XZ for tail writes, Y = derived height).</summary>
    public Vector3 CameraPosition => GlobalPosition;

    void ApplyHeight() {
        Vector3 position = GlobalPosition;
        position.Y = CameraHeight;
        GlobalPosition = position;
    }

    // ------------------------------------------------------------------ input

    public override void _UnhandledInput(InputEvent @event) {
        if (ConsoleInputLock.Active) {
            _panning = false;
            return;
        }

        if (@event is InputEventMouseButton button) {
            switch (button.ButtonIndex) {
                case MouseButton.Right:
                    _panning = button.Pressed;
                    GetViewport().SetInputAsHandled();
                    return;
                case MouseButton.WheelUp when button.Pressed:
                    AdjustV7(-WheelV7Step); // wheel up = zoom in = lower camera
                    GetViewport().SetInputAsHandled();
                    return;
                case MouseButton.WheelDown when button.Pressed:
                    AdjustV7(WheelV7Step);
                    GetViewport().SetInputAsHandled();
                    return;
            }
        }

        if (@event is InputEventMouseMotion motion && _panning) {
            PanByPixels(motion.Relative);
            GetViewport().SetInputAsHandled();
            return;
        }

        if (@event is InputEventKey key && key.Pressed && !key.Echo) {
            switch (key.Keycode) {
                case Key.Pageup:
                    AdjustV7(KeyV7Step);
                    GetViewport().SetInputAsHandled();
                    break;
                case Key.Pagedown:
                    AdjustV7(-KeyV7Step);
                    GetViewport().SetInputAsHandled();
                    break;
            }
        }
    }

    /// <summary>
    /// Pans the camera from a mouse delta in pixels, using "grab" semantics: dragging right moves the
    /// camera left, so the grabbed world point follows the cursor.
    /// </summary>
    public void PanByPixels(Vector2 pixelDelta) {
        float viewportHeight = GetViewport().GetVisibleRect().Size.Y;
        if (viewportHeight <= 0f) {
            return;
        }

        float worldPerPixel = 2f * Mathf.Max(CameraHeight, 1f) * Mathf.Tan(Mathf.DegToRad(Fov) * 0.5f) / viewportHeight;
        // Top-down camera: screen right = +X, screen down = +Z.
        var delta = new Vector3(-pixelDelta.X * worldPerPixel, 0f, -pixelDelta.Y * worldPerPixel);
        GlobalPosition += delta;
    }
}
