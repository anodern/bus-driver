# MBD Building Generation Notes

This document records the current behavior for Bus Driver
`Building` origins. It is intended as a handoff note for future agents working
on `src/world/BuildingSpawner.cs`, `src/core/fs/MbdFile.cs`,
`src/core/fs/BuildingDefLoader.cs`, and `src/core/fs/BuildingMeshTemplateLoader.cs`.

## Data Sources

- MBD origin type `0x01` is parsed as `MbdFile.Building`.
- `building.def` maps each MBD `modelNum` byte to a PMD path, a default material
  look, and optional width/depth metadata.
- PMD/PMG group names determine which building generation mode applies.
- The original editor "Buildings Edge Properties" dialog confirms several MBD
  fields:
  - `firstBuilding` -> `First Building`
  - `fbLook` -> `First Building` look
  - `seed` -> `Rnd seed`
  - `distance` -> `Distance type`
  - `flag bit0` -> `No Acc`

## MBD Building Fields

| Field | Current interpretation | Current use |
|---|---|---|
| `flag bit0` | `No Acc`, not mirroring | Disables `accN` group extraction for composite buildings |
| `distance` | Editor "Distance type" | Used only for non-adjacent chain merging (see Chain Resolution); no effect on piece spacing/geometry |
| `buildingNum` | Building scheme/category id | Used for chain grouping |
| `index0`, `index1` | Front edge spline segment | Main curve path; `length` usually matches this edge |
| `index2`, `index3` | Back/side edge points | Used to derive lateral side and mirroring |
| `length` | Edge length stored by editor | Fallback spacing and sanity reference |
| `firstBuilding` | Optional first-piece model override | Used for the first legacy/composite piece when present |
| `fbLook` | Material look for `firstBuilding` | Used with the first-piece override |
| `seed` | Random seed | Parsed but not used yet |
| `float1` | Likely random scale/height factor | Parsed but not used yet |
| `models[]` | Main model/style sequence | Drives repeated model selection |
| `ModelData.modelNum` | `building.def` model index | Resolves PMD path |
| `ModelData.baseLook` | `baseN` group selector | Used by composite buildings |
| `ModelData.topLook` | `topN` group selector | Used by composite buildings |
| `ModelData.accLook` | `accN` group selector | Used by composite buildings unless `No Acc` is set |
| `adds[]` | Additional accessory data | Parsed but not used yet |

Observed in `bus1.mbd`:

- Building `flag` only uses bit0.
- `flag bit0` correlates with editor `No Acc`; do not use it for left/right
  flipping.
- `index0 -> index1` closely matches `length`.
- `index2 -> index3` is a parallel/back edge, and `index0 -> index2` gives
  lateral depth/side.

## Chain Resolution

`BuildingSpawner.ResolveBuildingChain()` merges consecutive building origins
into one generated node. The current chain rule is:

- origins are connected by MBD node indices, not by MBD origin order,
- previous `index1 == next.index0`,
- `buildingNum` matches,
- the first `models[0].modelNum` matches,
- `flag bit0` matches,
- directly adjacent origin indices may chain when the checks above pass,
- non-adjacent origin indices may chain only when `distance` is non-zero and
  matches on both building origins.

Only the chain head spawns geometry. Later origins in the same chain return
`null` to avoid duplicate seams.

Do not assume that connected building origins are adjacent in the origin array.
For example, in `bus1.mbd` the terrace wall around origin `4537` uses
`/model/building/terrace2.pmd` and chains geometrically as
`4538 -> 4537 -> 4540`. These origins are separated by unrelated origin types in
the MBD list, but the original game treats them as one continuous wall. If this
chain is split by origin order, every piece gets its own `start/end` caps and the
wall appears broken into multiple chunks.

The non-adjacent rule must stay narrow. For example, the miami rail near origin
`2589` uses `/model/building/misc/miami_rail.pmd` with `distance=0`.
Geometrically, origin `2591` ends at `2589`'s start node, but merging it as
`2591 -> 2589 -> 2590` removes the start piece that the original asset expects
at that joint, leaving a visible break. It should remain `2589 -> 2590`, with
`2591` generated separately.

## Generation Modes

### Segmented Continuous Buildings

PMD groups:

- `start`, `center`, `end`
- optional `startcol`, `centercol`, `endcol`

Examples: walls, fences, rail-like buildings, and some hotel blocks.

These use the original curved placement path:

- `AppendBuildingSegment()` samples the building curve per vertex based on the
  vertex local Z progress.
- This intentionally bends the mesh along the MBD curve.
- Do not change this path when fixing independent building blocks.

### Center-Only Continuous Buildings

PMD group:

- `center`
- optional `centercol`

These are tiled with `TileCenterSegment()` and also use curved placement.

### Legacy/Composite Independent Buildings

PMG groups:

