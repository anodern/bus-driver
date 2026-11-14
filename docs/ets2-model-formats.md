# ETS2 1.50+ model formats (PMG v0x15 / PMD v4 / PMA v5 / PMC v6) and the automat→material→tobj chain

How the engine-independent core decodes the Euro Truck Simulator 2 1.50+ model containers shipped in
HashFS v2 archives — including the coaches DLC `dlc_bus.scs` (`vehicle/bus/man_lions_24/...`) — and
resolves a PMD's material slots through `/automat/*.mat` to shader effects and `.tobj` textures, plus
the sibling `.pma` animation clips and `.pmc` collision boxes.

Scope: `.pmg`, `.pmd`, `.pma`, `.pmc`, `.mat` text and the `tobj` source paths of the material chain.
Texel decoding (TOBJ companion part + GDeflate + DDS) is covered by `docs/scs-hashfs-v2.md` and
`src/core/fs/TobjTexture.cs`; this document only resolves *which* textures a model needs.

Readers:

| File | Purpose |
|------|---------|
| `src/core/fs/Ets2Pmg.cs` | `.pmg` v0x15 (u32 magic `0x506d6715`) — bones, groups, locators, interleaved mesh vertex/index data |
| `src/core/fs/Ets2Pmd.cs` | `.pmd` v4 (u32 version `4`) — looks, variants, visibility attributes, material path table |
| `src/core/fs/Ets2Automat.cs` | `/automat/xx/hash.mat` text — shader effect + texture slots |
| `src/core/fs/Ets2Material.cs` | chain resolver: PMD slot → automat → effect/textures, every path checked against the VFS |
| `src/core/fs/Ets2Pma.cs` | `.pma` v5 (u32 version `5`) — frame times, channel→bone map, per-frame local transforms |
| `src/core/fs/Ets2Animations.cs` | `animations.sui` semantic map: SII key → PMA path, wiper sweep/delay modes, `vehicle_animation_data` bindings |
| `src/core/fs/PmcFile.cs` | `.pmc` (v3 classic + ETS2 v6) — collision boxes and piece locators |

Verified against the retail install (`dlc_bus.scs`, `base_vehicle.scs`, `base_share.scs`, `base.scs`)
with the oracle dumps in `recon/ets2/` (gitignored) and the headless tests `--ets2-model-tests`
(170 checks, `tools/BusDriver.Smoke/Ets2ModelTests.cs`) and `--ets2-anim-tests` (143 checks,
`tools/BusDriver.Smoke/Ets2AnimTests.cs`).

## PMG v0x15 (model geometry)

The container is the classic Scania-TDS-era `Pmg` mesh file with a **32-bit magic** and a **112-byte
header**; all section offsets are absolute file offsets and sections are contiguous (for every
shipped model `triangleOffset + triangleSize == file length`, modulo the per-mesh index padding noted
below).

Header, little-endian:

| Offset | Type | Field |
|---|---|---|
| +0x00 | u32 | magic `0x506d6715` (low byte `0x15` = format version) |
| +0x04 | u32 | mesh count |
| +0x08 | u32 | group count |
| +0x0C | u32 | bone count |
| +0x10 | u32 | max bone influences: `0` on static models, `4` on every skinned model |
| +0x14 | u32 | locator count |
| +0x18 | u32 | unknown (0 on static models; nonzero on the six skinned `man_lions_24` PMGs) |
| +0x1C | u32 | unknown (same as above) |
| +0x20 | 40 B | bounds: center xyz, diagonal size, `coord1` xyz, `coord2` xyz (10 floats) |
| +0x48 | u32 | bone offset |
| +0x4C | u32 | group offset |
| +0x50 | u32 | locator offset |
| +0x54 | u32 | mesh-record offset |
| +0x58 | u32 | locator-name block offset |
| +0x5C | u32 | locator-name block size |
| +0x60 | u32 | vertex-data offset |
| +0x64 | u32 | vertex-data size |
| +0x68 | u32 | triangle-data offset |
| +0x6C | u32 | triangle-data size |

