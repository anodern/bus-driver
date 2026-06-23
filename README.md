# Bus Driver (Godot)

Port of Unity `Assets/Scripts/fs` from the original Bus Driver (2007) data layout.

## Setup

1. Install Godot 4.2+ with .NET support.
2. Place game data in a `base/` folder (same layout as the original Bus Driver):
   - **Zero config:** copy `base/` next to the Godot project root or exported executable.
   - **Override:** environment variable `BUS_DRIVER_BASE=E:\path\to\base` (directory or ZIP `.scs`).
   - **Editor:** set `BasePathOverride` on the `GameBootstrap` autoload.
3. Open this folder in Godot and build C# (Project → Tools → C# → Create C# solution if needed).

See [docs/vfs.md](docs/vfs.md) for mount order, mod overlays, and `.scs` limitations.

## Smoke test

**Godot:** Run `scenes/dev/FsSmokeTest.tscn`. It validates `prefab.def`, optionally SiiNunit/PMD, and loads `bus1.mbd` via chunk streaming. Requires `GameBootstrap` autoload (enabled in `project.godot`).

**Godot map dev scenes:** `scenes/dev/WorldLoadTest.tscn`, `scenes/dev/MapDriveTest.tscn`

See [docs/world-pipeline.md](docs/world-pipeline.md) for map loading architecture.

**Headless (no editor):**

```powershell
cd "D:\Code\Godot\bus-driver"
dotnet run --project tools/BusDriver.Smoke
```

Or pass an explicit base path:

```powershell
dotnet run --project tools/BusDriver.Smoke -- "E:\path\to\your\base"
```

Or set `BUS_DRIVER_BASE` and run without arguments.

## Layout

- `src/core/` — engine-agnostic parsers (`fs`, `vfs`, `GamePaths`)
- `src/world/` — chunk streaming, origin handlers, prefab/building spawners
- `src/loaders/`, `src/vehicle/`, `src/roads/`, … — Godot integration (mesh/map loaders, vehicle physics)
- `tools/BusDriver.Smoke/` — headless VFS + parser smoke test
- `src/third_party/SimpleJSON/` — copied from Unity project
