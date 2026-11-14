# SCS HashFS v2 archives (`.scs`, ETS2 1.50+ / ATS 1.50+)

Euro Truck Simulator 2 1.50 replaced the HashFS v1 container with **HashFS v2** in every base
archive, and the 2023+ DLCs (including the coaches DLC `dlc_bus.scs`) are shipped the same way. v2
keeps the `SCS#` + `CITY` magic and the CityHash64 path hash, but drops the plaintext CRC/listing
table in favour of a two-level compressed index, typed "parts" per entry, and a new payload codec
(**GDeflate**) for textures.

The format below was reverse engineered against a retail ETS2 install (114 `.scs` archives,
650,369 entries) and cross-checked with the public MIT reference implementation
[`Wilps93/scs_tools`](https://github.com/Wilps93/scs_tools) (`FORMAT.md`, `src/hashfs2.rs`,
`src/gdeflate.rs`, `src/tobj.rs`). The reader lives in `src/core/vfs/HashFsV2Archive.cs` and is
mounted by `GameDataMount` like any other archive.

## Layout

Header is **52 bytes (0x34)**, all little-endian:

| Offset | Type | Field |
|---|---|---|
| +0x00 | 4 B | `"SCS#"` |
| +0x04 | u16 | version = 2 |
| +0x06 | u16 | salt (0 in every ETS2 archive) |
| +0x08 | 4 B | `"CITY"` (hash method) |
| +0x0C | u32 | entry count (files + directories) |
| +0x10 | u32 | compressed entry-table size |
| +0x14 | u32 | metadata table size in **u32 words** |
| +0x18 | u32 | compressed metadata-table size |
| +0x1C | u64 | entry-table offset |
| +0x24 | u64 | metadata-table offset |
| +0x2C | u64 | security offset |

`security_offset` is **128 (0x80)** in every retail archive: bytes `0x34..0x80` hold the signature
block and the payload data region starts at `0x80`. Both index tables are zlib (`RFC 1950`) streams
stored near EOF.

```
+----------+-------------------------+-----------+-----------+
|  header  |  payload data region    | index 1   | index 2   |
|  0x00-34 |  0x80 .. table1_offset  | (zlib)    | (zlib)    |
+----------+-------------------------+-----------+-----------+
```

### Index 1 — entry table

Inflates to exactly `entry_count * 16` bytes:

```c
struct Entry {          // sorted ascending by hash
    uint64_t hash;      // CityHash64(path), no leading slash, '/' separators
    uint32_t meta_index;// u32-word index into index 2, first part descriptor
    uint16_t part_count;
    uint16_t flags;     // bit0 = directory, bit1 = ?, bit2 = preload
};
```

`hash("")` is the CityHash64 of the empty string (`0x9ae16a3b2f90404f`), which is how the root
directory is found.

### Index 2 — metadata table

Inflates to `meta_words * 4` bytes; treat it as a plain `uint32_t[]`. For an entry, read
`part_count` **part descriptors** starting at word `meta_index`:

```c
struct PartDescriptor {   // packed in one little-endian u32
    uint16_t header_word_low;
    uint8_t  header_word_high;
    uint8_t  kind;
};
// header word offset = low | high << 16
```

Header size depends on `kind`:

| `kind` | Meaning | Header |
|---|---|---|
| `kind & 0x80` | data part (exactly one per file entry) | 16 bytes |
| `1` | texture object (image metadata) | 8 bytes |
| `2` | texture sampler | 4 bytes |

A file entry is a **texture object** (`tobj`) iff its first part has `kind == 1`.

Data part header (16 bytes):

```c
struct DataPart {
    uint16_t zsize_low;
    uint8_t  zsize_high;   // stored size, 24 bit
    uint8_t  flags2;       // compression = flags2 & 0xF0
    uint16_t usize_low;
    uint8_t  usize_high;   // uncompressed size, 24 bit
    uint8_t  flags3;
    uint32_t unknown;
    uint32_t block_offset; // payload file offset = block_offset * 16
};
```