`+0x18`/`+0x1C` differ on every skinned model (`doors_121h4` `0x0409bab3`/`0xf3c296ef`,
`wiper` `0xc19f4760`/`0xc3242216`, `anim` `0x0595ae9e`/`0xa51d3541`, …). They are exposed raw and
marked unknown: no shipped reader path needs them (skin weights are inline in the vertex stream).

### Bones (200 B each)

`Token name` + `4×4` transform + reversed `4×4` transform + `Vec4` stretch + `Vec4` rotation +
`Vec3` translation + `Vec3` scale + `float` sign of determinant + `byte` parent + 3 bytes padding.
Layout is unchanged from the classic format (`src/core/fs/PmgFile.cs`).

### Groups (24 B each) and locators (44 B each)

Group: `Token name`, `i32 meshCount`, `i32 meshId`, `i32 locatorCount`, `i32 locatorId` — the group
owns meshes `[meshId, meshId+meshCount)`.

Locator: `Token name`, `Vec3 position`, `float scale`, `Vec4 rotation`, `i32 nameOffset` into the
NUL-separated locator-name block (`-1` = none). The block holds the readable names, e.g. the chassis
PMG's block is `"\0wheel.particles\0\0\0"` (16 locators point at those two strings).

### Mesh records (100 B each)

| Word | Type | Field |
|---|---|---|
| 0 | u32 | index count (u16 triangle list) |
| 1 | u32 | vertex count |
| 2 | u32 | format flags (raw; `0xfffffff0` with UVs, `0xffffffff` without — semantics unresolved) |
| 3 | u32 | look hint (0..3; matches the PMD look index — wheel meshes alternate 0,0,1,1) |
| 4 | u32 | material index into the PMD slot table |
| 5..14 | 10 floats | per-mesh bounds (same 40-byte layout as the header) |
| 15 | u32 | vertex stride in bytes |
| 16 | u32 | position attribute offset (absolute) |
| 17 | u32 | normal attribute offset (absolute) |
| 18 | u32 | UV offset (`0xffffffff` = absent) |
| 19 | u32 | color offset (`0xffffffff` = absent) |
| 20 | u32 | always `0xffffffff` (unused) |
| 21 | u32 | tangent offset (`0xffffffff` = absent) |
| 22 | u32 | bone-index offset (`0xffffffff` = absent) |
| 23 | u32 | bone-weight offset (`0xffffffff` = absent) |
| 24 | u32 | triangle offset (absolute) |

### Vertex data (interleaved)

Unlike the classic format (separate position/normal/UV/color arrays), v0x15 stores **one interleaved
vertex stream per mesh**; each attribute has its own absolute offset, so its relative offset is
`attributeOffset - positionOffset` and it is present iff the field is not `0xffffffff`. The decoder
reads `vertexCount` elements of `stride` bytes at each attribute offset. Vertex block size equals
`Σ stride × vertexCount` exactly (no padding); index blocks are u16, per-mesh, and may be padded to a
4-byte boundary (so `Σ indexCount × 2` can be a few bytes smaller than the header size).

Verified layouts (full census over the extracted `dlc_bus` + shared wheel PMGs):

| Stride | Layout (relative offsets) |
|---|---|
| 28 | pos 0, normal 12, color 24 (no UV) |
| 36 | pos 0, normal 12, color 24, UV 28 — *or* pos 0, normal 12, color 24, bone idx 28, bone weights 32 |
| 44 | 36-byte UV layout + UV2 at 36 — *or* + bone idx 36, bone weights 40 |
| 52 | 36-byte UV layout + UV2 36 + UV3 44 — *or* pos 0, normal 12, tangent 24 (Vec4), color 40, UV 44 |
| 60 | tangent layout + UV2 52 — *or* tangent layout + bone idx 52, bone weights 56 |
| 68 | tangent layout + UV2 52 + UV3 60 |
| 76 | tangent layout + UV2 52 + UV3 60 + bone idx 68, bone weights 72 |

