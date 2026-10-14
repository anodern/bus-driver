# World Pipeline (Phase 1)

Phase 1 delivers full `bus1.mbd` visualization with road collision, line markings, and spatial chunk loading. **Current status: ~70% complete** — see `roadmap.md` §2 for gaps (PDD prefabs, animation, LOD).

## Architecture

```
MbdFile
  └── WorldChunkManager (256 m grid, camera-driven load/unload)
        └── WorldChunk
              └── IOriginHandler → Node3D / registry entry
```

Handlers live in `src/world/handlers/`. Registration is in `OriginHandlerRegistry` (12 MBD origin types).

## Road mesh and markings

`RoadOriginHandler` delegates to `RoadMeshGenerator`:

- Bezier strips for pavement, center divider, sidewalks, terrain shoulders, railings
- `RoadDefLoader` (`src/core/fs/RoadDefLoader.cs`) reads `road.def` look data (lane count, center line, etc.)
- `RoadLineUvMapper` tiles 10 cm line strips from `lines.dds` (8-column atlas); **line surfaces have no collision**
- `RoadCollisionBuilder` adds `StaticBody3D` + `ConcavePolygonShape3D` for drivable surfaces
- `RoadMeshProbe` (dev) validates sidewalk widths and line UV mapping in smoke tests

### Road Railings

Railing meshes use `railing.def` and PMD groups such as `start5m`,
`center5m`, `end5m`, `start15m`, `center15m`, and `end15m`. The start/end role
is assigned across a connected road chain, not independently per road origin.

`RoadRailingChain` follows MBD node topology:

- previous road: current road `startIndex` node's `backOrigin`
- next road: current road `endIndex` node's `thisOrigin`
- chain only continues when the same side has matching `railNum` and
  `railOffset`, and the endpoints still connect

Do not scan all road origins by endpoint position to infer railing chains. At
intersections or overlapping endpoints that can choose the wrong branch and make
an internal segment receive `start`/`end` geometry, which appears as a broken
wall/railing.

## Physics layers

| Layer | Bit | Name | Usage |
|-------|-----|------|--------|
| 1 | `road` | Road, center, sidewalk, rail |
| 2 | `terrain` | Road shoulder terrain strips |
| 3 | `vehicle` | Vehicle rigid bodies |
| 4 | `trigger` | Bus stop `Area3D` |

Vehicle wheels use `WorldPhysicsLayers.VehicleGroundMask` (`road | terrain`).

Road meshes get `StaticBody3D` + `ConcavePolygonShape3D` via `RoadCollisionBuilder`.

## Chunk streaming

| Parameter | Default | Description |
|-----------|---------|-------------|
| `ChunkSize` | 256 | World units per chunk axis |
| `LoadRadius` | 512 | Load chunks within this distance of camera |
| `UnloadRadius` | 768 | Unload chunks beyond this distance |
| `OriginsPerFrame` | 8 | Yield interval while spawning a chunk |

Set `SpawnAllChunksOnReady = true` to load the entire map (dev / MapDriveTest).

## Origin handlers

| Type | Handler | Output |
|------|---------|--------|
| Road | `RoadOriginHandler` | Bezier road mesh + collision |
| Model | `ModelOriginHandler` | PMD instance |
| Prefab | `PrefabOriginHandler` | PMD from `prefab.def` + PDD offset; PDD lane debug overlay when `ShowDebugMarkers` |
| Building | `BuildingOriginHandler` | MBD building edge generation; see `docs/building-generation.md` |
| BusStop | `BusStopOriginHandler` | `BusStopZone` trigger |
| MissionModel | `MissionModelOriginHandler` | Model + mission metadata |
| AnimatedModel | `AnimatedModelOriginHandler` | Static model fallback |
| City / QuestPoint / NoWeather | marker handlers | `WorldRegistry` only |
| CutPlane / Mover | debug handlers | Optional debug visuals |
| Mover | path placeholder | `Path3D` when `ShowDebugMarkers` |

## Buildings

Building origins use `building.def` plus PMD/PMG group names. Continuous
`start/center/end` models are bent along the edge curve. Legacy/composite
`baseN/topN/accN` models, such as New York facade blocks, are placed as rigid
pieces and only moved/rotated/scaled as a whole. `flag bit0` is `No Acc`, not a
mirror flag. More field notes and pitfalls are in `docs/building-generation.md`.

## Prefabs

Prefabs are **PMD meshes** from `prefab.def`, positioned using Unity-compatible logic in `PrefabSpawner` (PDD node offset, not procedural PDD mesh).

When `WorldChunkManager.ShowDebugMarkers` is enabled, `PrefabLaneDebugBuilder` draws PDD lane curves (green strips) and connection nodes (colored markers + direction stubs) on top of the prefab mesh for junction debugging.

## Materials

`MatMaterialFactory` uses `GraphicsSettings.Profile`:

- **Modern** (default): `shaders/world_pbr.gdshader` with albedo + optional normal
- **Classic**: `StandardMaterial3D` (reserved for Phase 6)

## Dev scenes

| Scene | Purpose |
|-------|---------|
| `scenes/dev/WorldLoadTest.tscn` | Free camera + chunk HUD |
| `scenes/dev/MapDriveTest.tscn` | Full map + SII bus (`VehicleLoader`) on road collision |
| `scenes/dev/VehicleLoadTest.tscn` | Flat test pad + SII vehicle |
| `scenes/dev/FsSmokeTest.tscn` | VFS + MBD load smoke (buildings off by default) |
| `scenes/MapTest.tscn` | Legacy `MbdSceneBuilder` wrapper |

## Headless smoke

```powershell
dotnet run --project tools/BusDriver.Smoke
```

Prints MBD origin type distribution, `prefab.def` entry count, and `road.def` look verification (`city 2_no_lines`, `city 9_s4.5`, `hw 9_s4.5`).

## Known limits (Phase 1)

- **Buildings off by default in smoke**: no geometry when `building.def` is missing (avoids bad `model.def` indices)
- Building: single Bezier segment `index0→index1`, max 16 instances per segment; see `building-generation.md`
- AnimatedModel / Mover: no animation playback (static model or debug `Path3D`)
- Prefab: PMD placement from `prefab.def` only — **no PDD procedural junction mesh**
- Prefab–road junctions may have small visual gaps
- No mesh LOD or static merging
- Lighting: fixed `OutdoorSceneLighting` (not `Mission.sun_idx` / `sky_idx`)
