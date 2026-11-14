# ETS2 1.50+ model formats (PMG v0x15 / PMD v4) and the automat→material→tobj chain

How the engine-independent core decodes the Euro Truck Simulator 2 1.50+ model containers shipped in
HashFS v2 archives — including the coaches DLC `dlc_bus.scs` (`vehicle/bus/man_lions_24/...`) — and
resolves a PMD's material slots through `/automat/*.mat` to shader effects and `.tobj` textures.

Scope: `.pmg`, `.pmd`, `.mat` text and the `tobj` source paths of the material chain. Texel decoding
(TOBJ companion part + GDeflate + DDS) is covered by `docs/scs-hashfs-v2.md` and
`src/core/fs/TobjTexture.cs`; this document only resolves *which* textures a model needs.

Readers:

| File | Purpose |
|------|---------|
| `src/core/fs/Ets2Pmg.cs` | `.pmg` v0x15 (u32 magic `0x506d6715`) — bones, groups, locators, interleaved mesh vertex/index data |
| `src/core/fs/Ets2Pmd.cs` | `.pmd` v4 (u32 version `4`) — looks, variants, visibility attributes, material path table |
| `src/core/fs/Ets2Automat.cs` | `/automat/xx/hash.mat` text — shader effect + texture slots |
| `src/core/fs/Ets2Material.cs` | chain resolver: PMD slot → automat → effect/textures, every path checked against the VFS |

Verified against the retail install (`dlc_bus.scs`, `base_vehicle.scs`, `base_share.scs`) with the
oracle dumps in `recon/ets2/` (gitignored) and the headless test `--ets2-model-tests` (170 checks,
`tools/BusDriver.Smoke/Ets2ModelTests.cs`).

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

## Verification

```powershell
dotnet build tools/BusDriver.Smoke -v q --nologo
dotnet run --project tools/BusDriver.Smoke --no-build -- --ets2-model-tests
```

The test (exit code 19 on failure) mounts the install (`BUS_DRIVER_ETS2`, or the default Steam
path), decodes the three models and asserts: header counts and version, per-mesh vertex/index/
attribute invariants (u16 indices in range, finite positions, unit normals, bounds), PMD look/
variant/visibility/name decoding, all automat paths and all texture sources present in the VFS, and
three representative tobj payloads reconstructing through `TobjTexture` (including a cube map).
Output: `Ets2ModelTest PASS (170 checks, 0 failed)`.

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