* Tangent is `Vec4`: unit xyz at the attribute offset, handedness `w = ±1` in the following float.
* Bone data is `4 × u8` indices followed by `4 × u8` weights (`0x04040404` + `0x000000ff` =
  indices `[4,4,4,4]`, weights `[0,0,0,1]`).
* Colors are `u32` RGBA (`0xff808080`, …).
* UVs are **texel-scaled**, not 0..1 (e.g. `(74.99, -16.54)`); divide by the texture size when
  sampling.
* `Uv2`/`Uv3` are inferred from the unclaimed 8-byte slots of the verified strides; they are exposed
  as separate arrays and may carry lightmaps rather than UV sets on some materials.

Model statistics used by `--ets2-model-tests` (retail 1.50):

| Model | Bytes | Meshes | Groups | Bones | Locators | Verts | Indices |
|---|---|---|---|---|---|---|---|
| `chassis/chs_121_4x2.pmg` | 1,628 | 1 | 1 | 0 | 16 | 20 | 54 |
| `interior/model/standard_121h4.pmg` | 3,060,368 | 5 | 2 | 0 | 32 | 55,639 | 128,640 |
| `wheel/steel/front.pmg` (base_vehicle) | 144,272 | 8 | 2 | 0 | 1 | 3,610 | 8,640 |

The coach chassis PMG is only the shadow proxy (18 triangles, material 0 = `eut2.fakeshadow.rfx`);
the visible coach body is `cabin/cab_121h4.pmg` (3.6 MB, 25 meshes) plus `cabin/doors_121h4.pmg`
(15 meshes, 11 bones) and the interior.

## PMD v4 (model definition)

64-byte header, 16 u32 words, little-endian:

| Word | Field |
|---|---|
| 0 | version = `4` |
| 1 | material count |
| 2 | look count |
| 3 | unknown (0 in every shipped PMD; the classic format stored variant count here) |
| 4 | mesh count |
| 5 | group count |
| 6 | attribute count |
| 7 | attribute value size (bytes per variant) |
| 8 | material path block length |
| 9 | look offset |
| 10 | variant offset |
| 11 | attribute-link offset |
| 12 | attribute-value offset |
| 13 | attribute-definition offset |
| 14 | material path **offset table** offset |
| 15 | material path block offset |

`variantCount = attributeValueSize / 4` — v4 no longer stores it explicitly.

Region layout (in file order):

1. `lookCount` × `Token` (8 B) — look names (`default`, `black`, …).
2. `variantCount` × `Token` — variant names (`right`, `left`, …).
3. `groupCount` × `(i32 from, i32 to)` attribute links (1-based indices in shipped models; exported
   for diagnostics only).
4. `attributeCount` × `(Token name, i32 type, i32 offset)` — visibility attributes; `type 0` = int,
   `offset` is the int32 offset inside one variant's value block.
5. `variantCount × attributeValueSize` bytes of values.
6. `lookCount × materialCount` × u32 — **absolute** offsets of each material path string.
7. NUL-terminated material path strings (`/automat/xx/hash.mat`).

Visibility uses the classic semantics: `IsGroupVisible(variant, group)` reads the int32 at
`variant × attributeValueSize + attributeDefs[group].offset`; nonzero = visible. On the steel front
wheel this hides group 0 on the "left" variant and group 1 on the "right" variant, i.e. the mirrored
wheel side.

Material slot lookup is `look × materialCount + material`, and for each look the slot gives a
distinct automat (a different paint/wear variant of the same texture set).

## Automat material text

`/automat/xx/<16 hex digits>.mat` is plain text in the SII flavour — **not** the classic Bus
Driver/Scania `material`/`texture[i]` syntax of `src/core/fs/MatFile.cs`:

