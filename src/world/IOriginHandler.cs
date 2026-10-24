using System.Collections.Generic;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.World;

public sealed class OriginSpawnContext {
    public required MbdFile Mbd { get; init; }
    public required Node3D Parent { get; init; }
    public required uint OriginIndex { get; init; }
    public bool ShowDebugMarkers { get; init; }

    /// <summary>
    /// Bus stop IDs used by the active route. The bus-stop handler shows the green "active" shelter
    /// look for these stops and the map's default gray "inactive" look for every other stop. Null
    /// (free-roam map loading without a route) leaves every stop gray.
    /// </summary>
    public IReadOnlySet<uint>? RouteBusStopIds { get; init; }

    /// <summary>
    /// Per-stop passenger crowd models for the active route (mission <c>passengers[order]</c> PMD,
    /// keyed by <see cref="MbdFile.BusStop.stopID"/>). The bus-stop handler spawns the crowd inside the
    /// shelter at load time; null (free roam) spawns no route crowds.
    /// </summary>
    public IReadOnlyDictionary<uint, string>? RouteBusStopPassengerModels { get; init; }

    /// <summary>
    /// Bus stop IDs already served by the active route. A re-streamed chunk must not respawn crowds at
    /// these stops; null means no stop has been served yet.
    /// </summary>
    public IReadOnlySet<uint>? ServedBusStopIds { get; init; }

    /// <summary>
    /// Builds Mover models (with their animation and path motion). Default true; a scene that only wants
    /// to inspect the map can turn movers off without affecting the other origin types. When false the
    /// handler keeps its marker-only behaviour (<see cref="ShowMoverPaths"/>/<see cref="ShowDebugMarkers"/>).
    /// </summary>
    public bool SpawnMovers { get; init; } = true;

    /// <summary>Also attaches the Mover's MBD path as a <see cref="Path3D"/>. A path has no geometry by
    /// itself — it is an inspection aid in the editor's debug/draw view, not something that renders.</summary>
    public bool ShowMoverPaths { get; init; }

    /// <summary>
    /// Builds the sign objects attached to roads (map-authored sign records plus the repeated road-side
    /// lamp/pillar rows). Default true; turning it off leaves the bare road geometry.
    /// </summary>
    public bool SpawnSigns { get; init; } = true;
}

public interface IOriginHandler {
    OriginType OriginType { get; }
    bool CanHandle(Origin origin) => origin.nodeType == OriginType;
    Node3D? Spawn(OriginSpawnContext ctx, Origin origin);
}
