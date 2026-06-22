# Bus Driver (Godot)

Port of Unity `Assets/Scripts/fs` from `E:\Unity\Bus Driver Unity`.

## Setup

1. Install Godot 4.2+ with .NET support.
2. Point game data at your `base` folder (same layout as original Bus Driver):
   - Environment variable: `BUS_DRIVER_BASE=E:\path\to\base`
   - Or set `BasePathOverride` on the `GameBootstrap` autoload.
3. Open this folder in Godot and build C# (Project → Tools → C# → Create C# solution if needed).

## Smoke test

**Godot:** Run main scene `scenes/dev/FsSmokeTest.tscn`. It validates `prefab.def`, optionally SiiNunit/PMD, and loads the first 300 MBD origins (roads).

**Headless (no editor):**

```powershell
cd "E:\Godot\Bus Driver\smoke"
dotnet run -- "E:\path\to\your\base"
```

Or set `BUS_DRIVER_BASE` and run `dotnet run` from the `smoke` folder.

## Layout

- `src/core/` — engine-agnostic parsers (`fs`, `GamePaths`)
- `src/loaders/`, `src/vehicle/`, `src/roads/`, … — Godot integration (mesh/map loaders, vehicle physics)
- `src/third_party/SimpleJSON/` — copied from Unity project
