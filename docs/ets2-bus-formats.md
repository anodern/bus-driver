# ETS2 1.50+ bus/coach def formats (SII text, `dlc_bus.scs`)

How the engine-independent core parses Euro Truck Simulator 2 def files and resolves a coach
vehicle definition into its full accessory chain. Scope: the coach DLC `dlc_bus.scs`
(`def/vehicle/bus/...`, `def/vehicle/bus_desktop/*`, `def/vehicle/bus_dealer/*`,
`def/vehicle/bus_line/*`, `def/vehicle/ai/...`) as shipped for ETS2 1.50 / HashFS v2.
Models, textures and sounds (PMD/PMG/TOBJ/DDS, GDeflate) are out of scope here.

Verified against the extracted oracle tree (780 files):

| Kind | Count | Notes |
|------|-------|-------|
| `.sii` | 574 | all begin with `SiiNunit` |
| `.sui` | 110 | include mixins, never carry `SiiNunit` |
| `.soundref` | 96 | plain text `source="..."`, not SII |
| `@include` directives | 186 | 176 in `.sii`, 10 in `.sui`; all resolve |
| `vehicle` units | 19 | one per drivable def (3 desktop, 9 dealer, 6 line, 1 fallback) |
| `vehicle_*_accessory` units | 867 | every slot of every def is explicit in this DLC |

Retail ETS2 is plain-text SII; the binary BSII encoding is not needed for this tree
(see `recon/ets2/scs_tools_ref/FORMAT.md` §9).

## SII text syntax

```
SiiNunit
{
unit_class : unit.name
{
    field: value
    field[]: value          # array element
    field[3]: value         # indexed array element
    tuple_field: (1.0, 2.0, 3.0)
    quoted: "value with spaces"
    localized: "@@some_token@@"
    @include "relative/path.sui"
}
}
```

- Skip `#` to end of line and `//` line comments. The tokenizer is quote-, paren- and
  comment-aware; braces inside quoted values are not special in this tree.
- Unit headers may be indented/tab-separated (`accessory_interior_data\t: std_...`).
- Arrays are declared with a count line first (`sounds:4`) followed by one `field[]` per element.
  Value accessors (`Strings`/`Ints`/`Doubles`/`Bools`) return only the array occurrences when the
  name is used as an array, so the count line never pollutes the values; `Str`/`Int`/`Double`
  prefer a scalar occurrence, which keeps `sounds:4` readable as 4.
- `.sui` mixins are spliced textually and occur at two levels:
  - **field fragments** spliced inside a unit body (`sound.sui`, `color7m_settings.sui`,
    `common_bus_data.sui`, `animations.sui`, ...): the document has no units of its own;
  - **unit fragments** at top level, header-less (`def/camera/units/*.sui`, `glass_*.sui`,
    `wiper_data.sui`): the parser treats a leading `unit : name {` at top level as an implicit
    SiiNunit document and closes back to the implicit top level after each unit.
- Included unit fragments may be included by many parents; the resolver caches expansions and
  detects cycles (max depth 64).
- `@@token@@` localization placeholders are preserved verbatim (no lookup is performed here).

Tree split after expansion: 574 `.sii` documents all define at least one unit; 23 `.sui` files
define units and 87 are field-only fragments.

## `@include` resolution

`SiiIncludeResolver` (VFS-agnostic, `IVirtualFileSystem`):

- `@include "rel/path.sui"` resolves relative to the including file's directory.
- `@include "/def/..."` resolves from the VFS root after stripping the leading `/`.
- Missing includes are recorded (`IncludesMissing`, `Errors`) and replaced by an empty line so the
  rest of the document still parses.
- The coach tree needs one base-layer file: the 10 `def/vehicle/ai/*.sui` mixins include
  `drivers_generic.sui`, which ships in the base game defs, not in `dlc_bus.scs`. The probe
  therefore mounts `CompositeFs([DirectoryFs(dlc_bus), DirectoryFs(base_defs)])`.
- Statistics for this tree: 186 directives, 186 resolved, 0 missing; 685 files read
  (684 DLC SII files cached as documents + the one base-layer include).

