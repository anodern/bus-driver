using System;
using BusDriver.Core.Terminal;
using BusDriver.Editor;
using Godot;

namespace BusDriver.ConsoleHosts;

/// <summary>
/// Global fallback for the console <c>edit</c> command: when no editor scene is loaded, switch the current
/// scene to the map editor and hand it the requested map.
///
/// <para>The console itself (<c>DebugConsole</c> autoload) is global, but scene-dependent commands are
/// provided by scene-owned hosts (<c>IMapEditorConsoleHost</c>, <c>IRouteConsoleHost</c>, …). Before this
/// launcher existed, <c>edit</c> outside the editor scene had no host and printed the original
/// <c>edit: not implemented in this port</c> line, because nothing could change scenes at runtime. The
/// autoload now registers this launcher, so <c>edit bus1</c> works from any scene (driving, menu, headless
/// dev scene).</para>
///
/// <para>The map argument is validated with <see cref="MapEditorController.TryResolveMap"/> before the
/// switch so a typo cannot make the editor scene abort on a failed open; the argument is carried across the
/// scene boundary through <see cref="MapEditorController.PendingMapArgument"/>.</para>
/// </summary>
public sealed class MapEditorSceneLauncher : IMapEditorLauncher {
    public const string EditorScenePath = "res://scenes/dev/MapEditorTest.tscn";

    /// <summary>How long a queued scene switch may stay pending before another <c>edit</c> is allowed to retry.</summary>
    const ulong SwitchTimeoutMsec = 5000;

    readonly Node _owner;
    bool _entering;
    ulong _enteringSinceMsec;

    public MapEditorSceneLauncher(Node owner) {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
    }

    public bool TryOpenEditor(string mapArgument, out string message) {
        message = "";
        if (!GodotObject.IsInstanceValid(_owner)) {
            message = "edit: the console autoload is gone";
            return false;
        }

        SceneTree? tree = _owner.GetTree();
        if (tree == null) {
            message = "edit: no active scene tree";
            return false;
        }

        // Already inside the editor scene: don't reload it. Returning false with an empty message keeps the
        // legacy not-implemented line (and the MapEditorTest self-test assertion) for the no-host case.
        if (tree.CurrentScene?.SceneFilePath == EditorScenePath) {
            _entering = false;
            return false;
        }

        if (_entering) {
            if (Time.GetTicksMsec() - _enteringSinceMsec < SwitchTimeoutMsec) {
                message = "edit: the map editor is already opening";
                return false;
            }
            // The queued switch never completed (e.g. the scene failed to load): allow a retry.
            _entering = false;
        }

        string map = (mapArgument ?? "").Trim();
        if (map.Length > 0 &&
            !MapEditorController.TryResolveMap(map, out _, out _, out string resolveError)) {
            message = resolveError;
            return false;
        }

        MapEditorController.PendingMapArgument = map;
        _entering = true;
        _enteringSinceMsec = Time.GetTicksMsec();
        Error error = tree.ChangeSceneToFile(EditorScenePath);
        if (error != Error.Ok) {
            MapEditorController.PendingMapArgument = null;
            _entering = false;
            message = $"edit: could not open the map editor scene ({error})";
            return false;
        }

        message = map.Length == 0
            ? "edit: opening the map editor (default map)"
            : $"edit: opening the map editor with map '{map}'";
        return true;
    }
}