Compression codes (`flags2 & 0xF0`): `0x00` stored, `0x10` zlib, `0x30` **GDeflate**.

Both size fields are 24-bit and the spec allows them to wrap above 16 MiB. A scan of all 114
installed archives (650,369 entries) found **zero wraps** — the largest stored payload is
16,296,404 B and the largest uncompressed payload 16,724,884 B. The reader still compares expected
sizes modulo 2^24 and, for GDeflate, recovers the true stored size from the tile-stream header so a
future wrap cannot corrupt a read.

### Name tree

There is no path index: names are recovered by walking directory payloads. A directory entry's
payload is a listing:

```c
struct Listing {
    uint32_t count;
    uint8_t  name_length[count];
    char     names[];      // concatenated; a name starting with '/' is a subdirectory
};
```

The walk starts at the empty path plus the known SCS top-level roots (`def`, `material`,
`model`, `vehicle`, `map`, `ui`, `sound`, `automat`, `locale`, `asset`, `effect`, `prefab`,
`unit`, `video`, …) and the archive's own stem, so subtree archives (`locale.scs`) and archives
with an empty root (`core.scs`) still resolve. Unreachable entries are reported through
`UnresolvedHashes` — only 7 of 650,369 entries across the whole install (1 in `base.scs`, 2 in
`base_share.scs`, 4 in `core.scs`) have no path, and every one of them is still readable by hash.

## Payload decoding

- **stored** — copy `zsize` bytes from `block_offset * 16`.
- **zlib** — inflate; the inflated length must equal `usize`.
- **GDeflate** — a Microsoft GPU DEFLATE variant used for every texture. The payload starts with
  an 8-byte tile-stream header (`0x04, 0xFB`, `u16 tile count`, `u32 bitfield`), followed by a
  `u32 tile_offsets[count]` table and the tiles. Tiles expand to 64 KiB except the last. GDeflate
  differs from DEFLATE in its 32-lane interleaved bitstream, delayed copy offsets, and DEFLATE64
  length/offset symbols. Decoding is implemented in `src/core/fs/GDeflate.cs` and is only needed
  for texture entries; `HashFsV2Archive.ReadEntry` deliberately throws `NotSupportedException` for
  them so the archive reader stays independent of the texture pipeline (`ReadPayload` returns the
  compressed bytes plus the recovered uncompressed size for the decoder).

### Texture objects

The image metadata part (8 bytes) describes the texel payload:

| Offset | Type | Field |
|---|---|---|
| +0 | u16 | width − 1 |
| +2 | u16 | height − 1 |
| +4 | u8 | low nibble = mip count − 1, high nibble = format flags |
| +5 | u8 | pixel-format selector |
| +6 | u8 | `0x80` = 2D, `0x81` = cubemap |
| +7 | u8 | `0x09` |

The texel data uses the D3D12 `GetCopyableFootprints` layout (row pitch aligned to 256, each
subresource 512-byte aligned except the last; cubemaps are six faces, each a full mip chain).
`TobjTexture` rebuilds a standard DDS file from it; the DXGI format comes from
`(formatFlags, formatSelector)`:

| (`byte4` high nibble, `byte5`) | DDS format |
|---|---|
| (E,4), (D,4), (B,4) | BC3 / DXT5 |
| (E,0x54), (D,0x54) | BC3 / DXT5 (cubemap) |
| (3,5) | BC5 |
| (8,4), (7,4) | BC1 |
| (8,0x54), (7,0x54) | BC1 (cubemap) |
| (0,5) | BC4 |
| (B/D/8/7,5) | RGBA8 |
| (3,2) | RGBA8 (footprint-verified) |
| (8,0x55), (D,0x55) | RGBA8 (cubemap) |
| (D,3) | R8 |
| (3,4) | unverified — no matching D3D12 footprint (197 skybox entries); not decoded |

