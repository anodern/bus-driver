using Godot;

namespace BusDriver.Vehicle;

/// <summary>Simple smoothed chase camera that follows a target node from behind and above.</summary>
public partial class ChaseCamera : Camera3D {
    public Node3D Target;

    [Export] public Vector3 Offset = new(0f, 6f, -14f); // behind (+Z forward => behind is -Z)
    [Export] public float Damping = 4f;

    public override void _Process(double delta) {
        if (Target == null) {
            return;
        }
        Transform3D t = Target.GlobalTransform;
        Vector3 desired = t.Origin + t.Basis * Offset;
        float k = 1f - Mathf.Exp(-Damping * (float)delta);
        GlobalPosition = GlobalPosition.Lerp(desired, k);
        LookAt(t.Origin + t.Basis.Y * 1.5f, Vector3.Up);
    }
}
