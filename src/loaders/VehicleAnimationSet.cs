using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.fs.units;
using BusDriver.Vehicle;
using Godot;

namespace BusDriver;

/// <summary>
/// Binds the named vehicle animations (<c>door_open</c> / <c>door_close</c> / <c>wipers</c>) that
/// <c>base_vehicle_data_u</c> declares as independent <c>.pma</c> files.
///
/// <para>Reference behaviour: the vehicle's
/// <c>animated_model</c> property points at a second <b>PMD</b> (the body with movable parts), while
/// the named animations are separate <c>.pma</c> files. Only the <b>vehicle</b> unit carries
/// <c>one_shot</c>; world <c>AnimatedModel</c> origins always loop.</para>
///
/// <para>The <c>.pma</c> body grammar is resolved (56-byte records: two unit quaternions, local
/// position, local scale — see <see cref="PmaFile"/>), so binding an animation installs a transform
/// rig of one <see cref="Node3D"/> per PMG bone and plays real rotation / position / scale tracks.
/// The rig is built from the vehicle's <c>animated_model</c> PMG bone table when one is supplied.
/// Everything here is defensive: missing files or malformed headers log and return an empty result
/// instead of throwing.</para>
/// </summary>
public static class VehicleAnimationSet {
    /// <summary>Bindings created for one vehicle, keyed by the SII property name.</summary>
    public sealed class Result {
        public readonly Dictionary<string, PmaAnimationPlayer> Players =
            new(StringComparer.OrdinalIgnoreCase);

        public int BoundCount => Players.Count;

        public PmaAnimationPlayer? Get(string key) =>
            Players.TryGetValue(key, out PmaAnimationPlayer? p) ? p : null;

        public IEnumerable<string> BoundKeys => Players.Keys;
    }

    /// <summary>
    /// Attaches every declared vehicle animation under <paramref name="animatedParts"/>.
    /// Returns an empty result when the vehicle declares none.
    /// </summary>
    /// <param name="animatedParts">
    /// The <c>AnimatedParts</c> node produced by <see cref="VehicleModelGeometry.LoadBody"/>.
    /// </param>
    /// <param name="data">Parsed <c>driveable_vehicle_data</c> unit.</param>
    /// <param name="animatedPmdPath">
    /// The vehicle's <c>animated_model</c> PMD path; its PMG bone table defines the rig hierarchy the
    /// animation channels address.
    /// </param>
    public static Result Bind(Node3D? animatedParts, DriveableVehicleData? data, string? animatedPmdPath = null) {
        var result = new Result();
        if (animatedParts == null || data == null) {
            return result;
        }

        VehicleLoadLog.Section("PMA animations (door_open / door_close / wipers)");
        BindOne(result, animatedParts, "door_open", data.doorOpen, oneShot: true, animatedPmdPath);
        BindOne(result, animatedParts, "door_close", data.doorClose, oneShot: true, animatedPmdPath);
        BindOne(result, animatedParts, "wipers", data.wipers, oneShot: false, animatedPmdPath);

        if (result.BoundCount == 0) {
            VehicleLoadLog.Info("No .pma animations declared (or none resolvable) for this vehicle.");
        }

        return result;
    }

    static void BindOne(
        Result result,
        Node3D animatedParts,
        string key,
        string? rawPath,
        bool oneShot,
        string? animatedPmdPath) {
        if (string.IsNullOrWhiteSpace(rawPath)) {
            return;
        }

        string path = GamePaths.NormalizeRelativePath(rawPath);
        if (!path.EndsWith(".pma", StringComparison.OrdinalIgnoreCase)) {
            VehicleLoadLog.Info($"{key}: '{path}' is not a .pma file; skipped.");
            return;
        }

        if (!GamePaths.Vfs.Exists(path)) {
            VehicleLoadLog.Warn($"{key}: '{path}' not found through the VFS; skipped.");
            return;
        }

        // Vehicle clips are event-driven (the door/wiper systems call Play when needed); attaching must
        // not auto-play them, otherwise the doors open once at spawn and the looped wipers run forever.
        PmaAnimationPlayer? player = PmaAnimationPlayer.TryAttach(
            animatedParts,
            path,
            loop: !oneShot,
            logScope: $"VehicleAnim {key}",
            pmgPath: animatedPmdPath,
            autoPlay: false);

        if (player == null) {
            VehicleLoadLog.Warn($"{key}: '{path}' could not be attached.");
            return;
        }

        result.Players[key] = player;

        VehicleLoadLog.Info(
            $"{key}: '{path}' bound (duration={player.Pma.Duration:F3}s, " +
            $"frames={player.Pma.Frames}, bones={player.Pma.Bones}, one_shot={oneShot}, " +
            $"transform-track={(player.HasTransformTrack ? "yes" : "no")}, " +
            $"rig-bones={player.RigBoneCount}).");

        if (!player.HasTransformTrack) {
            VehicleLoadLog.Warn(
                $"{key}: '{path}' was attached without transform channels; the doors/wipers stay static.");
        }
    }

    /// <summary>Stops and detaches every bound player.</summary>
    public static void DisposeAll(Result? result) {
        if (result == null) {
            return;
        }

        foreach (PmaAnimationPlayer player in result.Players.Values) {
            player.Dispose();
        }
        result.Players.Clear();
    }

    // ---- playback triggers ---------------------------------------------------------------------

    /// <summary>Animation keys a vehicle may declare (<c>base_vehicle_data_u</c> properties).</summary>
    public const string DoorOpenKey = "door_open";
    public const string DoorCloseKey = "door_close";
    public const string WipersKey = "wipers";

    /// <summary>
    /// Plays the animation bound under <paramref name="key"/> (one_shot for doors, looping for the
    /// wipers). Returns false when the vehicle declares no such animation — the caller can then fall
    /// back to a static door mesh. This is the single entry point the gameplay layer needs; no UI is
    /// wired yet.
    /// </summary>
    public static bool Play(Result? result, string key) {
        PmaAnimationPlayer? player = result?.Get(key);
        if (player == null || !GodotObject.IsInstanceValid(player.Player)) {
            return false;
        }

        player.Player.Play(PmaAnimationPlayer.AnimationName);
        return true;
    }

    /// <summary>
    /// Stops a bound animation. <paramref name="keepState"/> false rewinds the animated properties to
    /// their pre-animation values (Godot's default); true holds the current pose.
    /// </summary>
    public static bool Stop(Result? result, string key, bool keepState = false) {
        PmaAnimationPlayer? player = result?.Get(key);
        if (player == null || !GodotObject.IsInstanceValid(player.Player)) {
            return false;
        }

        player.Player.Stop(keepState);
        return true;
    }

    /// <summary>Opens the doors when the vehicle declares <c>door_open</c>.</summary>
    public static bool OpenDoors(Result? result) => Play(result, DoorOpenKey);

    /// <summary>Closes the doors when the vehicle declares <c>door_close</c>.</summary>
    public static bool CloseDoors(Result? result) => Play(result, DoorCloseKey);

    /// <summary>Starts the wiper animation when the vehicle declares <c>wipers</c>.</summary>
    public static bool StartWipers(Result? result) => Play(result, WipersKey);

    /// <summary>Stops the wiper animation.</summary>
    public static bool StopWipers(Result? result) => Stop(result, WipersKey);

    /// <summary>True when the key is bound and its player is live.</summary>
    public static bool IsBound(Result? result, string key) => result?.Get(key) != null;
}
