using BusDriver.Core.fs;
using Godot;

namespace BusDriver.World;

public sealed class OriginSpawnContext {
    public required MbdFile Mbd { get; init; }
    public required Node3D Parent { get; init; }
    public required uint OriginIndex { get; init; }
    public bool ShowDebugMarkers { get; init; }
}

public interface IOriginHandler {
    OriginType OriginType { get; }
    bool CanHandle(Origin origin) => origin.nodeType == OriginType;
    Node3D? Spawn(OriginSpawnContext ctx, Origin origin);
}
