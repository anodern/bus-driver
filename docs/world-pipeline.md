# World Pipeline (Phase 1)

Phase 1 delivers full `bus1.mbd` visualization with road collision and spatial chunk loading.

## Architecture

```
MbdFile
  └── WorldChunkManager (256 m grid, camera-driven load/unload)
        └── WorldChunk
              └── IOriginHandler → Node3D / registry entry
```

Handlers live in `src/world/handlers/`. Registration is in `OriginHandlerRegistry`.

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
| Prefab | `PrefabOriginHandler` | PMD from `prefab.def` + PDD offset |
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

## Materials

`MatMaterialFactory` uses `GraphicsSettings.Profile`:

- **Modern** (default): `shaders/world_pbr.gdshader` with albedo + optional normal
- **Classic**: `StandardMaterial3D` (reserved for Phase 6)

## Dev scenes

| Scene | Purpose |
|-------|---------|
| `scenes/dev/WorldLoadTest.tscn` | Free camera + chunk HUD |
| `scenes/dev/MapDriveTest.tscn` | Full map + drivable vehicle |
| `scenes/MapTest.tscn` | Legacy `MbdSceneBuilder` wrapper |

## Headless smoke

```powershell
dotnet run --project tools/BusDriver.Smoke
```

Prints MBD origin type distribution and prefab.def entry count.

## Known limits (Phase 1)

- **Phase 1 默认关闭**：无 `building.def` 时不生成 Building（避免误用 `model.def` 索引导致海量无效加载）
- Building 沿 `index0→index1` 单段贝塞尔重复，每段最多 16 个实例
- AnimatedModel / Mover: no animation playback
- Prefab–road junctions may have small visual gaps
- No mesh LOD or static merging