## Vehicle definition and accessory chain

A drivable coach def is a `vehicle` unit:

```
vehicle : .bus
{
    accessories[]: .data
    accessories[]: .chassis
    ...
    vehicle_accessory : .chassis { data_path: "/def/vehicle/bus/<brand>/chassis/<stem>.sii" }
    vehicle_addon_accessory : .carpet { data_path: "..." }
    vehicle_paint_job_accessory : .paint { data_path: "..." }
    vehicle_wheel_accessory : .a_tire { data_path: "..." }
    vehicle_drv_plate_accessory : .drv_plate { data_path: "..." }
}
```

- Slot blocks are **not** only `vehicle_accessory`. In this DLC the block class encodes the slot
  kind; the resolver accepts any class that starts with `vehicle` and ends with `accessory`:
  `vehicle_accessory` 133 (data/chassis/cabin/engine/transm/interior/headl), `vehicle_addon_accessory`
  470, `vehicle_wheel_accessory` 231, `vehicle_paint_job_accessory` 19,
  `vehicle_drv_plate_accessory` 14 — 867 in total, exactly the `accessories[]` count of all 19 defs.
- Slot names are abbreviated: `transm`, `headl`, `paint`. `Ets2VehicleChain.Get` accepts the
  canonical aliases too (`transmission`, `head_light`, `paint_job`).
- The brand `data.sii` (`accessory_truck_data : vehicle.<brand>`) carries a `fallback[]` table
  (`"<key>|<file>"`, 15 entries per brand) and `defaults[]` paths
  (`man.lions_24` 14, `scania.touring_23` 12, `volvo.9700_23` 5). Its absolute
  `@include "/def/vehicle/bus/common_bus_data.sui"` adds two `pin_group[]` entries on top of the
  brand's own (3 total). For this DLC every slot has an explicit block, so the fallback branch is
  not exercised; it remains supported for older/other defs.
- Each slot's `data_path` is loaded through the same include-expanding library, and the accessory
  unit is selected by (expected class, filename stem) → class → stem → any `accessory_*` unit.
  Expected classes by slot: chassis→`accessory_chassis_data`, cabin→`accessory_cabin_data`,
  engine→`accessory_engine_data`, transmission→`accessory_transmission_data`,
  interior→`accessory_interior_data`, paint→`accessory_paint_job_data`,
  tank→`accessory_addon_tank_data`, head lights→`accessory_head_lights_data`,
  `a_tire*/b_tire*`→`accessory_wheel_data`, other wheel slots (`cover/disc/hub/nuts`)→
  `accessory_rim_data`, `data`→`accessory_truck_data`.
- Accessories may cross-reference units defined in the same expanded document by name, e.g.
  `glass_panes[]: .man.lions_24.pane.front` targets a `glass_pane_data` unit from an included
  `glass_121.sui`. The probe verifies such references resolve inside their document.

## Resolved coaches (`def/vehicle/bus_desktop/*.sii`)

| | man.lions_24 | scania.touring_23 | volvo.9700_23 |
|---|---|---|---|
| accessories slots | 51 | 47 | 47 |
| chassis | `139_6x24` (`chs_139_6x24.pmd/.pmc`, powered [f,t,f], steer 53, kerb 5200/6200/4100, cog 1.25, 56 pax) | `137_6x24` (`chs_137_6x24`, variant `Default`, steer 51, kerb 5400/6500/4300, 57 pax) | `143_6x24` (`chs_143_6x24`, variant `Default`, steer 48, kerb 6300/7600/5100, 78 pax) |
| cabin | `139h6` → `cab_139h6.pmd/.pmc`, doors 2 | `137h6` → `cab_137h6.pmd/.pmc` | `143d6` → `cab_143d6.pmd/.pmc` |
| engine | `d2676_382` 12.4 L / 2650 Nm / 2100 rpm | `dc13_450` 12.7 L / 2350 Nm / 2500 rpm | `d13k500` 12.8 L / 2500 Nm / 2100 rpm |
| transmission | `tm1226ddr` diff 2.53, 12 fwd / 4 rev, retarder 3 | `grso895_r` diff 3.08, 12/2, retarder 5 | `at2612f_r` diff 2.64, 12/4, retarder 3 |
| interior | `std_139h6` (`.../interior/model/standard_139h6_int.pmd`, ext `.../model/standard_139h6.pmd`) | `std_137h6` | `std_143d6` |
| tank | `525l_185l` 710 L, suitable_for chassis | `500l` 460 L (no suitable_for) | `3x205l` 615 L (no suitable_for) |
| paint | `color7m_b` price 12800, base_color (0.010963, 0.152938, 0.238383) | `color1_b` 6000 (0.752942, 0.752942, 0.752942) | `color6m_a` 14800 (0.168270, 0.167670, 0.162680) |
| head lights | `led` | `xenon` | `xenon` |