```
effect : "eut2.dif.spec.weight.add.env.rfx"
{
    additional_ambient : 0.000000
    diffuse : { 1.000000 , 1.000000 , 1.000000 }
    shininess : 60.000000
    texture : "texture_base"
    {
        source : "/vehicle/wheel/steel/front_new.tobj"
        u_address : clamp
    }
    texture : "texture_reflection"
    {
        source : "/material/environment/fuzzy_reflection/fuzzy_reflection.tobj"
        aniso : disabled
    }
}
```

The reader tolerates anything: `#` comments are stripped; `key : value` pairs accept a bare token, a
quoted string or a balanced `{ ... }` block; `texture : "slot" { ... }` becomes a texture entry with
its `source` path and sampler parameters; the `effect` key selects the shader. Shadow materials are
tiny (`effect : "eut2.fakeshadow.rfx" { shadowmap_bias : 0.000000 }`). `IsShadowEffect` is a
convenience check for the loader's shadow pass.

## Material chain resolution (`Ets2MaterialSet`)

```csharp
IVirtualFileSystem vfs = GameDataMount.Resolve().Vfs;
Ets2Pmg pmg = Ets2Pmg.Load(vfs, "vehicle/bus/man_lions_24/chassis/chs_121_4x2.pmg");
Ets2Pmd pmd = Ets2Pmd.Load(vfs, "vehicle/bus/man_lions_24/chassis/chs_121_4x2.pmd");
Ets2MaterialSet materials = Ets2MaterialSet.Resolve(vfs, "vehicle/bus/man_lions_24/chassis/chs_121_4x2.pmd", pmd);

foreach (Ets2MaterialSlot slot in materials.Slots) {
    // slot.Look, slot.Material, slot.AutomatPath, slot.Effect
    foreach (Ets2MaterialTexture tex in slot.Textures) {
        // tex.Slot, tex.Source, tex.VfsPath, tex.Exists
    }
}
```

`Resolve` loads the PMD when not supplied, caches automats per distinct path, and never throws for a
missing file: failures land on `slot.Error` and in `MissingAutomats` / `MissingTextures`, while
`AllAutomatsResolved` / `AllTexturesResolved` give the aggregate answer. Everything is data-level
(paths + effects + sampler parameters), so the same object feeds the engine-free layer and the Godot
loader.

Chain results on the three test models:

| Model | Slots | Automats resolved | Distinct tobj | Distinct effects |
|---|---|---|---|---|
| coach chassis `chs_121_4x2.pmd` | 1 | 1 | 0 | 1 (`eut2.fakeshadow.rfx`) |
| steel front wheel `front.pmd` | 8 (2 looks × 4 mats) | 8 | 3 | 4 |
| coach interior `standard_121h4_int.pmd` | 44 | 44 | 41 | 13 |

Wheel look 0 materials: `eut2.shadowonly.rfx`, `eut2.fakeshadow.rfx`,
`eut2.dif.spec.weight.add.env.rfx` (with `fuzzy_reflection` cube) and `eut2.dif.spec.rfx`; look 1
swaps the two non-shadow materials to the `*_bl` black variant. Interior effects include
`eut2.dif.spec.a.rfx`, `eut2.dif.lum.rfx`, `eut2.glass.rfx` and the decal/tsnmap family.

The texture sources resolve across archive layers exactly as the mount orders them: coach interior
tobjs from `dlc_bus.scs`, shared wheel tobjs from `base_vehicle.scs`, environment reflection cubes
and glass/metal/plastic from `base_share.scs` — no special-casing needed, `IVirtualFileSystem.Exists`
already sees the composed stack.

## PMA v5 (animation)

