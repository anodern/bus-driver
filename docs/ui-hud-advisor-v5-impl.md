# In-game HUD V5 — implementation notes

Status: implemented on `main` (commits `3754e60`, `eb53878`, `3bd8050`). This document supersedes the
design draft `docs/ui-hud-advisor-pilot.md` (untracked local draft; its file-name table and the
`BUSDRIVER_HUD_STYLE` A/B switch were never implemented — the shipped classes are
`VehicleInfoCard`, `RouteAdvisorView`, `HudMiniMap`, `RoadMapData`, and there is no classic fallback).

## What shipped

### Corner vehicle gauge (`VehicleInfoCard`, `src/ui/Vehicle/`)

- Transparent 320x372 cluster: no rectangular panel, only the circular dial and the bottom capsule.
- Outer ring = tachometer: 0–3000 rpm, labels `0/10/15/20/25/30` (x100 rpm), red needle at
  `EngineRpm`, thin red zone 1900–2200 rpm.
- Centre: 42 px speed, `km/h`, gear label (`GearLabel`, e.g. `D1`).
- Bottom capsule: left/right indicators, low beam, fog, parking, ABS; fuel/battery 12 segments and
  air 10 segments with `8.0 bar`.
- Diesel fuel shows `—` (F0 decision: no fuel model yet); battery-electric shows `Soc% · range km`.
- Data comes from `VehicleDashboardHud` in `DataOnly` mode, so the debug dashboard, the gauge and the
  tests share one snapshot implementation. The old 880x270 panel is no longer attached in
  `RouteDriveTest` / `MapDriveTest`; it remains in `VehicleLoadTest`, `VehicleSystemsTest` and
  `WheelPhysicsTest`.

### Compact route advisor (`RouteAdvisorView`, `HudMiniMap`, `RoadMapData`)

- Bottom-right card 300x336 (design px), dark skin: three stat cells (score/route/passengers),
  next-stop + docking + leg bar, one-line timetable strip, 276x140 minimap, footer.
- Removed from the player-facing card: speed (gauge owns it), doors, station radius, target/hold text,
  50%, duplicate labels. The eight legacy text lines stay as hidden labels so the existing
  `GameHudView` self-test contract is unchanged.
- Minimap draws real `bus1.mbd` road centrelines: `Road` start/end nodes + `tangent/3` cubic Bezier,
  width from `RoadDefLoader.GetLook(...).roadSize`; `Prefab` polygons bridge junctions. Roads within
  22 m of the stop polyline are highlighted gold; stops, next-stop ring and player arrow are layered
  on top. If no road is highlighted, the old stop-to-stop line is still drawn.
- Road extract is built once per mission from `WorldChunkManager.Map` (new read-only `Map` property)
  and injected into both the minimap and the full map overlay by `RouteDriveTestScene`.

### Full map (`M`)

- `g_show_map` default is now `0`; the dashboard-style minimap is always visible, `M` opens the full
  map.
- `RouteMapOverlay` uses the same dark palette and draws the road extract under the route/stops.
  `M`/cvar behavior, projection and `UiMapPreview` APIs are unchanged.

### Message toast

- The HUD message moved from bottom-centre to a top-centre pill (dark panel + border), still using
  the existing gold text and `MessageText`/`MessageColor` test seam.

## Verification (run 2026-11-15; re-run 2026-11-26)

| Check | Result |
|---|---|
| `dotnet build "Bus Driver.csproj"` | 0 errors |
| `UiGameHudTest` | PASS (45 checks; +4 advisor checks; locale now pinned to `en_us` for the self-test) |
| `UiResultPreview` | PASS (85 checks; the 2026-11-27 breakdown row adds one check) |
| `RouteDriveTest` | PASS |
| `UiMapPreview` | PASS (46 checks) |
| `UiSmokeTest` | PASS (112 checks) |
| `VehicleSystemsTest` | PASS (65 checks; +3 corner-gauge checks) |
| `--i18n-tests i18n` | PASS (215 checks, errors=0, warnings=23). 2026-11-26: the 11 new `ui_hud_*` keys were added to all 12 locales (10 English placeholders) and to `i18n/_extra/`, so 0 missing keys for every locale |

Visual verification (local, gitignored): `recon/v5/zh.png` (1920x1080), `recon/v5/zh-1280.png`
(1280x720), `recon/v5/map.png` (full map), `recon/v5/gauge-crop2.png`, `recon/v5/card-crop2.png`.

## Known gaps / next

- Diesel fuel is not modelled (`VehicleDashboardData` has no fuel field). The gauge shows `—`; adding a
  minimal tank model is the F1 follow-up.
- Full-map route line is still stop-to-stop over the road layer; the minimap highlights roads by
  corridor. A road-graph shortest-path trace would remove the straight chords and side-road loops.
- Dynamic mission messages are still English (`RouteDriveController.LastMessage`); existing M5 gap.
- The <1280 compact route-card layout (drop map) is not implemented yet; the card currently scales
  uniformly and was verified at 1280x720. 1024x768 needs the compact variant.
- The gauge face is redrawn on size/theme changes; needle/lamps/bars redraw only on value changes.
  The full-map road layer is drawn live (not baked to an `ImageTexture`); it is only visible with `M`
  and was acceptable in the capture, but baking is the next performance step if the full map grows.
- The design draft's `BUSDRIVER_HUD_STYLE=classic|advisor` fallback was **not** implemented: the old
  880x270 HUD is only reachable from the vehicle dev scenes, not selectable in-game. Add a cvar gate
  only if a classic player-facing HUD is still wanted.
- The draft's acceptance targets (UiGameHudTest ≥70, a dedicated ~14-check `VehicleGaugeCluster` test,
  ~20 `RoadMapTests`) are not met: coverage is UiGameHudTest 45 + VehicleSystemsTest 3 corner-gauge
  checks. A dedicated gauge/map test scene remains a follow-up.
- UiGameHudTest / UiResultPreview previously depended on the user's persisted `g_lang` (both fail on a
  zh_cn config). The self-test paths now pin `en_us` and restore the original locale; capture mode
  still honours the user locale.