- `base0`, `base1`, `base2`, `base3`
- `top0`, `top1`, `top2`, `top3`
- `acc0`, `acc1`, `acc2`, `acc3`
- collider group usually named `coll`

Examples: `newyork1.pmd`, `newyork2.pmd`, `newyork3.pmd`,
`newyork1_high.pmd`, and similar city facade/building models.

Important behavior:

- Do not merge every non-collider group. That stacks all `base/top/acc` variants
  on top of each other.
- Select exactly `base{baseLook}`, `top{topLook}`, and, unless `No Acc` is set,
  `acc{accLook}`.
- These models should be placed as rigid blocks. They should move up/down as a
  whole when the road/building edge height changes.
- Do not bend these models per vertex along the curve. Per-vertex sampling
  twists tall buildings and produces incorrect top/bottom deformation compared
  with the original game.

Current implementation:

- `BuildingMeshTemplateLoader.TryLoadComposite()` extracts selected
  `base/top/acc` groups.
- `BuildingSpawner.AppendRigidBuildingSegment()` samples the curve once at the
  piece start and applies one transform to the whole mesh.
- Continuous `start/center/end` models still use `AppendBuildingSegment()`.

## Orientation And Mirroring

Do not derive mirroring from `flag bit0`; that bit is `No Acc`.

Current orientation rule:

1. Use `index0 -> index1` as forward.
2. Compute curve right from forward.
3. Compare `index0 -> index2` against curve right.
4. Flip X only when `index2` lies on the negative side.

This keeps `No Acc` from accidentally flipping buildings.

## Tail Piece Handling

Legacy/composite tiling can leave a tiny remainder at the end of an edge.
Compressing a full building into that remainder creates a thin, crushed mesh.

Current guard:

- Do not enter the loop when `currentDistance` has already reached `rangeEnd`.
- Skip a piece if its length is `<= MinSpacing`.
- After at least one piece has been placed, skip the final remainder if it is
  less than `MinLegacyTailFillRatio` of the template spacing.

This guard is only for legacy/composite independent buildings. Continuous
center tiling has its own stretch/tail logic.

## Known Open Items

- `adds[]` is still not implemented. It likely controls extra accessory
  selection/placement beyond the main `accN` group.
- `seed` should eventually drive deterministic selection or accessory
  variation.
- `float1` likely contributes scale or height variation, but this is not yet
  verified.
- `distance` only gates non-adjacent chain merging (see Chain Resolution); it has no effect on
  geometry or piece spacing. `seed`, `float1` and `adds[]` remain unused.
- `building.def` width/depth are loaded but not used. They may be useful for
  vegetation-like building entries or future culling/placement heuristics.

## Verification

Use these checks after changing building generation:

```powershell
dotnet build
dotnet run --project tools/BusDriver.Smoke
```

Then visually inspect:

- newyork-style independent building rows: no vertical twisting, no stacked
  `base/top/acc` variants, no crushed tail slivers.
- wall/fence/hotel continuous rows: still bend along the path and keep
  start/center/end caps.
- `No Acc` examples: accessories disappear, but orientation does not flip.

## Original-Case Parity (Phase 1.5, 2026-11-11)

The checks above only prove that the generator follows the rules written in this
note; they do not prove those rules match the original game. From 2026-11-11,
original parity for buildings is verified with exported test cases, following
[original-map-parity-plan.md](original-map-parity-plan.md):

| Case | Covers |
|------|--------|
| B1 | Segmented continuous rows (`start`/`center`/`end(+col)` groups), bending, caps, piece spacing |
| B2 | Center-only tiled rows, stretch/tail logic |
| B3 | Legacy composite rigid buildings (`base*`/`top*`/`acc*`/`coll`), one-of-each selection, no per-vertex bending |
| B4 | Chain-merge boundaries (adjacent/non-adjacent, `distance`, `buildingNum`, first model, `flag bit0`) |
| B5 | Tail remainder (`MinSpacing`, `MinLegacyTailFillRatio`) |
| B6 | Unused fields (`seed`, `float1`, `adds[]`, `distance`, `building.def` width/depth) via original A/B |
| B7 | `No Acc` and orientation rule (`index0 -> index1` forward, flip X on `index0 -> index2` negative side) |

Each case: build a minimal map in the original editor, save the `.mbd`, capture
top/perspective reference screenshots (and optionally a Ninja Ripper OBJ), load
the same map in Godot (`ParityCaseTest.tscn` — **not built yet**, Phase 1.5 item 1.5.3), dump per-chain/piece AABB,
transform, mode, group selection, mirroring and unused-field values, then judge
against the plan's tolerances (chain endpoints/footprint corners ≤ 0.05 m;
mode/group/orientation/mirroring must be exact).

Before a case passes, treat "implemented according to the original" in this
note as a claim, not evidence; after passing, record the case ID and date here
and in `parity-checklist.md` M1-30.