`.pma` is the animation container that sits next to a skinned PMD/PMG (`wiper.pmd` +
`wiper_anim.pma`, `doors_139h6.pmd` + `entrance_anim_139h6.pma`, …). Version 5 is what ETS2 1.50
ships: **every** `.pma` in `dlc_bus.scs` (184), `base_vehicle.scs` (1,635) and `base.scs` (1,171)
decodes as v5; the classic Bus Driver/Scania v3 layout (`src/core/fs/PmaFile.cs`, header `0x2C`,
signature word) does not apply.

### Header (0x54 bytes)

| Offset | Type | Field |
|---|---|---|
| +0x00 | u32 | version = `5` |
| +0x04 | u32 | packed: **low u16 = frame count, high u16 = flags** (`0x0000` asset/character clips, `0x0006` vehicle interior/wiper/door clips) |
| +0x08 | u32 | channel count (one channel per animated bone) |
| +0x0C | u32 | checksum (varies per file) |
| +0x10 | 44 B | unknown metadata (11 floats; identical within a family — e.g. all `interior/model/*.pma` share one value — but not a quaternion; exposed raw) |
| +0x3C | f32 | duration in seconds = `(frames-1) * dt` |
| +0x40 | u32 | frame-time table offset = `0x54` (fixed) |
| +0x44 | u32 | channel-map offset = `0x54 + 4*frames` |
| +0x48 | u32 | record-grid offset = `channelMapOffset + channels` |
| +0x4C | u32 | declared size = `gridOffset + frames*channels*56` |
| +0x50 | u32 | extended size = `declaredSize + 12*frames` — a **virtual** marker that points past EOF, same convention as v3; do not treat it as a real section |

Do **not** read `+0x04` as a raw frame count: on 98 of the 184 `dlc_bus` files the high half is
nonzero. Mask the low 16 bits (the parser additionally cross-checks against `gridOffset`).

### Body

1. `f32[frames]` frame times at `0x54` — all `1/24 s` in `dlc_bus` (`base*.scs` also ship 30 fps and
   sparse/generated clips with long gaps, so derive `dt` from this table, never hard-code 24).
2. `u8[channels]` channel map = **0-based PMG bone indices** (e.g. `wiper_anim.pma` →
   `[59,60,61,63,64,65]` of the 72-bone interior `anim.pmg`; `[1..6]` of the 7-bone cabin `wiper.pmg`).
3. Record grid: `frames * channels` records of **56 bytes**, frame-major and **contiguous**
   (`stride = channels*56`, *not* interleaved with the extra block below):

| Offset | Type | Field |
|---|---|---|
| +0x00 | f32[4] | aux quaternion (usually identity; sporadically non-identity — role unresolved, ignored for playback) |
| +0x10 | f32[4] | local rotation quaternion, **(w, x, y, z)** |
| +0x20 | f32[3] | local translation |
| +0x2C | f32[3] | local scale (usually `1,1,1`) |

4. **Trailing 28-byte-per-frame block** when the file is longer than `declaredSize`:
   `fileLength - declaredSize == 28 * frames` (98 files in `dlc_bus`; exactly the `flags == 0x0006`
   clips). It is **not** interleaved into the grid — it is appended after it. Contents read as a grid
   of exact `0.0f`/`1.0f` values (a small integer/bool table); **semantics unknown**, so
   `Ets2Pma` exposes it as raw bytes and playback never reads it.

Size formula (asserted for every shipped file):

```
fileLength = 0x54 + 4*frames + channels + frames*channels*56 + (tail ? 28*frames : 0)
declaredSize = gridOffset + frames*channels*56          // always
```

### Transform semantics (verified)

The 56-byte record holds **absolute local (parent-relative) transforms, the bind pose included**:
for every channel of the cabin and interior door/wiper clips, frame 0 equals the PMG bone's bind
rotation and translation to 5 decimals (max quaternion distance ≈0.04°, translation <1e-3 m), and the
clip's last frame returns to the bind/closed pose. So playback is "write the sampled quaternion/
translation/scale straight onto that bone's local transform", with frame 0 as the rest pose. The
rigid-skinning path in the scene relies on exactly that: bind bone transform composed with the
record's local transform gives the posed model space matrix.