The community tables (scs_tools `FORMAT.md`, the decompiled `tobj.rs`) label the 16-byte 4×4
selector families `(E,4)`/`(D,4)`/`(E,0x54)`/`(D,0x54)` as **BC7**. That is wrong for the retail
1.50+ corpus: they are **BC3/DXT5**. BC3 and BC7 both use 16-byte 4×4 blocks, so the D3D12
footprint cannot distinguish them — the mapping must be decided from the payload itself. Evidence
(reproducible with `dotnet run --project tools/BusDriver.Smoke -- --gdeflate-tests --format-probe`):

- Decoded as DXT5 the images are continuous and readable (`trail70_colspec` shows the "TR70 R22.5"
  tire lettering and tread, `curtain_orange_difspec` the woven curtain, `bus_dome_cubemap` the
  coach ceiling); the same bytes decoded as BC7 are noise.
- DXT5 colour blocks satisfy a hard invariant: 2-bit palette index 3 is only legal when
  `colour0 > colour1`. Across every sampled `0xD`/`0xE` payload (46k+ blocks, all archives)
  there are **zero** violations, while BC5/RGBA8/BC1 payloads misread as DXT5 violate it in
  ~40–60 % of blocks.
- `DdsPixelFormat.Dxt5` is the engine-side mapping for DXGI 77 (BC3); DXGI 74/75 is BC2/DXT3.
  The old M1 code mapped the DXGI constant to `Dxt3`, which was wrong even for the community table.

Proof PNGs of the formerly-mis-mapped textures are regenerated with
`--gdeflate-tests --dump-proof` into `artifacts/ets2-texture-proof/` (gitignored); `DdsTextureFactory`
already uploads `Bc5`/`Bc4`/`R8` and `Dxt5`.

## Implementation

| File | Contents |
|---|---|
| `src/core/vfs/HashFsV2Archive.cs` | header, both index tables, part/data decoding, name walk, `ReadEntry`/`ReadPayload`/`TryGetTextureInfo`, unresolved-entry diagnostics; `SafeFileHandle` + `RandomAccess.Read` |
| `src/core/vfs/ScsArchiveFs.cs` | sniffing: `PK` → zip, `SCS#` v1 → `HashFsV1Archive`, `SCS#` v2 → `HashFsV2Archive` (`Container` = `zip` / `hashfs1` / `hashfs2`) |
| `src/core/vfs/GameDataMount.cs` | ETS2 install mounting: `BUS_DRIVER_ETS2`, `BUS_DRIVER_ETS2_DLC` |
| `src/core/fs/GDeflate.cs` | GDeflate tile decoder (see its own header for attribution) |
| `src/core/fs/TobjTexture.cs` | texture-object → DDS reconstruction |
| `tools/BusDriver.Smoke/HashFsV2Tests.cs` | `--scs-v2-tests` |
| `tools/BusDriver.Smoke/GDeflateTests.cs` | `--gdeflate-tests` (GDeflate + tobj→DDS against the local install), `--format-probe`, `--dump-proof` |
| `tools/BusDriver.Smoke/ScsArchiveCommands.cs` | `--scs-info/list/cat/extract/verify` for v2 |

Public reader surface: `TryResolve(path, out Entry)`, `TryGetEntry(hash, out Entry)`,
`HashPath(path)`, `Exists`, `OpenRead`, `EnumerateFiles(prefix, pattern)`, `GetParts(hash)`,
`TryGetTextureInfo(hash, out TextureInfo)`, `ReadPayload(hash)` (raw compressed bytes, GDeflate
included), `ReadEntry(hash)` (files and directory listings), `Entries`, `FileCount`,
`DirectoryCount`, `UnresolvedHashes`, `Diagnostics`.

### Mounting an ETS2 install

An ETS2 install has no usable `base/` directory, so `GameDataMount` recognises it by the presence of
`base.scs` + `def.scs` and mounts the whole archive set instead:

```powershell
$env:BUS_DRIVER_ETS2       = 'D:\Users\SteamLibrary\steamapps\common\Euro Truck Simulator 2'
$env:BUS_DRIVER_ETS2_DLC   = 'bus'   # all (default) | none | bus,dlc_bus.scs,...
dotnet run --project tools/BusDriver.Smoke -- --scs-v2-tests
```

