using System;
using BusDriver.Core.Game;
using Godot;

namespace BusDriver.Game;

/// <summary>
/// Menu → route-scene launch handshake (docs/ui-development-plan.md §5 M2).
///
/// <para>The UI validates the selected mission against the mounted game data and queues it here; the
/// scene tree then swaps to the existing route vertical slice
/// (<see cref="RouteScenePath"/>), which consumes the queued mission in
/// <c>RouteDriveTestScene.ResolveMissionId()</c> — ahead of the console switch, the
/// <c>BUSDRIVER_ROUTE_MISSION</c> override and the exported mission id. Loading progress travels the
/// other way through <see cref="LoadingProgressHub"/>.</para>
///
/// <para>All state is static because it has to survive the scene change (the menu scene is freed
/// before the route scene is ready). The handshake is single-threaded: the UI queues a launch on the
/// main thread and <see cref="StartRequestedLaunch"/> swaps the scene on the same frame.</para>
/// </summary>
public static class MissionLaunchService {
    /// <summary>Scene that runs the mission (the existing route vertical slice).</summary>
    public const string RouteScenePath = "res://scenes/dev/RouteDriveTest.tscn";

    static string? _pendingMission;
    static string? _lastRequestedMission;

    /// <summary>
    /// Mission queued for the next route-scene instance; <c>null</c> when no launch is pending.
    /// Not cleared by a failed scene change, so the caller can retry.
    /// </summary>
    public static string? PendingMission => _pendingMission;

    /// <summary>Last mission accepted by <see cref="RequestLaunch"/> (diagnostics / debriefing).</summary>
    public static string? LastRequestedMission => _lastRequestedMission;

    /// <summary>
    /// Test seam: replaces the scene change performed by <see cref="StartRequestedLaunch"/>. The
    /// delegate receives the scene tree and the scene path and returns whether the swap started.
    /// </summary>
    public static Func<SceneTree, string, bool>? SceneChangeOverride { get; set; }

    /// <summary>
    /// Validates <paramref name="missionId"/> against the mission catalog and queues it for the route
    /// scene. Rejected requests (unknown id, unsupported controller, missing game data) return
    /// <c>false</c> and leave any previously queued mission untouched — mounting may legitimately be
    /// incomplete when the menu is built, and that must not throw into the UI.
    /// </summary>
    public static bool RequestLaunch(string missionId) {
        if (string.IsNullOrWhiteSpace(missionId)) {
            GD.PushWarning("[launch] request rejected: no mission id");
            return false;
        }

        string wanted = missionId.Trim();
        MissionCatalogEntry entry;
        try {
            MissionCatalog catalog = MissionCatalogLoader.LoadCatalog();
            entry = MissionCatalogLoader.FindEntry(catalog, wanted);
        } catch (Exception e) {
            // VFS not mounted yet or game data missing: report and reject instead of throwing at the
            // menu. The previous pending mission (if any) stays queued.
            GD.PushWarning($"[launch] cannot validate mission '{wanted}' against the route catalog: {e.Message}");
            return false;
        }

        if (!entry.IsSupported) {
            GD.PushWarning($"[launch] mission '{entry.MissionId}' uses the unsupported controller " +
                           $"'{entry.ControllerType}' (only bus-lane missions can be driven)");
            return false;
        }

        _pendingMission = entry.MissionId;
        _lastRequestedMission = entry.MissionId;
        LoadingProgressHub.Reset();
        LoadingProgressHub.Report(LoadingProgressHub.Stage.Route, 0f);
        GD.Print($"[launch] mission '{entry.MissionId}' accepted (pending route launch)");
        return true;
    }

    /// <summary>
    /// Takes the queued mission (and clears it). <c>RouteDriveTestScene.ResolveMissionId()</c> calls
    /// this first so a menu launch always wins over the other mission-id sources; every other caller
    /// gets <c>null</c>.
    /// </summary>
    public static string? ConsumePendingMission() {
        string? pending = _pendingMission;
        _pendingMission = null;
        return pending;
    }

    /// <summary>
    /// Swaps to <see cref="RouteScenePath"/>; the new scene consumes <see cref="PendingMission"/> while
    /// it assembles the route. On failure the hub is put into the failed state (and the pending
    /// mission is kept for a retry) and <c>false</c> is returned.
    /// </summary>
    public static bool StartRequestedLaunch(SceneTree tree) {
        if (tree == null) {
            Fail("cannot start the route scene: the scene tree is not available");
            return false;
        }
        if (_pendingMission == null) {
            GD.PushWarning("[launch] no mission is pending; the route scene will use its default mission");
        }

        Func<SceneTree, string, bool> changeScene = SceneChangeOverride ?? DefaultChangeScene;
        bool started;
        try {
            started = changeScene(tree, RouteScenePath);
        } catch (Exception e) {
            Fail($"starting the route scene threw: {e.Message}");
            return false;
        }

        if (!started) {
            Fail($"the route scene '{RouteScenePath}' could not be started");
            return false;
        }

        GD.Print($"[launch] starting route scene '{RouteScenePath}'" +
                 (_pendingMission != null ? $" for mission '{_pendingMission}'" : ""));
        return true;
    }

    static bool DefaultChangeScene(SceneTree tree, string path) => tree.ChangeSceneToFile(path) == Error.Ok;

    static void Fail(string message) {
        LoadingProgressHub.Fail(message);
        GD.PushError($"[launch] {message}");
    }

    /// <summary>
    /// Clears the launch handshake state: pending mission, <see cref="LastRequestedMission"/> and the
    /// <see cref="SceneChangeOverride"/> test seam. Does not touch <see cref="LoadingProgressHub"/>.
    /// </summary>
    public static void Clear() {
        _pendingMission = null;
        _lastRequestedMission = null;
        SceneChangeOverride = null;
    }
}
