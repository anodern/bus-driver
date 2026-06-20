using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Marks a <see cref="VehicleController"/> as a towable trailer and defines its kingpin (the point
/// that connects to a towing vehicle's fifth wheel). Attach as a child of the trailer's controller.
/// </summary>
[GlobalClass]
public partial class TrailerModule : Node {
    /// <summary>Kingpin position in the trailer's local frame (+Z forward, +Y up).</summary>
    [Export] public Vector3 KingpinOffset = new(0f, 1.0f, 5.5f);

    public VehicleController Trailer { get; private set; }
    public bool Attached { get; private set; }

    public override void _Ready() {
        Trailer = GetParent() as VehicleController;
        if (Trailer == null) {
            GD.PushError($"{Name}: TrailerModule must be a child of a VehicleController.");
        }
    }

    /// <summary>World-space position of the kingpin.</summary>
    public Vector3 KingpinGlobal => Trailer != null ? Trailer.GlobalTransform * KingpinOffset : GlobalTransformOrigin();

    private Vector3 GlobalTransformOrigin() => Vector3.Zero;

    public void OnAttach() => Attached = true;
    public void OnDetach() => Attached = false;
}
