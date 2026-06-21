using BusDriver.Core.fs;
using BusDriver.Core.fs.units;
using Godot;

namespace BusDriver.Vehicle;

public enum VehicleCameraMode {
    Cockpit,
    Orbit,
    RearFollow,
    Bumper,
    Front,
    Door,
    Start,
    Free,
}

/// <summary>Parsed behind-camera offsets from <see cref="ActorBehindCamera"/>.</summary>
public sealed class BehindCameraData {
    public SiiPlacement? Close { get; init; }
    public SiiPlacement? Far { get; init; }
    public Vector3 DirectionClose { get; init; } = Vector3.Back;
    public Vector3 DirectionFar { get; init; } = Vector3.Back;
    public bool HasDirectionClose { get; init; }
    public bool HasDirectionFar { get; init; }

    public float CloseDistance => Close?.Position.Length() ?? 0f;
    public float FarDistance => Far?.Position.Length() ?? 0f;

    public static BehindCameraData? FromActor(ActorBehindCamera? actor) {
        if (actor == null) {
            return null;
        }

        return new BehindCameraData {
            Close = actor.ClosePlacement,
            Far = actor.FarPlacement,
            DirectionClose = actor.DirectionClose,
            DirectionFar = actor.DirectionFar,
            HasDirectionClose = actor.HasDirectionClose,
            HasDirectionFar = actor.HasDirectionFar,
        };
    }
}

/// <summary>Runtime camera anchors resolved from driveable vehicle SII camera units.</summary>
public sealed class VehicleCameraProfile {
    public SiiPlacement? Bumper { get; init; }
    public SiiPlacement? Cockpit { get; init; }
    public BehindCameraData? Behind { get; init; }
    public BehindCameraData? Front { get; init; }
    public BehindCameraData? Door { get; init; }
    public BehindCameraData? Start { get; init; }

    public static VehicleCameraProfile FromSii(DriveableVehicleData? data) {
        if (data == null) {
            return new VehicleCameraProfile();
        }

        return new VehicleCameraProfile {
            Bumper = data.camera_driver?.Placement,
            Behind = BehindCameraData.FromActor(data.cameraBehind),
            Front = BehindCameraData.FromActor(data.cameraFront),
            Door = BehindCameraData.FromActor(data.camera_door),
            Start = BehindCameraData.FromActor(data.camera_start),
        };
    }
}