`def/vehicle/bus/fallback.man.sii` (45 slots) is the fallback config: chassis `121_4x2`
(`chs_121_4x2.pmd/.pmc`, `powered_axle[]` **two** entries false/true, steer 53,
kerb 4420/8900, 48 pax), cabin `121h4`, engine `d2676_324` (2250 Nm), transmission `tm1226ddr`,
interior `std_121h4`, tank `400l` (400 L), paint `color0_a`.

## Implementation

| File | Role |
|------|------|
| `src/core/fs/SiiText.cs` | quote/comment-aware SII tokenizer (`#`, `//`, multi-line `/* ... */` per the SCS spec) + `SiiDocument`/`SiiUnit`/`SiiField` model with typed accessors |
| `src/core/fs/SiiIncludeResolver.cs` | textual `@include` expansion (relative + root-absolute, cache, cycle-safe, missing-include diagnostics) |
| `src/core/fs/Ets2VehicleChain.cs` | `Ets2DefLibrary` (cached expansion), `Ets2VehicleChainResolver`, `Ets2VehicleChain`, `Ets2AccessorySlot` |
| `tools/BusDriver.Smoke/Ets2DefProbe.cs` | `--ets2-def-tests` regression probe |
| `tools/BusDriver.Smoke/Program.cs` | one dispatch arm: `--ets2-def-tests` |

Core layer is Godot-free (`BusDriver.Core.fs`). The probe builds a `CompositeFs` over
`artifacts/ets2-extract/dlc_bus` (DLC layer) and `artifacts/ets2-extract/def` (base defs).

```
dotnet run --project tools/BusDriver.Smoke -- --ets2-def-tests
# prints: Ets2DefTest PASS (N checks)      exit 0 (1 on failure)
```

Roots are overridable with `BUSDRIVER_ETS2_BUS_DEF` / `BUSDRIVER_ETS2_BASE_DEF` or
`--ets2-bus-def <path>` / `--ets2-base-def <path>`. If the oracle tree is absent the probe prints
the regeneration command:

```
python recon/ets2/scs_v2.py extract "<ETS2>/dlc_bus.scs" artifacts/ets2-extract/dlc_bus def/
```

The probe checks, in order: file kind counts; every `.sii`/`.sui` parses with zero errors;
`.soundref` payloads; include statistics; brand `data.sii` include merge semantics; accessory
class inventory; the 19 vehicle defs and their slot counts; full chains for all 19 defs (slot
count, brand, data path, completeness, expected unit class per slot, `defaults[]` existence);
per-def `vehicle_*_accessory` block total (867); local `.` cross-references; the
`fallback.man.sii` baseline; and detailed field assertions for the three desktop coaches
(chassis/cabin/engine/transmission/interior/tank/paint/head-light/15 wheel slots each).

## Limitations / notes

- Plain-text SII only: no BSII decoding, no escaped-quote handling (not needed by this tree),
  no nested unit-block semantics beyond brace skipping.
- Includes are only recognised as their own line (`@include`; no inline includes).
- The accessory chain validates unit classes and def structure, not model/texture existence;
  PMD/PMG/TOBJ loading is a separate (GDeflate/TOBJ) problem.
- `fallback[]` resolution is implemented but unused by this DLC (all slots explicit); this is
  asserted by the probe so a future DLC change that starts relying on it will be visible.
- Number formatting assumes invariant culture; all def numbers in this tree are dot-decimal.