Clip shapes in `dlc_bus`: cabin `wiper_anim.pma` 17 f / 6 ch (88° sweep, closed loop), cabin
`entrance_anim_139h6.pma` 33 f / 10 ch (both door leaves, 140° at f16, opens and closes inside one
clip), interior `wiper_anim.pma` 17 f / 6 ch (flags 6, trailing block), interior
`entrance_doors_anim.pma` 180° on 5 bones, `windscreen_shade_anim.pma` 19 ch.

### Clip wiring (`animations.sui`)

The interior accessory def `@include`s a **header-less SII fragment**
`vehicle/bus/man_lions_24/interior/animations.sui` that maps semantic keys to PMA paths
(`wiper_anim`, `entrance_doors_anim`, `left_window_anim`, `windscreen_left_shade_anim`,
`blinker_anim`, …), plus `wiper_duration_and_delay[]: (1.8,2.0), (1.8,0.0), (1.0,0.0)`,
`blinker_delay: 0.333` and a few `*_default` scalars. The fields end up inline in the
`accessory_interior_data` unit (that is where the include sits), which is why
`Ets2Animations.ParseUnit` can read them without a second pass. Cabin bones are wired by the cabin
def: `wiper_model`/`wiper_anim`, and `vehicle_animation_data : .entrance { type: entrance_doors; anim:
cabin/entrance_anim_139h6.pma; model: doors_139h6.pmd }` (the loader finds the door model this way).

## PMC v6 (collision)

`.pmc` is the classic ConverterPIX collision container; ETS2 1.50 ships **version 6** in all 22
`dlc_bus` files but the header and record stream are unchanged from the v3 Bus Driver/Scania layout —
only the meaning of one record type was undocumented.

Header, 40 bytes, 10 × u32 (little-endian):

| Word | Field |
|---|---|
| 0 | version = `6` |
| 1 | look count |
| 2 | variant count |
| 3 | material count |
| 4 | piece count |
| 5 | look offset |
| 6 | variant offset |
| 7 | material offset |
| 8 | piece offset |
| 9 | variant-definition offset — `u32[variantCount]` array whose first entry is the locator offset of variant 0 (the only variant shipped models use) |

Then a `[i32 type][i32 size]` record stream starting at that locator offset:

| Type | Size | Payload |
|---|---|---|
| `1` | 64 B | **box**: alias u32, weight f32, name u64, center `Vec3`, rotation `Vec4`, size `Vec3` (full extents) |
| `8` | 56 B | **piece locator** — a placement marker only, no shape: alias/weight/name + center + rotation |
| `6` | `0xFFFFFFFF` | end marker |

Quaternions are raw **(w, x, y, z)** (Godot: `Quaternion(x=raw.y, y=raw.z, z=raw.w, w=raw.x)`);
`PmcBlock.Size` is the **full** box extents, used directly as `BoxShape3D.Size`.

Gotchas:

* A file may legally have **zero boxes**: `chassis/chs_139_6x24.pmc` has 1 piece and no boxes, and
  the old parser threw on that. `PmcFile` now tolerates it through `allowEmpty` (the 3-arg
  constructor / `PmcFile.Parse(data, …)`), while the classic `PmcFile(path)` still throws so the
  Scania/sign/vehicle callers keep their contract.
* Piece locators are **not** collision shapes; keep them separate (`PieceLocatorCount`) so callers
  don't build phantom boxes.
* Observed totals for `dlc_bus`: 22 files, 46 boxes, 38 piece locators; `cabin/cab_139h6.pmc` =
  2 pieces/2 boxes, `interior/model/standard_139h6_int.pmc` = 9 pieces/2 boxes.
* Collision data is bound per accessory slot: the chassis/cabin/interior defs each name their own
  `.pmc` in `collision:`, and interior boxes are expressed in cabin space through the `interior`
  PMG locator.

