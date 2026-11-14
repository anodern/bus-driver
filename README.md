# Bus Driver (Godot)

Port of Unity `Assets/Scripts/fs` from the original Bus Driver (2007) data layout.

**Current status (2026-10-21):** The map is drivable with range streaming, simulation-first vehicle physics, doors/lights/wipers, and a dashboard. M0 implementation is complete; M1 world validation and M2 driving validation remain open (M2: 13/26 checklist items checked). M3 route gameplay has not started. Next: assemble the `airport1` mission data, then build a stop-by-stop route with passengers and results. See [docs/roadmap.md](docs/roadmap.md#27-下一步执行顺序2026-10-21) and [route gameplay design](docs/vehicle-route-driving-design.md).

## Setup

1. Install Godot 4.8 beta1 with .NET support and the .NET 10 SDK (matching `Godot.NET.Sdk/4.8.0-beta.1` in the main project). The game, Smoke, and MaterialCheck projects all target `net10.0`; .NET 8 compatibility is no longer maintained. New tools and core features should use .NET 10. Use `project.godot` and the project files as the version source of truth.
2. Place game data in a `base/` folder (same layout as the original Bus Driver):
   - **Zero config:** copy `base/` next to the Godot project root or exported executable.
   - **Archive:** a `base.scs` next to (or instead of) `base/` is mounted too — ZIP (Bus Driver 2007) and HashFS v1 (Scania TDS / pre-1.50 ETS2) both work without unpacking. When both exist, `base/` wins per file and the archive fills the gaps.
   - **Override:** environment variable `BUS_DRIVER_BASE=E:\path\to\base` (extracted directory, install root, or a `.scs` file).
   - **Editor:** set `BasePathOverride` on the `GameBootstrap` autoload.
   - **Mods:** drop folders, `.scs` (ZIP / HashFS v1 / HashFS v2) or `.zip` files into `mods/` next to the project/executable. Mods layer above base data; names are applied alphabetically, so later names win. Rename with a leading `.` or a `.disabled` suffix to switch a mod off. See [docs/vfs.md#mods](docs/vfs.md#mods).
   - **Euro Truck Simulator 2 (1.50+, including the Coaches DLC):** point `BUS_DRIVER_ETS2` at the install
     (`D:\Users\SteamLibrary\steamapps\common\Euro Truck Simulator 2`) and the whole install mounts — every
     `dlc_*.scs` ordered by its manifest `relative_priority`, then `def.scs`, `base_vehicle`,
     `base_share`, `base_map`, `base`, `effect`, `locale`, `core`. `BUS_DRIVER_ETS2_DLC=bus` narrows the
     DLC set. HashFS v2 archives are read directly and GDeflate `tobj` textures decode to DDS, so no
     extraction is needed: see [docs/scs-hashfs-v2.md](docs/scs-hashfs-v2.md),
     [docs/ets2-bus-formats.md](docs/ets2-bus-formats.md) and
     [docs/ets2-model-formats.md](docs/ets2-model-formats.md).
     To mount ETS2 **below** the Bus Driver data instead (coach bodies/models on a Bus Driver map, e.g.
     the drivable-coach mod), set `BUS_DRIVER_ETS2_EXTRA=<install>` (or `BUS_DRIVER_ETS2_MODE=extra`):
     `prefab.def` and `bus1.mbd` keep coming from the Bus Driver installation while ETS2 coach
     definitions and meshes resolve from the install. See [docs/vfs.md](docs/vfs.md#mount-order).
     For **editor runs** (`F6`) — which inherit no shell environment — put the install in a git-ignored
     `ets2.local.cfg` at the project root (`extra = <install>`, optional `dlc = bus`); `GameBootstrap`
     reads it before mounting. Nothing needs to be copied into `mods/`: the `dlc_*.scs` archives are
     read straight from the installation. See [docs/ets2-coach-drive.md](docs/ets2-coach-drive.md).
3. Open this folder in Godot and build C# (Project → Tools → C# → Create C# solution if needed).

See [docs/vfs.md](docs/vfs.md) for mount order and mod overlays, [docs/scs-hashfs.md](docs/scs-hashfs.md) for the legacy HashFS v1 format and archive tools, and [docs/scs-hashfs-v2.md](docs/scs-hashfs-v2.md) for HashFS v2 (ETS2 1.50+), GDeflate textures and ETS2 mounting.

The project has already been upgraded to Godot 4.8; use the 4.8 .NET editor and console executable for scene tests. Older 4.6.3 measurements in the material and performance reports are historical baselines, not 4.8 validation results.

## Smoke test

**Godot:** Run `scenes/dev/FsSmokeTest.tscn`. It validates `prefab.def`, optionally SiiNunit/PMD, and loads `bus1.mbd` via chunk streaming. Requires `GameBootstrap` autoload (enabled in `project.godot`).

**Godot dev scenes:**

| Scene | Purpose |
|-------|---------|
| `scenes/dev/WorldLoadTest.tscn` | Free camera + chunk streaming HUD |
| `scenes/dev/MapDriveTest.tscn` | Drivable SII bus + dashboard; range streaming by default (512/768 m), full-map mode via `BUSDRIVER_MAP_LOAD_ALL=1` |
| `scenes/dev/VehicleLoadTest.tscn` | Flat pad + SII vehicle |
| `scenes/dev/WheelPhysicsTest.tscn` | 6×4 physics sandbox |
| `scenes/dev/TractorTrailerTest.tscn` | Tractor + semi-trailer hitch test |
| `scenes/dev/VehicleDynamicsTest.tscn` | Headless dynamics regression, 8 tests (`--headless --fixed-fps 60`) |
| `scenes/dev/VehicleSystemsTest.tscn` | Headless doors/lights/wipers/dashboard regression, 40 checks (plus 13 door-animation checks when base assets are mounted) (`--headless --fixed-fps 60`) |

See [docs/world-pipeline.md](docs/world-pipeline.md) for map loading architecture and [docs/vehicle-physics.md](docs/vehicle-physics.md) for vehicle physics.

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
- `src/world/` — chunk streaming, origin handlers, building/bus-stop spawners
- `src/roads/` — road mesh, line UV mapping, railing chains
- `src/loaders/`, `src/vehicle/`, `src/materials/`, … — Godot integration
- `tools/BusDriver.Smoke/` — headless VFS + parser smoke test
- `docs/` — `roadmap.md`, `world-pipeline.md`, `vehicle-physics.md`, `vfs.md`, `building-generation.md`, `parity-checklist.md`, `original-map-parity-plan.md`
- `src/third_party/SimpleJSON/` — copied from Unity project
