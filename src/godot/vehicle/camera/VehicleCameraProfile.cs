using BusDriver.Core.fs;
using BusDriver.Core.fs.units;
using Godot;
using SimpleJSON;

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

    public Vector3? AnchorPosition => Close?.Position ?? Far?.Position;

    public string SourceUnitName { get; init; } = "";
    public string RawPositionClose { get; init; } = "";
    public string RawPositionFar { get; init; } = "";

    public static BehindCameraData? FromActor(ActorBehindCamera? actor) {
        if (actor == null) {
            return null;
        }

        return new BehindCameraData {
            Close = SiiVehicleCoordinates.TransformPlacement(actor.ClosePlacement),
            Far = SiiVehicleCoordinates.TransformPlacement(actor.FarPlacement),
            DirectionClose = actor.HasDirectionClose
                ? SiiVehicleCoordinates.DirectionToVehicle(actor.DirectionClose)
                : Vector3.Back,
            DirectionFar = actor.HasDirectionFar
                ? SiiVehicleCoordinates.DirectionToVehicle(actor.DirectionFar)
                : Vector3.Back,
            HasDirectionClose = actor.HasDirectionClose,
            HasDirectionFar = actor.HasDirectionFar,
            SourceUnitName = actor.UnitName ?? "",
            RawPositionClose = actor.positionClose ?? "",
            RawPositionFar = actor.positionFar ?? "",
        };
    }

    public Vector3 ResolveViewPosition(float farBlend) {
        Vector3 close = Close?.Position ?? new Vector3(0f, 3f, -8f);
        Vector3 far = Far?.Position ?? close;
        return close.Lerp(far, Mathf.Clamp(farBlend, 0f, 1f));
    }

    public void LogToConsole(string label) {
        if (Close == null && Far == null && string.IsNullOrWhiteSpace(RawPositionClose)) {
            GD.Print($"[VehicleCamera] {label}: (missing)");
            return;
        }

        GD.Print(
            $"[VehicleCamera] {label} unit='{SourceUnitName}' " +
            $"close='{RawPositionClose}' -> vehicle {FormatVec(Close?.Position)} " +
            $"far='{RawPositionFar}' -> vehicle {FormatVec(Far?.Position)} " +
            $"dirClose={DirectionClose} parsedClose={Close != null} parsedFar={Far != null}");
    }

    static string FormatVec(Vector3? v) =>
        v == null ? "null" : $"({v.Value.X:F3}, {v.Value.Y:F3}, {v.Value.Z:F3})";
}

/// <summary>Runtime camera anchors resolved from driveable vehicle SII camera units.</summary>
public sealed class VehicleCameraProfile {
    public SiiPlacement? Bumper { get; init; }
    public BehindCameraData? Cabin { get; init; }
    public BehindCameraData? Orbit { get; init; }
    public BehindCameraData? Behind { get; init; }
    public BehindCameraData? Front { get; init; }
    public BehindCameraData? Door { get; init; }
    public BehindCameraData? Start { get; init; }

    public static VehicleCameraProfile FromSii(DriveableVehicleData? data) {
        if (data == null) {
            return new VehicleCameraProfile();
        }

        return new VehicleCameraProfile {
            Bumper = SiiVehicleCoordinates.TransformPlacement(data.camera_driver?.Placement),
            Cabin = BehindCameraData.FromActor(data.camera_cabin),
            Orbit = BehindCameraData.FromActor(data.cameraOrbit),
            Behind = BehindCameraData.FromActor(data.cameraBehind),
            Front = BehindCameraData.FromActor(data.cameraFront),
            Door = BehindCameraData.FromActor(data.camera_door),
            Start = BehindCameraData.FromActor(data.camera_start),
        };
    }

    public static void LogFromSii(DriveableVehicleData? data, VehicleCameraProfile profile) {
        GD.Print("[VehicleCamera] ── SII camera profile ──");
        LogActorRef("camera_cabin", data?.camera_cabin);
        LogActorRef("camera_orbit", data?.cameraOrbit);
        LogActorRef("camera_behind", data?.cameraBehind);
        LogActorRef("camera_front", data?.cameraFront);
        LogActorRef("camera_door", data?.camera_door);
        LogActorRef("camera_start", data?.camera_start);
        LogActorRef("camera_driver", data?.camera_driver);

        profile.Cabin?.LogToConsole("cabin");
        profile.Orbit?.LogToConsole("orbit");
        profile.Behind?.LogToConsole("behind");
        profile.Front?.LogToConsole("front");
        profile.Door?.LogToConsole("door");
        profile.Start?.LogToConsole("start");
        if (profile.Bumper != null) {
            Vector3 p = profile.Bumper.Value.Position;
            GD.Print($"[VehicleCamera] driver parsed=({p.X:F3}, {p.Y:F3}, {p.Z:F3})");
        } else {
            GD.Print("[VehicleCamera] driver: (missing)");
        }

        if (data?.rawData != null) {
            LogUnresolvedRef("camera_front", data.rawData, data.cameraFront);
            LogUnresolvedRef("camera_door", data.rawData, data.camera_door);
            LogUnresolvedRef("camera_start", data.rawData, data.camera_start);
        }
    }

    static void LogUnresolvedRef(string key, SimpleJSON.JSONObject rawData, Unit? resolved) {
        if (!rawData.HasKey(key)) {
            return;
        }

        string refName = rawData[key];
        GD.Print(resolved == null
            ? $"[VehicleCamera]   WARN {key} ref '{refName}' not resolved"
            : $"[VehicleCamera]   OK {key} ref '{refName}' -> {resolved.UnitName}");
    }

    static void LogActorRef(string key, Unit? actor) {
        GD.Print(actor == null
            ? $"[VehicleCamera]   {key} -> (not resolved)"
            : $"[VehicleCamera]   {key} -> unit '{actor.UnitName}' ({actor.ClassName})");
    }
}
