using Godot;

namespace BusDriver.World;

/// <summary>
/// Keeps a freshly spawned <c>fall</c> sign rigid body asleep for its first few physics frames.
///
/// Godot/Jolt resets the sleeping state when a body is inserted into the physics space, which can
/// wake a body one or two frames after spawn even if it was explicitly put to sleep. Re-asserting
/// sleep for a few frames makes the "stays in its authored pose until something hits it" behaviour
/// hold; the guard removes itself afterwards, so collisions wake the body normally.
/// </summary>
public partial class SignSleepGuard : Node {
    [Export] public int HoldFrames = 4;

    int _remaining;

    public override void _Ready() {
        _remaining = Mathf.Max(1, HoldFrames);
    }

    public override void _PhysicsProcess(double delta) {
        if (GetParent() is RigidBody3D body && GodotObject.IsInstanceValid(body)) {
            body.Sleeping = true;
        }
        if (--_remaining <= 0) {
            QueueFree();
        }
    }
}