Layer order (highest priority first): `mods/`, DLC archives, then
`def.scs`, `base_vehicle.scs`, `base_share.scs`, `base_map.scs`, `base.scs`, `effect.scs`,
`locale.scs`, `core.scs`, `version.scs`, `base_cfg.scs`, then the project `config/` overlay.
DLC priority is read from each archive's `<dlc>.manifest.sii` (`relative_priority: 107` for
`dlc_bus.scs`; ties break on the file name) so newer DLC content overrides older DLC content.

### CLI

```powershell
dotnet run --project tools/BusDriver.Smoke -- --scs-info   <archive.scs>
dotnet run --project tools/BusDriver.Smoke -- --scs-list   <archive.scs> [prefix] [pattern]
dotnet run --project tools/BusDriver.Smoke -- --scs-cat    <archive.scs> <game/path>
dotnet run --project tools/BusDriver.Smoke -- --scs-cat    <archive.scs> #<entry-hash>
dotnet run --project tools/BusDriver.Smoke -- --scs-extract <archive.scs> <outputDir> [prefix]
dotnet run --project tools/BusDriver.Smoke -- --scs-v2-tests
```

`--scs-info` prints the header, directory/file counts, compression mix, unresolved entries and
top-level roots; it also sums every non-GDeflate payload, which is why a run over `base.scs`
(9.5 GB) takes ~27 s while `def.scs` (110 MB) takes a second.

## Verification (retail ETS2 1.52, HashFS v2)

| Archive | Entries | Files | Directories | Unresolved | Notes |
|---|---|---|---|---|---|
| `def.scs` | 68,372 | 66,066 | 2,306 | 0 | 66,066/66,066 byte-identical to the `scs_extractor` tree |
| `base.scs` | 181,525 | 179,221 | 2,303 | 1 | 839 stored / 143,280 zlib / 35,103 GDeflate |
| `base_vehicle.scs` | 54,724 | 51,237 | 3,487 | 0 | 18,276 GDeflate |
| `base_share.scs` | 44,102 | 42,877 | 1,223 | 2 | 10,692 GDeflate |
| `base_map.scs` | 2,196 | 2,177 | 19 | 0 | no textures |
| `dlc_bus.scs` | 4,501 | 3,845 | 656 | 0 | coaches DLC; 111 stored / 2,805 zlib / 929 GDeflate |
| `core.scs` | 24 | 18 | 2 | 4 | 4 orphans, all SII readable by hash |
| `locale.scs` | 565 | 521 | 44 | 0 | subtree root |
| `version.scs` | 2 | 1 | 1 | 0 | |

The official `scs_extractor` shipped with 1.52 is older than the coaches DLC and aborts on
`dlc_bus.scs` (`fs_hashfs_v2.cpp: get_meta_token_name: Unsupported meta type`), which is why the
name/part decoding above is validated against `def.scs` and the game's own strings instead.

## Known limitations

- **`scs_extractor` compat**: the reader decodes what the shipped extractor cannot; there is no
  intent to produce files byte-identical to extractor output for GDeflate textures — those are
  rebuilt as DDS from the footprint description.
- **Single-file archives** (`base_cfg.scs`) have no directory entry; read the lone entry by hash.
- **Model containers changed in 1.50**. The coach `.pmg`/`.pmd` files no longer start with the
  classic `Pmg`/`Pmd` text magic but with `15 67 6d 50` (u32 `0x506d6715`) and a table-style
  `.pmd` (u32 version 4). Archive reading is unaffected; the model decoders in `src/core/fs/` still
  target the classic containers (see `docs/scs-scania-formats.md`).

## Attribution

The HashFS v2 layout, GDeflate bitstream and tobj→DDS reconstruction were derived from
[`Wilps93/scs_tools`](https://github.com/Wilps93/scs_tools) (MIT). The files consumed as reference
live under `recon/ets2/scs_tools_ref/` and are not part of the build.