## Verification

```powershell
dotnet build tools/BusDriver.Smoke -v q --nologo
dotnet run --project tools/BusDriver.Smoke --no-build -- --ets2-model-tests
dotnet run --project tools/BusDriver.Smoke --no-build -- --ets2-anim-tests
```

The model test (exit code 19 on failure) mounts the install (`BUS_DRIVER_ETS2`, or the default Steam
path), decodes the three models and asserts: header counts and version, per-mesh vertex/index/
attribute invariants (u16 indices in range, finite positions, unit normals, bounds), PMD look/
variant/visibility/name decoding, all automat paths and all texture sources present in the VFS, and
three representative tobj payloads reconstructing through `TobjTexture` (including a cube map).
Output: `Ets2ModelTest PASS (170 checks, 0 failed)`.

The animation test (exit code 20 on failure) enumerates **every** `.pma` of `dlc_bus.scs`,
`base_vehicle.scs` and `base.scs` straight out of their `HashFsV2Archive` (no extraction, and PMAs are
never GDeflate — asserted) and checks, per file: version 5, the size formula above, sane
frames/channels, unit rotations, finite transforms, tail length 0 or `28*frames` and tail present iff
flags `0x0006`, `dt` from the frame-time table. It then resolves the semantic map from the vehicle def
(31 clips, 3 wiper modes, `blinker_delay`), verifies cabin/interior clips against their PMGs (channel
bone indices < bone count, frame 0 == bind pose) and parses all 22 `.pmc` (version 6, type 1/8 records,
box validity, zero-box tolerance). Output: `Ets2AnimTest PASS (143 checks, 0 failed)`.

## Known unknowns

* PMG header words `+0x18`/`+0x1C`: nonzero only on skinned PMGs, unrelated to the geometry the
  loader needs; exposed raw.
* Mesh `format flags` (word 2) and `look hint` (word 3): flags semantics unknown (exposed raw);
  look hint is used as a look selector only for diagnostics — material look selection already comes
  from the PMD slot table and the per-mesh material index.
* Extra UV sets in the wide strides are inferred from slot arithmetic; they may be lightmap/UV2/UV3
  depending on material, and are exposed as separate arrays.
* The 12-byte `Token` charset and base-38 decode are the classic ones; all shipped look/variant/
  attribute names decode to readable ASCII.
* PMA v5 header bytes `+0x10..+0x3B` (11 floats): per-family metadata, not a quaternion, untouched by
  playback; exposed as `HeaderMetadata`.
* PMA v5 trailing `28 B/frame` block (present when `fileLength > declaredSize`, i.e. the
  `flags == 0x0006` vehicle clips): values are exact `0`/`1` grids, role unknown (plausibly per-bone
  event/skin flags — occurrence counts scale with `channels`, not confirmed); parsed as raw bytes,
  never used for playback.
* PMA record aux quaternion (`+0x00`): identity in most records, sporadically non-identity; role
  unresolved (same slot as the v3 `PmaSample.AuxRotation`), exposed raw and ignored.
* PMA duration is `(frames-1)*dt` (not `frames*dt`), and `+0x50` "extended size" is a virtual
  `+12*frames` marker past EOF on both v3 and v5 — do not read it as a section extent.

### Skinning caveat (rigid split, not Skeleton3D)

The scene plays animations by writing each clip channel straight onto a bone `Node3D` and splitting
skinned meshes rigidly: every vertex joins its dominant bone (max of the 4 inline weights) and becomes
a `MeshInstance3D` under that bone with the inverse bind (`bone.TransformReversed`) as its local
transform. Verified: on `doors_139h6.pmg` (4,880 verts) and `wiper.pmg` (7,870 verts) **all** vertices
are single-bone, so this is exact for the door/wiper clips; interiors `anim.pmg` has 6,944
multi-weight vertices and would need a real `Skeleton3D`, so that model is not animated.
